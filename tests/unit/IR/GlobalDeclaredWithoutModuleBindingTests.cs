using System.Collections.Generic;
using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// `global t` plus an assignment in a function makes `t` a module global even when the
/// module never binds it at its top level. A reader in another function must see that name.
/// </summary>
public class GlobalDeclaredWithoutModuleBindingTests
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

    private static IEnumerable<string> VarNames(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).SelectMany(i => i switch
        {
            Copy c => new[] { c.Dst as Variable, c.Src as Variable },
            Binary b => new[] { b.Dst as Variable, b.Src1 as Variable, b.Src2 as Variable },
            Return r => new[] { r.Value as Variable },
            _ => new Variable?[0],
        }).OfType<Variable>().Select(v => v.Name);

    private const string Reader = "def rd() -> uint8:\n    return t\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalOnlyAFunctionBinds_IsReadByAnother(bool cpython)
    {
        var ir = Gen("def setit():\n    global t\n    t = 5\n" + Reader + "setit()\ny: uint8 = rd()\n", cpython);
        Assert.Contains("t", VarNames(ir, "setit"));
        Assert.Contains("t", VarNames(ir, "rd"));
        Assert.DoesNotContain("setit.t", VarNames(ir, "setit"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoFunctionsDeclaringTheSameGlobal_ShareIt(bool cpython)
    {
        var ir = Gen("def a():\n    global t\n    t = 5\ndef b():\n    global t\n    t = 6\n" + Reader +
                     "a()\nb()\ny: uint8 = rd()\n", cpython);
        Assert.Contains("t", VarNames(ir, "a"));
        Assert.Contains("t", VarNames(ir, "b"));
        Assert.Contains("t", VarNames(ir, "rd"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleThatBindsTheName_IsUnchanged(bool cpython)
    {
        var ir = Gen("t: uint8 = 1\ndef setit():\n    global t\n    t = 5\n" + Reader + "setit()\ny: uint8 = rd()\n", cpython);
        Assert.Contains("t", VarNames(ir, "setit"));
        Assert.Contains("t", VarNames(ir, "rd"));
    }
}
