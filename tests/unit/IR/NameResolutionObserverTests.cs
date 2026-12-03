using PyMCU.Frontend;
using PyMCU.IR;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// The observer-mode resolution pass (PYMCU_RESOLVE_OBSERVE=1).
///
/// It decides each simple name's binding once, before lowering, and derives the storage key
/// from that binding plus the expansion the name is read in. Nothing downstream reads its
/// answer: it only says where the ladder's answer differs from its own. These tests pin the
/// rule it applies -- the module level binds the global, a function body binds its own frame,
/// an expansion binds a copy of the callee's frame -- and that it is off unless asked for.
/// </summary>
public class NameResolutionObserverTests
{
    private static FunctionEntry Entry(string prefix, string src)
    {
        var ast = new Parser(new Lexer(src).Tokenize()).ParseProgram();
        var func = ast.Functions[0];
        return new FunctionEntry { Prefix = prefix, Func = func, SourceFile = "main.py" };
    }

    private static NameResolution Built(params FunctionEntry[] entries)
    {
        var r = new NameResolution();
        r.Build(entries);
        return r;
    }

    [Fact]
    public void TheObserverIsOffUnlessAskedFor()
    {
        // A build that does not set the variable pays nothing and prints nothing, which is
        // what keeps the firmware byte-identical.
        Assert.Equal(Environment.GetEnvironmentVariable("PYMCU_RESOLVE_OBSERVE") is "1",
                     NameResolution.Enabled);
    }

    // `main` of the entry file IS the module's top level: the compiler splices the
    // module-level statements into its body, and every read of a name bound there answers the
    // bare global.
    [Fact]
    public void ANameBoundAtModuleLevel_ResolvesToTheModuleGlobal()
    {
        var r = Built(Entry("", "def main():\n    px: uint8 = 99\n"));
        Assert.Equal("px", r.Resolve("", "main", "", "px"));
    }

    [Fact]
    public void ANameBoundAtAModulesTopLevel_CarriesThatModulesPrefix()
    {
        var r = Built(Entry("pymcu_hal_gpio_", "def __module_init():\n    port: uint8 = 3\n"),
                      Entry("pymcu_hal_gpio_", "def read() -> None:\n    pass\n"));
        Assert.Equal("pymcu_hal_gpio_port",
                     r.Resolve("pymcu_hal_gpio_", "pymcu_hal_gpio___module_init", "", "port"));
        // Read from another function of the same module, the module global still answers.
        Assert.Equal("pymcu_hal_gpio_port",
                     r.Resolve("pymcu_hal_gpio_", "pymcu_hal_gpio_read", "", "port"));
    }

    [Fact]
    public void ALocalAndAParameterResolveToTheFunctionsOwnFrame()
    {
        var r = Built(Entry("", "def f(a: uint8) -> uint8:\n    b: uint8 = a\n    return b\n"));
        Assert.Equal("f.a", r.Resolve("", "f", "", "a"));
        Assert.Equal("f.b", r.Resolve("", "f", "", "b"));
    }

    // The factorization the pass exists for: the binding is the callee's and does not depend
    // on the expansion, the key is that binding plus THIS expansion instance.
    [Fact]
    public void ALocalOfAnExpandedInline_IsKeyedByTheExpansionInstance()
    {
        var r = Built(Entry("", "def write(data: uint8) -> None:\n    tmp: uint8 = data\n"));
        Assert.Equal("inline1.write.data", r.Resolve("", "main", "inline1.write.", "data"));
        Assert.Equal("inline7.write.tmp", r.Resolve("", "main", "inline7.write.", "tmp"));
    }

    // A name the expansion does not bind is not the expansion's: it belongs to whatever scope
    // the prefix is being expanded into. The ladder's "prefix first, always" is what let an
    // outer name answer a callee's parameter and the other way round.
    [Fact]
    public void ANameTheExpansionDoesNotBind_FallsOutOfTheExpansionFrame()
    {
        var r = Built(Entry("", "def write(data: uint8) -> None:\n    tmp: uint8 = data\n"),
                      Entry("", "def main():\n    total: uint8 = 0\n"));
        Assert.Equal("total", r.Resolve("", "main", "inline1.write.", "total"));
    }

    [Fact]
    public void AGlobalDeclaration_MakesTheNameTheModulesBinding()
    {
        var r = Built(Entry("", "def main():\n    count: uint8 = 0\n"),
                      Entry("", "def bump() -> None:\n    global count\n    count = count + 1\n"));
        Assert.Equal("count", r.Resolve("", "bump", "", "count"));
    }

    // Everything the pass does not claim -- a field, a class, a function, a builtin -- is
    // answered null and never compared, so an unclaimed name can never be reported as a
    // discrepancy.
    [Fact]
    public void ANameNobodyBinds_IsUnclaimed()
    {
        var r = Built(Entry("", "def f(a: uint8) -> uint8:\n    return a\n"));
        Assert.Null(r.Resolve("", "f", "", "nowhere"));
    }

