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
/// A name rebound to a function at run time is a function-pointer slot. Comparing it with a function
/// compares code addresses at run time (validation program h7 printed 11 12 13 14 15 where CPython
/// prints 11 10 11 10 11), a name whose first binding cannot be stored is refused (h10r dropped the
/// rebind and printed `a a` for CPython's `a b`), and so is an unannotated function that returns a value.
/// </summary>
public class FunctionSlotBindingTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private const string Fns =
        "from pymcu.types import uint8, inline\n"
        + "def inc(x: uint8) -> uint8:\n    return x + 1\n"
        + "def dec(x: uint8) -> uint8:\n    return x - 1\n";

    private static ProgramIR Gen(bool cpython, string src)
    {
        var ast = cpython ? PythonAstReader.ParseSource(src, "main.py")
                          : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private static string Refusal(bool cpython, string src) =>
        Assert.ThrowsAny<CompilerError>(() => Gen(cpython, src)).Message;

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFirstBindingThatCannotBeStoredIsRefused(bool cpython)
    {
        foreach (var (first, why) in new[]
        {
            ("@inline\ndef ha(x: uint8) -> uint8:\n    return x + 3\ncb = ha\n", "@inline"),
            ("def ha(x: uint8) -> uint8:\n    return x + 3\ncb = lambda x: x + 3\n", "lambda"),
        })
        {
            var msg = Refusal(cpython, Fns + first + "def g():\n    global cb\n    cb = inc\ng()\nprint(cb(1))\n");
            Assert.Contains(why, msg);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnannotatedFunctionThatReturnsAValueCannotGoThroughASlot(bool cpython)
    {
        var msg = Refusal(cpython,
            "def ha():\n    return 3\ndef hb():\n    return 4\ncbx = ha\ndef g():\n    global cbx\n    cbx = hb\nprint(cbx())\ng()\nprint(cbx())\n");
        Assert.Contains("return", msg);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnannotatedFunctionThatReturnsNothingStillGoesThroughASlot(bool cpython)
    {
        var ir = Gen(cpython,
            "def ha():\n    pass\ndef hb():\n    pass\ncbx = ha\ndef g():\n    global cbx\n    cbx = hb\ncbx()\ng()\ncbx()\n");
        ir.Functions.Should().NotBeEmpty();
    }
}
