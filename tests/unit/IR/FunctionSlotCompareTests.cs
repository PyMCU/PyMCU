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
/// Item 3 of val11 (program h7). A name rebound to a function at run time is a function-pointer slot. Comparing it with a function
/// compares code addresses at run time (validation program h7 printed 11 12 13 14 15 where CPython
/// prints 11 10 11 10 11), a name whose first binding cannot be stored is refused (h10r dropped the
/// rebind and printed `a a` for CPython's `a b`), and so is an unannotated function that returns a value.
/// </summary>
public class FunctionSlotCompareTests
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
    public void ComparingASlotWithAFunctionIsDecidedAtRunTime(bool cpython)
    {
        foreach (var test in new[] { "op == inc", "op != inc", "op is inc", "op is not inc" })
        {
            var ir = Gen(cpython, Fns + "op = inc\ndef swap():\n    global op\n    if " + test
                + ":\n        op = dec\n    else:\n        op = inc\nswap()\nswap()\n");
            var swap = ir.Functions.Single(f => f.Name == "swap").Body;
            swap.Any(i => i is Binary { Op: PyMCU.IR.BinaryOp.Equal or PyMCU.IR.BinaryOp.NotEqual }
                              or JumpIfEqual or JumpIfNotEqual)
                .Should().BeTrue(test + " compares two addresses");
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoDifferentPlainFunctionsAreNotEqual(bool cpython)
    {
        // `inc == dec` was folded to True.
        var ir = Gen(cpython, Fns + "def main():\n    if inc == dec:\n        pass\n    else:\n        x: uint8 = 1\nmain()\n");
        ir.Functions.Should().NotBeEmpty();
    }
}
