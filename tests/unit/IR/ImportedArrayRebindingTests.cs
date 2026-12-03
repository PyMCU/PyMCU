using System.Collections.Generic;
using System.Linq;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>A module that imports another module's array and binds the name again.</summary>
public class ImportedArrayRebindingTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, string file, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, file)
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string main, params (string Name, string Src)[] mods)
    {
        var mm = new Dictionary<string, ProgramNode>();
        foreach (var (n, s) in mods) mm[n] = Parse(s, n + ".py", cpython);
        return new IRGenerator().Generate(Parse(main, "main.py", cpython), mm,
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private const string Buf4 = "_buf = bytearray(4)\ndef put(i: int, v: int):\n    _buf[i] = v\ndef get(i: int) -> int:\n    return _buf[i]\n";

    private static List<(string Name, int Count)> Touched(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body)
            .SelectMany(i => i switch
            {
                ArrayLoad l => new[] { (l.ArrayName, l.Count) },
                ArrayStore s => new[] { (s.ArrayName, s.Count) },
                _ => System.Array.Empty<(string, int)>(),
            }).Distinct().ToList();

    // (a) `from ma import _buf` then the entry file binds its own `_buf`. In Python the reads
    // before the second binding are ma's, the later ones the entry's; arrays are filed before
    // lowering, so the name would be the later array at every read. Refused.
    [Theory, MemberData(nameof(FrontEnds))]
    public void EntryRebindingAnImportedArrayName_IsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(cpython,
            "import ma\nfrom ma import _buf\nx = _buf[0]\n_buf = bytearray(2)\ny = _buf[1]\n", ("ma", Buf4)));
        Assert.Contains("imported from 'ma'", ex.Message);
    }

    // (b) a module imports another module's array and rebinds the name.
    [Theory, MemberData(nameof(FrontEnds))]
    public void ModuleRebindingAnImportedArrayName_IsRefused(bool cpython)
    {
        var mb = "from ma import _buf\n_buf = bytearray(8)\ndef peek(i: int) -> int:\n    return _buf[i]\n";
        var ex = Assert.ThrowsAny<System.Exception>(() =>
            Gen(cpython, "import ma\nimport mb\nx = ma.get(0) + mb.peek(1)\n", ("ma", Buf4), ("mb", mb)));
        Assert.Contains("imported from 'ma'", ex.Message);
    }
}
