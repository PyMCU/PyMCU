using System.Collections.Generic;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A module's arrays are filed under the bare name, so two modules (or a module and the entry
/// file) binding an array of the same name shared ONE storage: `ma.put(1, 10); mb.put(1, 20)`
/// then `ma.get(1)` read 20, with no diagnostic. Until arrays are namespaced per module the
/// second binding is refused.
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

    private const string Buf4 = "_buf = bytearray(4)\ndef get(i: int) -> int:\n    return _buf[i]\n";
    private const string Buf8 = "_buf = bytearray(8)\ndef get(i: int) -> int:\n    return _buf[i]\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoModulesBindingTheSameArrayName_AreRefused(bool cpython)
    {
        var e = Assert.Throws<CompilerError>(() => Gen(cpython,
            "import ma\nimport mb\nx = ma.get(1) + mb.get(1)\n", ("ma", Buf4), ("mb", Buf8)));
        Assert.Contains("'_buf'", e.Message);
        Assert.Contains("share", e.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleAndTheEntryFileBindingTheSameArrayName_AreRefused(bool cpython)
    {
        var e = Assert.Throws<CompilerError>(() => Gen(cpython,
            "import ma\n_buf = bytearray(2)\nx = ma.get(1) + _buf[0]\n", ("ma", Buf4)));
        Assert.Contains("'_buf'", e.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void DifferentArrayNamesInTwoModules_Compile(bool cpython)
    {
        var ir = Gen(cpython, "import ma\nimport mb\nx = ma.get(1) + mb.get(1)\n",
            ("ma", Buf4), ("mb", Buf8.Replace("_buf", "_other")));
        Assert.NotEmpty(ir.Functions);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnArrayImportedByNameIntoTheEntryFile_IsNotACollision(bool cpython)
    {
        var ir = Gen(cpython, "from ma import _buf\n_buf[0] = 3\n", ("ma", Buf4));
        Assert.NotEmpty(ir.Functions);
    }
}
