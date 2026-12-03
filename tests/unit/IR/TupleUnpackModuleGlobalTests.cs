using System.Collections.Generic;
using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A tuple-unpack target written at the module's top level binds a module global like a
/// single-name binding does. It used to stay main's local, so a function reading it saw
/// storage nobody wrote: `show.a` under the hand-written front end, a bare `a` under the
/// CPython-AST one.
/// </summary>
public class TupleUnpackModuleGlobalTests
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

    private static IEnumerable<Variable> Vars(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).SelectMany(i => i switch
        {
            Copy c => new[] { c.Dst as Variable, c.Src as Variable },
            Binary b => new[] { b.Dst as Variable, b.Src1 as Variable, b.Src2 as Variable },
            Return r => new[] { r.Value as Variable },
            _ => new Variable?[0],
        }).OfType<Variable>();

    private static IEnumerable<string> Stored(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).OfType<Copy>()
            .Select(c => c.Dst).OfType<Variable>().Select(v => v.Name);

    private const string Head = "x: uint8 = 3\ndef show() -> uint8:\n    return a + b\n";

    private void StoredAndRead(string src, bool cpython, params string[] names)
    {
        var ir = Gen(src, cpython);
        var read = Vars(ir, "show").Select(v => v.Name).ToHashSet();
        var written = Stored(ir, "main").ToHashSet();
        foreach (var n in names)
        {
            Assert.Contains(n, written);
            Assert.Contains(n, read);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATopLevelUnpack_IsStoredWhereAFunctionReadsIt(bool cpython) =>
        StoredAndRead(Head + "a, b = x, x + 1\ny: uint8 = show()\n", cpython, "a", "b");

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnpackInsideAnIf_IsStoredWhereAFunctionReadsIt(bool cpython) =>
        StoredAndRead(Head + "if x == 3:\n    a, b = x, x + 1\ny: uint8 = show()\n", cpython, "a", "b");

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnpackInsideAFor_IsStoredWhereAFunctionReadsIt(bool cpython) =>
        StoredAndRead(Head + "for i in range(2):\n    a, b = x, i\ny: uint8 = show()\n", cpython, "a", "b");

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnpackInsideATry_IsStoredWhereAFunctionReadsIt(bool cpython) =>
        StoredAndRead(Head + "try:\n    a, b = x, x + 1\nexcept ValueError:\n    pass\ny: uint8 = show()\n",
            cpython, "a", "b");

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStarredTarget_IsStoredWhereAFunctionReadsIt(bool cpython) =>
        StoredAndRead("x: uint8 = 3\ndef show() -> uint8:\n    return a + c\n" +
                      "a, *b, c = x, 1, 2, x + 1\ny: uint8 = show()\n", cpython, "a", "c");

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionsOwnLocalOfThatName_StaysLocal(bool cpython)
    {
        var ir = Gen("def f() -> uint8:\n    a, b = 1, 2\n    return a + b\nx: uint8 = f()\n", cpython);
        Assert.Contains("f.a", Vars(ir, "f").Select(v => v.Name));
    }
}
