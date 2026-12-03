using System.Collections.Generic;
using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A str an @inline function returns is a text the compiler knows. The caller's binding has to
/// own that text: it used to sit under the result temporary, which the binding only aliased, and
/// the next label (the exit of any later @inline expansion) dropped the alias, so the name read
/// as the interned id. Read off the IR (a len() is folded from the text), under both front ends.
/// </summary>
public class StrReturnedByInlineTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramIR Gen(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" });
    }

    /// The constants a function stores into the variable `name`.
    private static HashSet<int> Stored(ProgramIR ir, string fn, string name) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).OfType<Copy>()
            .Where(c => c.Dst is Variable v && v.Name == name && c.Src is Constant)
            .Select(c => ((Constant)c.Src).Value).ToHashSet();

    private const string Helpers =
        "@inline\ndef f_helper() -> str:\n    s = \"hello\"\n    return s\n"
        + "@inline\ndef other() -> uint8:\n    return 3\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallResultBoundToAName_KeepsItsTextAfterAnotherInlineCall(bool cpython)
    {
        var ir = Gen(Helpers + "def main():\n    t = f_helper()\n    o = other()\n    n: uint8 = len(t)\n", cpython);
        Assert.Contains(5, Stored(ir, "main", "main.n"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredStrBoundToACallResult_KeepsItsText(bool cpython)
    {
        var ir = Gen(Helpers + "def main():\n    t: str = f_helper()\n    n: uint8 = len(t)\n", cpython);
        Assert.Contains(5, Stored(ir, "main", "main.n"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AWalrusBoundToACallResult_KeepsItsText(bool cpython)
    {
        var ir = Gen(Helpers + "def main():\n    a: uint8 = 0\n    if (t := f_helper()) == \"hello\":\n"
                     + "        a = 1\n    else:\n        a = 2\n    n: uint8 = len(t)\n", cpython);
        Assert.Contains(1, Stored(ir, "main", "main.a"));
        Assert.DoesNotContain(2, Stored(ir, "main", "main.a"));
        Assert.Contains(5, Stored(ir, "main", "main.n"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrElementOfATupleResult_KeepsItsTextWhenUnpacked(bool cpython)
    {
        var ir = Gen("@inline\ndef f_helper() -> tuple[uint8, str]:\n    return (1, \"two\")\n"
                     + "@inline\ndef other() -> uint8:\n    return 3\n"
                     + "def main():\n    a, b = f_helper()\n    o = other()\n    n: uint8 = len(b)\n", cpython);
        Assert.Contains(3, Stored(ir, "main", "main.n"));
    }
}
