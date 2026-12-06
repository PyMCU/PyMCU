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

    // ---- a name rebound at run time is a function-pointer slot ------------------------------------

    private static ProgramIR GenFor(string arch, bool cpython, string main, params (string Name, string Src)[] mods)
    {
        var mm = new Dictionary<string, ProgramNode>();
        foreach (var (n, src) in mods) mm[n] = Parse(src, n + ".py", cpython);
        return new IRGenerator().Generate(Parse(main, "main.py", cpython), mm,
            new DeviceConfig { Arch = arch, Chip = arch == "avr" ? "atmega328p" : "x" });
    }

    private static int IndirectCallsIn(ProgramIR ir, string fn) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).OfType<IndirectCall>().Count();

    private static IEnumerable<string> StoredIn(ProgramIR ir, string fn, string slot) =>
        ir.Functions.Where(f => f.Name == fn).SelectMany(f => f.Body).OfType<Copy>()
            .Where(c => c.Dst is Variable v && v.Name == slot && c.Src is FunctionRef)
            .Select(c => ((FunctionRef)c.Src).FunctionName);

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAssignmentThroughGlobalMakesTheNameAFunctionPointer(bool cpython)
    {
        var ir = Gen(cpython, Fns + "cb = h1\ndef setit():\n    global cb\n    cb = h2\ndef main():\n    cb()\n    setit()\n    cb()\nmain()\n");
        Assert.Equal(new[] { "h2" }, StoredIn(ir, "setit", "cb"));
        Assert.Equal(new[] { "h1" }, StoredIn(ir, "main", "cb"));
        Assert.Equal(2, IndirectCallsIn(ir, "main"));
        Assert.Empty(CalleesOf(ir, "main").Where(c => c is "h1" or "h2"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ANameBoundOnceStillCallsDirectly(bool cpython)
    {
        var ir = Gen(cpython, Fns + "cb = h1\ndef main():\n    cb()\nmain()\n");
        Assert.Equal(0, IndirectCallsIn(ir, "main"));
        Assert.Equal(new[] { "h1" }, CalleesOf(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodOrANestedInlineDefThatReBindsTheNameStoresTheAddress(bool cpython)
    {
        var viaMethod = Gen(cpython, Fns + "cb = h2\nclass C:\n    def m(self):\n        global cb\n        cb = h1\nc = C()\nc.m()\ncb()\n");
        Assert.Equal(1, IndirectCallsIn(viaMethod, "main"));
        var viaInline = Gen(cpython, "from pymcu.types import inline\n" + Fns
            + "cb = h2\n@inline\ndef outer():\n    @inline\n    def inner():\n        global cb\n        cb = h1\n"
            + "    inner()\nouter()\ncb()\n");
        Assert.Equal(1, IndirectCallsIn(viaInline, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAliasOfAnAliasCanBeRebound(bool cpython)
    {
        var ir = Gen(cpython, Fns + "cb = h1\ncb2 = cb\ndef swap():\n    global cb2\n    cb2 = h2\nswap()\ncb2()\n");
        Assert.Equal(new[] { "h2" }, StoredIn(ir, "swap", "cb2"));
        Assert.Equal(1, IndirectCallsIn(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ArgumentsAndAReturnValueGoThroughTheSlot(bool cpython)
    {
        var ir = Gen(cpython, "def a(x: uint8) -> uint8:\n    return x + 3\ndef b(x: uint8) -> uint8:\n    return x * 2\n"
            + "f = a\ndef pick():\n    global f\n    f = b\npick()\nz: uint8 = f(10)\n");
        var call = ir.Functions.Single(f => f.Name == "main").Body.OfType<IndirectCall>().Single();
        Assert.Single(call.Args);
        Assert.Equal(DataType.UINT8, ((Temporary)call.Dst).Type);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnotherModulesStoreRebindsTheModulesOwnCall(bool cpython)
    {
        var ir = Gen(cpython, "import ma\ndef h():\n    pass\nma.cb = h\nma.run()\nma.cb()\n",
            ("ma", "def h1():\n    pass\ncb = h1\ndef run():\n    cb()\n"));
        Assert.Equal(1, IndirectCallsIn(ir, "ma_run"));
        Assert.Equal(new[] { "h" }, StoredIn(ir, "main", "ma_cb"));
        Assert.Equal(1, IndirectCallsIn(ir, "main"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void FunctionsWithDifferentSignaturesAreRefusedNamingBoth(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "def a(x: uint8) -> uint8:\n    return x\ndef b():\n    pass\ncb = a\ndef pick():\n    global cb\n    cb = b\npick()\n"));
        Assert.Contains("a(uint8) -> uint8", ex.Message);
        Assert.Contains("b()", ex.Message);
        Assert.Contains("signatures differ", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void WhatIsNotAPlainModuleLevelFunctionIsRefusedWithTheReason(bool cpython)
    {
        string head = "from pymcu.types import inline\n" + Fns + "cb = h1\n";
        var inl = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, head
            + "@inline\ndef h3():\n    pass\ndef pick():\n    global cb\n    cb = h3\npick()\n"));
        Assert.Contains("is @inline", inl.Message);
        foreach (var value in new[] { "lambda: None", "h1()", "C().m", "5" })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, head
                + "class C:\n    def m(self):\n        pass\ndef pick():\n    global cb\n    cb = " + value + "\npick()\n"));
            Assert.Contains("plain module-level function", ex.Message);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInterruptHandlerCannotBeAFunctionPointer(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "from pymcu.types import compile_isr\n" + Fns
            + "cb = h1\ndef pick():\n    global cb\n    cb = h2\ncompile_isr(cb, 0x0020)\npick()\n"));
        Assert.Contains("cannot be an interrupt handler", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void FromImportOfAFunctionPointerIsRefusedWithTheReason(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "from ma import cb\ncb()\n",
            ("ma", "def h1():\n    pass\ndef h2():\n    pass\ncb = h1\ndef pick():\n    global cb\n    cb = h2\n")));
        Assert.Contains("CPython binds a copy at import", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AugmentedOrUnpackingBindingsOfTheNameStayRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, Fns
            + "cb = h1\ndef pick():\n    global cb\n    cb, n = h2, 1\npick()\n"));
        Assert.Contains("something other than the name of a plain module-level function", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATargetWithoutIndirectCallsRefusesWithAnExactMessage(bool cpython)
    {
        foreach (var arch in new[] { "arm", "pic18", "pic14" })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => GenFor(arch, cpython, Fns
                + "cb = h1\ndef pick():\n    global cb\n    cb = h2\npick()\ncb()\n"));
            Assert.Contains("indirect calls are not supported on this target (arch '" + arch + "')", ex.Message);
            Assert.True(ex.Line > 0);
        }
        // A name bound once is a direct call on every target.
        GenFor("arm", cpython, Fns + "cb = h1\ncb()\n");
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AFunctionStoredInAPointerSlotMustBeAnnotated(bool cpython)
    {
        // Their inferred widths could differ (uint8 here, uint16 there) and the call carries none.
        var param = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "def a(x):\n    pass\ndef b(x):\n    pass\ncb = a\ndef pick():\n    global cb\n    cb = b\npick()\ncb(1)\n"));
        Assert.Contains("its parameter 'x' has no type", param.Message);
        Assert.Contains("Annotate", param.Message);
        var ret = Assert.ThrowsAny<CompilerError>(() => Gen(cpython,
            "def a(x: uint8):\n    return x\ndef b(x: uint8):\n    return x + 300\ncb = a\ndef pick():\n    global cb\n    cb = b\npick()\n"));
        Assert.Contains("its return value has no type", ret.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnnotatedFunctionsAndNoneReturningOnesAreAccepted(bool cpython)
    {
        Gen(cpython, "def a(x: uint8) -> uint8:\n    return x\ndef b(x: uint8) -> uint8:\n    return x + 1\n"
            + "cb = a\ndef pick():\n    global cb\n    cb = b\npick()\nz: uint8 = cb(1)\n");
        Gen(cpython, "def a(x: uint8):\n    pass\ndef b(x: uint8):\n    pass\ncb = a\ndef pick():\n    global cb\n    cb = b\npick()\ncb(1)\n");
    }
}
