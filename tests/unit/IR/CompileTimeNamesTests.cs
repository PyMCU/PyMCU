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
}
