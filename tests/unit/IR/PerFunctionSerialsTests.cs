using FluentAssertions;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// The temporaries and labels the generator mints are numbered per emitted function, so a
/// statement added to one function renumbers nothing in another, and the names stay unique
/// program-wide (the backend keys storage by name) and keep the `tmp_` / `L_` prefixes.
/// </summary>
public class PerFunctionSerialsTests
{
    private static ProgramIR Gen(string src, bool python) =>
        new IRGenerator().Generate(
            python ? PythonAstReader.ParseSource(src, "main.py")
                   : new Parser(new Lexer(src).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" });

    private static string Program(string extraInA) =>
        "from pymcu.types import uint8, ptr\n" +
        "O: ptr[uint8] = ptr(0x3e)\n" +
        "def a():\n" +
        "    x: uint8 = O[0]\n" +
        "    while x < 9:\n" +
        "        x = x + 1\n" +
        extraInA +
        "    O[0] = x\n" +
        "def b():\n" +
        "    y: uint8 = O[0]\n" +
        "    while y < 7:\n" +
        "        y = y + 2\n" +
        "    O[0] = y\n" +
        "def main():\n" +
        "    a()\n" +
        "    b()\n";

    private static List<string> Body(ProgramIR p, string fn) =>
        p.Functions.Single(f => f.Name == fn).Body.Where(i => i is not DebugLine)
            .Select(i => i.ToString()!).ToList();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStatementAddedToOneFunctionLeavesTheOthersBodiesUntouched(bool python)
    {
        var before = Gen(Program(""), python);
        var after = Gen(Program("    O[0] = x + 3\n    O[0] = x + 4\n"), python);

        Body(after, "a").Should().NotEqual(Body(before, "a"));
        Body(after, "b").Should().Equal(Body(before, "b"));
        Body(after, "main").Should().Equal(Body(before, "main"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MintedNamesKeepTheirPrefixAndAreUniqueAcrossFunctions(bool python)
    {
        var p = Gen(Program(""), python);

        var temps = p.Functions
            .SelectMany(f => f.Body.SelectMany(i => System.Text.RegularExpressions.Regex
                                  .Matches(i.ToString()!, @"tmp_\w+").Select(m => m.Value))
                              .Select(n => (Fn: f.Name, n)))
            .ToList();
        var labels = p.Functions
            .SelectMany(f => f.Body.OfType<Label>().Select(l => (Fn: f.Name, l.Name)))
            .ToList();

        temps.Should().NotBeEmpty();
        labels.Should().NotBeEmpty().And.OnlyContain(l => l.Name.StartsWith("L_"));
        // A name is minted in one function only; the other function never mentions it.
        temps.GroupBy(t => t.n).Should().OnlyContain(g => g.Select(t => t.Fn).Distinct().Count() == 1);
        labels.GroupBy(l => l.Name).Should().OnlyContain(g => g.Count() == 1);
        temps.Where(t => t.Fn == "b").Should().OnlyContain(t => t.n.EndsWith("_b"));
        labels.Where(l => l.Fn == "a").Should().OnlyContain(l => l.Name.EndsWith("_a"));
    }
}
