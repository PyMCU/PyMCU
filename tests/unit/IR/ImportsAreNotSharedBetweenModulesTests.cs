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
/// A name a file imports is bound in that file only. A module that never imported `helper`
/// has no binding for it, whatever another module imported under that spelling: the call is
/// an undefined name, as it is in CPython. Read under both front ends.
/// </summary>
public class ImportsAreNotSharedBetweenModulesTests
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

    private const string Mc = "def helper() -> uint8:\n    return 5\n";
    private const string Mb = "from mc import helper\ndef bb() -> uint8:\n    return helper()\n";
    private const string Main = "import ma\nimport mb\nx: uint8 = ma.aa() + mb.bb()\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleCannotCallAFunctionOnlyAnotherModuleImported(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Main,
            ("mc", Mc), ("mb", Mb), ("ma", "def aa() -> uint8:\n    return helper()\n")));
        Assert.Contains("'helper'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleCanCallTheFunctionItImportedItself(bool cpython)
    {
        var ir = Gen(cpython, Main,
            ("mc", Mc), ("mb", Mb), ("ma", "from mc import helper\ndef aa() -> uint8:\n    return helper()\n"));
        Assert.Contains(ir.Functions, f => f.Name == "ma_aa");
    }
}
