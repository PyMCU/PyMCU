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
/// The truth of a str value: the empty string is falsy wherever the value comes from. A str
/// parameter of a compiled function is the flash address of its text (never zero), so it is
/// tested by its first byte; a name that is not a str is tested as the number it is, whatever
/// a module global of the same spelling holds. Read off the IR, under both front ends.
/// </summary>
public class StrTruthinessTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramIR Gen(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private static List<Instruction> Body(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).ToList();

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrParameterIsTestedByItsFirstByte(bool cpython)
    {
        var ir = Gen("def f(s: str) -> uint8:\n    if s:\n        return 1\n    return 0\nr: uint8 = f(\"\")\n", cpython);
        Assert.Contains(Body(ir, "f"), i => i is FlashLoadPtr);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void NotOfAStrParameterIsTestedByItsFirstByte(bool cpython)
    {
        var ir = Gen("def f(s: str) -> uint8:\n    if not s:\n        return 1\n    return 0\nr: uint8 = f(\"\")\n", cpython);
        Assert.Contains(Body(ir, "f"), i => i is FlashLoadPtr);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAndOfAStrParameterIsTestedByItsFirstByte(bool cpython)
    {
        var ir = Gen("def f(s: str, n: uint8) -> uint8:\n    if s and n:\n        return 1\n    return 0\nr: uint8 = f(\"\", 1)\n", cpython);
        Assert.Contains(Body(ir, "f"), i => i is FlashLoadPtr);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrFieldHoldingTheEmptyTextIsFalsy(bool cpython)
    {
        var ir = Gen("class H:\n    def __init__(self, s: str):\n        self.s = s\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 0\n"
                     + "h = H(\"\")\nr: uint8 = h.has()\n", cpython);
        var main = Body(ir, "main");
        Assert.DoesNotContain(main, i => i is Copy { Src: Constant { Value: 1 }, Dst: Temporary });
        Assert.Contains(main, i => i is Copy { Src: Constant { Value: 0 }, Dst: Temporary });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrFieldHoldingATextIsTruthy(bool cpython)
    {
        var ir = Gen("class H:\n    def __init__(self, s: str):\n        self.s = s\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 0\n"
                     + "h = H(\"q\")\nr: uint8 = h.has()\n", cpython);
        Assert.Contains(Body(ir, "main"), i => i is Copy { Src: Constant { Value: 1 }, Dst: Temporary });
    }

    private const string StrPick = "def pick(n: uint8) -> str:\n    if n == 1:\n        return \"\"\n    return \"abc\"\n";
    private const string IntPick = "def pick(n: uint8) -> uint8:\n    if n == 1:\n        return 0\n    return 5\n";

    // The empty string has the interned id 256: the call result is compared with it.
    private static bool ComparesWithEmptyId(List<Instruction> body) =>
        body.Any(i => i is JumpIfNotEqual { Src2: Constant { Value: 256 } } or JumpIfEqual { Src2: Constant { Value: 256 } });

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrCallResultBoundToANameIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(StrPick + "r = pick(1)\nx: uint8 = 0\nif r:\n    x = 1\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void NotAndWhileOfAStrCallResultAreFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(StrPick + "r = pick(1)\nx: uint8 = 0\nif not r:\n    x = 1\nwhile r:\n    x = 2\n    r = pick(1)\n", cpython);
        Assert.True(Body(ir, "main").Count(i => i is JumpIfNotEqual { Src2: Constant { Value: 256 } }) >= 2);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrCallResultTestedDirectlyIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(StrPick + "x: uint8 = 0\nif pick(1):\n    x = 1\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntCallResultKeepsIntegerTruthiness(bool cpython)
    {
        var ir = Gen(IntPick + "r = pick(1)\nx: uint8 = 0\nif r:\n    x = 1\n", cpython);
        Assert.False(ComparesWithEmptyId(Body(ir, "main")));
        Assert.Contains(Body(ir, "main"), i => i is JumpIfZero { Condition: Variable { Name: "r" } });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrFieldFilledFromACallResultIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(StrPick + "class H:\n    def __init__(self, s: str):\n        self.s = s\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 0\n"
                     + "h = H(pick(1))\nr: uint8 = h.has()\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntFieldFilledFromACallResultKeepsIntegerTruthiness(bool cpython)
    {
        var ir = Gen(IntPick + "class H:\n    def __init__(self, s: uint8):\n        self.s = s\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 0\n"
                     + "h = H(pick(1))\nr: uint8 = h.has()\n", cpython);
        Assert.False(ComparesWithEmptyId(Body(ir, "main")));
    }

    // A str parameter is tested by its first byte, which cannot tell "\0abc" from "": refuse it.
    [Theory, MemberData(nameof(FrontEnds))]
    public void ATextWithANulCannotBePassedToAStrParameter(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(
            "def f(s: str) -> uint8:\n    if s:\n        return 1\n    return 0\nr: uint8 = f(\"\\0abc\")\n", cpython));
        Assert.Contains("NUL", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntegerArgumentToAnIntParameterIsNotRefused(bool cpython)
    {
        var ir = Gen("def f(s: uint8) -> uint8:\n    if s:\n        return 1\n    return 0\nr: uint8 = f(0)\n", cpython);
        Assert.Contains(Body(ir, "f"), i => i is JumpIfZero { Condition: Variable { Name: "f.s" } });
    }
}
