using FluentAssertions;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A module-level bytes constant handed to `write(self, buf)` and read there with a run-time
/// index goes to a flash table. The gate asked whether the NAME `buf` was ever stored through,
/// so a `buf = bytearray(4)` the program fills elsewhere -- another object -- refused the
/// constant with "'_MATCH_ROM' is not addressable at run time" (adafruit_onewire's
/// `_MATCH_ROM`, in a program that keeps its own `buf`). The sequence's own name decides.
/// </summary>
public class NamedSequenceFlashTableTests
{
    private static ProgramIR Gen(string src) =>
        Optimizer.Optimize(new IRGenerator().Generate(
            new Parser(new Lexer(src).Tokenize()).ParseProgram(),
            new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" }));

    private const string Bus =
        "_MATCH_ROM = b\"\\x55\"\n" +
        "class Bus:\n" +
        "    def __init__(self):\n" +
        "        self.total = 0\n" +
        "    def write(self, buf, start=0, end=None):\n" +
        "        if end is None:\n" +
        "            end = len(buf)\n" +
        "        for i in range(start, end):\n" +
        "            self.total += buf[i]\n" +
        "    def readinto(self, buf):\n" +
        "        for i in range(len(buf)):\n" +
        "            buf[i] = i\n" +
        "bus = Bus()\n";

    [Fact]
    public void AGlobalBufferWrittenElsewhere_DoesNotVetoTheConstantsTable()
    {
        var act = () => Gen(Bus +
            "buf = bytearray(4)\n" +
            "bus.readinto(buf)\n" +
            "bus.write(_MATCH_ROM)\n");

        act.Should().NotThrow();
    }
}
