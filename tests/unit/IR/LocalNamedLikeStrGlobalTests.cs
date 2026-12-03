using System.Collections.Generic;
using System.Linq;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A name that is not a str is tested as the number it is, whatever a module global of the
/// same spelling holds. Read off the IR, under both front ends.
/// </summary>
public class LocalNamedLikeStrGlobalTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramIR Gen(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private static List<Instruction> Body(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).ToList();

    // A parameter named like a module global that holds "" is a number, not that global's str.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntParameterNamedLikeAStrGlobalIsTestedAsANumber(bool cpython)
    {
        var ir = Gen("state = \"\"\ndef setit():\n    global state\n    state = \"run\"\n"
                     + "def f(state: uint8) -> uint8:\n    if state:\n        return 1\n    return 0\n"
                     + "setit()\nr: uint8 = f(0)\n", cpython);
        var f = Body(ir, "f");
        Assert.Contains(f, i => i is JumpIfZero { Condition: Variable { Name: "f.state" } });
        Assert.DoesNotContain(f, i => i is JumpIfEqual or JumpIfNotEqual);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntLocalNamedLikeAStrGlobalIsTestedAsANumber(bool cpython)
    {
        var ir = Gen("state = \"\"\ndef setit():\n    global state\n    state = \"run\"\n"
                     + "def f(n: uint8) -> uint8:\n    state: uint8 = n\n    while state:\n        state = state - 1\n    return state\n"
                     + "setit()\nr: uint8 = f(3)\n", cpython);
        Assert.DoesNotContain(Body(ir, "f"), i => i is JumpIfEqual or JumpIfNotEqual);
    }
}
