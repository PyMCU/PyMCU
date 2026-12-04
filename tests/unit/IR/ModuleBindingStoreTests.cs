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

    // `:=` at the top level binds a module global a function can read, wherever the
    // expression sits, and the value has to be stored.
    [Theory]
    [InlineData(false, "if (w := n + 1) > 1:\n    pass\n")]
    [InlineData(true, "if (w := n + 1) > 1:\n    pass\n")]
    [InlineData(false, "while (w := n) > 5:\n    n -= 1\n")]
    [InlineData(true, "while (w := n) > 5:\n    n -= 1\n")]
    [InlineData(false, "x: uint8 = (w := n + 1) + 1\n")]
    [InlineData(true, "x: uint8 = (w := n + 1) + 1\n")]
    [InlineData(false, "x: uint8 = max((w := n + 1), 2)\n")]
    [InlineData(true, "x: uint8 = max((w := n + 1), 2)\n")]
    public void AWalrusAtTheTopLevelAFunctionReads_IsAGlobalAndIsStored(bool cpython, string stmt)
    {
        var ir = Gen(cpython, "n: uint8 = 3\n" + stmt + "def get() -> uint8:\n    return w\nr: uint8 = get()\n");
        Assert.Contains(ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body),
            i => i.ToString()!.Contains("Dst = Variable { Name = w,"));
    }

    private const string RunTimeN = "n: uint8 = 3\ndef bump():\n    global n\n    n = n + 1\nbump()\n";

    // The global is assigned from a hidden counter at the top of each iteration, so a function
    // sees the current value, the last one after the loop, and nothing when no iteration runs.
    [Theory]
    [InlineData(false, "for k in range(n):\n    pass\n")]
    [InlineData(true, "for k in range(n):\n    pass\n")]
    [InlineData(false, "for k in range(n, 0, -1):\n    pass\n")]
    [InlineData(true, "for k in range(n, 0, -1):\n    pass\n")]
    [InlineData(false, "for k in range(1, n):\n    if k == 2:\n        break\n")]
    [InlineData(true, "for k in range(1, n):\n    if k == 2:\n        break\n")]
    public void ARunTimeRangeLoopVariableAFunctionReads_IsNotTheCounterItself(bool cpython, string loop)
    {
        var ir = Gen(cpython, RunTimeN + loop + Reader + "r: uint8 = get()\n");
        var main = ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).ToList();
        Assert.Contains(main, i => i is Copy { Dst: Variable { Name: "k" }, Src: Variable });
        Assert.DoesNotContain(main, i => i is AugAssign && i.ToString()!.Contains("Name = k,"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ARunTimeRangeLoopInAFunctionWithGlobal_IsNotTheCounterItself(bool cpython)
    {
        var ir = Gen(cpython, "n: uint8 = 3\nk: uint8 = 0\ndef run(m: uint8):\n    global k\n    for k in range(m):\n        pass\n"
                              + Reader + "run(n)\nr: uint8 = get()\n");
        var run = ir.Functions.Where(f => f.Name == "run").SelectMany(f => f.Body).ToList();
        Assert.Contains(run, i => i is Copy { Dst: Variable { Name: "k" }, Src: Variable });
        Assert.DoesNotContain(run, i => i is AugAssign && i.ToString()!.Contains("Name = k,"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopVariableNoFunctionReads_IsNotStored(bool cpython)
    {
        var ir = Gen(cpython, "t: uint8 = 0\nfor k in range(3):\n    t += 1\ndef get() -> uint8:\n    return t\nr: uint8 = get()\n");
        Assert.Equal(new[] { "call get" }, Trace(ir, "k"));
    }
}

/// <summary>
/// A method of a class in an imported module reads, and writes through `global`, the MODULE's
/// binding of a free name, never the entry file's of the same name.
/// </summary>
public class ModuleOwnedNameTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, string file, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, file)
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    // Every class gets the constructor a real program gives it, so its methods are compiled.
    private static ProgramIR Gen(bool cpython, string ma, string main) =>
        new IRGenerator().Generate(Parse(main, "main.py", cpython),
            new Dictionary<string, ProgramNode>
            {
                ["ma"] = Parse(ma.Replace("class Dev:\n", "class Dev:\n    def __init__(self):\n        self.n: uint8 = 0\n"),
                               "ma.py", cpython),
            },
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" },
            projectModules: new HashSet<string> { "ma" });

    private const string Entry = "import ma\nlast: uint8 = 7\nK = 50\nLIM: const[uint8] = 9\nTAB = [9, 8, 7]\n" +
                                 "def helper() -> uint8:\n    return 99\n";
    private const string Module = "last: uint8 = 0\nK = 5\nLIM: const[uint8] = 6\nTAB = [1, 2, 3]\n" +
                                  "def helper() -> uint8:\n    return 40\n";

    private static IEnumerable<Instruction> Body(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body);

    private static string Copies(ProgramIR ir) => string.Join("; ",
        ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).OfType<Copy>()
            .Select(c => c + ""));

    private static Val ReturnedBy(ProgramIR ir, string fn) =>
        Body(ir, fn).OfType<Return>().LastOrDefault()?.Value
        ?? throw new Xunit.Sdk.XunitException("no return in " + fn + "; functions: "
            + string.Join(",", ir.Functions.Select(f => f.Name)));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodReadsItsModulesGlobalNotTheEntryFilesOfTheSameName(bool cpython)
    {
        var ir = Gen(cpython, Module + "class Dev:\n    def peek(self) -> uint8:\n        return last\n",
                     Entry + "def main():\n    d = ma.Dev()\n    r = d.peek()\n");
        Assert.Equal("ma_last", Assert.IsType<Variable>(ReturnedBy(ir, "ma_Dev_peek")).Name);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStaticMethodReadsItsModulesGlobal(bool cpython)
    {
        var ir = Gen(cpython, Module + "class Dev:\n    @staticmethod\n    def sm() -> uint8:\n        return last\n",
                     Entry + "def main():\n    r = ma.Dev.sm()\n");
        Assert.Equal("ma_last", Assert.IsType<Variable>(ReturnedBy(ir, "ma_Dev_sm")).Name);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlinedMethodReadsItsModulesGlobal(bool cpython)
    {
        var ir = Gen(cpython, Module + "class Dev:\n    @inline\n    def peek(self) -> uint8:\n        return last\n",
                     Entry + "def main():\n    d = ma.Dev()\n    r = d.peek()\n");
        Assert.True(Body(ir, "main").OfType<Copy>().Any(c => c.Src is Variable { Name: "ma_last" }), Copies(ir));
        Assert.DoesNotContain(Body(ir, "main").OfType<Copy>(), c => c.Src is Variable { Name: "last" });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodThatDeclaresGlobalWritesItsModulesGlobal(bool cpython)
    {
        var ir = Gen(cpython, Module + "class Dev:\n    def setl(self, v: uint8):\n        global last\n        last = v\n",
                     Entry + "def main():\n    d = ma.Dev()\n    d.setl(3)\n");
        var written = ir.Functions.SelectMany(f => f.Body).OfType<Copy>().Select(c => c.Dst).OfType<Variable>()
            .Select(v => v.Name).ToHashSet();
        Assert.Contains("ma_last", written);
        Assert.DoesNotContain(ir.Functions.SelectMany(f => f.Body).OfType<Copy>(),
            c => c.Dst is Variable { Name: "last" } && c.Src is not Constant { Value: 7 });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlinedPropertySetterWritesItsModulesGlobal(bool cpython)
    {
        var ir = Gen(cpython,
            Module + "class Dev:\n    @property\n    def prop(self) -> uint8:\n        return last\n" +
            "    @prop.setter\n    def prop(self, v: uint8):\n        global last\n        last = v\n",
            Entry + "def main():\n    d = ma.Dev()\n    d.prop = 4\n    r = d.prop\n");
        var written = ir.Functions.SelectMany(f => f.Body).OfType<Copy>().Select(c => c.Dst).OfType<Variable>()
            .Select(v => v.Name).ToHashSet();
        Assert.Contains("ma_last", written);
        Assert.Contains(Body(ir, "main").OfType<Copy>(), c => c.Src is Variable { Name: "ma_last" });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodReadsItsModulesConstantsNotTheEntryFilesOfTheSameName(bool cpython)
    {
        var ir = Gen(cpython,
            Module + "class Dev:\n    def k(self) -> uint8:\n        return K\n    def lim(self) -> uint8:\n        return LIM\n",
            Entry + "def main():\n    d = ma.Dev()\n    r = d.k() + d.lim()\n");
        Assert.Equal(5, Assert.IsType<Constant>(ReturnedBy(ir, "ma_Dev_k")).Value);
        Assert.Equal(6, Assert.IsType<Constant>(ReturnedBy(ir, "ma_Dev_lim")).Value);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlinedMethodIndexesItsModulesTableNotTheEntryFilesOfTheSameName(bool cpython)
    {
        var ir = Gen(cpython, Module + "class Dev:\n    @inline\n    def t(self) -> uint8:\n        return TAB[1]\n",
                     Entry + "def main():\n    d = ma.Dev()\n    r = d.t()\n");
        Assert.True(Body(ir, "main").OfType<Copy>().Any(c => c.Src is Constant { Value: 2 }), Copies(ir));
        Assert.DoesNotContain(Body(ir, "main").OfType<Copy>(), c => c.Src is Constant { Value: 8 } && c.Dst is Temporary);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodCallsItsModulesFunctionNotTheEntryFilesOfTheSameName(bool cpython)
    {
        var ir = Gen(cpython, Module + "class Dev:\n    def hc(self) -> uint8:\n        return helper()\n",
                     Entry + "def main():\n    d = ma.Dev()\n    r = d.hc()\n");
        Assert.Contains(Body(ir, "ma_Dev_hc").OfType<Call>(), c => c.FunctionName == "ma_helper");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodOfAClassInTheEntryFileReadsTheEntryGlobal(bool cpython)
    {
        var ir = Gen(cpython, Module,
            Entry + "class Loc:\n    def peek(self) -> uint8:\n        return last\ndef main():\n    l = Loc()\n    r = l.peek()\n");
        var reads = ir.Functions.SelectMany(f => f.Body).OfType<Copy>().Select(c => c.Src)
            .OfType<Variable>().Select(v => v.Name).ToHashSet();
        Assert.Contains("last", reads);
        Assert.DoesNotContain("ma_last", reads);
    }
}

/// <summary>
/// A str held at run time is its interned id, which is never zero, and every truth test (`or`,
/// `and`, `not`, `if`, `while`, the ternary) used to read that id as a number: the empty
/// string was true. The test compares the slot with the id of "" instead.
/// </summary>
public class EmptyStringTruthinessTests
{
    public static IEnumerable<object[]> Shapes()
    {
        foreach (var cpython in new[] { false, true })
            foreach (var use in new[]
            {
                "y = s or \"b\"", "y = s and \"b\"", "y = \"b\" if s else \"c\"",
                "if s:\n            y = \"b\"", "if not s:\n            y = \"b\"",
                "while s:\n            n += 1",
            })
                yield return new object[] { cpython, use };
    }

    [Theory, MemberData(nameof(Shapes))]
    public void ALoopCarriedStrThatStartsEmpty_IsTestedAgainstTheIdOfTheEmptyString(bool cpython, string use)
    {
        string src = "def main():\n    s = \"\"\n    n: uint8 = 0\n    while n < 2:\n        " + use +
                     "\n        s = \"a\"\n        n += 1\n";
        var ast = cpython ? PythonAstReader.ParseSource(src, "main.py")
                          : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        var body = new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" })
            .Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).ToList();
        int emptyId = body.OfType<Copy>().First(c => c.Dst is Variable { Name: "main.s" }).Src is Constant { Value: var id }
            ? id : -1;
        Assert.True(emptyId >= 256, "the empty string is stored as its interned id");
        Assert.Contains(body, i => i is JumpIfEqual { Src1: Variable { Name: "main.s" }, Src2: Constant c } && c.Value == emptyId
                                   || i is JumpIfNotEqual { Src1: Variable { Name: "main.s" }, Src2: Constant c2 } && c2.Value == emptyId);
        Assert.DoesNotContain(body, i => i is JumpIfZero { Condition: Variable { Name: "main.s" } }
                                         || i is JumpIfNotZero { Condition: Variable { Name: "main.s" } });
    }
}
