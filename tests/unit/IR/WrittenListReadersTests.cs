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
/// A list literal the program writes into (an element store, a swap, `reverse()`) is no longer its
/// literal's elements: every reader has to read what the writes left. Iteration, `in`, unpacking,
/// printing and passing the list to a function folded the literal's own elements and ignored the
/// writes, while index reads and len/sum/min/max were right. Validation programs e1 and e2b (reverse
/// then `for v in xs`) print the old order on the emulator before this and match CPython after.
/// Read under both front ends.
/// </summary>
public class WrittenListReadersTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string body) =>
        new IRGenerator().Generate(
            Parse("from pymcu.chips.atmega328p import PORTB\nfrom pymcu.types import uint8\n" + body, cpython),
            new Dictionary<string, ProgramNode>(), new DeviceConfig { Arch = "avr", Chip = "atmega328p" });

    private static List<Instruction> Fn(ProgramIR ir, string name) => ir.Functions.Single(f => f.Name == name).Body.ToList();

    private static readonly string[] Writes =
    {
        "xs.reverse()", "xs[0] = 9", "xs[0], xs[3] = xs[3], xs[0]", "xs[1] += 5",
    };

    [Theory, MemberData(nameof(FrontEnds))]
    public void ForOverAWrittenLocalListReadsItsSlotsNotTheLiteral(bool cpython)
    {
        foreach (var write in Writes)
        {
            var body = Fn(Gen(cpython, "def main():\n    xs = [1, 2, 3, 4]\n    " + write
                + "\n    for v in xs:\n        PORTB.value = v\nmain()\n"), "main");
            // Each pass copies a slot to the port; a constant copy would be the stale literal.
            body.OfType<Copy>().Count(c => c.Src is Variable { Name: var n } && n.StartsWith("main.xs__")
                    && c.Dst is Variable { Name: "main.v" }).Should().Be(4, write);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ForOverAnUnwrittenLocalListStillFoldsItsLiteral(bool cpython)
    {
        var body = Fn(Gen(cpython, "def main():\n    xs = [1, 2, 3, 4]\n    for v in xs:\n        PORTB.value = v\nmain()\n"), "main");
        body.OfType<Copy>().Count(c => c.Src is Variable { Name: var n } && n.StartsWith("main.xs__")).Should().Be(0);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void MembershipUnpackingAndPrintReadTheSlotsOfAWrittenList(bool cpython)
    {
        foreach (var read in new[]
        {
            "PORTB.value = 3 in xs", "a, b, c, d = xs\n    PORTB.value = a",
        })
        {
            var ir = Gen(cpython, "def main():\n    xs = [1, 2, 3, 4]\n    xs.reverse()\n    " + read + "\nmain()\n");
            Fn(ir, "main").OfType<Copy>().Any(c => c.Src is Variable { Name: var n } && n.StartsWith("main.xs__")
                || c.Dst is Variable { Name: var d } && d.StartsWith("main.xs__") && c.Src is not Constant).Should().BeTrue(read);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AWrittenListPassedToAFunctionIsLaidOutFromItsSlots(bool cpython)
    {
        // Before: a link failure on an array that was never laid out.
        var ir = Gen(cpython, "def show(ys):\n    PORTB.value = ys[0]\ndef main():\n    xs = [PORTB.value, 2, 3, 4]\n    xs.reverse()\n    show(xs)\nmain()\n");
        Fn(ir, "main").OfType<Call>().Any(c => c.FunctionName == "show").Should().BeTrue();
        Fn(ir, "main").Any(i => i is ArrayStore).Should().BeTrue("the slots are copied into a buffer the callee can read");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleLevelListThatIsReversedIsStoredAndIteratedFromStorage(bool cpython)
    {
        // Validation program e1: the module-level list is promoted to storage because reverse() writes it.
        var ir = Gen(cpython, "xs = [1, 2, 3, 4, 5]\nxs.reverse()\nfor v in xs:\n    PORTB.value = v\n");
        var main = Fn(ir, "main");
        main.OfType<ArrayLoad>().Count().Should().BeGreaterThan(0, "iteration reads the stored, reversed elements");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void SubscriptingASliceOfAListLiteralIsRefusedNotReadAs255(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "def main():\n    xs = [1, 2, 3, 4]\n    PORTB.value = xs[1:3][0]\nmain()\n"));
        Assert.Contains("subscripts a slice of a list literal", ex.Message);
    }
}
