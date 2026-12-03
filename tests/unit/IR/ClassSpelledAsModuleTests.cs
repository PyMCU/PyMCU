using System.Collections.Generic;
using System.Linq;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>Class b of module a and a module a_b spell one frame prefix.</summary>
public class ClassSpelledAsModuleTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, string file, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, file)
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string main, params (string Name, string Src)[] mods)
    {
        var mm = new Dictionary<string, ProgramNode>();
        foreach (var (n, s) in mods) mm[n] = Parse(s, n + ".py", cpython);
        return new IRGenerator().Generate(Parse(main, "main.py", cpython), mm,
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private const string Buf4 = "_buf = bytearray(4)\ndef put(i: int, v: int):\n    _buf[i] = v\ndef get(i: int) -> int:\n    return _buf[i]\n";

    private static List<(string Name, int Count)> Touched(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body)
            .SelectMany(i => i switch
            {
                ArrayLoad l => new[] { (l.ArrayName, l.Count) },
                ArrayStore s => new[] { (s.ArrayName, s.Count) },
                _ => System.Array.Empty<(string, int)>(),
            }).Distinct().ToList();

    // (c) module `a` has class `b`; module `a_b` is another module. A method of a.b prefixes
    // `a_b_`, which is also module a_b's prefix, so every key built from it would be shared.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassSpelledLikeAnotherModule_IsRefused_ForAGlobalInAMethod(bool cpython)
    {
        var a = "x = 1\nclass b:\n    def m(self) -> int:\n        global x\n        x = x + 1\n        return x\n";
        var ex = Assert.ThrowsAny<System.Exception>(() =>
            Gen(cpython, "import a\nimport a_b\nr = a.b().m()\ns = a_b.f()\n", ("a", a), ("a_b", "x = 5\ndef f() -> int:\n    return x\n")));
        Assert.Contains("the module 'a_b'", ex.Message);
        Assert.Contains("PyMCU limitation", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassSpelledLikeAnotherModule_IsRefused_ForAnArray(bool cpython)
    {
        var a = "_buf = bytearray(4)\nclass b:\n    def m(self, i: int) -> int:\n        return _buf[i]\n";
        var ab = "_buf = bytearray(8)\ndef f(i: int) -> int:\n    return _buf[i]\n";
        var ex = Assert.ThrowsAny<System.Exception>(() =>
            Gen(cpython, "import a\nimport a_b\nr = a.b().m(1)\ns = a_b.f(1)\n", ("a", a), ("a_b", ab)));
        Assert.Contains("the module 'a_b'", ex.Message);
        Assert.Contains("PyMCU limitation", ex.Message);
    }

    // Control: a class and a module whose spellings differ keep their own arrays.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AClassAndAModuleWithDifferentSpellings_KeepTheirOwnArrays(bool cpython)
    {
        var a = "_buf = bytearray(4)\nclass b:\n    def m(self, i: int) -> int:\n        return _buf[i]\n";
        var ac = "_buf = bytearray(8)\ndef f(i: int) -> int:\n    return _buf[i]\n";
        var ir = Gen(cpython, "import a\nimport a_c\nr = a.b().m(1)\ns = a_c.f(1)\n", ("a", a), ("a_c", ac));
        var loads = ir.Functions.SelectMany(f => f.Body).OfType<ArrayLoad>()
            .Select(l => (l.ArrayName, l.Count)).Distinct().ToList();
        Assert.Contains(("a__buf", 4), loads);
        Assert.Contains(("a_c__buf", 8), loads);
    }
}
