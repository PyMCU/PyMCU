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
/// `a, b = t` where `t` holds a tuple of known length (`t = f()`, a tuple literal of run-time
/// values, a fixed array) unpacks what `a, b = t[0], t[1]` unpacks. The reference is that
/// explicit form: the same instructions, read under both front ends. A list whose length is
/// only known at run time keeps its refusal.
/// </summary>
public class TupleUnpackThroughANameTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, "main.py")
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static string Body(string src, bool cpython)
    {
        var ir = new IRGenerator().Generate(Parse(src, cpython), new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
        return string.Join("\n", ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body)
            .Where(i => i is not DebugLine).Select(i => i.ToString()));
    }

    private const string Head =
        "P: ptr[uint8] = ptr(0x25)\nQ: ptr[uint8] = ptr(0x28)\nR: ptr[uint8] = ptr(0x29)\n";

    private static string Tail(string unpack) =>
        "    " + unpack + "\n    P.value = a\n    Q.value = b\nmain()\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATupleReturnedByACallUnpacksThroughItsName(bool cpython)
    {
        string f = Head + "def f(p: uint8):\n    return p, p + 1\ndef main():\n    t = f(R.value)\n";
        Assert.Equal(Body(f + Tail("a, b = t[0], t[1]"), cpython), Body(f + Tail("a, b = t"), cpython));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATupleOfRuntimeValuesUnpacksThroughItsName(bool cpython)
    {
        string f = Head + "def main():\n    g = R.value\n    t = (g, g + 1)\n";
        Assert.Equal(Body(f + Tail("a, b = t[0], t[1]"), cpython), Body(f + Tail("a, b = t"), cpython));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFixedArrayUnpacksThroughItsName(bool cpython)
    {
        string f = Head + "def main():\n    t: uint8[2] = [R.value, 7]\n";
        Assert.Equal(Body(f + Tail("a, b = t[0], t[1]"), cpython), Body(f + Tail("a, b = t"), cpython));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMismatchedCountIsRefusedByName(bool cpython)
    {
        string f = Head + "def main():\n    t: uint8[2] = [R.value, 7]\n    a, b, c = t\nmain()\n";
        var ex = Assert.ThrowsAny<CompilerError>(() => Body(f, cpython));
        Assert.Contains("size mismatch", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AListWhoseLengthIsOnlyKnownAtRunTimeStaysRefused(bool cpython)
    {
        string f = Head + "def main():\n    xs = [R.value]\n    xs.append(3)\n    a, b = xs\nmain()\n";
        var ex = Assert.ThrowsAny<CompilerError>(() => Body(f, cpython));
        Assert.Contains("Tuple unpacking RHS", ex.Message);
    }
}
