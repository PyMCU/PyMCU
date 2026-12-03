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
/// A name the module's top level binds and a function reads must really be stored. A loop that
/// is lowered at compile time keeps its variable as a constant of the body, so the global the
/// function reads was never written. Read off the IR of `main`, under both front ends.
/// </summary>
public class ModuleBindingStoreTests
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

    /// The stores of constants into `names` and the calls of `main`, in order: "k=2", "call get".
    private static List<string> Trace(ProgramIR ir, params string[] names) =>
        ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body)
            .Select(i => i switch
            {
                Copy { Dst: Variable v, Src: Constant c } when names.Contains(v.Name) => $"{v.Name}={c.Value}",
                Call c => "call " + c.FunctionName,
                _ => "",
            }).Where(s => s.Length > 0).ToList();

    private const string Reader = "def get() -> uint8:\n    return k\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnrolledRangeLoopVariableAFunctionReads_IsStoredAtEachIteration(bool cpython)
    {
        var ir = Gen(cpython, "t: uint8 = 0\nfor k in range(3):\n    t += 1\n" + Reader + "r: uint8 = get()\n");
        Assert.Equal(new[] { "k=0", "k=1", "k=2", "call get" }, Trace(ir, "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnrolledLoopWithAnEmptyBody_StillStoresTheVariable(bool cpython)
    {
        var ir = Gen(cpython, "for k in range(3):\n    pass\n" + Reader + "r: uint8 = get()\n");
        Assert.Equal(new[] { "k=0", "k=1", "k=2", "call get" }, Trace(ir, "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallInTheBodyToAFunctionThatReadsTheVariable_SeesTheCurrentIteration(bool cpython)
    {
        var ir = Gen(cpython, "t: uint8 = 0\nfor k in range(3):\n    t += get()\n" +
                              "def get() -> uint8:\n    return k\n");
        Assert.Equal(new[] { "k=0", "call get", "k=1", "call get", "k=2", "call get" }, Trace(ir, "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopOverAConstantList_StoresEachElement(bool cpython)
    {
        var ir = Gen(cpython, "for k in [5, 6, 7]:\n    pass\n" + Reader + "r: uint8 = get()\n");
        Assert.Equal(new[] { "k=5", "k=6", "k=7", "call get" }, Trace(ir, "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATupleTargetLoop_StoresBothNames(bool cpython)
    {
        var ir = Gen(cpython, "for a, b in [(1, 2), (3, 4)]:\n    pass\n" +
                              "def get() -> uint8:\n    return a + b\nr: uint8 = get()\n");
        Assert.Equal(new[] { "a=1", "b=2", "a=3", "b=4", "call get" }, Trace(ir, "a", "b"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnEnumerateLoop_StoresTheIndexAndTheElement(bool cpython)
    {
        var ir = Gen(cpython, "for i, k in enumerate([5, 6]):\n    pass\n" +
                              "def get() -> uint8:\n    return k + i\nr: uint8 = get()\n");
        Assert.Equal(new[] { "i=0", "k=5", "i=1", "k=6", "call get" }, Trace(ir, "i", "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABreakLeavesTheValueItBrokeAt(bool cpython)
    {
        var ir = Gen(cpython, "for k in range(5):\n    if k == 2:\n        break\n" + Reader + "r: uint8 = get()\n");
        // The store opens every iteration, before the test that breaks, so the break leaves
        // the value it broke at.
        Assert.Equal(new[] { "k=0", "k=1", "k=2", "k=3", "k=4", "call get" }, Trace(ir, "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopThatRunsZeroTimesBindsNothing(bool cpython)
    {
        var ir = Gen(cpython, "for k in range(0):\n    pass\n" + Reader + "r: uint8 = get()\n");
        Assert.Equal(new[] { "call get" }, Trace(ir, "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopVariableNoFunctionReads_IsNotStored(bool cpython)
    {
        var ir = Gen(cpython, "t: uint8 = 0\nfor k in range(3):\n    t += 1\ndef get() -> uint8:\n    return t\nr: uint8 = get()\n");
        Assert.Equal(new[] { "call get" }, Trace(ir, "k"));
    }
}
