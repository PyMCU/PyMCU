using FluentAssertions;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// `a or b` and `a and b` pick an operand by the truth of the left one. A condition decides
/// that truth at compile time for None and for a name bound to a string, and the value form
/// did not: `x = s0 or one` kept the interned id of "" (nonzero) and `x = nn or one` read a
/// slot that None never wrote. The two spellings now answer the same.
/// </summary>
public class AndOrStaticOperandTests
{
    private static List<Instruction> Main(string src) =>
        new IRGenerator().Generate(
            new Parser(new Lexer(src).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" }).Functions.Single(f => f.Name == "main").Body;

    private const string Pre =
        "from pymcu.types import uint8\n" +
        "def main():\n" +
        "    nn = None\n" +
        "    s0 = \"\"\n" +
        "    one: uint8 = 1\n";

    private static bool XTakesOne(List<Instruction> body) =>
        body.Any(i => i is Copy { Dst: Variable x, Src: Variable o }
                      && x.Name.EndsWith("x") && o.Name.EndsWith("one"));

    [Theory]
    [InlineData("nn or one")]
    [InlineData("s0 or one")]
    public void AFalsyStaticLeftOfOrSelectsTheRightOperand(string expr)
    {
        var body = Main(Pre + $"    x = {expr}\n");

        XTakesOne(body).Should().BeTrue(because: "the left operand is falsy, so the value is `one`");
        body.Any(i => i is JumpIfNotZero).Should().BeFalse(because: "nothing is left to test");
    }

    [Fact]
    public void AFalsyStringLeftOfAndIsTheValue()
    {
        var body = Main(Pre + "    x = s0 and one\n");

        XTakesOne(body).Should().BeFalse(because: "\"\" and 1 is \"\", not 1");
    }
}
