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

    // Every shape below either reaches the function CPython calls or is refused; none may call
    // a different one.
    [Theory, MemberData(nameof(FrontEnds))]
    public void ABindingLoweredAfterTheCallerStillReachesItsFunction(bool cpython)
    {
        var ir = Gen(cpython, Fns + "def f():\n    cb()\ncb = h1\nf()\n");
        Assert.Equal(new[] { "h1" }, CalleesOf(ir, "f"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStraightLineRebindingIsRefusedNotResolvedToTheFirstFunction(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            Fns + "cb = h1\ndef f():\n    cb()\nf()\ncb = h2\nf()\n"));
        Assert.Contains("rebound", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ARunTimeConditionalBindingIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            Fns + "g: uint8 = 0\nif g > 3:\n    cb = h1\nelse:\n    cb = h2\ndef f():\n    cb()\nf()\n"));
        Assert.DoesNotContain("'h1' then", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AParameterOrLocalNamedLikeTheBindingIsNeverTheFunction(bool cpython)
    {
        var ir = Gen(cpython, Fns + "cb = h1\ndef g(cb: uint8):\n    return cb + 1\n"
            + "def k():\n    cb = 5\n    return cb\nx: uint8 = g(2) + k()\n");
        Assert.Empty(CalleesOf(ir, "g"));
        Assert.Empty(CalleesOf(ir, "k"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void EachFileCallsItsOwnBinding(bool cpython)
    {
        var ir = Gen(cpython, Fns + "import ma\ncb = h1\ndef f():\n    cb()\nf()\nma.run()\n",
            ("ma", "def other():\n    pass\ncb = other\ndef run():\n    cb()\n"));
        Assert.Equal(new[] { "h1" }, CalleesOf(ir, "f"));
        Assert.Equal(new[] { "ma_other" }, CalleesOf(ir, "ma_run"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasOfAnAliasIsTheSameFunction(bool cpython)
    {
        // `b = a` after `a = h1`: both names mean h1, from a function and from the module level.
        var fromFn = Gen(cpython, Fns + "a = h1\nb = a\ndef f():\n    b()\nf()\n");
        Assert.Equal(new[] { "h1" }, CalleesOf(fromFn, "f"));
        var top = Gen(cpython, Fns + "cb = h1\nx = cb\nx()\n");
        Assert.Contains("h1", CalleesOf(top, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasOfAnAliasRebindingIsStillRefused(bool cpython)
    {
        Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            Fns + "cb = h1\ncb2 = cb\ndef swap():\n    global cb2\n    cb2 = h2\nswap()\ncb2()\n"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasOfAnAliasOfAnImportedModuleIsCalledThroughTheImport(bool cpython)
    {
        const string ma = "def h2():\n    pass\ncb = h2\ncb2 = cb\n";
        var viaModule = Gen(cpython, "import ma\ndef go():\n    ma.cb2()\ngo()\n", ("ma", ma));
        Assert.Equal(new[] { "ma_h2" }, CalleesOf(viaModule, "go"));
        var viaFrom = Gen(cpython, "from ma import cb2\ndef go():\n    cb2()\ngo()\n", ("ma", ma));
        Assert.Equal(new[] { "ma_h2" }, CalleesOf(viaFrom, "go"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ASingleAliasIsCalledThroughImportMa(bool cpython)
    {
        var ir = Gen(cpython, "import ma\ndef go():\n    ma.cb()\ngo()\n", ("ma", "def h2():\n    pass\ncb = h2\n"));
        Assert.Equal(new[] { "ma_h2" }, CalleesOf(ir, "go"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ImportingTheBoundNameCallsTheFunctionOfTheFileThatBoundIt(bool cpython)
    {
        var ir = Gen(cpython, "from ma import cb\ndef other():\n    cb()\ndef main():\n    other()\nmain()\n",
            ("ma", "def h1():\n    pass\ncb = h1\n"));
        Assert.Equal(new[] { "ma_h1" }, CalleesOf(ir, "other"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodOrANestedClassMethodThatReBindsTheNameIsRefused(bool cpython)
    {
        foreach (var cls in new[]
        {
            "class C:\n    def m(self):\n        global cb\n        cb = h1\n",
            "class C:\n    class D:\n        def m(self):\n            global cb\n            cb = h1\n",
        })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Fns + "cb = h2\n" + cls + "cb()\n"));
            Assert.Contains("bound to the function 'h2' at compile time", ex.Message);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlineDefNestedInAnotherDefThatReBindsTheNameIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "from pymcu.types import inline\n" + Fns
            + "cb = h2\n@inline\ndef outer():\n    @inline\n    def inner():\n        global cb\n        cb = h1\n"
            + "    inner()\nouter()\ncb()\n"));
        Assert.Contains("bound to the function 'h2' at compile time", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIfThatFoldsBindsTheNameToTheArmItTakes(bool cpython)
    {
        var ir = Gen(cpython, Fns + "SEL = 1\nif SEL:\n    cb = h1\nelse:\n    cb = h2\ndef other():\n    cb()\ndef main():\n    other()\nmain()\n");
        Assert.Equal(new[] { "h1" }, CalleesOf(ir, "other"));
        ir = Gen(cpython, Fns + "SEL = 2\nif SEL == 1:\n    cb = h1\nelif SEL == 2:\n    cb = h2\nelse:\n    cb = h1\n"
            + "def other():\n    cb()\ndef main():\n    other()\nmain()\n");
        Assert.Equal(new[] { "h2" }, CalleesOf(ir, "other"));
        ir = Gen(cpython, Fns + "SEL = 0\nif SEL:\n    cb = h1\nelse:\n    cb = h2\ndef other():\n    cb()\ndef main():\n    other()\nmain()\n");
        Assert.Equal(new[] { "h2" }, CalleesOf(ir, "other"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnIfThatDoesNotFoldIsRefusedWithTheTrueReason(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "from pymcu.chips.atmega328p import PORTB\n" + Fns
            + "if PORTB.value:\n    cb = h1\nelse:\n    cb = h2\ndef other():\n    cb()\ndef main():\n    other()\nmain()\n"));
        Assert.Contains("depending on a run-time condition", ex.Message);
        Assert.DoesNotContain("undefined function", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameBoundInAnImportedModuleIsCalledThroughTheImport(bool cpython)
    {
        var ir = Gen(cpython, "from ma import cb\ndef other():\n    cb()\ndef main():\n    other()\nmain()\n",
            ("ma", "n: uint8 = 0\ndef h2():\n    global n\n    n = 2\ncb = h2\n"));
        Assert.Equal(new[] { "ma_h2" }, CalleesOf(ir, "other"));
    }

    private const string Isr = "from pymcu.types import inline, Callable, compile_isr\n"
        + "def h1():\n    pass\n@inline\ndef install(h: Callable):\n    compile_isr(h, 0x0020)\ncb = h1\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABoundNameRegisteredAsAnInterruptHandlerIsTheFunction(bool cpython)
    {
        foreach (var use in new[] { "compile_isr(cb, 0x0020)\n", "install(cb)\n", "install(h1)\n" })
        {
            var ir = Gen(cpython, Isr + use);
            var h1 = ir.Functions.Single(f => f.Name == "h1");
            Assert.True(h1.IsInterrupt, use);
            Assert.Equal(0x0020, h1.InterruptVector);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ABoundNamePassedToACallableParameterIsTheFunctionsAddress(bool cpython)
    {
        var ir = Gen(cpython, "from pymcu.types import Callable\ndef h1():\n    pass\n"
            + "def run(f: Callable):\n    f()\ncb = h1\ncb2 = cb\nrun(h1)\nrun(cb)\nrun(cb2)\n");
        var passed = ir.Functions.Single(f => f.Name == "main").Body.OfType<Call>()
            .Where(c => c.FunctionName == "run").Select(c => ((FunctionRef)c.Args[0]).FunctionName).ToList();
        Assert.Equal(new[] { "h1", "h1", "h1" }, passed);
    }
}
