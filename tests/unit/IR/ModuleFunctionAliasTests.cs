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
/// `cb = h2` at a module's top level binds the name to a function at compile time. A call
/// through the name from any function of the file is a direct call of that function, and an
/// assignment to the name from a function (`global cb`) is refused: it used to leave every
/// call going to the first binding. Read off the IR under both front ends.
/// </summary>
public class ModuleFunctionAliasTests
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

    private const string Fns = "n: uint8 = 0\ndef h1():\n    global n\n    n = 1\ndef h2():\n    global n\n    n = 2\n";

    private static IEnumerable<string> CalleesOf(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).OfType<Call>().Select(c => c.FunctionName);

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallFromAnotherFunctionReachesTheBoundFunction(bool cpython)
    {
        var ir = Gen(cpython, Fns + "cb = h2\ndef other():\n    cb()\ndef main():\n    other()\nmain()\n");
        Assert.Equal(new[] { "h2" }, CalleesOf(ir, "other"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallInsideAnImportedModuleReachesItsOwnFunction(bool cpython)
    {
        var ir = Gen(cpython, "import ma\nma.run()\n",
            ("ma", "n: uint8 = 0\ndef h2():\n    global n\n    n = 2\ncb = h2\ndef run():\n    cb()\n"));
        Assert.Equal(new[] { "ma_h2" }, CalleesOf(ir, "ma_run"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnImportedModulesCallIsNotReadThroughTheEntryFilesBinding(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            Fns + "cb = h1\nimport ma\nma.run()\n", ("ma", "def run():\n    cb()\n")));
        Assert.DoesNotContain("h1", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAssignmentThroughGlobalIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            Fns + "cb = h1\ndef setit():\n    global cb\n    cb = h2\ndef main():\n    setit()\n    cb()\nmain()\n"));
        Assert.Contains("compile time", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AParameterNamedLikeTheBindingKeepsItsOwnMeaning(bool cpython)
    {
        var ir = Gen(cpython, Fns + "cb = h1\ndef run(cb: Callable):\n    cb()\ndef main():\n    run(h2)\nmain()\n");
        Assert.DoesNotContain("h1", CalleesOf(ir, "run"));
    }
}
