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
/// The code of an imported module sees its own globals, the names it imported and the
/// builtins, and never the entry file's: the entry file's globals are filed under the bare
/// spelling, and a lookup that missed its own key must not fall to it. Read off the IR of the
/// module's function, under both front ends.
/// </summary>
public class ModuleCodeIgnoresEntryGlobalsTests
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

    private static List<Val> Returned(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).OfType<Return>()
            .Select(r => r.Value).ToList();

    private static IEnumerable<string> Reads(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).SelectMany(i => i switch
        {
            Binary b => new[] { b.Src1, b.Src2 },
            Copy c => new[] { c.Src },
            Return r => new[] { r.Value },
            _ => new Val[0],
        }).OfType<Variable>().Select(v => v.Name);

    /// Every instruction of the function (or of the whole program) as text, for a name it mentions.
    private static string Text(ProgramIR ir, string? fn = null) =>
        string.Join("\n", ir.Functions.Where(f => fn == null || f.Name == fn).SelectMany(f => f.Body)
            .Select(i => i.ToString()));

    private const string Entry = "from ma import f1, f3, K\nLIM: uint8 = 100\nOFS = 200\nSCALE = 1.5\n"
        + "x: uint8 = f1()\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void APlainFunctionReadsItsOwnModulesConstants(bool cpython)
    {
        var ir = Gen(cpython, Entry,
            ("ma", "LIM: const[uint8] = 7\nOFS = 9\ndef f1() -> uint8:\n    return LIM + OFS\n"));
        Assert.Equal(16, Assert.IsType<Constant>(Assert.Single(Returned(ir, "ma_f1"))).Value);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodReadsItsOwnModulesConstants(bool cpython)
    {
        var ir = Gen(cpython, "from ma import K\nLIM: uint8 = 100\nk = K()\nx: uint8 = k.m1()\n",
            ("ma", "LIM: const[uint8] = 7\nclass K:\n    def __init__(self):\n        self.a: uint8 = 1\n"
                 + "    def m1(self) -> uint8:\n        return LIM + self.a\n"));
        var m1 = ir.Functions.Where(f => f.Name == "ma_K_m1").SelectMany(f => f.Body).OfType<Binary>().Single();
        Assert.Equal(7, Assert.IsType<Constant>(m1.Src1).Value);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlineFunctionOfAModuleKeepsItsOwnModulesView(bool cpython)
    {
        var ir = Gen(cpython, "from ma import f3\nLIM: uint8 = 100\nOFS = 200\nx: uint8 = f3()\n",
            ("ma", "LIM: const[uint8] = 7\nOFS = 9\n@inline\ndef f3() -> uint8:\n    return LIM + OFS\n"));
        Assert.DoesNotContain(100, ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body)
            .OfType<Copy>().Select(c => c.Src).OfType<Constant>().Select(c => c.Value));
        Assert.Contains(16, ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body)
            .OfType<Copy>().Select(c => c.Src).OfType<Constant>().Select(c => c.Value));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFloatConstantOfTheModuleIsNotTheEntryFiles(bool cpython)
    {
        var ir = Gen(cpython, "from ma import h\nSCALE = 1.5\nx = h(2.0)\n",
            ("ma", "SCALE = 2.5\ndef h(x: float) -> float:\n    return x * SCALE\n"));
        Assert.Contains("ma_SCALE", Reads(ir, "ma_h"));
        Assert.DoesNotContain("SCALE", Reads(ir, "ma_h"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameTheModuleImportedIsTheExportersNotTheEntryFiles(bool cpython)
    {
        var ir = Gen(cpython, "from ma import f\ncnt: uint8 = 100\nx: uint8 = f()\n",
            ("mb", "cnt: uint8 = 1\ndef inc():\n    global cnt\n    cnt = cnt + 1\n"),
            ("ma", "from mb import cnt\ndef f() -> uint8:\n    return cnt + 1\n"));
        Assert.Contains("mb_cnt", Reads(ir, "ma_f"));
        Assert.DoesNotContain("cnt", Reads(ir, "ma_f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnImportedFloatConstantIsTheExportersNotTheEntryFiles(bool cpython)
    {
        var ir = Gen(cpython, "from ma import h\nSCALE = 1.5\nx = h(2.0)\n",
            ("mb", "SCALE = 2.5\n"),
            ("ma", "from mb import SCALE\ndef h(x: float) -> float:\n    return x * SCALE\n"));
        Assert.Contains("mb_SCALE", Reads(ir, "ma_h"));
        Assert.DoesNotContain("SCALE", Reads(ir, "ma_h"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnImportedNameIsTheExportersInAMethodToo(bool cpython)
    {
        var ir = Gen(cpython, "from ma import K\ncnt: uint8 = 100\nx: uint8 = K().m()\n",
            ("mb", "cnt: uint8 = 1\n"),
            ("ma", "from mb import cnt\nclass K:\n    def m(self) -> uint8:\n        return cnt + 3\n"));
        Assert.Contains("mb_cnt", Text(ir));
        Assert.DoesNotContain("cnt", Reads(ir, "ma_K_m").Concat(Reads(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleScalarIsNotTheEntryFilesBufferOfTheSameName(bool cpython)
    {
        // `n` is a scalar of ma and a bytearray of the entry file: `n == 6` is a comparison.
        var ir = Gen(cpython, "from ma import e\nn = bytearray(4)\nx: uint8 = e()\n",
            ("ma", "n: uint8 = 5\ndef e() -> uint8:\n    if n == 6:\n        return 1\n    return 0\n"));
        Assert.Contains("ma_n", Text(ir, "ma_e"));
        Assert.DoesNotContain("Variable { Name = n", Text(ir, "ma_e"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleStringConstantKeepsItsTextInTheModulesFunction(bool cpython)
    {
        var ir = Gen(cpython, "from ma import ln\nx: uint8 = ln()\n",
            ("ma", "from pymcu.types import uint8\nNAME = \"ma\"\ndef ln() -> uint8:\n    return len(NAME)\n"));
        Assert.Equal(2, Assert.IsType<Constant>(Assert.Single(Returned(ir, "ma_ln"))).Value);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleStringConstantComparesByTextInTheModulesFunction(bool cpython)
    {
        var ir = Gen(cpython, "from ma import eq\nx: uint8 = eq()\n",
            ("ma", "from pymcu.types import uint8\nNAME = \"ma\"\ndef eq() -> uint8:\n    if NAME == \"ma\":\n        return 1\n    return 0\n"));
        Assert.Equal(1, Assert.IsType<Constant>(Returned(ir, "ma_eq").First()).Value);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleStringConstantFoldsInAMethodAndAConcatenation(bool cpython)
    {
        var ir = Gen(cpython, "from ma import K\nk = K()\nx: uint8 = k.n()\ny: uint8 = k.c()\n",
            ("ma", "from pymcu.types import uint8\nNAME = \"ma\"\nclass K:\n"
                 + "    def __init__(self):\n        self.a: uint8 = 1\n"
                 + "    def n(self) -> uint8:\n        return len(NAME)\n"
                 + "    def c(self) -> uint8:\n        return len(NAME + \"!\")\n"));
        Assert.Equal(2, Assert.IsType<Constant>(Assert.Single(Returned(ir, "ma_K_n"))).Value);
        Assert.Equal(3, Assert.IsType<Constant>(Assert.Single(Returned(ir, "ma_K_c"))).Value);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassTheModuleImportedIsTheExportersNotTheEntryFiles(bool cpython)
    {
        var ir = Gen(cpython, "from ma import cl\nclass Cl:\n    def __init__(self):\n        self.v: uint8 = 101\nx: uint8 = cl()\n",
            ("mb", "from pymcu.types import uint8\nclass Cl:\n    def __init__(self):\n        self.v: uint8 = 21\n"),
            ("ma", "from pymcu.types import uint8\nfrom mb import Cl\ndef cl() -> uint8:\n    c = Cl()\n    return c.v\n"));
        Assert.Equal(21, Assert.IsType<Constant>(Assert.Single(Returned(ir, "ma_cl"))).Value);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUntypedModuleFlagIsNotTheEntryFilesInACondition(bool cpython)
    {
        // The entry file's `flag = 1` is a compile-time truth; the module's `flag = 0` is not it.
        var ir = Gen(cpython, "from ma import f\nflag = 1\nx: uint8 = f()\n",
            ("ma", "from pymcu.types import uint8\nflag = 0\ndef f() -> uint8:\n    if flag:\n        return 100\n    return 7\n"));
        Assert.Contains("ma_flag", Text(ir, "ma_f"));
        Assert.Equal(2, Returned(ir, "ma_f").Count);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABitIndexConstantIsTheModulesNotTheEntryFiles(bool cpython)
    {
        var ir = Gen(cpython, "from ma import f\nfrom pymcu.types import const\nBIT: const[uint8] = 1\nx: uint8 = f()\n",
            ("ma", "from pymcu.types import uint8, const, ptr\nBIT: const[uint8] = 5\nREG: ptr[uint8] = ptr(0x24)\n"
                 + "def f() -> uint8:\n    if REG[BIT]:\n        return 100\n    return 7\n"));
        Assert.Contains("Bit = 5", Text(ir, "ma_f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionNeverReadsANameOnlyTheEntryFileImported(bool cpython)
    {
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(cpython, "from mc import zf\nfrom ma import f\nx: uint8 = f()\n",
            ("mc", "from pymcu.types import uint8\ndef zf() -> uint8:\n    return 100\n"),
            ("ma", "from pymcu.types import uint8\ndef f() -> uint8:\n    return zf()\n")));
        Assert.Contains("zf", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleNeverReadsAGlobalOfAModuleOnlyTheEntryFileImported(bool cpython) =>
        Refuses(cpython, "name 'v' is not defined", "import mc\nfrom ma import f\nx: uint8 = f()\n",
            ("mc", "from pymcu.types import uint8\nv: uint8 = 7\n"),
            ("ma", "from pymcu.types import uint8\ndef f() -> uint8:\n    return v\n"));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleStillReadsAModuleItImportedItself(bool cpython)
    {
        var ir = Gen(cpython, "from ma import f\nx: uint8 = f()\n",
            ("mc", "from pymcu.types import uint8\nv: uint8 = 7\n"),
            ("ma", "from pymcu.types import uint8\nimport mc\ndef f() -> uint8:\n    return mc.v\n"));
        Assert.Contains("mc_v", Reads(ir, "ma_f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAssignmentBeforeAnImportOfTheSameNameRefuses(bool cpython)
    {
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(cpython,
            "from pymcu.types import uint8\nx: uint8 = 100\nfrom mb import x\ny: uint8 = x\n",
            ("mb", "from pymcu.types import uint8\nx: uint8 = 7\n")));
        Assert.Contains("'x'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassBeforeAnImportOfTheSameNameRefuses(bool cpython)
    {
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(cpython,
            "from pymcu.types import uint8\nclass K:\n    def __init__(self):\n        self.v: uint8 = 100\nfrom mb import K\ny: uint8 = K().v\n",
            ("mb", "from pymcu.types import uint8\nclass K:\n    def __init__(self):\n        self.v: uint8 = 7\n")));
        Assert.Contains("'K'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionDefinedAfterAnImportOfTheSameNameRefuses(bool cpython)
    {
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(cpython,
            "from pymcu.types import uint8\nfrom mb import h\ndef h() -> uint8:\n    return 100\ny: uint8 = h()\n",
            ("mb", "from pymcu.types import uint8\ndef h() -> uint8:\n    return 7\n")));
        Assert.Contains("'h'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAssignmentAfterAnImportOfTheSameNameStillWins(bool cpython)
    {
        var ir = Gen(cpython, "from pymcu.types import uint8\nfrom mb import x\nx: uint8 = 100\ny: uint8 = x\n",
            ("mb", "from pymcu.types import uint8\nx: uint8 = 7\n"));
        Assert.Contains(ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).OfType<Copy>(),
            c => c.Src is Constant { Value: 100 });
    }

    private const string U8 = "from pymcu.types import uint8\n";

    private static void Refuses(bool cpython, string needle, string main, params (string Name, string Src)[] mods)
    {
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(cpython, main, mods));
        Assert.Contains(needle, ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModuleNameOfAnotherModuleIsNotBareInAModule(bool cpython) =>
        Refuses(cpython, "name 'v' is not defined",
            "import mc\nfrom ma import f\nx: uint8 = f()\n", ("mc", U8 + "v: uint8 = 7\n"),
            ("ma", U8 + "def f() -> uint8:\n    return v\n"));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATheEntryFilesImportedConstantIsNotAModulesName(bool cpython) =>
        Refuses(cpython, "name 'z' is not defined",
            "from mc import z\nfrom ma import f\nx: uint8 = f()\n",
            ("mc", "from pymcu.types import const\nz: const[uint8] = 100\n"),
            ("ma", U8 + "def f() -> uint8:\n    return z\n"));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFromImportedNameStillResolvesAsAModuleMember(bool cpython)
    {
        var ir = Gen(cpython, "from ma import f\nx: uint8 = f()\n",
            ("mc", U8 + "v: uint8 = 7\n"), ("ma", U8 + "from mc import v\ndef f() -> uint8:\n    return v\n"));
        Assert.Contains("mc_v", Reads(ir, "ma_f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TheEntryFileDoesNotSeeANameOnlyAnImportedModuleDefines(bool cpython) =>
        Refuses(cpython, "name 'vq' is not defined",
            "import mb\ndef f() -> uint8:\n    return vq\nx: uint8 = f() + mb.g()\n",
            ("mb", U8 + "vq: uint8 = 7\ndef g() -> uint8:\n    return vq\n"));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFromImportOfOneNameDoesNotBringTheModulesOtherGlobalsIntoTheEntryFile(bool cpython) =>
        Refuses(cpython, "name 'vq' is not defined",
            "from mb import g\ndef f() -> uint8:\n    return vq\nx: uint8 = f() + g()\n",
            ("mb", U8 + "vq: uint8 = 7\ndef g() -> uint8:\n    return vq\n"));

    [Theory, MemberData(nameof(FrontEnds))]
    public void TheEntryFileReadsAGlobalItImportedByName(bool cpython)
    {
        var ir = Gen(cpython, "from mb import g, vq\ndef f() -> uint8:\n    return vq\nx: uint8 = f() + g()\n",
            ("mb", U8 + "vq: uint8 = 7\ndef g() -> uint8:\n    return vq\n"));
        Assert.Contains("mb_vq", Reads(ir, "f"));
    }

    // The bound body of an imported module's method is lowered in that module's frame, so it
    // reads the module's own globals; in the entry file's frame they were invisible to it and
    // the shared body was abandoned for a per-site expansion.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AnImportedModulesSharedMethodBodyReadsItsOwnModulesGlobals(bool cpython)
    {
        var ir = Gen(cpython, "import mb\ns = mb.Sink()\ns.put(1)\ns.put(2)\ns.put(3)\n",
            ("mb", U8 + "LIM: uint8 = 5\nclass Sink:\n    def __init__(self):\n        self.buf = bytearray(4)\n"
                 + "        self.n = 0\n        self.total = 0\n    def put(self, v: uint8) -> None:\n"
                 + "        self.buf[self.n] = v\n        self.n = self.n + 1\n"
                 + "        self.total = self.total + v + LIM\n        self.total = self.total + self.n\n"));
        Assert.Contains(ir.Functions, f => f.Name == "_bound_s_put");
    }

    private const string ListMsg = "module-level list literal";

    private const string Fns = "def s():\n    L[0] = 3\ndef g() -> uint8:\n    return L[0]\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreIntoTheEntryFilesListFromAFunctionIsStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\n" + Fns + "s()\nx: uint8 = g()\n");
        Assert.Contains("ArrayStore", Text(ir, "s"));
        Assert.Contains("ArrayLoad", Text(ir, "g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreAndAReadInOneFunctionGoThroughTheStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef f() -> uint8:\n    L[0] = 3\n    return L[0]\nx: uint8 = f()\n");
        Assert.Contains("ArrayStore", Text(ir, "f"));
        Assert.Contains("ArrayLoad", Text(ir, "f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAugmentedStoreIntoTheEntryFilesListIsStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef g() -> uint8:\n    L[0] += 2\n    return L[0]\nx: uint8 = g()\n");
        Assert.Contains("ArrayStore", Text(ir, "g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalDeclaredStoreIsStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s():\n    global L\n    L[0] = 3\ndef g() -> uint8:\n    return L[0]\ns()\nx: uint8 = g()\n");
        Assert.Contains("ArrayStore", Text(ir, "s"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ARunTimeIndexStoreIsStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s(i: uint8, v: uint8):\n    L[i] = v\ndef g(i: uint8) -> uint8:\n    return L[i]\ns(1, 9)\nx: uint8 = g(1)\n");
        Assert.Contains("ArrayStore", Text(ir, "s"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATopLevelStoreThenAFunctionReadGoesThroughTheStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\nL[0] = 3\ndef g() -> uint8:\n    return L[0]\nx: uint8 = g()\n");
        Assert.Contains("ArrayLoad", Text(ir, "g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATupleTargetStoreIsStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef sw():\n    L[0], L[1] = L[1], L[0]\nsw()\nx: uint8 = L[0]\n");
        Assert.Contains("ArrayStore", Text(ir, "sw"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModulesOwnFunctionStoreIsStorage(bool cpython)
    {
        var ir = Gen(cpython, "from ma import s, g\ns()\nx: uint8 = g()\n",
            ("ma", U8 + "L = [7, 8]\n" + Fns));
        Assert.Contains("ArrayStore", Text(ir, "ma_s"));
        Assert.Contains("ArrayLoad", Text(ir, "ma_g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AModulesTopLevelStoreIsReadBackThroughTheStorage(bool cpython)
    {
        var ir = Gen(cpython, "from ma import g\nx: uint8 = g()\n",
            ("ma", U8 + "L = [7, 8]\nL[0] = 3\ndef g() -> uint8:\n    return L[0]\n"));
        Assert.Contains("ArrayLoad", Text(ir, "ma_g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughFromImportReachesTheModulesStorage(bool cpython)
    {
        var ir = Gen(cpython, "from ma import g, L as K\nK[1] = 5\nx: uint8 = g()\n",
            ("ma", U8 + "L = [7, 8]\ndef g() -> uint8:\n    return L[1]\n"));
        Assert.Contains("ArrayLoad", Text(ir, "ma_g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughTheModuleAttributeReachesTheModulesStorage(bool cpython)
    {
        var ir = Gen(cpython, "import ma\nma.L[0] = 3\nx: uint8 = ma.g()\n",
            ("ma", U8 + "L = [7, 8]\ndef g() -> uint8:\n    return L[0]\n"));
        Assert.Contains("ArrayLoad", Text(ir, "ma_g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANegativeAndAFloatLiteralListTakeStoresToo(bool cpython)
    {
        var neg = Gen(cpython, U8 + "L = [-1, 5]\ndef s():\n    L[1] = -100\ns()\n");
        Assert.Contains("ArrayStore", Text(neg, "s"));
        var flt = Gen(cpython, U8 + "L = [1.5, 2.5]\ndef s():\n    L[0] = 3.5\ns()\n");
        Assert.Contains("ArrayStore", Text(flt, "s"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALiteralStoreWiderThanTheListWidensTheElementType(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s():\n    L[0] = 1000\ns()\n");
        Assert.Equal(DataType.UINT16, Assert.Single(ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>()
            .Select(a => a.ElemType).Distinct()));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AUint16ParameterStoredWidensTheElementType(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s(v: uint16):\n    L[0] = v\ns(1000)\n");
        Assert.Equal(DataType.UINT16, Assert.Single(ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>()
            .Select(a => a.ElemType).Distinct()));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAugmentedStoreTakesTheTypeOfItsOperand(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s(v: uint16):\n    L[0] += v\ns(1000)\n");
        Assert.Equal(DataType.UINT16, Assert.Single(ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>()
            .Select(a => a.ElemType).Distinct()));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAnnotatedReturnOfACallWidensTheElementType(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef r() -> uint16:\n    return 1000\ndef s():\n    L[0] = r()\ns()\n");
        Assert.Equal(DataType.UINT16, Assert.Single(ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>()
            .Select(a => a.ElemType).Distinct()));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnUnannotatedRunTimeValueGetsTheUntypedIntWidth(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s(v):\n    L[0] = v\ns(1000)\n");
        Assert.Equal(DataType.INT16, Assert.Single(ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>()
            .Select(a => a.ElemType).Distinct()));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANegativeLiteralStoredIntoAPositiveListMakesItSigned(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s():\n    L[0] = -5\ns()\n");
        Assert.Equal(DataType.INT16, Assert.Single(ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>()
            .Select(a => a.ElemType).Distinct()));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFloatStoredIntoAnIntegerListKeepsTheRefusal(bool cpython) =>
        Refuses(cpython, ListMsg, U8 + "L = [7, 8]\ndef s():\n    L[0] = 1.5\ns()\n");

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasOfAModuleListStoresIntoTheModuleListStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef s():\n    M = L\n    M[0] = 1\ndef g() -> uint8:\n    return L[0]\ns()\nx: uint8 = g()\n");
        Assert.Contains("ArrayLoad", Text(ir, "g"));
        Assert.Contains("ArrayStore", Text(ir, "s"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasAtTopLevelStoresIntoTheModuleListStorage(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\nM = L\nM[0] = 1\ndef g() -> uint8:\n    return L[0]\nx: uint8 = g()\n");
        Assert.Contains("ArrayLoad", Text(ir, "g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasNothingStoresThroughDoesNotPromoteTheList(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\nK = b\"\\xA5\\x3C\"\ndef f() -> uint8:\n    M = L\n    B = K\n    return M[0] + B[1]\nx: uint8 = f()\n");
        Assert.DoesNotContain("Array", Text(ir, "f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AListNothingStoresIntoStaysACompileTimeSequence(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef g() -> uint8:\n    return L[0]\nx: uint8 = g()\n");
        Assert.DoesNotContain("Array", Text(ir, "g"));
        Assert.Contains(7, Returned(ir, "g").OfType<Constant>().Select(c => c.Value));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreIntoAFunctionsOwnListOfTheSameNameLeavesTheModulesListAlone(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\ndef f() -> uint8:\n    L = [1, 2]\n    L[0] = 5\n    return L[0]\n"
                              + "def g() -> uint8:\n    return L[0]\nx: uint8 = f() + g()\n");
        Assert.DoesNotContain("ArrayLoad", Text(ir, "g"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreIntoAStringListStillRefuses(bool cpython) =>
        Refuses(cpython, ListMsg, "L = [\"a\", \"b\"]\ndef s():\n    L[0] = \"c\"\ns()\n");

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreAtTheEntryFilesTopLevelIsKept(bool cpython)
    {
        var ir = Gen(cpython, U8 + "L = [7, 8]\nL[0] = 3\ndef g() -> uint8:\n    return L[0]\nx: uint8 = g()\n");
        Assert.DoesNotContain(7, Returned(ir, "g").OfType<Constant>().Select(c => c.Value));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredArrayTakesStoresFromAFunction(bool cpython)
    {
        var ir = Gen(cpython, "from ma import s, g\ns()\nx: uint8 = g()\n",
            ("ma", U8 + "L: uint8[2] = [7, 8]\ndef s():\n    L[0] = 3\ndef g() -> uint8:\n    return L[0]\n"));
        Assert.Contains("ArrayStore", Text(ir, "ma_s"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnEntryFilesTupleIsNotTheModulesListOfTheSameName(bool cpython)
    {
        var ir = Gen(cpython, "from ma import f\nL = (1, 2)\nx: uint8 = f()\n",
            ("ma", U8 + "L: uint8[2] = [7, 8]\ndef f() -> uint8:\n    L[0] = 3\n    return L[0]\n"));
        Assert.Contains("ArrayStore", Text(ir, "ma_f"));
    }
}
