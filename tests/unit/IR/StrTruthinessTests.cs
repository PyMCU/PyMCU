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

    private static string Pad(string src) => StrPick + src;

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopCarriedStrCallResultIsFalsyWhenEmpty(bool cpython)
    {
        // the name is bound to a literal too, so the loop test would fold it: refused, not wrong
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(
            Pad("def main():\n    n: uint8 = 0\n    r = \"ab\"\n    while r:\n        r = pick(n)\n        n += 1\n"), cpython));
        Assert.Contains("'r'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AWhileNotOverACallResultNameIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(Pad("def main():\n    n: uint8 = 0\n    r = pick(n)\n    while not r:\n        r = pick(n)\n        n += 1\n"), cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalBoundFromACallInAnotherFunctionIsFalsyWhenEmpty(bool cpython)
    {
        // the reader is lowered before and after the writer
        foreach (string order in new[]
                 {
                     "def t() -> uint8:\n    if r:\n        return 1\n    return 0\ndef setr():\n    global r\n    r = pick(1)\n",
                     "def setr():\n    global r\n    r = pick(1)\ndef t() -> uint8:\n    if r:\n        return 1\n    return 0\n",
                 })
        {
            var ir = Gen(StrPick + "r = \"\"\n" + order + "setr()\nx: uint8 = t()\n", cpython);
            Assert.True(ComparesWithEmptyId(Body(ir, "t")));
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntGlobalNamedLikeTheCallBoundOneKeepsIntegerTruth(bool cpython)
    {
        var ir = Gen(IntPick + "r: uint8 = 0\ndef setr():\n    global r\n    r = pick(1)\n"
                     + "def t() -> uint8:\n    if r:\n        return 1\n    return 0\nsetr()\nx: uint8 = t()\n", cpython);
        Assert.False(ComparesWithEmptyId(Body(ir, "t")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ADeclaredStrBoundToACallResultIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(Pad("def main():\n    r: str = pick(1)\n    if r:\n        x: uint8 = 1\n"), cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    private const string Holder =
        "class H:\n    def __init__(self):\n        self.k: uint8 = 1\n"
        + "    def m(self, n: uint8) -> str:\n        if n == 1:\n            return \"\"\n        return \"abc\"\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrMethodResultTestedDirectlyIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(Holder + "o = H()\nx: uint8 = 0\nif o.m(1):\n    x = 1\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrMethodResultBoundToANameIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(Holder + "o = H()\nr = o.m(1)\nx: uint8 = 0\nif r:\n    x = 1\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFieldFilledFromAMethodResultIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(Holder + "class W:\n    def __init__(self, h: H):\n        self.s = h.m(1)\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 0\n"
                     + "w = W(H())\nx: uint8 = w.has()\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFieldWrittenOutsideTheConstructorIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(StrPick + "class W:\n    def __init__(self):\n        self.s = \"x\"\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 0\n"
                     + "    def load(self):\n        self.s = pick(1)\n"
                     + "w = W()\nw.load()\nx: uint8 = w.has()\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameWrittenAsANumberAfterTheCallKeepsIntegerTruth(bool cpython)
    {
        var ir = Gen(IntPick + "def main():\n    r = pick(1)\n    r = r + 1\n    x: uint8 = 0\n    if r:\n        x = 1\n", cpython);
        Assert.False(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionPassingAStrResultOnIsFalsyWhenEmpty(bool cpython)
    {
        var ir = Gen(StrPick + "def h() -> str:\n    return pick(1)\nx: uint8 = 0\nif h():\n    x = 1\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    private const string TwoClasses =
        "def num(n: uint16) -> uint16:\n    return n\n"
        + "class A:\n    def __init__(self, n: uint8):\n        self.state = pick(n)\n"
        + "class B:\n    def __init__(self, x: uint16):\n        self.state: uint16 = num(x)\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFieldOfOneClassIsAStrAndTheSameNameInAnotherClassIsAnInteger(bool cpython)
    {
        var str = Gen(StrPick + TwoClasses + "a = A(1)\nb = B(256)\nx: uint8 = 0\nif a.state:\n    x = 1\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(str, "main")));
        var num = Gen(StrPick + TwoClasses + "a = A(1)\nb = B(256)\nx: uint8 = 0\nif b.state:\n    x = 1\n", cpython);
        Assert.False(ComparesWithEmptyId(Body(num, "main")));
        Assert.Contains(Body(num, "main"), i => i is JumpIfZero { Condition: Variable });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFieldSetInABaseClassIsAStrThroughASubclassInstance(bool cpython)
    {
        var ir = Gen(StrPick + "class Base:\n    def __init__(self, n: uint8):\n        self.s = pick(n)\n"
                     + "class Sub(Base):\n    def other(self) -> uint8:\n        return 1\n"
                     + "o = Sub(1)\nx: uint8 = 0\nif o.s:\n    x = 1\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "main")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntegerLocalOfAnotherFunctionIsNotAffectedByAStrResultName(bool cpython)
    {
        var ir = Gen(StrPick + "def num(n: uint16) -> uint16:\n    return n\n"
                     + "def a() -> uint8:\n    r = pick(1)\n    if r:\n        return 1\n    return 0\n"
                     + "def b(x: uint16) -> uint8:\n    r: uint16 = num(x)\n    if r:\n        return 1\n    return 0\n"
                     + "p: uint8 = a()\nq: uint8 = b(256)\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "a")));
        Assert.False(ComparesWithEmptyId(Body(ir, "b")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionAndAMethodOfTheSameNameStillCompile(bool cpython)
    {
        var ir = Gen("def get(n: uint8) -> str:\n    if n == 1:\n        return \"\"\n    return \"abc\"\n"
                     + "class K:\n    def get(self) -> uint16:\n        return 300\n"
                     + "k = K()\nr = get(1)\nx: uint8 = 0\nif r:\n    x = 1\nz = k.get()\n", cpython);
        Assert.NotEmpty(Body(ir, "main"));
    }

    // The field reaches a method compiled on its own as a parameter, a plain slot that is no id
    // holder by flow; the class says it is a str, so the test compares with the id of "" (which
    // is not 256 here: the text of the first literal lowered is). Testing the slot as a number
    // read the id of "abc" as falsy and the id of "" as truthy.
    private const string PickAbcFirst = "def pick(n: uint8) -> str:\n    if n == 2:\n        return \"abc\"\n    return \"\"\n";

    private static bool ComparesParameter(List<Instruction> body, string slot) =>
        body.Any(i => i is JumpIfNotEqual { Src1: Variable v } && v.Name == slot
                      || i is JumpIfEqual { Src1: Variable w } && w.Name == slot);

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANonInlineMethodTestsItsStrFieldWithTheIdOfTheEmptyString(bool cpython)
    {
        var ir = Gen(PickAbcFirst + "class A:\n    def __init__(self, n: uint8):\n        self.s = pick(n)\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 2\n"
                     + "a = A(1)\nb = A(2)\nx: uint8 = a.has()\ny: uint8 = b.has()\n", cpython);
        Assert.True(ComparesParameter(Body(ir, "A_has"), "A_has.self_s"));
        Assert.DoesNotContain(Body(ir, "A_has"), i => i is JumpIfZero { Condition: Variable { Name: "A_has.self_s" } });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void NotOfAStrFieldInANonInlineMethodComparesWithTheEmptyId(bool cpython)
    {
        var ir = Gen(PickAbcFirst + "class A:\n    def __init__(self, n: uint8):\n        self.s = pick(n)\n"
                     + "    def no(self) -> uint8:\n        if not self.s:\n            return 1\n        return 2\n"
                     + "a = A(1)\nx: uint8 = a.no()\n", cpython);
        Assert.True(ComparesParameter(Body(ir, "A_no"), "A_no.self_s"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrFieldOfABaseClassIsTestedInASubclassMethod(bool cpython)
    {
        var ir = Gen(PickAbcFirst + "class Base:\n    def __init__(self, n: uint8):\n        self.s = pick(n)\n"
                     + "class Sub(Base):\n    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 2\n"
                     + "a = Sub(1)\nx: uint8 = a.has()\n", cpython);
        Assert.True(ComparesParameter(Body(ir, "Sub_has"), "Sub_has.self_s"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIntegerFieldOfTheSameNameInAMethodKeepsIntegerTruthiness(bool cpython)
    {
        var ir = Gen("def num(n: uint16) -> uint16:\n    return n\n"
                     + "class B:\n    def __init__(self, v: uint16):\n        self.s: uint16 = num(v)\n"
                     + "    def has(self) -> uint8:\n        if self.s:\n            return 1\n        return 2\n"
                     + "b = B(256)\nx: uint8 = b.has()\n", cpython);
        Assert.False(ComparesParameter(Body(ir, "B_has"), "B_has.self_s"));
        Assert.Contains(Body(ir, "B_has"), i => i is JumpIfZero { Condition: Variable { Name: "B_has.self_s" } });
    }

    private static ProgramIR GenModules(string main, string mod, bool cpython)
    {
        ProgramNode Parse(string src, string file) =>
            cpython ? PythonAstReader.ParseSource(src, file) : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(Parse(main, "main.py"),
            new Dictionary<string, ProgramNode> { ["mm"] = Parse(mod, "mm.py") },
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFieldStoredThroughAnotherReceiverIsFalsyWhenEmpty(bool cpython)
    {
        // the reader is lowered before the writer, and the writer's receiver is a module global
        foreach (string order in new[]
                 {
                     "def rd() -> uint8:\n    if o.name:\n        return 1\n    return 0\ndef wr():\n    o.name = pick(1)\n",
                     "def wr():\n    o.name = pick(1)\ndef rd() -> uint8:\n    if o.name:\n        return 1\n    return 0\n",
                 })
        {
            var ir = Gen(StrPick + "class O:\n    def __init__(self):\n        self.name = \"x\"\no = O()\n" + order
                         + "def main():\n    wr()\n    x: uint8 = rd()\nmain()\n", cpython);
            Assert.True(ComparesWithEmptyId(Body(ir, "rd")));
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFieldWrittenAsANumberThroughAnotherReceiverKeepsIntegerTruth(bool cpython)
    {
        var ir = Gen(StrPick + "class O:\n    def __init__(self):\n        self.name = pick(1)\no = O()\n"
                     + "def wr():\n    o.name += 1\n"
                     + "def rd() -> uint8:\n    if o.name:\n        return 1\n    return 0\n"
                     + "def main():\n    wr()\n    x: uint8 = rd()\nmain()\n", cpython);
        Assert.False(ComparesWithEmptyId(Body(ir, "rd")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStrResultOfAnImportedFunctionBoundToAGlobalIsFalsyWhenEmpty(bool cpython)
    {
        // the reader is lowered before the writer, and the callee belongs to another module
        var ir = GenModules("from mm import pick\nr = \"q\"\n"
                            + "def t() -> uint8:\n    if r:\n        return 1\n    return 0\n"
                            + "def s():\n    global r\n    r = pick(1)\n"
                            + "def main():\n    s()\n    x: uint8 = t()\nmain()\n",
                            "def pick(n: uint8) -> str:\n    if n == 1:\n        return \"\"\n    return \"abc\"\n", cpython);
        Assert.True(ComparesParameter(Body(ir, "t"), "r"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlineLocalBoundToAStrResultAndALiteralIsRefusedNotTestedAsANumber(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(StrPick
            + "@inline\ndef f(n: uint8) -> uint8:\n    r = \"ab\"\n    x: uint8 = 0\n    while r:\n"
            + "        r = pick(n)\n        n += 1\n        x += 1\n    return x\n"
            + "def main():\n    y: uint8 = f(1)\nmain()\n", cpython));
        Assert.Contains("'r'", ex.Message);
    }

    private const string TwoNameClasses =
        "class A:\n    def __init__(self):\n        self.name = \"x\"\n"
        + "class B:\n    def __init__(self, n: uint8):\n        self.name = n\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughAKnownReceiverMarksOnlyThatClass(bool cpython)
    {
        var ir = Gen(StrPick + TwoNameClasses + "a = A()\nb = B(0)\ndef wr():\n    a.name = pick(1)\n"
                     + "def rd() -> uint8:\n    if b.name:\n        return 1\n    return 0\n"
                     + "def rda() -> uint8:\n    if a.name:\n        return 1\n    return 0\n"
                     + "def main():\n    wr()\n    x: uint8 = rd()\n    y: uint8 = rda()\nmain()\n", cpython);
        Assert.False(ComparesWithEmptyId(Body(ir, "rd")));
        Assert.Contains(Body(ir, "rd"), i => i is JumpIfZero { Condition: Variable { Name: "b_name" } });
        Assert.True(ComparesWithEmptyId(Body(ir, "rda")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReceiverBoundFromAConstructorInTheSameFunctionIsKnown(bool cpython)
    {
        var ir = Gen(StrPick + TwoNameClasses + "def main():\n    a = A()\n    b = B(0)\n    a.name = pick(1)\n"
                     + "    x: uint8 = 0\n    y: uint8 = 0\n    if b.name:\n        x = 1\n    if a.name:\n        y = 1\n"
                     + "main()\n", cpython);
        Assert.Single(Body(ir, "main"), i => i is JumpIfNotEqual { Src2: Constant { Value: 256 } });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughAReceiverOfUnknownClassIsRefusedWhenSeveralClassesHaveTheField(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(StrPick + TwoNameClasses + "a = A()\nb = B(0)\n"
            + "def wr(o):\n    o.name = pick(1)\n"
            + "def rd() -> uint8:\n    if a.name:\n        return 1\n    return 0\n"
            + "def main():\n    wr(a)\n    x: uint8 = rd()\nmain()\n", cpython));
        Assert.Contains("'name'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughAReceiverOfUnknownClassTakesTheOnlyClassWithTheField(bool cpython)
    {
        var ir = Gen(StrPick + "class A:\n    def __init__(self):\n        self.name = \"x\"\na = A()\n"
                     + "def wr(o):\n    o.name = pick(1)\n"
                     + "def rd() -> uint8:\n    if a.name:\n        return 1\n    return 0\n"
                     + "def main():\n    wr(a)\n    x: uint8 = rd()\nmain()\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "rd")));
    }

    // A field no method of the class declares cannot be stored from outside at all: it is refused.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AFieldOnlyEverStoredFromOutsideIsRefusedAtTheStore(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(StrPick
            + "class O:\n    def __init__(self):\n        self.k: uint8 = 1\no = O()\n"
            + "def wr():\n    o.name = pick(1)\nwr()\n", cpython));
        Assert.Contains("'name'", ex.Message);
    }

    private const string BaseSubAndOther =
        "class Base:\n    def __init__(self):\n        self.name = \"x\"\n"
        + "class Sub(Base):\n    def other(self) -> uint8:\n        return 1\n"
        + "class C:\n    def __init__(self, n: uint8):\n        self.name = n\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAmbiguousStrFieldIsRefusedOnASubclassInstanceToo(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(StrPick + BaseSubAndOther + "s = Sub()\n"
            + "def wr(o):\n    o.name = pick(1)\n"
            + "def rd() -> uint8:\n    if s.name:\n        return 1\n    return 0\n"
            + "def main():\n    wr(s)\n    x: uint8 = rd()\nmain()\n", cpython));
        Assert.Contains("'name'", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughASubclassReceiverMarksTheBaseClassField(bool cpython)
    {
        var ir = Gen(StrPick + BaseSubAndOther + "s = Sub()\nc = C(0)\ndef wr():\n    s.name = pick(1)\n"
                     + "def rd() -> uint8:\n    if s.name:\n        return 1\n    return 0\n"
                     + "def rdc() -> uint8:\n    if c.name:\n        return 1\n    return 0\n"
                     + "def main():\n    wr()\n    x: uint8 = rd()\n    y: uint8 = rdc()\nmain()\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "rd")));
        Assert.False(ComparesWithEmptyId(Body(ir, "rdc")));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughAnUnknownReceiverFindsTheOnlyBaseClassField(bool cpython)
    {
        var ir = Gen(StrPick + "class Base:\n    def __init__(self):\n        self.name = \"x\"\n"
                     + "class Sub(Base):\n    def other(self) -> uint8:\n        return 1\n"
                     + "s = Sub()\ndef wr(o):\n    o.name = pick(1)\n"
                     + "def rd() -> uint8:\n    if s.name:\n        return 1\n    return 0\n"
                     + "def main():\n    wr(s)\n    x: uint8 = rd()\nmain()\n", cpython);
        Assert.True(ComparesWithEmptyId(Body(ir, "rd")));
    }
}
