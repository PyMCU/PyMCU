using System.Collections.Generic;
using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A name bound only inside a block of the module's top level (while, if, for, try, with, match,
/// `except ... as e`) is a module global in Python, and a function reading it sees that binding.
/// Global registration walked the top-level statements only, so the name stayed `main.t` and the
/// reader was refused with "name 't' is not defined".
/// </summary>
public class NestedModuleBindingGlobalTests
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

    private void SameStorage(string src, bool cpython)
    {
        var ir = Gen(src, cpython);
        Assert.Contains("t", VarNames(ir, "rd"));
        Assert.Contains("t", VarNames(ir, "main"));
        Assert.DoesNotContain("main.t", VarNames(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingInAWhile_IsReadByAFunction(bool cpython) =>
        SameStorage(Reader + "i: uint8 = 0\nwhile i < 3:\n    t = i + 1\n    i = i + 1\nx: uint8 = rd()\n", cpython);

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingInAnIf_IsReadByAFunction(bool cpython) =>
        SameStorage(Reader + "c: uint8 = 1\nif c == 1:\n    t: uint8 = 4\nx: uint8 = rd()\n", cpython);

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopVariable_IsReadByAFunction(bool cpython) =>
        SameStorage(Reader + "n: uint8 = 3\nacc: uint8 = 0\nfor t in range(n):\n    acc = acc + t\nx: uint8 = rd()\n", cpython);

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingInATry_IsReadByAFunction(bool cpython) =>
        SameStorage(Reader + "try:\n    t = 5\nexcept ValueError:\n    pass\nx: uint8 = rd()\n", cpython);

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnExceptTarget_IsReadByAFunction(bool cpython)
    {
        var ir = Gen(Reader + "try:\n    x: uint8 = 1\nexcept ValueError as t:\n    pass\ny: uint8 = rd()\n", cpython);
        Assert.Contains("t", VarNames(ir, "rd"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMatchCapture_IsReadByAFunction(bool cpython)
    {
        var ir = Gen(Reader + "v: uint8 = 2\nmatch v:\n    case t:\n        pass\ny: uint8 = rd()\n", cpython);
        Assert.Contains("t", VarNames(ir, "rd"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AWithTarget_IsReadByAFunction(bool cpython)
    {
        var ir = Gen("class Ctx:\n    def __enter__(self) -> uint8:\n        return 3\n    def __exit__(self) -> None:\n        pass\n" +
                     Reader + "with Ctx() as t:\n    pass\ny: uint8 = rd()\n", cpython);
        Assert.Contains("t", VarNames(ir, "rd"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingInAnExplicitMain_IsReadByAFunction(bool cpython) =>
        SameStorage(Reader + "i: uint8 = 0\nwhile i < 3:\n    t = i + 1\n    i = i + 1\ndef main():\n    x: uint8 = rd()\n", cpython);

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameNoFunctionReads_KeepsItsFunctionScopedKey(bool cpython)
    {
        var ir = Gen("def rd() -> uint8:\n    return 1\ni: uint8 = 0\nwhile i < 3:\n    t = i + 1\n    i = i + 1\n", cpython);
        Assert.Contains("main.t", VarNames(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionsOwnLocalOfThatName_StaysLocal(bool cpython)
    {
        var ir = Gen("def rd() -> uint8:\n    t = 2\n    return t\ni: uint8 = 0\nwhile i < 3:\n    t = i + 1\n    i = i + 1\n", cpython);
        Assert.Contains("rd.t", VarNames(ir, "rd"));
        Assert.Contains("main.t", VarNames(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANestedBindingInsideAFunction_StaysLocal(bool cpython)
    {
        var ir = Gen("def f() -> uint8:\n    i: uint8 = 0\n    while i < 3:\n        u = i\n        i = i + 1\n    return u\n" +
                     "x: uint8 = f()\n", cpython);
        Assert.Contains("f.u", VarNames(ir, "f"));
    }

    // A top-level buffer is registered by its own path; it must not also become a scalar global.
    [Theory, MemberData(nameof(FrontEnds))]
    public void ATopLevelBufferReadByAFunction_IsNotReRegisteredAsAScalar(bool cpython)
    {
        var ir = Gen("buf: bytearray = bytearray(4)\ndef rd(i: uint8) -> uint8:\n    return buf[i]\nx: uint8 = rd(1)\n", cpython);
        Assert.DoesNotContain(ir.Functions.SelectMany(f => f.Body).OfType<Copy>(),
            c => c.Dst is Variable { Name: "buf" });
    }
}
