using System.Collections.Generic;
using FluentAssertions;
using System.Linq;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A module global that is None on one path and a number on another keeps a tag byte beside
/// its payload. Read under both front ends.
/// </summary>
public class OptionalModuleGlobalTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string src) =>
        new IRGenerator().Generate(Parse(src, cpython), new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });

    private const string Head = "from pymcu.chips.atmega328p import PORTB\n"
        + "from pymcu.types import uint8\nfrom typing import Optional\n";

    private static List<Instruction> Body(ProgramIR ir, string fn) =>
        ir.Functions.Single(f => f.Name == fn).Body.ToList();

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredOptionalGlobalWritesItsTagUnderTheGlobalKeyAtTheDeclaration(bool cpython)
    {
        var ir = Gen(cpython, Head + "x: Optional[uint8] = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "if x is None:\n    PORTB.value = 1\n");
        var main = Body(ir, "main");
        // `main.x$tag` is a slot nothing reads: the init store must land on the global's own tag.
        main.OfType<Copy>().Any(c => c.Dst is Variable { Name: "main.x$tag" }).Should().BeFalse();
        int init = main.FindIndex(i => i is Copy { Src: Constant { Value: 1 }, Dst: Variable { Name: "x$tag" } });
        int firstJump = main.FindIndex(i => i is JumpIfNotEqual);
        Assert.True(init >= 0, "no `x$tag = 1` store for `x: Optional[uint8] = None`");
        Assert.True(init < firstJump, "the tag init must run before the conditional store");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredOptionalGlobalNarrowedByATestCanBeReadInTheElseArm(bool cpython)
    {
        Gen(cpython, Head + "x: Optional[uint8] = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "if x is None:\n    PORTB.value = 1\nelse:\n    PORTB.value = x\n");
    }

    private const string UseX = "def use():\n    if x is None:\n        PORTB.value = 1\n    else:\n        PORTB.value = x\n";

    private static bool TestsTag(ProgramIR ir, string fn, string tag = "x$tag") =>
        Body(ir, fn).OfType<Binary>().Any(b => b.Src1 is Variable v && v.Name == tag);

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionTestingANoneGlobalStoredUnderAModuleConditionReadsTheTag(bool cpython)
    {
        // The def had no tag: it took the module's `x = None` and always chose the None arm.
        var g = Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n" + UseX + "use()\n");
        TestsTag(g, "use").Should().BeTrue("`use` must test the tag byte, not the module's compile-time None");
        // The same with the def written above the conditional store.
        var h = Gen(cpython, Head + "x = None\n" + UseX + "if PORTB.value == 3:\n    x = PORTB.value\nuse()\n");
        TestsTag(h, "use").Should().BeTrue();
        // The declared spelling.
        var c = Gen(cpython, Head + "x: Optional[uint8] = None\nif PORTB.value == 3:\n    x = PORTB.value\n" + UseX + "use()\n");
        TestsTag(c, "use").Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TheModuleLevelNoneStoreInitialisesTheTagBeforeAnyTest(bool cpython)
    {
        var ir = Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n" + UseX + "use()\n");
        var main = Body(ir, "main");
        int init = main.FindIndex(i => i is Copy { Src: Constant { Value: 1 }, Dst: Variable { Name: "x$tag" } });
        Assert.True(init >= 0, "main must write the None tag: an AVR register home is not zeroed at power-up");
        Assert.True(init < main.FindIndex(i => i is JumpIfNotEqual or JumpIfEqual or JumpIfZero or JumpIfNotZero));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TheTestIsTheSameWhicheverFunctionLowersFirst(bool cpython)
    {
        // A module-level instance makes main lower first; the facts main leaves must not decide `use`.
        string cls = "class Dummy:\n    def __init__(self):\n        self.v = 1\nd = Dummy()\n";
        var ir = Gen(cpython, Head + cls + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n" + UseX + "use()\n");
        TestsTag(ir, "use").Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANarrowingNeverFoldsTheTestOfAnOptionalModuleGlobal(bool cpython)
    {
        // `while x is not None: pass` waits for another frame to clear x: folding it to a constant
        // from the proof two lines above would make it an infinite loop.
        var ir = Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "if x is not None:\n    while x is not None:\n        pass\n" + UseX + "use()\n");
        Body(ir, "main").OfType<Binary>().Count(b => b.Src1 is Variable { Name: "x$tag" }).Should().BeGreaterThan(1,
            "both tests read the tag");
    }

    public static IEnumerable<object[]> NoneFactSites() => new[]
    {
        "x = None",
        "if x is None:\n    pass",
        "if x is not None:\n    pass\nelse:\n    pass",
        "if not x:\n    pass",
        "while x is None:\n    break",
        "match x:\n    case None:\n        pass\n    case _:\n        pass",
        "y = (x := None)",
        "z = 0 if x is None else x",
    }.SelectMany(site => new[] { new object[] { false, site }, new object[] { true, site } });

    [Theory, MemberData(nameof(NoneFactSites))]
    public void NoSiteHoldsACompileTimeNoneFactForAnOptionalModuleGlobal(bool cpython, string site)
    {
        // The compiler throws an internal error at the end of a function that still holds a None
        // fact for such a name; a new add site that forgets the guard fails here.
        Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + UseX + site + "\nuse()\n");
        // The same sites inside a function that stores the global.
        string inFn = string.Join("\n", site.Replace("y = (x := None)", "x = None").Split('\n').Select(l => "    " + l));
        Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "def poke():\n    global x\n" + inFn + "\n" + UseX + "poke()\nuse()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TheTagInitSurvivesTheOptimizerWhenOnlyAnotherFunctionReadsIt(bool cpython)
    {
        // The init store is in main and the only reader is `use`: a dead-store pass that looks at
        // main alone would drop it, and an AVR register home starts undefined.
        var ir = PyMCU.IR.Optimizer.Optimize(Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + UseX + "use()\n"));
        ir.Functions.Select(f => f.Name).Should().Contain("use", "the reader must stay a separate function for this test to mean something");
        Body(ir, "main").OfType<Copy>().Any(c => c.Src is Constant { Value: 1 } && c.Dst is Variable { Name: "x$tag" })
            .Should().BeTrue("the `x = None` init of the tag must survive in main");
    }

    // ---- a function assigns the global ----------------------------------------------------------

    private const string Brief = "x = None\n"
        + "def setup(a: uint8):\n    global x\n    x = a + 1\n"
        + "def clear():\n    global x\n    x = None\n"
        + UseX
        + "use()\nsetup(PORTB.value)\nuse()\nclear()\nuse()\n";

    private static bool Writes(List<Instruction> body, string dst, int? constant = null) =>
        body.OfType<Copy>().Any(c => c.Dst is Variable v && v.Name == dst
            && (constant == null || c.Src is Constant { Value: var k } && k == constant));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionThatAssignsANumberWritesThePayloadThenTheTag(bool cpython)
    {
        var ir = Gen(cpython, Head + Brief);
        var setup = Body(ir, "setup");
        int payload = setup.FindIndex(i => i is Copy { Dst: Variable { Name: "x" } });
        int tag = setup.FindIndex(i => i is Copy { Src: Constant { Value: 0 }, Dst: Variable { Name: "x$tag" } });
        Assert.True(payload >= 0 && tag > payload, "setup must store x, then mark the tag as the number member");
        // 0 must not read as None: the test is on the tag, not on the payload.
        TestsTag(ir, "use").Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionThatAssignsNoneWritesOnlyTheTag(bool cpython)
    {
        var clear = Body(Gen(cpython, Head + Brief), "clear");
        Writes(clear, "x$tag", 1).Should().BeTrue();
        Writes(clear, "x").Should().BeFalse("None has no payload; the old value stays and the tag says it is not read");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANumberAtModuleLevelThatAFunctionClearsIsTagged(bool cpython)
    {
        var ir = Gen(cpython, Head + "x = 5\ndef clear():\n    global x\n    x = None\n" + UseX + "use()\nclear()\nuse()\n");
        var main = Body(ir, "main");
        int payload = main.FindIndex(i => i is Copy { Src: Constant { Value: 5 }, Dst: Variable { Name: "x" } });
        int tag = main.FindIndex(i => i is Copy { Src: Constant { Value: 0 }, Dst: Variable { Name: "x$tag" } });
        Assert.True(payload >= 0 && tag > payload, "the module-level 5 must write the number tag, not leave BSS zero to say it");
        Writes(Body(ir, "clear"), "x$tag", 1).Should().BeTrue();
        TestsTag(ir, "use").Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredOptionalAssignedByFunctionsSharesItsTag(bool cpython)
    {
        var ir = Gen(cpython, Head + "x: Optional[uint8] = None\n"
            + "def setup(a: uint8):\n    global x\n    x = a\n"
            + "def clear():\n    global x\n    x = None\n" + UseX + "setup(PORTB.value)\nuse()\nclear()\nuse()\n");
        Writes(Body(ir, "main"), "x$tag", 1).Should().BeTrue();
        Writes(Body(ir, "setup"), "x$tag", 0).Should().BeTrue();
        Writes(Body(ir, "clear"), "x$tag", 1).Should().BeTrue();
        TestsTag(ir, "use").Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInterruptThatSetsTheGlobalWhileMainWaitsForItReadsTheTagEveryIteration(bool cpython)
    {
        string src = "from pymcu.chips.atmega328p import PORTB\nfrom pymcu.types import uint8, interrupt\n"
            + "x = None\n@interrupt(0x0020)\ndef on_tick():\n    global x\n    x = PORTB.value\n"
            + "def main():\n    while x is None:\n        pass\n    if x is not None:\n        PORTB.value = x\nmain()\n";
        var ir = Gen(cpython, src);
        var main = Body(ir, "main");
        int loop = main.FindIndex(i => i is Label);
        int test = main.FindIndex(loop, i => i is Binary { Src1: Variable { Name: "x$tag" } });
        int back = main.FindLastIndex(i => i is Jump);
        Assert.True(loop >= 0 && test > loop && back > test, "the tag test sits inside the wait loop, after its label");
        // The compiler shares x and its tag with the handler, which makes the tag a register on AVR.
        var opt = PyMCU.IR.Optimizer.Optimize(ir);
        opt.IsrSharedGlobals.Should().Contain("x$tag");
        // Its init is in main and the reader is main itself, but the handler also writes it: the
        // init must survive (an AVR register home starts undefined).
        Body(opt, "main").OfType<Copy>().Any(c => c.Src is Constant { Value: 1 } && c.Dst is Variable { Name: "x$tag" })
            .Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANumberZeroIsNotNone(bool cpython)
    {
        // The tag, not the payload, says None: the payload 0 after `setup(255)` (256 in the wide slot)
        // or after `x = 0` must still take the not-None arm.
        var ir = Gen(cpython, Head + "x = None\ndef zero():\n    global x\n    x = 0\n" + UseX + "zero()\nuse()\n");
        Writes(Body(ir, "zero"), "x$tag", 0).Should().BeTrue();
        Body(ir, "use").OfType<Binary>().Any(b => b.Src1 is Variable { Name: "x" }).Should().BeFalse(
            "no test may read the payload to decide None");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALiteralOnlyGlobalHasTheNarrowestPayloadAndAComputedOneTheWidest(bool cpython)
    {
        var narrow = Gen(cpython, Head + "x = None\ndef s():\n    global x\n    x = 7\n" + UseX + "s()\nuse()\n");
        narrow.Globals.Single(g => g.Name == "x").Type.Should().Be(DataType.UINT8);
        var wide = Gen(cpython, Head + Brief);
        wide.Globals.Single(g => g.Name == "x").Type.Should().Be(DataType.INT32);
        var mid = Gen(cpython, Head + "x = None\ndef s():\n    global x\n    x = 300\n" + UseX + "s()\nuse()\n");
        mid.Globals.Single(g => g.Name == "x").Type.Should().Be(DataType.UINT16);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnOptionalGlobalDeclaredWithAWideAnnotationKeepsIt(bool cpython)
    {
        var ir = Gen(cpython, Head + "from pymcu.types import uint16\n"
            + "x: Optional[uint16] = None\ndef s():\n    global x\n    x = 7\n" + UseX + "s()\nuse()\n");
        ir.Globals.Single(g => g.Name == "x").Type.Should().Be(DataType.UINT16);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingFormThatWouldSkipTheTagIsRefused(bool cpython)
    {
        foreach (var body in new[] { "for x in range(3):\n        pass", "x, y = 1, 2", "with Cm() as x:\n        pass" })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head + "class Cm:\n    def __enter__(self):\n        return 1\n    def __exit__(self, a, b, c):\n        pass\n"
                + "x = None\ndef s():\n    global x\n    x = 1\n    " + body + "\n" + UseX + "s()\nuse()\n"));
            Assert.Contains("assign it with `x = ...`", ex.Message);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreOfAFloatStrOrSequenceIntoASharedOptionalGlobalIsRefusedWithTheReason(bool cpython)
    {
        foreach (var (value, reason) in new[]
        {
            ("1.5", "only an integer or bool module global can be None"),
            ("\"ab\"", "this store is a str, which has no tag slot beside it"),
            ("(1, 2)", "a tuple or list here"),
            ("[1, 2]", "a tuple or list here"),
        })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
                + "x = None\ndef s():\n    global x\n    x = 1\n    x = " + value + "\n" + UseX + "s()\nuse()\n"));
            Assert.Contains(reason, ex.Message);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredFloatOptionalThatAFunctionAssignsIsRefusedWithTheReason(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head
            + "x: Optional[float] = None\ndef s():\n    global x\n    x = 1.5\n    pass\n"
            + "def use():\n    if x is None:\n        PORTB.value = 1\ns()\nuse()\n"));
        Assert.Contains("only an integer or bool module global can be None", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ArithmeticOnANarrowedOptionalGlobalCompiles(bool cpython)
    {
        // The narrowing proves x is a number for the read; only a TEST of it is never folded. Treating
        // the narrowed operand as live made the guarded-arithmetic lowering recurse without end.
        var ir = Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "def use():\n    if x is not None:\n        PORTB.value = x + 1\nuse()\n");
        TestsTag(ir, "use").Should().BeTrue();
    }

    // ---- a call that may store the global ends its narrowing --------------------------------------

    private static string Narrowed(string call) => Head + "x = None\n"
        + "def setup(a: uint8):\n    global x\n    x = a\n"
        + "def clear():\n    global x\n    x = None\n"
        + "def outer():\n    clear()\n"
        + "def noop():\n    PORTB.value = 2\n"
        + "setup(PORTB.value)\nif x is not None:\n    " + call + "\n    PORTB.value = x\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallThatStoresTheGlobalEndsItsNarrowing(bool cpython)
    {
        foreach (var call in new[] { "clear()", "outer()" })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Narrowed(call)));
            Assert.Contains("'x' may be None here", ex.Message);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallThatDoesNotStoreTheGlobalKeepsTheNarrowing(bool cpython)
    {
        Gen(cpython, Narrowed("noop()"));
        // setup() only ever stores numbers into x, so the proof that x is not None survives it.
        Gen(cpython, Narrowed("setup(3)"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACalleeThatMayStoreSomethingOfUnknownKindEndsTheNarrowing(bool cpython)
    {
        // `x = y` where y is not known to be a number may be None.
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Head + "x = None\n"
            + "def put(a: Optional[uint8]):\n    global x\n    x = a\n"
            + "put(PORTB.value)\nif x is not None:\n    put(None)\n    PORTB.value = x\n"));
        Assert.Contains("'x' may be None here", ex.Message);
    }

    // Every place that records a compile-time None fact for a name must keep it away from an optional
    // module global. The sites below name something that is never one (a parameter, a property key,
    // a flattened field, or the scan's own registration, which the registration undoes); any other
    // site has to go through NoteNoneValued, which does.
    private static readonly string[] NoneFactArgumentsThatCannotBeAModuleGlobal =
    {
        "paramName", "propNoneKey", "flattenedName", "qualifiedParam", "paramKey", "n",
        "currentModulePrefix + name",
    };

    [Fact]
    public void ANewSiteThatRecordsANoneFactMustGoThroughNoteNoneValued()
    {
        string dir = System.IO.Path.Combine(RepositoryFile.Root(), "src", "compiler", "IR", "IRGenerator");
        var raw = new List<string>();
        foreach (var file in System.IO.Directory.GetFiles(dir, "*.cs"))
            foreach (var line in System.IO.File.ReadLines(file))
            {
                int at = line.IndexOf("noneValuedNames.Add(", System.StringComparison.Ordinal);
                if (at < 0 || line.TrimStart().StartsWith("//")) continue;
                string arg = line[(at + "noneValuedNames.Add(".Length)..];
                arg = arg[..arg.IndexOf(')')];
                if (!NoneFactArgumentsThatCannotBeAModuleGlobal.Contains(arg))
                    raw.Add(System.IO.Path.GetFileName(file) + ": " + line.Trim());
            }
        // OptionalGlobals.cs holds NoteNoneValued itself, the one place allowed to add the key it was given.
        raw.RemoveAll(l => l.StartsWith("OptionalGlobals.cs:"));
        raw.Should().BeEmpty("a site that adds a None fact for an arbitrary key must call NoteNoneValued, "
            + "or an optional module global would fold a test another function can change");
    }

    // ---- reads of an optional global that is not narrowed ------------------------------------------

    private static string ReadsOf(string stmt) => Head + "x = None\n"
        + "def put(a: uint8):\n    global x\n    x = a\n"
        + "def use():\n    " + stmt + "\n"
        + "put(PORTB.value)\nuse()\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void EqualityWithAnOptionalGlobalAnswersFromTheTagBeforeItReadsThePayload(bool cpython)
    {
        foreach (var (stmt, noneAnswer) in new[]
        {
            ("if x == 0:\n        PORTB.value = 1", 0),
            ("if x != 0:\n        PORTB.value = 1", 1),
            ("if x == PORTB.value:\n        PORTB.value = 1", 0),
        })
        {
            var use = Body(Gen(cpython, ReadsOf(stmt)), "use");
            int guard = use.FindIndex(i => i is JumpIfNotEqual { Src1: Variable { Name: "x$tag" } });
            int payload = use.FindIndex(i => i is Binary { Src1: Variable { Name: "x" } });
            Assert.True(guard >= 0 && payload > guard, stmt + ": the tag test comes before the payload compare");
            use.OfType<Copy>().Any(c => c.Src is Constant k && k.Value == noneAnswer).Should().BeTrue(
                stmt + ": None answers " + noneAnswer + " without a fault");
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TruthOfAnOptionalGlobalTestsTheTagFirst(bool cpython)
    {
        foreach (var stmt in new[]
        {
            "if x:\n        PORTB.value = 1", "while x:\n        PORTB.value = 1", "if not x:\n        PORTB.value = 1",
            "PORTB.value = 1 if x else 2",
        })
        {
            var use = Body(Gen(cpython, ReadsOf(stmt)), "use");
            use.Any(i => i is JumpIfEqual { Src1: Variable { Name: "x$tag" } } or JumpIfNotEqual { Src1: Variable { Name: "x$tag" } }
                or Binary { Src1: Variable { Name: "x$tag" } }).Should().BeTrue(stmt);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ArithmeticOnAnUnnarrowedOptionalGlobalRaisesTypeErrorWhenNone(bool cpython)
    {
        // CPython raises TypeError for None + 1; the lowering guards on the tag and signals the error.
        var use = Body(Gen(cpython, ReadsOf("z = x + 1\n    PORTB.value = z")), "use");
        use.Any(i => i.GetType().Name == "SignalError").Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void EqualityWithAnOptionalLocalIsDecidedFromItsTag(bool cpython)
    {
        // Oracle probe 406: `pos != last` with `last` None on the first pass, a number after.
        var ir = Gen(cpython, Head + "def scan(n: uint8):\n    last = None\n    i = 0\n    total = 0\n"
            + "    while i < n:\n        pos = (i // 2) * 2 + PORTB.value\n        if pos != last:\n"
            + "            total = total + 1\n            last = pos\n        i = i + 1\n    return total\n"
            + "PORTB.value = scan(4)\n");
        var body = Body(ir, "scan");
        body.Any(i => i is JumpIfNotEqual { Src1: Variable { Name: "scan.last$tag" } }
            or JumpIfEqual { Src1: Variable { Name: "scan.last$tag" } }
            or Binary { Src1: Variable { Name: "scan.last$tag" } }).Should().BeTrue("the tag is read before the payload");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TwoOptionalsComparedWithEachOtherFollowCPythonOnNone(bool cpython)
    {
        var ir = Gen(cpython, Head + "def get(a: uint8):\n    if a > 3:\n        return a\n    return None\n"
            + "def main():\n    x = get(PORTB.value)\n    y = get(PORTB.value + 1)\n    if x == y:\n"
            + "        PORTB.value = 1\nmain()\n");
        var main = Body(ir, "main");
        main.Any(i => i is SignalError).Should().BeFalse("None == None is True and None == 5 is False; nothing raises");
        main.OfType<Copy>().Count(c => c.Src is Constant { Value: 1 }).Should().BeGreaterThan(0, "the None/None leaf answers True");
    }
}
