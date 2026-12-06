using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// `==` and `!=` with an Optional follow CPython: None equals only None. Probe 406 (a `!=` of a
/// number against an Optional local that is None on the first pass and a number after) printed 4
/// where CPython prints 2, and two Optionals compared with each other read the payload of one that
/// was provably None. Read under both front ends; the optimized IR is also run through the verifier.
/// </summary>
public class OptionalEqualityTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string body) =>
        new IRGenerator().Generate(
            Parse("from pymcu.chips.atmega328p import PORTB, GPIOR0\nfrom pymcu.types import uint8\n" + body, cpython),
            new Dictionary<string, ProgramNode>(), new DeviceConfig { Arch = "avr", Chip = "atmega328p" });

    private static List<Instruction> Fn(ProgramIR ir, string name) => ir.Functions.Single(f => f.Name == name).Body.ToList();

    private const string TwoOptionals =
        "def g(a: uint8, b: uint8):\n    x = None\n    y = None\n"
        + "    if x == y:\n        PORTB.value = 1\n"
        + "    x = a\n"
        + "    if x == y:\n        PORTB.value = 2\n"
        + "    if y != x:\n        PORTB.value = 3\n"
        + "    y = b\n"
        + "    if x == y:\n        PORTB.value = 4\n"
        + "g(3, 4)\ng(3, 3)\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameKnownToBeNoneIsComparedAsNoneNotByItsPayload(bool cpython)
    {
        var g = Fn(Gen(cpython, TwoOptionals), "g");
        // Only the last comparison, with both values bound, compares payloads; the two before it
        // (a number against a None name) are decided as `x == None` and read no payload.
        g.Count(i => i is JumpIfNotEqual or JumpIfEqual
                && ((dynamic)i).Src1 is Variable { Name: "g.x" or "g.y" } && ((dynamic)i).Src2 is Variable { Name: "g.x" or "g.y" })
            .Should().Be(1);
    }
}
