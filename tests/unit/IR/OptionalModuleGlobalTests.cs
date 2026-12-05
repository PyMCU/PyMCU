using System.Collections.Generic;
using FluentAssertions;
using System.Linq;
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

    [Theory, MemberData(nameof(FrontEnds))]
    public void ArithmeticOnANarrowedOptionalGlobalCompiles(bool cpython)
    {
        // The narrowing proves x is a number for the read; only a TEST of it is never folded. Treating
        // the narrowed operand as live made the guarded-arithmetic lowering recurse without end.
        var ir = Gen(cpython, Head + "x = None\nif PORTB.value == 3:\n    x = PORTB.value\n"
            + "def use():\n    if x is not None:\n        PORTB.value = x + 1\nuse()\n");
        TestsTag(ir, "use").Should().BeTrue();
    }
}
