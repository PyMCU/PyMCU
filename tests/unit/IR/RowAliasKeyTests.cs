using System.Collections.Generic;
using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A row alias (`r = g[y]`) is filed under the key of the binding of `r` in the frame that
/// binds it. A module-level alias and a function's own local of the same name are different
/// bindings, so the local is an ordinary value and the alias is not read through it.
/// </summary>
public class RowAliasKeyTests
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

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleLevelRowAlias_IsNotReadThroughAFunctionsLocalOfTheSameName(bool cpython)
    {
        var ir = Gen("g = [[0] * 4 for _ in range(3)]\ny: uint8 = 1\nr = g[y]\nr[2] = 5\n"
                     + "def other() -> uint8:\n    r: uint8 = 3\n    return r\n"
                     + "z: uint8 = other()\n", cpython);
        var other = ir.Functions.Single(f => f.Name == "other");
        Assert.DoesNotContain(other.Body, i => i is ArrayLoad or ArrayStore);
        Assert.Contains(other.Body, i => i is Copy { Dst: Variable { Name: "other.r" } });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ARowAliasInAFunction_IsKilledByARebindOfThatNameOnly(bool cpython)
    {
        var ir = Gen("g = [[0] * 4 for _ in range(3)]\ny: uint8 = 1\n"
                     + "def f() -> uint8:\n    r = g[y]\n    r[1] = 7\n    r = 4\n    return r\n"
                     + "z: uint8 = f()\n", cpython);
        var f = ir.Functions.Single(fn => fn.Name == "f");
        Assert.Contains(f.Body, i => i is ArrayStore);
        Assert.Contains(f.Body, i => i is Copy { Dst: Variable { Name: "f.r" } });
    }
}
