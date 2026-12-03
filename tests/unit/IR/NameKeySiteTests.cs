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
}
