using System.Collections.Generic;
using System.Linq;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// The key a name is stored under at the sites that take it from the name-resolution pass:
/// a local that shadows a global, a global declared in a function, an @inline callee's local
/// that has the caller's name, and an except-as name. Read off the IR, under both front ends.
/// </summary>
public class NameKeySiteTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramIR Gen(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" });
    }

    /// The variables a function's copies write to.
    private static HashSet<string> Written(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).OfType<Copy>()
            .Select(c => c.Dst).OfType<Variable>().Select(v => v.Name).ToHashSet();

    private static HashSet<string> WrittenEverywhere(ProgramIR ir) =>
        ir.Functions.SelectMany(f => f.Body).OfType<Copy>()
            .Select(c => c.Dst).OfType<Variable>().Select(v => v.Name).ToHashSet();

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALocalThatShadowsAGlobal_IsKeyedByItsFunction(bool cpython)
    {
        var ir = Gen("x: uint8 = 1\ndef f() -> uint8:\n    x: uint8 = 3\n    return x\ny: uint8 = f()\n", cpython);
        Assert.Contains("f.x", Written(ir, "f"));
        Assert.DoesNotContain("x", Written(ir, "f"));
        Assert.Contains("x", Written(ir, "main"));
    }

    // CPython scoping: a name an ordinary function assigns, in any binding form, and does not
    // declare `global` is a local of it for the whole body. The module's x is never written.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnannotatedAssignmentInAnOrdinaryFunction_IsALocalAndTheGlobalIsUntouched(bool cpython)
    {
        var ir = Gen("x = 5\ndef f(p: uint8) -> uint8:\n    x = p + 1\n    return x\nr: uint8 = f(2)\n", cpython);
        Assert.Contains("f.x", WrittenAnywhere(ir, "f"));
        Assert.DoesNotContain("x", WrittenAnywhere(ir, "f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATupleUnpackingInAnOrdinaryFunction_IsALocalAndTheGlobalIsUntouched(bool cpython)
    {
        var ir = Gen("x = 5\ndef f(p: uint8) -> uint8:\n    a, x = p, p + 1\n    return a + x\nr: uint8 = f(2)\n", cpython);
        Assert.Contains("f.x", WrittenAnywhere(ir, "f"));
        Assert.DoesNotContain("x", WrittenAnywhere(ir, "f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ARuntimeListRebindInAnOrdinaryFunction_IsALocalAndTheGlobalIsUntouched(bool cpython)
    {
        var ir = Gen("x = [1, 2, 3]\ndef f(n: uint8) -> uint8:\n    x = [0] * n\n    return len(x)\nr: uint8 = f(2)\n", cpython);
        Assert.Contains("f.x", WrittenAnywhere(ir, "f"));
        Assert.DoesNotContain("x", WrittenAnywhere(ir, "f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALocalArrayShadowingAGlobalArray_IsItsOwnArray(bool cpython)
    {
        var ir = Gen("x = bytearray(2)\ndef f(n: uint8) -> uint8:\n    x = bytearray(4)\n    x[1] = n\n    return x[1]\nr: uint8 = f(2)\n", cpython);
        var arrays = ir.Functions.Where(fn => fn.Name == "f").SelectMany(fn => fn.Body)
            .OfType<ArrayStore>().Select(a => a.ArrayName).ToHashSet();
        Assert.Contains("f.x", arrays);
        Assert.DoesNotContain("x", arrays);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAugmentedAssignmentInAnOrdinaryFunction_IsStillRefusedAsAReadBeforeTheBinding(bool cpython)
    {
        var ex = Assert.Throws<CompilerError>(() =>
            Gen("x = 5\ndef f() -> uint8:\n    x += 1\n    return x\nr: uint8 = f()\n", cpython));
        Assert.Contains("'x' is assigned later in f()", ex.Message);
    }

    /// Every variable a function writes, whatever the instruction that writes it.
    private static HashSet<string> WrittenAnywhere(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body)
            .SelectMany(i => i switch
            {
                Copy c when c.Dst is Variable v => new[] { v.Name },
                Binary b when b.Dst is Variable v => new[] { v.Name },
                Unary u when u.Dst is Variable v => new[] { v.Name },
                Call c when c.Dst is Variable v => new[] { v.Name },
                _ => System.Array.Empty<string>(),
            }).ToHashSet();

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalDeclaredInAFunction_IsKeyedByTheModule(bool cpython)
    {
        var ir = Gen("x: uint8 = 1\ndef g():\n    global x\n    x = 7\ng()\nz: uint8 = x\n", cpython);
        Assert.Contains("x", Written(ir, "g"));
        Assert.DoesNotContain("g.x", Written(ir, "g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlineCalleesLocalWithTheCallersName_IsKeyedByTheExpansion(bool cpython)
    {
        var ir = Gen("@inline\ndef h() -> uint8:\n    x: uint8 = 9\n    return x\n"
                     + "def c() -> uint8:\n    x: uint8 = 1\n    y: uint8 = h()\n    return x + y\n"
                     + "r: uint8 = c()\n", cpython);
        var w = Written(ir, "c");
        Assert.Contains("c.x", w);
        Assert.Contains(w, k => k.StartsWith("inline") && k.EndsWith(".h.x"));
    }

    // The except-as key is bookkeeping, not storage: what it decides is where the name is in
    // scope. It is the handler's own function (and expansion), so the name is readable in the
    // handler and an undefined name in the same function after it.
    private const string Raiser = "def f() -> uint8:\n    try:\n        raise ValueError(\"a\")\n"
        + "    except ValueError as e:\n        return 2\n    return 1\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnExceptAsName_ControlWithoutAnyRead_Compiles(bool cpython)
        => Assert.NotEmpty(Gen(Raiser + "r: uint8 = f()\n", cpython).Functions);

    // An except-as inside an expansion the pass has no frame for (a super() call, a method
    // expanded in place, a nested @inline def, a property setter) is keyed by the expansion.
    private const string Hdr = "from pymcu.types import uint8, ptr\nG: ptr[uint8] = ptr(0x3E)\n";
    private const string Handler = "        try:\n            raise ValueError(\"a\")\n"
        + "        except ValueError as e:\n            G.value = 1\n";

    public static IEnumerable<object[]> ExpansionsWithAnExceptAs()
    {
        var progs = new[]
        {
            Hdr + "class Base:\n    @inline\n    def go(self):\n" + Handler
                + "class D(Base):\n    @inline\n    def go(self):\n        super().go()\nD().go()\n",
            Hdr + "def f():\n    @inline\n    def g():\n" + Handler
                + "    g()\nf()\n",
            Hdr + "class C:\n    def m(self):\n" + Handler + "C().m()\n",
            Hdr + "class P:\n    @property\n    def v(self) -> uint8:\n        return 1\n"
                + "    @v.setter\n    def v(self, x: uint8):\n" + Handler + "p = P()\np.v = 3\n",
        };
        foreach (var p in progs)
            foreach (var cpython in new[] { false, true }) yield return new object[] { p, cpython };
    }

    [Theory, MemberData(nameof(ExpansionsWithAnExceptAs))]
    public void AnExceptAsName_InAnExpansionTheFramesDoNotNameCompiles(string src, bool cpython)
        => Assert.NotEmpty(Gen(src, cpython).Functions);

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnExceptAsName_IsUndefinedAfterItsHandler(bool cpython)
    {
        var src = "def f() -> uint8:\n    try:\n        raise ValueError(\"a\")\n"
            + "    except ValueError as e:\n        pass\n    z: uint8 = e\n    return 1\nr: uint8 = f()\n";
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(src, cpython));
        Assert.Contains("'e'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnExceptAsName_OfAnotherFunction_IsNotInScope(bool cpython)
    {
        var src = Raiser + "def g() -> uint8:\n    z: uint8 = e\n    return 1\nr: uint8 = f()\ns: uint8 = g()\n";
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(src, cpython));
        Assert.Contains("'e'", ex.Message);
    }

    // A property setter's parameter has the global's name: the setter reads and writes its own
    // slot, the module's global is written once (its initialiser) and read as itself.
    private const string SetterOverGlobal = "from pymcu.types import uint8\nvalue: uint8 = 7\n"
        + "class C:\n    def __init__(self):\n        self._x: uint8 = 0\n"
        + "    @property\n    def x(self) -> uint8:\n        return self._x\n"
        + "    @x.setter\n    def x(self, value: uint8):\n{body}"
        + "c = C()\nc.x = 3\nr: uint8 = value\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ASetterParameterNamedLikeAGlobal_IsItsOwnSlot(bool cpython)
    {
        var ir = Gen(SetterOverGlobal.Replace("{body}", "        self._x = value\n"), cpython);
        var main = ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).ToList();
        var dsts = main.OfType<Copy>().Select(c => c.Dst).OfType<Variable>().Select(v => v.Name).ToList();
        Assert.Single(dsts, "value");
        // the argument 3 reaches the field, not the global's 7
        Assert.Contains(main.OfType<Copy>(), c => c.Dst is Variable { Name: "c__x" } && c.Src is Constant { Value: 3 });
        Assert.Contains(main.OfType<Copy>(), c => c.Dst is Variable { Name: "r" } && c.Src is Variable { Name: "value" });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ASetterThatAssignsItsParameter_LeavesTheGlobalAlone(bool cpython)
    {
        var ir = Gen(SetterOverGlobal.Replace("{body}", "        value = value + 1\n        self._x = value\n"), cpython);
        var main = ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).ToList();
        var dsts = main.OfType<Copy>().Select(c => c.Dst).OfType<Variable>().Select(v => v.Name).ToList();
        Assert.Single(dsts, "value");
        Assert.Contains(dsts, n => n != "value" && n.EndsWith("value"));
        Assert.DoesNotContain(main.OfType<Copy>(), c => c.Dst is Variable { Name: "c__x" } && c.Src is Constant { Value: 8 });
        Assert.Contains(main.OfType<Copy>(), c => c.Dst is Variable { Name: "r" } && c.Src is Variable { Name: "value" });
    }
}
