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
    public void ReverseOfAListOfKnownLengthSwapsTheEnds(bool cpython)
    {
        var body = Main(Gen(cpython, "def main():\n    L = [PORTB.value, 2, 3]\n    L.reverse()\n    PORTB.value = L[0]\nmain()\n"));
        // L[0] <- L[2] and L[2] <- the saved first element: the two ends swap, the middle stays.
        body.OfType<Copy>().Any(c => c.Src is Variable { Name: "main.L__2" } && c.Dst is Variable { Name: "main.L__0" }).Should().BeTrue();
        body.OfType<Copy>().Any(c => c.Dst is Variable { Name: "main.L__2" }).Should().BeTrue();
        body.OfType<Copy>().Any(c => c.Dst is Variable { Name: "main.L__1" } && c.Src is not Constant).Should().BeFalse();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ReverseOfALiteralListReordersItsElements(bool cpython)
    {
        Gen(cpython, "L = [1, 2, 3]\nL.reverse()\nPORTB.value = L[0]\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ReverseOfABufferAndOfARunTimeListCompiles(bool cpython)
    {
        Gen(cpython, "def main():\n    b = bytearray(4)\n    b[0] = PORTB.value\n    b.reverse()\n    PORTB.value = b[3]\nmain()\n");
        var body = Main(Gen(cpython, "def main():\n    L: list[uint8] = [1, 2, 3]\n    L.append(PORTB.value)\n"
            + "    L.reverse()\n    PORTB.value = L[0]\nmain()\n"));
        body.Any(i => i is Label).Should().BeTrue("a run-time list reverses in a loop over its length");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void SortStaysRefused(bool cpython)
    {
        Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "def main():\n    L = [3, 1, 2]\n    L.sort()\nmain()\n"));
    }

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

    [Theory, MemberData(nameof(FrontEnds))]
    public void AListDeclaredAndExtendedInTheSameRunTimeIterationStillCompiles(bool cpython)
    {
        // The list is fresh on every pass, so one compile-time size bump per pass is exact.
        Gen(cpython, "def main():\n    for i in range(PORTB.value):\n        L = [1, 2]\n        L.extend([3])\n"
            + "        PORTB.value = len(L)\nmain()\n");
        Gen(cpython, "def main():\n    while PORTB.value:\n        L = [1, 2]\n        L.extend([3])\n"
            + "        PORTB.value = len(L)\nmain()\n");
        Gen(cpython, "def main():\n    if PORTB.value:\n        L = [1, 2]\n        L.extend([3])\n"
            + "        PORTB.value = len(L)\nmain()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AListBoundOutsideTheRunTimeLoopIsStillRefused(bool cpython)
    {
        foreach (var loop in new[] { "for i in range(PORTB.value):", "while PORTB.value:" })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
                "def main():\n    L = [1, 2]\n    " + loop + "\n        L.extend([3])\n    PORTB.value = len(L)\nmain()\n"));
            Assert.Contains("runs in a different context than where", ex.Message);
        }
    }
}
