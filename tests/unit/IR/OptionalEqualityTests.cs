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

    private const string Probe406 =
        "def scan(n):\n    last = None\n    i = 0\n    total = 0\n    while i < n:\n"
        + "        pos = (i // 2) * 2 + GPIOR0.value\n        if pos {OP} last:\n"
        + "            total = total + 1\n            last = pos\n        i = i + 1\n    return total\n"
        + "PORTB.value = scan(4)\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void Probe406TestsTheNoneTagAndKeepsTheVerifierQuiet(bool cpython)
    {
        foreach (var op in new[] { "!=", "==" })
        {
            var ir = Gen(cpython, Probe406.Replace("{OP}", op));
            var scan = Fn(ir, "scan");
            // The None test is a compare against the None member's index, not against member 0.
            scan.Any(i => i is JumpIfNotEqual { Src1: Variable { Name: "scan.last$tag" }, Src2: Constant { Value: 1 } })
                .Should().BeTrue(op);
            // The answer is a plain byte: no tagged temp for the comparison's result.
            ir.Globals.Concat(scan.OfType<Copy>().Select(c => c.Dst).OfType<Variable>())
                .Any(v => v.Name.StartsWith("tmp_") && v.Name.EndsWith("$tag")).Should().BeFalse(op);
            Verifier.Verify(Optimizer.Optimize(ir)).Where(v => v.ToString().Contains("storage-width")).Should().BeEmpty(op);
        }
    }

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

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoLiveOptionalsAreEqualWhenBothAreNoneOrTheirPayloadsMatch(bool cpython)
    {
        var ir = Gen(cpython, "def get(a: uint8):\n    if a > 3:\n        return a\n    return None\n"
            + "def main():\n    x = get(PORTB.value)\n    y = get(GPIOR0.value)\n    if x == y:\n        PORTB.value = 1\nmain()\n");
        var main = Fn(ir, "main");
        main.Any(i => i is SignalError).Should().BeFalse();
        main.Count(i => i is JumpIfNotEqual { Src2: Constant } or Binary { Src2: Constant }).Should().BeGreaterThan(1,
            "both tags are tested before any payload is compared");
        Verifier.Verify(Optimizer.Optimize(ir)).Where(v => v.ToString().Contains("storage-width")).Should().BeEmpty();
    }
}
