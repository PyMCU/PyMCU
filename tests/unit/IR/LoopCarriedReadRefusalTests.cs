using System.Collections.Generic;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A read inside a loop of a name the function assigns further down the body is refused (the
/// local is made where its first assignment is lowered), and the refusal says so instead of
/// calling the name never assigned. Read under both front ends.
/// </summary>
public class LoopCarriedReadRefusalTests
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
    public void ALoopCarriedReadOfANameAssignedBelowItIsNotCalledNeverAssigned(bool cpython)
    {
        // Read on the first pass, unguarded, before the assignment below it: UnboundLocalError.
        var msg = Refusal(cpython, Head
            + "def main():\n    n: uint8 = PIND.value\n    while n > 0:\n        PORTB.value = last\n"
            + "        last = n\n        n -= 1\nmain()\n");
        Assert.Contains("'last' is read in main() on the first pass of a loop, before any assignment to it", msg);
        Assert.DoesNotContain("never assigned", msg);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameNoFunctionAssignsIsStillNeverAssigned(bool cpython)
    {
        var msg = Refusal(cpython, Head
            + "def main():\n    n: uint8 = PIND.value\n    while n > 0:\n        PORTB.value = ghost\n        n -= 1\nmain()\n");
        Assert.Contains("never assigned", msg);
    }
}
