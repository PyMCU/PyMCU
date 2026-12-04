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
/// An instance an @inline function returns through a local lives in that expansion's frame, which
/// the next expansion at the same depth rewrites. The first call's object must not be silently
/// replaced by the second's.
/// </summary>
public class InlineInstanceThroughLocalTests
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

    private const string Head = "class P:\n    def __init__(self, x: uint8):\n        self.x = x\n@inline\n"
        + "def helper(a: uint8) -> P:\n    s = P(a)\n    return s\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoCallsStoredInTwoNames_AreRefused(bool cpython)
    {
        var ex = Assert.Throws<CompilerError>(() => Gen(Head + "t = helper(3)\nu = helper(10)\nr: uint8 = t.x\n", cpython));
        Assert.Contains("returns an instance it built in a local", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void OneCall_IsAccepted(bool cpython)
    {
        Gen(Head + "t = helper(3)\nr: uint8 = t.x\n", cpython);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ReturningTheConstructorDirectly_GivesEveryCallItsOwnObject(bool cpython)
    {
        Gen("class P:\n    def __init__(self, x: uint8):\n        self.x = x\n@inline\n"
            + "def helper(a: uint8) -> P:\n    return P(a)\nt = helper(3)\nu = helper(10)\nr: uint8 = t.x\n", cpython);
    }
}
