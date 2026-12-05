using System.Collections.Generic;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A program that stays refused says why. Each of these used to name something that was not the
/// cause (an integer, a function nothing defines, an expression type, a name never assigned);
/// the message now names the list or the loop, and the advice it gives is one that compiles.
/// Read under both front ends.
/// </summary>
public class RefusalNamesTheCauseTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, string file, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, file)
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static string Refusal(bool cpython, string main, string? ma = null)
    {
        var mm = new Dictionary<string, ProgramNode>();
        if (ma != null) mm["ma"] = Parse(ma, "ma.py", cpython);
        var ex = Assert.ThrowsAny<CompilerError>(() => new IRGenerator().Generate(
            Parse(main, "main.py", cpython), mm, new DeviceConfig { Arch = "avr", Chip = "atmega328p" }));
        return ex.Message;
    }

    private const string Head = "from pymcu.chips.atmega328p import PORTB, PIND\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ReverseOnAListLiteralNamesTheListAndTheSwap(bool cpython)
    {
        foreach (var src in new[]
        {
            Head + "L = [3, 1, 2]\nL.reverse()\ndef main():\n    PORTB.value = L[0]\nmain()\n",
            Head + "L = [3, 1, 2]\ndef f():\n    global L\n    L.reverse()\ndef main():\n    f()\n    PORTB.value = L[0]\nmain()\n",
        })
        {
            var msg = Refusal(cpython, src);
            Assert.Contains("'L.reverse()' is not supported", msg);
            Assert.Contains("L[i], L[j] = L[j], L[i]", msg);
            Assert.DoesNotContain("is an integer", msg);
            Assert.DoesNotContain("undefined function", msg);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ExtendInALoopNamesTheListNotTheExpressionType(bool cpython)
    {
        var msg = Refusal(cpython, Head
            + "L = [3, 1, 2]\ndef main():\n    i: uint8 = 0\n    while i < 2:\n        L.extend([4])\n        i += 1\n"
            + "    PORTB.value = len(L)\nmain()\n");
        Assert.Contains("L.extend() runs in a different context", msg);
        Assert.DoesNotContain("PyMCU.Frontend", msg);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ExtendOnAnImportedListLiteralIsNotCalledAnUntypedEmptyList(bool cpython)
    {
        var msg = Refusal(cpython, Head + "from ma import L\ndef main():\n    L.extend([8])\n    PORTB.value = L[0]\nmain()\n",
            "L = [3, 1, 2]\n");
        Assert.Contains("'L' is a list literal fixed at compile time", msg);
        Assert.DoesNotContain("untyped", msg);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReadPastAnExtendLoweredLaterSaysTheExtendIsTheCause(bool cpython)
    {
        var msg = Refusal(cpython, Head + "from ma import L\ndef main():\n    PORTB.value = L[3]\nmain()\n",
            "L = [3, 1, 2]\nL.extend([4])\n");
        Assert.Contains("array index 3 out of range", msg);
        Assert.Contains("extend() elsewhere", msg);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnOrdinaryIndexErrorGetsNoExtendNote(bool cpython)
    {
        var msg = Refusal(cpython, Head + "L = [3, 1, 2]\ndef main():\n    PORTB.value = L[5]\nmain()\n");
        Assert.Contains("array index 5 out of range", msg);
        Assert.DoesNotContain("extend", msg);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AListMethodThatIsMissingSaysWhatARunTimeListHas(bool cpython)
    {
        var msg = Refusal(cpython, Head
            + "def main():\n    L: list[uint8] = [3, 1, 2]\n    L.reverse()\n    PORTB.value = L[0]\nmain()\n");
        Assert.Contains("list.reverse(): method not supported", msg);
        Assert.Contains("append() and clear()", msg);
    }
}
