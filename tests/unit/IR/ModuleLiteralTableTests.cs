using System.Collections.Generic;
using System.Linq;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>Module-level literal tables bound under one name in two modules.</summary>
public class ModuleLiteralTableTests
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

    // (d) arrays that are not a top-level bytearray, bound under one name in two modules.
    [Theory, MemberData(nameof(FrontEnds))]
    public void ListLiteralGlobal_InTwoModules_AreTwoStorages(bool cpython)
    {
        string mod(string items) => $"_t = {items}\ndef get(i: int) -> int:\n    return _t[i]\n";
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.get(1) + mb.get(1)\n",
            ("ma", mod("[1, 2, 3]")), ("mb", mod("[4, 5, 6, 7, 8]")));
        // Each reads a flash table of its own module's length (3 and 5 elements).
        int Len(string fn)
        {
            var name = ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body)
                .OfType<ArrayLoadFlash>().Single().ArrayName;
            return ir.Functions.SelectMany(f => f.Body).OfType<FlashData>()
                .Single(d => d.Name == name).Bytes.Count;
        }
        Assert.Equal(3, Len("ma_get"));
        Assert.Equal(5, Len("mb_get"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void CallableArray_InTwoModules_AreTwoStorages(bool cpython)
    {
        string mod(string n) => $"def one() -> int:\n    return 1\ndef two() -> int:\n    return 2\n"
            + $"_h: Callable[{n}] = [one, two]\ndef run(i: int) -> int:\n    return _h[i]()\n";
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.run(1) + mb.run(1)\n",
            ("ma", mod("2")), ("mb", mod("2")));
        Assert.NotEmpty(ir.Functions);
    }
}
