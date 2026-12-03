using System.Collections.Generic;
using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A global array or buffer has one storage, under the module's own key. Reading the name from
/// a function or an @inline body answers that key, not a frame-qualified spelling that names
/// nothing.
/// </summary>
public class GlobalArrayReadKeyTests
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

    private const string Prog =
        "gbuf: uint8[3] = bytearray(3)\n"
        + "@inline\ndef total(b: bytearray, n: uint8) -> uint8:\n"
        + "    t: uint8 = 0\n    i: uint8 = 0\n    while i < n:\n        t = t + b[i]\n        i = i + 1\n    return t\n"
        + "def main() -> None:\n    gbuf[0] = 5\n    gbuf[1] = 6\n    x: uint8 = total(gbuf, 3)\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalBufferPassedToAnInline_IsAddressedByItsOwnKey(bool cpython)
    {
        var ir = Gen(Prog, cpython);
        var names = ir.Functions.SelectMany(f => f.Body).OfType<ArrayLoad>().Select(l => l.ArrayName)
            .Concat(ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>().Select(s => s.ArrayName))
            .Distinct().ToList();
        Assert.Contains("gbuf", names);
        Assert.DoesNotContain("main.gbuf", names);
        Assert.DoesNotContain(ir.Functions.SelectMany(f => f.Body).OfType<Copy>(),
            c => c.Dst is Variable { Name: "main.gbuf" } || c.Src is Variable { Name: "main.gbuf" });
    }
}
