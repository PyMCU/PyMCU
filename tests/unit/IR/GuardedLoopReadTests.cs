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
/// One rule: a read is refused when it can never run with the name bound. Outside a loop a read
/// above every binding of the name is that, guarded or not. Inside a loop whose body binds the
/// name, the back edge can reach a guarded read after the binding further down the body, so it
/// compiles; only a read reached unconditionally on the first pass, with no assignment before it,
/// is refused (CPython raises UnboundLocalError there). Read under both front ends.
/// </summary>
public class GuardedLoopReadTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string body) =>
        new IRGenerator().Generate(
            Parse("from pymcu.chips.atmega328p import PORTB\nfrom pymcu.types import uint8\n" + body, cpython),
            new Dictionary<string, ProgramNode>(), new DeviceConfig { Arch = "avr", Chip = "atmega328p" });

    private static string Refusal(bool cpython, string body) =>
        Assert.ThrowsAny<CompilerError>(() => Gen(cpython, body)).Message;

    private const string Definite =
        "'prev' is read in f() on the first pass of a loop, before any assignment to it";

    private static string WhileDef(string pre, string read) =>
        pre + "def f():\n    n = 0\n    first = True\n    while n < 3:\n" + read
        + "        prev = n\n        first = False\n        n = n + 1\nf()\n";

    private static string ForDef(string pre, string read) =>
        pre + "def f():\n    first = True\n    for i in range(PORTB.value):\n" + read
        + "        prev = i\n        first = False\nf()\n";

    private const string Unguarded = "        PORTB.value = prev\n";
    private const string Guarded = "        if not first:\n            PORTB.value = prev\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADefiniteReadOnTheFirstPassIsRefusedInWhileAndFor(bool cpython)
    {
        foreach (var pre in new[] { "", "prev = 0\n" })   // a module global of the same name changes nothing
        {
            Assert.Contains(Definite, Refusal(cpython, WhileDef(pre, Unguarded)));
            Assert.Contains(Definite, Refusal(cpython, ForDef(pre, Unguarded)));
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGuardedReadWhoseBindingIsLaterInTheSameBodyCompilesAndReadsTheLocal(bool cpython)
    {
        foreach (var pre in new[] { "", "prev = 0\n" })
            foreach (var src in new[] { WhileDef(pre, Guarded), ForDef(pre, Guarded) })
            {
                var body = Gen(cpython, src).Functions.Single(f => f.Name == "f").Body;
                // The slot exists before the loop and the read is of the local, not of a module global.
                body.OfType<Copy>().Any(c => c.Dst is Variable { Name: "f.prev" } && c.Src is Constant { Value: 0 })
                    .Should().BeTrue("the local is given its slot ahead of the loop");
                body.OfType<Copy>().Any(c => c.Src is Variable { Name: "f.prev" }).Should().BeTrue("the read is of f.prev");
            }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void EveryGuardKindMakesTheReadGuarded(bool cpython)
    {
        foreach (var read in new[]
        {
            "        if i > 0:\n            PORTB.value = prev\n",
            "        if i > 5:\n            pass\n        elif i > 0:\n            PORTB.value = prev\n",
            "        PORTB.value = i > 0 and prev\n",
            "        PORTB.value = prev if i > 0 else 0\n",
            "        try:\n            PORTB.value = prev\n        except ValueError:\n            pass\n",
            "        match i:\n            case 1:\n                PORTB.value = prev\n            case _:\n                pass\n",
        })
            Gen(cpython, "def f():\n    for i in range(PORTB.value):\n" + read + "        prev = i\nf()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameAssignedBeforeTheLoopCompiles(bool cpython)
    {
        Gen(cpython, "prev = 0\ndef f():\n    prev = 1\n    for i in range(3):\n        PORTB.value = prev\n        prev = i\nf()\n");
        Gen(cpython, "def f():\n    prev = 1\n    n = 0\n    while n < 3:\n        PORTB.value = prev\n        prev = n\n        n = n + 1\nf()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingInAnEnclosingLoopBodyCounts(bool cpython)
    {
        Gen(cpython, "def f():\n    for j in range(3):\n        for i in range(3):\n            if i > 0:\n"
            + "                PORTB.value = prev\n        prev = j\nf()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingOnlyAfterTheLoopKeepsTheRefusal(bool cpython)
    {
        foreach (var pre in new[] { "", "prev = 0\n" })
        {
            var msg = Refusal(cpython, pre + "def f():\n    for i in range(3):\n        if i > 0:\n"
                + "            PORTB.value = prev\n    prev = 1\nf()\n");
            Assert.Contains("prev", msg);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGuardedReadOutsideAnyLoopStaysRefused(bool cpython)
    {
        // Case (2): above every binding the read fails on every execution that reaches it.
        var msg = Refusal(cpython, "x = 5\ndef f():\n    if PORTB.value:\n        PORTB.value = x\n    x = 1\nf()\n");
        Assert.Contains("'x' is assigned later in f(), so in Python it is a local of f", msg);
    }
}
