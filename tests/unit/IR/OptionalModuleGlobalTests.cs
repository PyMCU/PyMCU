using System.Collections.Generic;
using FluentAssertions;
using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A module global that is None on one path and a number on another keeps a tag byte beside
/// its payload. Read under both front ends.
/// </summary>
public class OptionalModuleGlobalTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string src) =>
        new IRGenerator().Generate(Parse(src, cpython), new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });

    private const string Head = "from pymcu.chips.atmega328p import PORTB\n"
        + "from pymcu.types import uint8\nfrom typing import Optional\n";

    private static List<Instruction> Body(ProgramIR ir, string fn) =>
        ir.Functions.Single(f => f.Name == fn).Body.ToList();

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredOptionalGlobalWritesItsTagUnderTheGlobalKeyAtTheDeclaration(bool cpython)
    {
        var ir = Gen(cpython, Head + "x: Optional[uint8] = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "if x is None:\n    PORTB.value = 1\n");
        var main = Body(ir, "main");
        // `main.x$tag` is a slot nothing reads: the init store must land on the global's own tag.
        main.OfType<Copy>().Any(c => c.Dst is Variable { Name: "main.x$tag" }).Should().BeFalse();
        int init = main.FindIndex(i => i is Copy { Src: Constant { Value: 1 }, Dst: Variable { Name: "x$tag" } });
        int firstJump = main.FindIndex(i => i is JumpIfNotEqual);
        Assert.True(init >= 0, "no `x$tag = 1` store for `x: Optional[uint8] = None`");
        Assert.True(init < firstJump, "the tag init must run before the conditional store");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredOptionalGlobalNarrowedByATestCanBeReadInTheElseArm(bool cpython)
    {
        Gen(cpython, Head + "x: Optional[uint8] = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "if x is None:\n    PORTB.value = 1\nelse:\n    PORTB.value = x\n");
    }
}
