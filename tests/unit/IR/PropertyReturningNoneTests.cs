using FluentAssertions;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A property whose getter returns None on every path is None where it is read, as a call to a
/// None-returning function is. The read expanded the getter and handed back its result slot, so a
/// name bound to it was not None (`x is None` answered False, printing x showed 255) and `if
/// obj.prop:` tested whatever byte the slot held. microcontroller.cpu.architecture is this shape.
/// </summary>
public class PropertyReturningNoneTests
{
    private const string Prelude =
        "from pymcu.types import uint8, ptr\n" +
        "O: ptr[uint8] = ptr(0x3F)\n" +
        "class P:\n" +
        "    @property\n" +
        "    def nothing(self):\n" +
        "        return None\n" +
        "    @property\n" +
        "    def five(self):\n" +
        "        return 5\n" +
        "p = P()\n";

    private static List<int> Stores(string src)
    {
        var ir = new IRGenerator().Generate(
            new Parser(new Lexer(Prelude + src).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode>(), new DeviceConfig { Arch = "avr" });
        return ir.Functions.SelectMany(f => f.Body).OfType<Copy>()
            .Where(c => c.Dst is MemoryAddress && c.Src is Constant)
            .Select(c => (int)((Constant)c.Src).Value).ToList();
    }

    [Fact]
    public void ANameBoundToTheReadIsNone()
    {
        var s = Stores(
            "x = p.nothing\n" +
            "if x is None:\n    O.value = 1\n" +
            "else:\n    O.value = 2\n");
        s.Should().Contain(1).And.NotContain(2);
    }

    [Fact]
    public void ATruthTestOfTheReadTakesTheFalseBranch()
    {
        var s = Stores(
            "if p.nothing:\n    O.value = 1\n" +
            "else:\n    O.value = 2\n");
        s.Should().Contain(2).And.NotContain(1);
    }

    [Fact]
    public void AGetterThatReturnsANumberIsNotNone()
    {
        var s = Stores(
            "y = p.five\n" +
            "if y is None:\n    O.value = 1\n" +
            "else:\n    O.value = 2\n");
        s.Should().Contain(2).And.NotContain(1);
    }
}
