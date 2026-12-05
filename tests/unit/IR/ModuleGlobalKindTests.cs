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
/// A module global holds one kind of value. A number global that is assigned None or a tuple
/// somewhere else was lowered by dropping that assignment; it is refused where it is written,
/// and the Optional spelling that compiles is named. Read under both front ends.
/// </summary>
public class ModuleGlobalKindTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string src) =>
        new IRGenerator().Generate(Parse(src, cpython), new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });

    private const string Head = "from pymcu.chips.atmega328p import PORTB\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANumberGlobalAssignedNoneInAFunctionIsRefusedAtTheAssignment(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x = 0\ndef setn():\n    global x\n    x = None\ndef main():\n    setn()\n    if x is None:\n        PORTB.value = 1\nmain()\n"));
        Assert.Contains("holds a number elsewhere and None here", ex.Message);
        Assert.Contains("Optional[", ex.Message);
        Assert.Equal(5, ex.Line);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANoneGlobalAssignedANumberInAFunctionIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x = None\ndef sets():\n    global x\n    x = 5\ndef main():\n    sets()\n    if x is not None:\n        PORTB.value = x\nmain()\n"));
        Assert.Contains("holds a number elsewhere and None here", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATupleAssignedToANumberGlobalIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x = 0\ndef sett():\n    global x\n    x = (1, 2)\ndef main():\n    sett()\n    PORTB.value = x\nmain()\n"));
        Assert.Contains("a tuple or list here", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredOptionalGlobalTakesNoneAndANumber(bool cpython)
    {
        var ir = Gen(cpython, Head
            + "x: Optional[uint8] = 0\ndef setn():\n    global x\n    x = None\ndef main():\n    setn()\n    if x is None:\n        PORTB.value = 1\nmain()\n");
        Assert.Contains(ir.Functions, f => f.Name == "main");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalThatOnlyEverHoldsNumbersOrOnlyASequenceStillCompiles(bool cpython)
    {
        Gen(cpython, Head + "x = 0\ndef sets():\n    global x\n    x = 5\ndef main():\n    sets()\n    PORTB.value = x\nmain()\n");
        Gen(cpython, Head + "t = (1, 2)\ndef sett():\n    global t\n    t = (3, 4)\ndef main():\n    sett()\nmain()\n");
    }
}
