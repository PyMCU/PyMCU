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
/// Programs the name tables cannot hold, refused where the name is written, and the near
/// neighbours that are legal Python and must keep compiling: a read before a local binding,
/// a class spelled like a module, an array bound to another array.
/// </summary>
public class NameRefusalsTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, string file, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, file)
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string main, params (string Name, string Src)[] mods)
    {
        var mm = new Dictionary<string, ProgramNode>();
        foreach (var (n, s) in mods) mm[n] = Parse(s, n + ".py", cpython);
        return new IRGenerator().Generate(Parse(main, "main.py", cpython), mm,
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private static CompilerError Refused(bool cpython, string main, params (string Name, string Src)[] mods) =>
        Assert.Throws<CompilerError>(() => Gen(cpython, main, mods));

    private static List<string> Arrays(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body)
            .SelectMany(i => i switch
            {
                ArrayLoad l => new[] { l.ArrayName },
                ArrayStore s => new[] { s.ArrayName },
                _ => System.Array.Empty<string>(),
            }).Distinct().ToList();

    // ----- a read before the binding that makes the name a local ---------------------------

    private const string X = "from pymcu.types import uint8, ptr\nG: ptr[uint8] = ptr(0x3E)\nx: uint8 = 5\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnOrdinaryFunctionThatReadsThenAssignsAGlobalsName_IsRefusedAtTheRead(bool cpython)
    {
        var ex = Refused(cpython, X + "def f() -> uint8:\n    y = x + 1\n    x = 3\n    return y\ndef main():\n    G.value = f()\n");
        Assert.Contains("'x' is assigned later in f()", ex.Message);
        Assert.Equal(5, ex.Line);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnOrdinaryFunctionThatReadsThenBindsTheNameAsALoopVariable_IsRefused(bool cpython)
    {
        var ex = Refused(cpython, X + "def f():\n    G.value = x\n    for x in range(3):\n        pass\ndef main():\n    f()\n");
        Assert.Contains("'x' is assigned later in f()", ex.Message);
    }

    // The read hides inside an expression the walk used to skip: every shape is the same
    // UnboundLocalError in Python, and the refusal must name the read wherever it sits.
    [Theory]
    [InlineData(false, "a, b = x, p")]
    [InlineData(true, "a, b = x, p")]
    [InlineData(false, "a = [x, p]")]
    [InlineData(true, "a = [x, p]")]
    [InlineData(false, "a = f\"{x}\"")]
    [InlineData(true, "a = f\"{x}\"")]
    [InlineData(false, "a = lambda: x")]
    [InlineData(true, "a = lambda: x")]
    [InlineData(false, "a = {1: x}")]
    [InlineData(true, "a = {1: x}")]
    [InlineData(false, "a = p if x else 0")]
    [InlineData(true, "a = p if x else 0")]
    [InlineData(false, "a = [i + x for i in range(2)]")]
    [InlineData(true, "a = [i + x for i in range(2)]")]
    [InlineData(false, "a = p[x]")]
    [InlineData(true, "a = p[x]")]
    [InlineData(false, "raise ValueError(x)")]
    [InlineData(true, "raise ValueError(x)")]
    public void AReadBeforeTheLocalBindingInsideAnExpressionOrRaise_IsRefused(bool cpython, string read)
    {
        var ex = Refused(cpython, X + "def f(p: uint8) -> uint8:\n    " + read + "\n    x = 3\n    return p\n" +
            "def main():\n    G.value = f(1)\n");
        Assert.Contains("'x' is assigned later in f()", ex.Message);
    }

    // The arms of an if/try/match are alternatives: a binding in one arm is no binding on the
    // path through another, so a read there is a read before the binding.
    [Theory]
    [InlineData(false, "if p:\n        x = 2\n    else:\n        return x")]
    [InlineData(true, "if p:\n        x = 2\n    else:\n        return x")]
    [InlineData(false, "if p:\n        x = 2\n    elif p == 3:\n        return x\n    else:\n        x = 4")]
    [InlineData(true, "if p:\n        x = 2\n    elif p == 3:\n        return x\n    else:\n        x = 4")]
    [InlineData(false, "try:\n        x = 2\n    except ValueError:\n        return x")]
    [InlineData(true, "try:\n        x = 2\n    except ValueError:\n        return x")]
    [InlineData(false, "match p:\n        case 1:\n            x = 2\n        case _:\n            return x")]
    [InlineData(true, "match p:\n        case 1:\n            x = 2\n        case _:\n            return x")]
    public void AReadInAnArmThatDoesNotBindTheName_IsRefused(bool cpython, string arms)
    {
        var ex = Refused(cpython, X + "def f(p: uint8) -> uint8:\n    " + arms + "\n    x = 3\n    return p\n" +
            "def main():\n    G.value = f(1)\n");
        Assert.Contains("'x' is assigned later in f()", ex.Message);
    }

    // Every way through binds it, or leaves the path: the read after is of a bound local.
    [Theory]
    [InlineData(false, "if p:\n        x = 2\n    else:\n        x = 4\n    y = x")]
    [InlineData(true, "if p:\n        x = 2\n    else:\n        x = 4\n    y = x")]
    [InlineData(false, "if p:\n        x = 2\n    else:\n        return p\n    y = x")]
    [InlineData(true, "if p:\n        x = 2\n    else:\n        return p\n    y = x")]
    [InlineData(false, "try:\n        x = 2\n    except ValueError:\n        x = 4\n    y = x")]
    [InlineData(true, "try:\n        x = 2\n    except ValueError:\n        x = 4\n    y = x")]
    [InlineData(false, "match p:\n        case 1:\n            x = 2\n        case _:\n            x = 4\n    y = x")]
    [InlineData(true, "match p:\n        case 1:\n            x = 2\n        case _:\n            x = 4\n    y = x")]
    public void AReadAfterArmsThatAllBindTheName_IsNotARead(bool cpython, string arms)
    {
        Gen(cpython, X + "def f(p: uint8) -> uint8:\n    " + arms + "\n    return p\n" +
            "def main():\n    G.value = f(1)\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReadInANestedDefBeforeTheLocalBinding_IsRefused(bool cpython)
    {
        var ex = Refused(cpython, X + "def f(p: uint8) -> uint8:\n    @inline\n    def h() -> uint8:\n        return x\n" +
            "    x = 3\n    return h()\ndef main():\n    G.value = f(1)\n");
        Assert.Contains("'x' is assigned later in f()", ex.Message);
    }

    // A comprehension's own target and a lambda's parameter are not the function's local.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AComprehensionTargetOrLambdaParameterSpelledLikeTheLocal_IsNotARead(bool cpython)
    {
        foreach (var shadow in new[] { "a = [x for x in range(2)]", "a = lambda x: x" })
        {
            try
            {
                Gen(cpython, X + "def f(p: uint8) -> uint8:\n    " + shadow + "\n    x = 3\n    return p\n" +
                    "def main():\n    G.value = f(1)\n");
            }
            catch (CompilerError ex)
            {
                Assert.DoesNotContain("is assigned later", ex.Message);
            }
        }
    }

    // ----- a name the module declares const -------------------------------------------------

    private const string Lim = "from pymcu.types import uint8, const\nLIM: const[uint8] = 10\n";

    // Python: the assignment in an ordinary function binds a local, and the module's constant is
    // another name. Only `global LIM`, or the module's own top level, would be writing it.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionThatAssignsAModuleConstsName_WritesALocalAndTheConstIsUntouched(bool cpython)
    {
        var ir = Gen(cpython, Lim + "def f(p: uint8) -> uint8:\n    LIM = p\n    return LIM + 1\n" +
            "def main():\n    r = f(3) + LIM\n");
        var written = ir.Functions.Where(f => f.Name == "f").SelectMany(f => f.Body)
            .SelectMany(i => i is Copy { Dst: Variable v } ? new[] { v.Name } : System.Array.Empty<string>()).ToList();
        Assert.Contains("f.LIM", written);
        Assert.DoesNotContain("LIM", written);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionThatDeclaresAModuleConstGlobalAndAssignsIt_IsStillRefused(bool cpython)
    {
        var ex = Refused(cpython, Lim + "def f(p: uint8):\n    global LIM\n    LIM = p\ndef main():\n    f(3)\n");
        Assert.Contains("cannot assign to constant 'LIM'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TheTopLevelAssigningAConst_IsStillRefused(bool cpython)
    {
        var ex = Refused(cpython, Lim + "LIM = 3\ndef main():\n    pass\n");
        Assert.Contains("cannot assign to constant 'LIM'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void MainThatReadsThenBindsTheNameWithAWalrus_IsRefused(bool cpython)
    {
        var ex = Refused(cpython, X + "def main():\n    G.value = x\n    if (x := 3) > 1:\n        G.value = 0\n");
        Assert.Contains("'x' is assigned later in main()", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void MainThatReadsThenBindsTheNameInAnExceptHandler_IsRefused(bool cpython)
    {
        var ex = Refused(cpython, X +
            "def main():\n    G.value = x\n    try:\n        G.value = 1\n    except ValueError as x:\n        G.value = 2\n");
        Assert.Contains("'x' is assigned later in main()", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ARepeatedReadAboveABindingInTheSameLoop_IsRefusedAsAPyMCULimitation(bool cpython)
    {
        var ex = Refused(cpython, X +
            "def main():\n    for i in range(G.value):\n        if i > 0:\n            G.value = x\n        x = i\n");
        Assert.Contains("inside the loop that reads it", ex.Message);
        Assert.Contains("PyMCU limitation", ex.Message);
    }

    // An imported module's function that assigns the module's own global's name makes a local.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AnImportedModulesFunctionThatAssignsItsGlobalsName_WritesALocal(bool cpython)
    {
        var ir = Gen(cpython, X + "import m\ndef main():\n    G.value = m.f()\n",
            ("m", "x = 7\ndef f() -> uint8:\n    x = 2\n    return x + 1\n"));
        var written = ir.Functions.Where(f => f.Name == "m_f").SelectMany(f => f.Body)
            .OfType<Copy>().Select(c => c.Dst).OfType<Variable>().Select(v => v.Name).ToList();
        Assert.Contains("m_f.x", written);
        Assert.DoesNotContain("m_x", written);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameThatIsAParameterOrBoundBeforeItsRead_IsAccepted(bool cpython)
    {
        Gen(cpython, X + "def f(x: uint8) -> uint8:\n    return x + 1\n" +
            "def main():\n    G.value = f(2)\n    G.value = x\n");
        Gen(cpython, X + "def main():\n    global x\n    G.value = x\n    x = 3\n");
    }

    // ----- a class spelled like a module ---------------------------------------------------

    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassThatUsesNothingOfItsModuleBesidesAModuleOfTheSameSpelling_Compiles(bool cpython)
    {
        var a = "class b:\n    def __init__(self):\n        self.v = 3\n    def m(self) -> int:\n        return self.v\n";
        var ab = "def f() -> int:\n    return 4\n";
        var ir = Gen(cpython, "import a\nimport a_b\nr = a.b().m()\ns = a_b.f()\n", ("a", a), ("a_b", ab));
        Assert.Contains(ir.Functions, f => f.Name == "a_b_f");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodThatReadsAGlobalOfItsModule_IsRefusedWhenAModuleHasTheClassSpelling(bool cpython)
    {
        // Looked up under the class's prefix, which is a_b's: a_b does not have `_buf`, and a
        // method that is not inlined stops with "name '_buf' is not defined".
        var a = "_buf = bytearray(4)\nclass b:\n    def m(self, i: int) -> int:\n        return _buf[i]\n";
        var ab = "_other = bytearray(8)\ndef f(i: int) -> int:\n    return _other[i]\n";
        var ex = Refused(cpython, "import a\nimport a_b\nr = a.b().m(1)\ns = a_b.f(1)\n", ("a", a), ("a_b", ab));
        Assert.Contains("'_buf'", ex.Message);
        Assert.Contains("a_b", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassAndAModuleWhoseOnlySharedNamesAreLocals_Compile(bool cpython)
    {
        Gen(cpython, "import a\nimport a_b\nr = a.b().m(3)\ns = a_b.f()\n",
            ("a", "class b:\n    def m(self, i: int) -> int:\n        n = i + 1\n        return n\n"),
            ("a_b", "n: int = 50\ni: int = 60\ndef f() -> int:\n    return n + i\n"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodCalledLikeAFunctionOfTheSpelledModule_IsRefusedNamingTheName(bool cpython)
    {
        var ex = Refused(cpython, "import a\nimport a_b\nr = a.b().m()\ns = a_b.m()\n",
            ("a", "class b:\n    def m(self) -> int:\n        return 1\n"), ("a_b", "def m() -> int:\n    return 2\n"));
        Assert.Contains("'m'", ex.Message);
        Assert.Contains("PyMCU limitation", ex.Message);
        Assert.Contains("a_b", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodThatReadsAModuleFunctionTheSpelledModuleAlsoHas_IsRefused(bool cpython)
    {
        var ex = Refused(cpython, "import a\nimport a_b\nr = a.b().m()\ns = a_b.helper()\n",
            ("a", "class b:\n    def m(self) -> int:\n        return helper()\ndef helper() -> int:\n    return 1\n"),
            ("a_b", "def helper() -> int:\n    return 2\n"));
        Assert.Contains("'helper'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassSpelledLikeAModuleThatIsNotInTheProgram_Compiles(bool cpython)
    {
        Gen(cpython, "import a\nr = a.b().m()\n",
            ("a", "x: int = 10\nclass b:\n    def m(self) -> int:\n        global x\n        x = x + 1\n        return x\n"));
    }

    // ----- an array bound to another array -------------------------------------------------

    private const string M = "buf = bytearray(4)\ndef get(i: int) -> int:\n    return buf[i]\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void WritingIntoAnImportedArrayByIndex_WritesTheImportedStorage(bool cpython)
    {
        var ir = Gen(cpython, "import m\nfrom m import buf\nbuf[0] = 1\nx = m.get(0)\ny = m.buf[0]\nz = buf[0]\n", ("m", M));
        Assert.Equal(new[] { "m_buf" }, Arrays(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionLocalArrayOfTheImportedSpelling_IsALocalArray(bool cpython)
    {
        var ir = Gen(cpython, "import m\nfrom m import buf\ndef f() -> int:\n    buf = bytearray(2)\n    buf[0] = 7\n    return buf[0]\n" +
            "buf[0] = 3\nx = f()\ny = m.get(0)\n", ("m", M));
        Assert.Equal(new[] { "f.buf" }, Arrays(ir, "f"));
        Assert.Contains("m_buf", Arrays(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ArraysUnderAnotherName_KeepTheirOwnStorage(bool cpython)
    {
        var ir = Gen(cpython, "import m\nfrom m import buf as mb\nbuf = bytearray(2)\nbuf[0] = 4\nmb[0] = 8\nx = buf[0]\ny = mb[0]\n", ("m", M));
        Assert.Equal(new[] { "buf", "m_buf" }, Arrays(ir, "main").OrderBy(n => n).ToArray());
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAnnotatedRebindingOfAnImportedArray_IsRefused(bool cpython)
    {
        var ex = Refused(cpython, "from m import buf\nx = buf[0]\nbuf: bytearray = bytearray(2)\ny = buf[0]\n", ("m", M));
        Assert.Contains("imported from 'm'", ex.Message);
        Assert.Contains("PyMCU limitation", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnImportedArrayNameBoundToAnotherArrayOrInsideAnIf_IsRefused(bool cpython)
    {
        Assert.Contains("imported from 'm'", Refused(cpython,
            "from m import buf\nother = bytearray(3)\nbuf = other\n", ("m", M)).Message);
        Assert.Contains("imported from 'm'", Refused(cpython,
            "from m import buf\nx = buf[0]\nif x == 0:\n    buf = bytearray(2)\n", ("m", M)).Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void GlobalDeclaredAndBoundToANewArrayInAFunction_IsRefused(bool cpython)
    {
        var own = Refused(cpython,
            "buf = bytearray(4)\ndef f():\n    global buf\n    buf = bytearray(2)\n    buf[0] = 7\nbuf[0] = 3\nf()\nx = buf[0]\n");
        Assert.Contains("`global buf`", own.Message);
        Assert.Contains("f()", own.Message);
        var imported = Refused(cpython,
            "from m import buf\ndef f():\n    global buf\n    buf = bytearray(2)\nf()\nx = buf[0]\n", ("m", M));
        Assert.Contains("`global buf`", imported.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void GlobalDeclaredAndWrittenIntoByIndex_IsAccepted(bool cpython)
    {
        var ir = Gen(cpython, "buf = bytearray(4)\ndef f():\n    global buf\n    buf[0] = 7\nf()\nx = buf[0]\n");
        Assert.Contains("buf", Arrays(ir, "f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AssigningAnArrayToAnImportedModulesName_IsRefusedAndIndexingItIsNot(bool cpython)
    {
        var ex = Refused(cpython, "import m\nm.buf = bytearray(4)\nx = m.get(0)\n", ("m", M));
        Assert.Contains("'m.buf'", ex.Message);
        Assert.Contains("PyMCU limitation", ex.Message);
        var ir = Gen(cpython, "import m\nm.buf[0] = 6\nx = m.buf[0]\ny = m.get(0)\n", ("m", M));
        Assert.Equal(new[] { "m_buf" }, Arrays(ir, "main"));
        var inFn = Refused(cpython, "import m\ndef f():\n    m.buf = bytearray(4)\nf()\n", ("m", M));
        Assert.Contains("'m.buf'", inFn.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ImportingTheSameModuleTwice_IsNotAnError(bool cpython)
    {
        Gen(cpython, "import m\nimport m\nx = m.get(0)\n", ("m", M));
    }
}
