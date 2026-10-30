using System.Linq;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// `self._unparsed_pulses = []` in __init__, grown with append() and emptied with clear()
/// (adafruit_irremote's NonblockingGenericDecode). The literal was refused with "needs a
/// declared size", which a field cannot satisfy for a list that grows. It is a heap list, as
/// the same literal bound to a local is, and the field holds the reference.
/// </summary>
public class HeapListFieldTests
{
    private static ProgramIR Gen(string src) =>
        new IRGenerator().Generate(
            new Parser(new Lexer(src).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode>(), new DeviceConfig { Arch = "avr" });

    private const string Collector =
        "from pymcu.types import uint8\n" +
        "class Collector:\n" +
        "    def __init__(self):\n" +
        "        self._xs = []\n" +
        "    def feed(self, p: uint8) -> uint8:\n" +
        "        self._xs.append(p)\n" +
        "        return len(self._xs)\n" +
        "    def reset(self) -> None:\n" +
        "        self._xs.clear()\n" +
        "c = Collector()\n" +
        "n: uint8 = c.feed(3)\n" +
        "c.reset()\n";

    [Fact]
    public void AnEmptyListField_IsAHeapListThatGrows()
    {
        var ir = Gen(Collector);
        Assert.Contains(ir.Functions.SelectMany(f => f.Body), i => i is GcAlloc);
    }

    [Fact]
    public void ClearOnAHeapList_ZeroesTheLengthAndKeepsTheBuffer()
    {
        var ir = Gen(Collector);
        var stores = ir.Functions.SelectMany(f => f.Body)
            .OfType<StoreIndirect>().Where(s => s.Src is Constant { Value: 0 });
        Assert.NotEmpty(stores);
    }

    // The generator machine keeps the method's `self` as its `_recv`, so the list is reached as
    // `self._recv._xs`: a field of a field. len() of it did not find the list.
    [Fact]
    public void LenOfTheListInsideAGeneratorMethod_Compiles()
    {
        var ir = Gen(
            "class Collector:\n" +
            "    def __init__(self):\n" +
            "        self._xs = []\n" +
            "    def run(self, n: int):\n" +
            "        for i in range(n):\n" +
            "            self._xs.append(i + 5)\n" +
            "            yield len(self._xs)\n" +
            "c = Collector()\n" +
            "total = 0\n" +
            "for k in c.run(3):\n" +
            "    total = total + k\n");
        Assert.NotNull(ir);
    }
}
