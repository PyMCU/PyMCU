using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// An optional module global of another module: read as `m.x`, stored as `m.x = v` or through an
/// alias, initialised at startup even when it is an installed module's, and refused through
/// `from m import x`. Read under both front ends.
/// </summary>
public class OptionalModuleGlobalModuleTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string lib, string main)
    {
        var config = new DeviceConfig { Arch = "avr", Chip = "atmega328p" };
        var program = Parse("from pymcu.chips.atmega328p import PORTB\nfrom pymcu.types import uint8\n" + main, cpython);
        new ConditionalCompilator(config).Process(program);
        return new IRGenerator().Generate(program,
            new Dictionary<string, ProgramNode> { ["lib"] = Parse(lib, cpython) }, config);
    }

    private const string Lib = "x = None\n"
        + "def setup(a: uint8):\n    global x\n    x = a\n"
        + "def clear():\n    global x\n    x = None\n"
        + "def use() -> uint8:\n    if x is None:\n        return 1\n    return x\n";

    private static List<Instruction> Body(ProgramIR ir, string fn) => ir.Functions.Single(f => f.Name == fn).Body.ToList();

    private static bool Writes(List<Instruction> body, string dst, int? constant = null) =>
        body.OfType<Copy>().Any(c => c.Dst is Variable v && v.Name == dst
            && (constant == null || c.Src is Constant { Value: var k } && k == constant));

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnotherModulesOptionalGlobalIsReadThroughItsTag(bool cpython)
    {
        var ir = Gen(cpython, Lib, "import lib\nlib.setup(PORTB.value)\nif lib.x is not None:\n    PORTB.value = lib.x\n"
            + "lib.clear()\nif lib.x is None:\n    PORTB.value = lib.use()\n");
        Body(ir, "main").OfType<Binary>().Count(b => b.Src1 is Variable { Name: "lib_x$tag" }).Should().Be(2);
        Writes(Body(ir, "lib___module_init"), "lib_x$tag", 1).Should().BeTrue("the module's own init writes the None tag");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreFromAnotherModuleWritesThePayloadThenTheTag(bool cpython)
    {
        var ir = Gen(cpython, Lib, "import lib\nlib.x = PORTB.value\nPORTB.value = lib.use()\nlib.x = None\nPORTB.value = lib.use()\n");
        var main = Body(ir, "main");
        int payload = main.FindIndex(i => i is Copy { Dst: Variable { Name: "lib_x" } });
        int tag = main.FindIndex(i => i is Copy { Src: Constant { Value: 0 }, Dst: Variable { Name: "lib_x$tag" } });
        Assert.True(payload >= 0 && tag > payload, "lib.x = <number>: payload, then the number member");
        Writes(main, "lib_x$tag", 1).Should().BeTrue("lib.x = None writes the None member");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreFromAnotherModuleAloneMakesTheGlobalShared(bool cpython)
    {
        // The module itself never stores a number; only the importer does.
        var ir = Gen(cpython, "x = None\ndef use() -> uint8:\n    if x is None:\n        return 1\n    return x\n",
            "import lib\nlib.x = PORTB.value\nPORTB.value = lib.use()\n");
        Body(ir, "lib_use").OfType<Binary>().Any(b => b.Src1 is Variable { Name: "lib_x$tag" }).Should().BeTrue();
        Writes(Body(ir, "main"), "lib_x$tag", 0).Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasedModuleNarrowsAndStoresLikeTheModule(bool cpython)
    {
        var ir = Gen(cpython, Lib, "import lib as q\nq.setup(PORTB.value)\nif q.x is not None:\n    PORTB.value = q.x\n"
            + "q.x = None\nif q.x is None:\n    PORTB.value = 7\n");
        Body(ir, "main").OfType<Binary>().Count(b => b.Src1 is Variable { Name: "lib_x$tag" }).Should().Be(2);
        Writes(Body(ir, "main"), "lib_x$tag", 1).Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void FromImportOfAnOptionalGlobalIsRefusedWithTheReason(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Lib,
            "from lib import x, setup\nsetup(PORTB.value)\nif x is not None:\n    PORTB.value = x\n"));
        Assert.Contains("CPython binds a copy at import", ex.Message);
        Assert.Contains("import lib", ex.Message);
        Assert.Equal(3, ex.Line);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInstalledModulesTagIsWrittenAtStartupEvenForALiteralZero(bool cpython)
    {
        // A zero initialiser needs no write for a plain global, but an AVR register home is not zeroed
        // at power-up and the tag's zero is the number member.
        var ir = Gen(cpython, "x = 0\ndef clear():\n    global x\n    x = None\ndef use() -> uint8:\n    if x is None:\n        return 1\n    return x\n",
            "import lib\nPORTB.value = lib.use()\nlib.clear()\nPORTB.value = lib.use()\n");
        Writes(Body(ir, "lib___module_init"), "lib_x$tag", 0).Should().BeTrue();
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInstalledModulesDeclaredOptionalKeepsItsMembersAtStartup(bool cpython)
    {
        var ir = Gen(cpython, "from typing import Optional\nx: Optional[uint8] = 5\ndef clear():\n    global x\n    x = None\n"
            + "def use() -> uint8:\n    if x is None:\n        return 1\n    return x\n",
            "import lib\nPORTB.value = lib.use()\nlib.clear()\nPORTB.value = lib.use()\n");
        var init = Body(ir, "lib___module_init");
        Writes(init, "lib_x", 5).Should().BeTrue();
        Writes(init, "lib_x$tag", 0).Should().BeTrue();
    }
}
