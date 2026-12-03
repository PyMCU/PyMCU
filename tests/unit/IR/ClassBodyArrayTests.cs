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
/// `_a = bytearray(4)` in a class body is one array shared by the class; `self._a[i]` reads and
/// writes it.
/// </summary>
public class ClassBodyArrayTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, string file, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, file)
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static List<Instruction> Gen(bool cpython, string main, params (string Name, string Src)[] mods) =>
        GenIn(cpython, false, main, mods);

    /// An installed module runs only the part of its level that holds state; a project module runs it all.
    private static List<Instruction> GenIn(bool cpython, bool project, string main, params (string Name, string Src)[] mods)
    {
        var mm = new Dictionary<string, ProgramNode>();
        foreach (var (n, s) in mods) mm[n] = Parse(s, n + ".py", cpython);
        var ir = new IRGenerator().Generate(Parse(main, "main.py", cpython), mm,
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" }, null, null, project ? new HashSet<string>(mods.Select(m => m.Name)) : null);
        return ir.Functions.SelectMany(f => f.Body).ToList();
    }

    private const string Cls =
        "class K:\n    _a = bytearray(4)\n" +
        "    def get(self, i: int) -> int:\n        return self._a[i]\n" +
        "    def put(self, i: int, v: int):\n        self._a[i] = v\n";

    private static void Check(List<Instruction> body)
    {
        Assert.Contains(body, i => i is ArrayLoad { Count: 4 });
        Assert.Contains(body, i => i is ArrayStore { Count: 4 });
        Assert.DoesNotContain(body, i => i is BitCheck);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ClassInTheEntryFile(bool cpython) =>
        Check(Gen(cpython, Cls + "def main():\n    k = K()\n    k.put(1, 5)\n    x = k.get(1)\n    k.put(x, 2)\n"));

    private const string UseModule =
        "import ma\ndef main():\n    k = ma.K()\n    k.put(1, 5)\n    x = k.get(1)\n    k.put(x, 2)\n";
    private const string UseRuntime =
        "import ma\ndef f(n: int) -> int:\n    k = ma.K()\n    k.put(n, 5)\n    return k.get(n)\n" +
        "def main():\n    x = f(1)\n    y = f(x)\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ClassInAnInstalledModule(bool cpython) => Check(Gen(cpython, UseModule, ("ma", Cls)));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ClassInAProjectModule(bool cpython) => Check(GenIn(cpython, true, UseModule, ("ma", Cls)));

    [Theory, MemberData(nameof(FrontEnds))]
    public void ClassInAnInstalledModuleRuntimeIndex(bool cpython) => Check(Gen(cpython, UseRuntime, ("ma", Cls)));
}
