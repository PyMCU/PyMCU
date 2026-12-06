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
/// `L.reverse()` reorders in place whatever the storage (a list or buffer of known length is a
/// run of index swaps, a run-time list a loop over its length), and `L.extend(...)` inside a loop
/// that really runs at run time is refused for the true reason: the length cannot be known
/// while compiling. Read under both front ends.
/// </summary>
public class ListReverseExtendTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string body) =>
        new IRGenerator().Generate(
            Parse("from pymcu.chips.atmega328p import PORTB\nfrom pymcu.types import uint8\n" + body, cpython),
            new Dictionary<string, ProgramNode>(), new DeviceConfig { Arch = "avr", Chip = "atmega328p" });

    private static List<Instruction> Main(ProgramIR ir) => ir.Functions.Single(f => f.Name == "main").Body.ToList();

    [Theory, MemberData(nameof(FrontEnds))]
    public void ExtendInAnUnrolledLoopGrowsOncePerIteration(bool cpython)
    {
        var body = Main(Gen(cpython, "def main():\n    L = [1, 2]\n    for i in range(3):\n        L.extend([i, i])\n"
            + "    PORTB.value = len(L)\nmain()\n"));
        body.OfType<Copy>().Any(c => c.Dst is Variable { Name: "main.L__7" }).Should().BeTrue("2 + 3 * 2 elements");
        body.OfType<Copy>().Any(c => c.Src is Constant { Value: 8 }).Should().BeTrue("len(L) is 8");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ExtendInALoopWhoseCountIsKnownOnlyAtRunTimeIsRefusedWithTheReason(bool cpython)
    {
        // Compiled, this printed 3 whatever the count: the size bump ran once, while compiling.
        foreach (var src in new[]
        {
            "def main():\n    L = [1, 2]\n    for i in range(PORTB.value):\n        L.extend([i])\n    PORTB.value = len(L)\nmain()\n",
            "def main():\n    b = bytearray(2)\n    for i in range(PORTB.value):\n        b.extend(bytes(1))\n    PORTB.value = len(b)\nmain()\n",
        })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, src));
            Assert.Contains("runs in a different context than where", ex.Message);
        }
    }
}