    [Fact]
    public void ASpellingIsNamedByTheScopeItCameFrom()
    {
        Assert.Equal("inline-prefix",
                     NameResolution.SpellingOf("inline1.write.data", "", "main", "inline1.write."));
        Assert.Equal("function-qualified", NameResolution.SpellingOf("f.b", "", "f", ""));
        Assert.Equal("module-qualified",
                     NameResolution.SpellingOf("pymcu_hal_gpio_port", "pymcu_hal_gpio_", "", ""));
        Assert.Equal("bare", NameResolution.SpellingOf("px", "", "main", ""));
        // A scope spelling wins over the heuristics: `board___module_init.D0` ends in a digit
        // and carries a double underscore, and it is still the function's qualification.
        Assert.Equal("function-qualified",
                     NameResolution.SpellingOf("board___module_init.D0", "board_",
                                               "board___module_init", ""));
        Assert.Equal("sequence-element", NameResolution.SpellingOf("base__3", "", "", ""));
    }

    // An explicit `def main()` is a scope of its own: a name its body binds without `global` is
    // main's local even when the module has a global of that name, and a statement spliced in
    // from the module level still binds the global.
    [Fact]
    public void AnExplicitMain_BindsItsOwnLocals_AndKeepsTheModuleGlobalsOfSplicedStatements()
    {
        var ast = new Parser(new Lexer(
            "px: uint8 = 5\ndef main():\n    px = 2\n    loc: uint8 = 1\n").Tokenize()).ParseProgram();
        var main = ast.Functions[0];
        var spliced = new HashSet<Statement>(ReferenceEqualityComparer.Instance);
        bool user = true;
        var r = new NameResolution();
        r.AddModuleLevel("", ast);
        r.SetUserMain(main.Body, spliced, () => user);
        r.Build(new[] { new FunctionEntry { Prefix = "", Func = main, SourceFile = "main.py" } });
        Assert.Equal("main.px", r.Resolve("", "main", "", "px"));
        Assert.Equal("main.loc", r.Resolve("", "main", "", "loc"));
        user = false;   // a spliced module-level statement is being lowered
        Assert.Equal("px", r.Resolve("", "main", "", "px"));
    }

    // Under an inline prefix the caller's frame is never consulted: a callee the pass has no
    // scope for could bind any name, so it declines instead of answering from the caller.
    [Fact]
    public void AnExpansionOfAnUnknownCallee_NeverAnswersFromTheCallersFrame()
    {
        var r = Built(Entry("", "def f(x: uint8) -> uint8:\n    return x\n"));
        Assert.Equal("f.x", r.Resolve("", "f", "", "x"));
        Assert.Null(r.Resolve("", "f", "inline3.sqrt.", "x"));
    }

    [Fact]
    public void AFunctionWithNoScope_DeclinesInsteadOfResolvingAgainstTheEntryModule()
    {
        var r = Built(Entry("", "def main():\n    px: uint8 = 99\n"));
        Assert.Equal("px", r.Resolve("", "main", "", "px"));
        Assert.Null(r.Resolve("", "__pymcu_sqrtf", "", "px"));
    }

    // `global t` plus an assignment makes t the module's even when no module-level statement
    // binds it, for a reader elsewhere and inside an expansion of the writer.
    [Fact]
    public void AGlobalOnlyAFunctionBinds_IsAModuleGlobal()
    {
        var r = Built(Entry("", "def setit() -> None:\n    global t\n    t = 5\n"),
                      Entry("", "def rd() -> None:\n    pass\n"));
        Assert.Equal("t", r.Resolve("", "setit", "", "t"));
        Assert.Equal("t", r.Resolve("", "rd", "", "t"));
        Assert.Equal("t", r.Resolve("", "main", "inline2.setit.", "t"));
    }

    // An inline parameter the inliner bound to the argument's own storage answers the
    // argument's key in the ladder; KeyOf has no alias notion, so the pass declines.
    [Fact]
    public void AParameterTheInlinerForwards_IsDeclined()
    {
        var r = Built(Entry("", "def write(data: uint8) -> None:\n    tmp: uint8 = data\n"));
        r.SetForwardedParam(k => k == "inline1.write.data");
        Assert.Null(r.Resolve("", "main", "inline1.write.", "data"));
        Assert.Equal("inline1.write.tmp", r.Resolve("", "main", "inline1.write.", "tmp"));
        Assert.Equal("inline2.write.data", r.Resolve("", "main", "inline2.write.", "data"));
    }

