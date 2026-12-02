using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A method that assigns into a field of an instance it holds (`self.inner.x = self.inner.x + v`),
/// and a generator method doing the same through its machine's `_recv`. The read folded against
/// the 0 __init__ stored, so every call stored `0 + v` and the field ended at the last addend
/// (30 where CPython answers 60). Two causes: a name already marked mutable kept the constant the
/// constructor had recorded, and the loop invalidation did not know a direct write through a held
/// instance is a write.
/// </summary>
public class HeldFieldWriteFoldTests
{
    private static ProgramIR Gen(string src) =>
        new IRGenerator().Generate(
            new Parser(new Lexer(src).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode>(), new DeviceConfig { Arch = "avr" });

    private static IEnumerable<Instruction> Main(ProgramIR ir) =>
        ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body);

    // Reading the field back means an Add whose operand is the field's own storage, not 0.
    private static bool AddsTo(IEnumerable<Instruction> body, string fieldSuffix) =>
        body.OfType<Binary>().Any(b => b.Op == PyMCU.IR.BinaryOp.Add
            && (b.Src1 is Variable { } v1 && v1.Name.EndsWith(fieldSuffix)
                || b.Src2 is Variable { } v2 && v2.Name.EndsWith(fieldSuffix)));

    [Fact]
    public void ASequenceOfCalls_ReadsTheFieldTheLastCallWrote()
    {
        var ir = Gen(
            "class Inner:\n" +
            "    def __init__(self) -> None:\n" +
            "        self.x = 0\n" +
            "class Outer:\n" +
            "    def __init__(self, inner) -> None:\n" +
            "        self.inner = inner\n" +
            "    def bump(self, v: int) -> None:\n" +
            "        self.inner.x = self.inner.x + v\n" +
            "inner = Inner()\n" +
            "o = Outer(inner)\n" +
            "o.bump(10)\n" +
            "o.bump(10)\n" +
            "o.bump(10)\n");
        Assert.True(AddsTo(Main(ir), "inner_x"));
    }

    [Fact]
    public void AGeneratorMethodAccumulatingIntoAField_ReadsTheFieldBack()
    {
        var ir = Gen(
            "class Src:\n" +
            "    def __init__(self) -> None:\n" +
            "        self.n = 0\n" +
            "    def take(self) -> int:\n" +
            "        self.n = self.n + 10\n" +
            "        return self.n\n" +
            "    def left(self) -> int:\n" +
            "        return 3 - self.n // 10\n" +
            "class Reader:\n" +
            "    def __init__(self, src) -> None:\n" +
            "        self.src = src\n" +
            "        self.seen = 0\n" +
            "    def read(self):\n" +
            "        while self.src.left() > 0:\n" +
            "            v = self.src.take()\n" +
            "            self.seen = self.seen + v\n" +
            "            yield v\n" +
            "r = Reader(Src())\n" +
            "total = 0\n" +
            "for x in r.read():\n" +
            "    total = total + x\n");
        Assert.True(AddsTo(Main(ir), "_seen"));
    }
}
