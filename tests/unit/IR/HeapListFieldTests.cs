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
}