    // A name bound only inside a block of the module level is a module global only when a
    // function reads it or declares it global (the generator's ProgramFacts rule); otherwise
    // it is a local of the module-level scope.
    [Fact]
    public void ANameBoundOnlyInABlock_IsAGlobalOnlyWhenTheFactsSayAFunctionReadsIt()
    {
        const string src = "def main():\n    t: uint8 = 1\n    if t:\n        h: uint8 = 2\n"
                           + "        k: uint8 = 3\n";
        var ast = new Parser(new Lexer(src).Tokenize()).ParseProgram();
        var r = new NameResolution();
        r.AddModuleLevel("", ast, new HashSet<string> { "k" });
        r.Build(new[] { new FunctionEntry { Prefix = "", Func = ast.Functions[0], SourceFile = "main.py" } });
        Assert.Equal("t", r.Resolve("", "main", "", "t"));
        Assert.Equal("main.h", r.Resolve("", "main", "", "h"));
        Assert.Equal("k", r.Resolve("", "main", "", "k"));
    }

    // An @inline callee is never compiled as a function of its own, so its frame is filed
    // by BuildInline and answered by the prefix's callee name; same-named frames agree or decline.
    [Fact]
    public void AnInlineCalleesFrame_AnswersTheExpansionsNames()
    {
        var r = new NameResolution();
        r.BuildInline(new[] { Entry("m_", "def probe(a: uint8) -> uint8:\n    t: uint8 = a\n    return t\n") });
        Assert.Equal("inline1.probe.a", r.Resolve("m_", "main", "inline1.probe.", "a"));
        Assert.Equal("inline2.f.probe.t", r.Resolve("m_", "f", "inline2.f.probe.", "t"));
        Assert.Null(r.Resolve("m_", "main", "inline1_probe_", "a"));   // the super() form declines
    }

    [Fact]
    public void SameNamedInlineFrames_AnswerOnlyWhenTheyAgree()
    {
        var r = new NameResolution();
        r.BuildInline(new[] { Entry("", "def get(a: uint8) -> uint8:\n    return a\n"),
                              Entry("", "def get(b: uint8) -> uint8:\n    return b\n") });
        Assert.Null(r.Resolve("", "main", "inline1.get.", "a"));
    }

    // A local the generator bound to what it was assigned (`r = pos` reads `pos`) answers that
    // storage in the ladder, so the pass declines it like a forwarded parameter.
    [Fact]
    public void ALocalTheGeneratorForwards_IsDeclined()
    {
        var r = Built(Entry("", "def wheel(pos: uint8) -> uint8:\n    r = pos\n    return r\n"));
        r.SetForwardedParam(k => k == "wheel.r");
        Assert.Null(r.Resolve("", "wheel", "", "r"));
        Assert.Equal("wheel.pos", r.Resolve("", "wheel", "", "pos"));
    }

    // The attribute initializers a class body schedules bind the flattened field slot at the
    // module's top level, though no statement of the tree does.
    [Fact]
    public void AClassAttributeSlot_IsAModuleGlobal()
    {
        const string src = "def main():\n    pass\n";
        var ast = new Parser(new Lexer(src).Tokenize()).ParseProgram();
        var r = new NameResolution();
        r.AddModuleLevel("", ast, new HashSet<string>(), new[] { "Box_value" });
        r.Build(new[] { new FunctionEntry { Prefix = "", Func = ast.Functions[0], SourceFile = "main.py" } });
        Assert.Equal("Box_value", r.Resolve("", "main", "", "Box_value"));
    }

    // A module's arrays are kept under the module's key, which is the global's key too.
    [Fact]
    public void AModuleGlobalArray_IsKeyedByItsModule()
    {
        var ast = new Parser(new Lexer("_buf: uint8[4] = bytearray(4)\ndef f() -> None:\n    pass\n")
            .Tokenize()).ParseProgram();
        var r = new NameResolution();
        r.AddModuleLevel("pkg_", ast);
        r.Build(new[] { new FunctionEntry { Prefix = "pkg_", Func = ast.Functions[0], SourceFile = "m.py" } });
        Assert.Equal("pkg__buf", r.Resolve("pkg_", "pkg_f", "", "_buf"));
    }

    // A method's prefix carries its class (`Counted_`), and `global ticks` there names the
    // module's ticks, not a slot of the class.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGlobalDeclaredInAMethod_IsTheModulesNotTheClasss(bool cpython)
    {
        const string src = "ticks: uint8 = 0\ndef bump() -> None:\n    global ticks\n    ticks += 1\n";
        var ast = cpython ? PythonAstReader.ParseSource(src, "main.py")
                          : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        var r = new NameResolution();
        r.AddModuleLevel("", ast);
        r.Build(new[] { new FunctionEntry { Prefix = "Counted_", Func = ast.Functions[0], SourceFile = "main.py" } });
        Assert.Equal("ticks", r.Resolve("Counted_", "Counted_bump", "", "ticks"));
    }
}
