using FluentAssertions;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// compileTimeNames lists the emitted names that stand for a compile-time value. A name some
/// instruction stores a run-time value to owns storage, whichever fact a frame held about it:
/// the answer must not depend on which expansion of the same @inline body came last.
/// </summary>
public class CompileTimeNamesTests
{
    private static List<string> Names(string src, bool python) =>
        new IRGenerator().Generate(
            python ? PythonAstReader.ParseSource(src, "main.py")
                   : new Parser(new Lexer(src).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" }).CompileTimeNames;

    private const string Pre =
        "from pymcu.types import uint8, inline, ptr\n" +
        "O: ptr[uint8] = ptr(0x3e)\n" +
        "@inline\n" +
        "def f(a: uint8) -> uint8:\n" +
        "    r = a + 1\n" +
        "    return r * 2\n" +
        "def main():\n" +
        "    n: uint8 = O[0]\n";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALocalWrittenAtRunTimeByAnEarlierExpansionIsNotListedWhenALaterOneFoldsIt(bool python)
    {
        var names = Names(Pre + "    O[0] = f(n)\n    O[0] = f(5)\n", python);

        names.Should().NotContain("inline1.f.r");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALocalWrittenAtRunTimeByALaterExpansionIsNotListedEither(bool python)
    {
        var names = Names(Pre + "    O[0] = f(5)\n    O[0] = f(n)\n", python);

        names.Should().NotContain("inline1.f.r");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALocalOnlyEverFoldedToAConstantIsListed(bool python)
    {
        var names = Names(Pre + "    O[0] = f(5)\n    O[0] = f(6)\n", python);

        names.Should().Contain("inline1.f.r");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ANameBoundToNoneIsNotListedAsACompileTimeValue(bool python)
    {
        // The payload slot of an Optional field that only ever holds None has no storage at all, so a
        // read of it is a bug the verifier must see, not a placeholder read it should skip.
        var names = Names(
            "from pymcu.types import uint8\n"
            + "class P:\n    def __init__(self):\n        self.f = None\n"
            + "    def set(self, x: uint8):\n        self.f = x\n"
            + "objs = [P(), P()]\nfor p in objs:\n    q = p.f\n", python);

        names.Should().NotContain(n => n.EndsWith("_f") && !n.EndsWith("$tag"));
    }
}
