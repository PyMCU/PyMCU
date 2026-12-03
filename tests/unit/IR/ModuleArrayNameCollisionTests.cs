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
/// `_buf = bytearray(4)` in one module and `_buf = bytearray(8)` in another are two arrays
/// (two libraries each with a private `_BUFFER` is the ordinary shape). An array an imported
/// module binds is filed under that module's key, as the module's scalars are, and the entry
/// file keeps the bare name; the name resolves in the frame it is written in.
/// </summary>
public class ModuleArrayNameCollisionTests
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
    private const string Buf8 = "_buf = bytearray(8)\ndef put(i: int, v: int):\n    _buf[i] = v\ndef get(i: int) -> int:\n    return _buf[i]\n";

    /// The (array, element count) a function's loads and stores address.
    private static List<(string Name, int Count)> Touched(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body)
            .SelectMany(i => i switch
            {
                ArrayLoad l => new[] { (l.ArrayName, l.Count) },
                ArrayStore s => new[] { (s.ArrayName, s.Count) },
                _ => System.Array.Empty<(string, int)>(),
            }).Distinct().ToList();

    private static (string Name, int Count) Only(ProgramIR ir, string fn)
    {
        var t = Touched(ir, fn);
        Assert.Single(t);
        return t[0];
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoModulesBindingTheSameArrayName_AreTwoStorages(bool cpython)
    {
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.get(1) + mb.get(1)\n",
            ("ma", Buf4), ("mb", Buf8));
        var a = Only(ir, "ma_get");
        var b = Only(ir, "mb_get");
        Assert.NotEqual(a.Name, b.Name);
        Assert.Equal(4, a.Count);
        Assert.Equal(8, b.Count);
        Assert.Equal(a, Only(ir, "ma_put"));
        Assert.Equal(b, Only(ir, "mb_put"));
        Assert.Equal(4, ir.GlobalArrays[a.Name]);
        Assert.Equal(8, ir.GlobalArrays[b.Name]);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleAndTheEntryFileBindingTheSameArrayName_AreTwoStorages(bool cpython)
    {
        var ir = Gen(cpython, "import ma\n_buf = bytearray(2)\nx = ma.get(1) + _buf[0]\n", ("ma", Buf4));
        var a = Only(ir, "ma_get");
        Assert.Equal(4, a.Count);
        Assert.NotEqual("_buf", a.Name);
        var m = Touched(ir, "main");
        Assert.Contains(("_buf", 2), m);
        Assert.DoesNotContain(a, m);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void DifferentArrayNamesInTwoModules_Compile(bool cpython)
    {
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.get(1) + mb.get(1)\n",
            ("ma", Buf4), ("mb", Buf8.Replace("_buf", "_other")));
        Assert.NotEmpty(ir.Functions);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnArrayImportedByNameIntoTheEntryFile_IsTheModulesArray(bool cpython)
    {
        var ir = Gen(cpython, "from ma import _buf\nimport ma\n_buf[0] = 3\nx = ma.get(0)\n", ("ma", Buf4));
        var a = Only(ir, "ma_get");
        Assert.Contains(a, Touched(ir, "main"));
        Assert.DoesNotContain(Touched(ir, "main"), t => t.Name == "_buf");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnArrayImportedByNameIntoAnotherModule_IsTheOwnersArray(bool cpython)
    {
        var user = "from ma import _buf\ndef peek(i: int) -> int:\n    return _buf[i]\n";
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.get(0) + mb.peek(1)\n",
            ("ma", Buf4), ("mb", user));
        Assert.Equal(Only(ir, "ma_get"), Only(ir, "mb_peek"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnArrayReachedByAttributeFromAnotherModule_IsTheOwnersArray(bool cpython)
    {
        var user = "import ma\ndef peek(i: int) -> int:\n    return ma._buf[i]\n_buf = bytearray(8)\n";
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.get(0) + mb.peek(1)\n",
            ("ma", Buf4), ("mb", user));
        Assert.Equal(Only(ir, "ma_get"), Only(ir, "mb_peek"));
        Assert.Equal(4, Only(ir, "mb_peek").Count);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlineFunctionOfEachModule_ReadsItsOwnArray(bool cpython)
    {
        string inl(string size) => $"_buf = bytearray({size})\n@inline\ndef get(i: int) -> int:\n    return _buf[i]\n";
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.get(1) + mb.get(1)\n",
            ("ma", inl("4")), ("mb", inl("8")));
        var t = Touched(ir, "main").Where(a => a.Name != "_buf").ToList();
        Assert.Contains(t, a => a.Count == 4);
        Assert.Contains(t, a => a.Count == 8);
        Assert.Equal(2, t.Select(a => a.Name).Distinct().Count());
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodReadsItsModulesArrayNotAnotherModulesOfTheSameName(bool cpython)
    {
        string cls(string size) => $"_buf = bytearray({size})\nclass Dev:\n    def get(self, i: int) -> int:\n        return _buf[i]\n";
        var ir = Gen(cpython, "import ma\nimport mb\na = ma.Dev()\nb = mb.Dev()\nx = a.get(1) + b.get(1)\n",
            ("ma", cls("4")), ("mb", cls("8")));
        var counts = ir.Functions.SelectMany(f => f.Body).OfType<ArrayLoad>()
            .Select(l => (l.ArrayName, l.Count)).Distinct().ToList();
        Assert.Contains(counts, c => c.Count == 4);
        Assert.Contains(counts, c => c.Count == 8);
        Assert.Equal(2, counts.Select(c => c.ArrayName).Distinct().Count());
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionLocalOfTheArraysName_ShadowsTheModulesArray(bool cpython)
    {
        var ma = Buf4 + "def local(i: int) -> int:\n    _buf = bytearray(2)\n    _buf[0] = 5\n    return _buf[i]\n";
        var ir = Gen(cpython, "import ma\nx = ma.local(0) + ma.get(1)\n", ("ma", ma));
        var own = Only(ir, "ma_get");
        Assert.DoesNotContain(Touched(ir, "ma_local"), a => a.Name == own.Name);
    }
}
