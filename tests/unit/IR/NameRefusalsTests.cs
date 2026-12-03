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

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameThatIsAParameterOrBoundBeforeItsRead_IsAccepted(bool cpython)
    {
        Gen(cpython, X + "def f(x: uint8) -> uint8:\n    return x + 1\n" +
            "def main():\n    G.value = f(2)\n    G.value = x\n");
        Gen(cpython, X + "def main():\n    global x\n    G.value = x\n    x = 3\n");
    }
}
