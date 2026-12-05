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
/// and the flag spelling that compiles is named. Read under both front ends.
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
        Assert.Contains("_set = False", ex.Message);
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
    public void ADeclaredOptionalGlobalAssignedInAFunctionIsRefused(bool cpython)
    {
        // The declared form lowered the function's store to nothing and folded every `is None`.
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x: Optional[uint8] = 0\ndef setn():\n    global x\n    x = None\ndef main():\n    setn()\n    if x is None:\n        PORTB.value = 1\nmain()\n"));
        Assert.Contains("declared Optional and assigned inside a function", ex.Message);
        Assert.Equal(5, ex.Line);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalThatOnlyEverHoldsNumbersOrOnlyASequenceStillCompiles(bool cpython)
    {
        Gen(cpython, Head + "x = 0\ndef sets():\n    global x\n    x = 5\ndef main():\n    sets()\n    PORTB.value = x\nmain()\n");
        Gen(cpython, Head + "t = (1, 2)\ndef sett():\n    global t\n    t = (3, 4)\ndef main():\n    sett()\nmain()\n");
    }

    private static string Rest(string fnDef, string setBody) => Head + fnDef
        + "def sets(a: uint8):\n    global x\n    x = " + setBody + "\ndef main():\n    sets(PORTB.value)\n"
        + "    if x is None:\n        PORTB.value = 1\nmain()\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANoneGlobalFilledByArithmeticInAFunctionIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "x = None\n" + Rest("", "a + 1")));
        Assert.Contains("_set = False", ex.Message);
        Assert.Equal(1, ex.Line);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANoneGlobalFilledByACallOrANameInAFunctionIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "x = None\n" + Rest("def g() -> uint8:\n    return 9\n", "g()")));
        Assert.Contains("_set = False", ex.Message);
        var named = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "x = None\n" + Rest("", "a")));
        Assert.Contains("holds None here and another value elsewhere", named.Message);
        Assert.Contains("_set = False", named.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANumberGlobalFilledByACallThatReturnsNoneIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "x = 0\n" + Rest("def f():\n    return None\n", "f()")));
        Assert.Contains("holds a number elsewhere and None here", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANumberGlobalFilledByACallThatMayReturnNoneIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "x = 0\n" + Rest("def f(a: uint8) -> Optional[uint8]:\n    if a > 3:\n        return a\n    return None\n", "f(a)")));
        Assert.Contains("this call can hand back None", ex.Message);
        Assert.Contains("_set = False", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANumberGlobalFilledByNumbersStillCompiles(bool cpython)
    {
        Gen(cpython, "x = 0\n" + Rest("def f(a: uint8) -> uint8:\n    return a\n", "f(a)"));
        Gen(cpython, "x = 0\n" + Rest("", "a + 1"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANumberGlobalFilledByAnImportedNoneCallIsRefusedAtTheStore(bool cpython)
    {
        var lib = Parse("def noop():\n    return None\n", cpython);
        var main = Parse(Head + "from lib8 import noop\nx = 0\ndef sets():\n    global x\n    x = noop()\n"
            + "def main():\n    sets()\n    if x is None:\n        PORTB.value = 1\nmain()\n", cpython);
        var ex = Assert.ThrowsAny<CompilerError>(() => new IRGenerator().Generate(main,
            new Dictionary<string, ProgramNode> { ["lib8"] = lib }, new DeviceConfig { Arch = "avr", Chip = "atmega328p" }));
        Assert.Contains("this call hands back None", ex.Message);
        Assert.Contains("_set = False", ex.Message);
    }

    private const string UseX = "def use():\n    if x is None:\n        PORTB.value = 1\n    else:\n        PORTB.value = x\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANoneGlobalStoredUnderAConditionAndReadByAFunctionIsRefused(bool cpython)
    {
        // The function's test had no tag to read, so it took the module's `x = None` and always wrote 1.
        var g = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n" + UseX + "use()\n"));
        Assert.Contains("holds None here and another value elsewhere", g.Message);
        Assert.Equal(2, g.Line);
        // The same with the def written above the conditional store.
        var h = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x = None\n" + UseX + "if PORTB.value == 3:\n    x = PORTB.value\nuse()\n"));
        Assert.Contains("holds None here and another value elsewhere", h.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredOptionalGlobalStoredUnderAConditionAndReadByAFunctionIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "from pymcu.types import uint8\nfrom typing import Optional\n"
            + "x: Optional[uint8] = None\nif PORTB.value == 3:\n    x = PORTB.value\n" + UseX + "use()\n"));
        Assert.Contains("assigned here from a value the compiler cannot fold", ex.Message);
        Assert.Equal(6, ex.Line);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANoneGlobalStoredUnderAConditionAndReadOnlyByTheModuleStillCompiles(bool cpython)
    {
        // No other frame sees the name: the module's own flow carries its None state.
        Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "if x is None:\n    PORTB.value = 1\nelse:\n    PORTB.value = x\n");
        // A function whose own local shares the spelling does not read the global.
        Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "def other():\n    x = 5\n    PORTB.value = x\nif x is None:\n    PORTB.value = 1\nother()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStraightLineNoneThenValueReadByADefStillCompiles(bool cpython)
    {
        // Ordered with the module's other code, and the def runs after both stores: nothing is lost.
        Gen(cpython, Head + "x = None\nx = PORTB.value\n" + UseX + "use()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANoneStoredByAFunctionIntoAGlobalInitialisedFromARegisterIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x = PORTB.value\ndef clear():\n    global x\n    x = None\n" + UseX + "clear()\nuse()\n"));
        Assert.Contains("holds None here and another value elsewhere", ex.Message);
    }
}
