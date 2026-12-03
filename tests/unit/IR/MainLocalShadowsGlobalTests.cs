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
/// In the entry file's explicit `def main()`, a name the body the user wrote assigns without
/// `global` is a LOCAL of main for the whole body, whatever module global shares the spelling.
/// The ladder took "main" for the module's top level and wrote the global: `hh = 9` in main
/// changed what `rd()` returned (9 where CPython answers 7). The statements the compiler splices
/// into main from the module level are the one place where that name IS the global.
/// </summary>
public class MainLocalShadowsGlobalTests
{
    private const string Head =
        "hh: uint8 = 7\n" +
        "def rd() -> uint8:\n" +
        "    return hh\n";

    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramIR Gen(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" });
    }

    private static List<Instruction> Main(ProgramIR ir) =>
        ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).ToList();

    private static IEnumerable<string> Written(ProgramIR ir) =>
        Main(ir).OfType<Copy>().Select(c => c.Dst).OfType<Variable>().Select(v => v.Name);

    private static bool Reads(ProgramIR ir, string fn, string name) =>
        ir.Functions.Single(f => f.Name == fn).Body.OfType<Return>()
            .Any(r => r.Value is Variable v && v.Name == name);

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAssignedNameInMain_IsALocalAndTheReaderStillSeesTheGlobal(bool cpython)
    {
        var ir = Gen(Head + "def main():\n    hh = 9\n    x: uint8 = rd()\n", cpython);
        Assert.Contains("main.hh", Written(ir));
        Assert.Equal(1, Written(ir).Count(n => n == "hh"));   // only the module's own init
        Assert.True(Reads(ir, "rd", "hh"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalDeclaredInMain_StillWritesTheGlobal(bool cpython)
    {
        var ir = Gen(Head + "def main():\n    global hh\n    hh = 9\n    x: uint8 = rd()\n", cpython);
        Assert.DoesNotContain("main.hh", Written(ir));
        Assert.Equal(2, Written(ir).Count(n => n == "hh"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReadOnlyUseInMain_ReadsTheGlobal(bool cpython)
    {
        var ir = Gen(Head + "def main():\n    x: uint8 = hh + rd()\n", cpython);
        Assert.DoesNotContain("main.hh", Written(ir));
        Assert.Contains(Main(ir), i => i is Copy { Src: Variable { Name: "hh" } });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAugmentedAssignmentInMain_WorksOnTheLocal(bool cpython)
    {
        var ir = Gen(Head + "def main():\n    hh = 1\n    hh += 2\n    x: uint8 = rd() + hh\n", cpython);
        Assert.Contains(Main(ir), i => i is AugAssign { Target: Variable { Name: "main.hh" } });
        Assert.DoesNotContain(Main(ir), i => i is AugAssign { Target: Variable { Name: "hh" } });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ALoopVariableInMain_IsALocal(bool cpython)
    {
        var ir = Gen(Head + "def main():\n    for hh in range(3):\n        x: uint8 = rd() + hh\n", cpython);
        Assert.Equal(1, Written(ir).Count(n => n == "hh"));
        Assert.True(Reads(ir, "rd", "hh"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAnnotatedLocalInMain_IsALocal(bool cpython)
    {
        var ir = Gen(Head + "def main():\n    hh: uint8 = 9\n    x: uint8 = rd() + hh\n", cpython);
        Assert.Equal(1, Written(ir).Count(n => n == "hh"));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void WithoutAMain_EveryModuleLevelStoreIsTheGlobal(bool cpython)
    {
        var ir = Gen(Head + "x: uint8 = rd()\nhh = 9\ny: uint8 = rd()\n", cpython);
        Assert.DoesNotContain("main.hh", Written(ir));
        Assert.Equal(2, Written(ir).Count(n => n == "hh"));
    }

    // The ISR handshake the compiler used to accept by writing the global from main.
    private const string IsrFlag =
        "flag: uint8 = 0\n" +
        "def isr():\n" +
        "    global flag\n" +
        "    flag = 1\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AReadOfMainsLocalBeforeItsAssignment_IsRefusedAtTheRead(bool cpython)
    {
        var ex = Assert.Throws<CompilerError>(() => Gen(
            IsrFlag + "def main():\n    while True:\n        if flag == 1:\n            flag = 0\n", cpython));
        Assert.Contains("'flag'", ex.Message);
        Assert.Contains("global flag", ex.Message);
        Assert.Equal(7, ex.Line);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void TheSameMainWithAGlobalDeclaration_ReadsAndWritesTheGlobal(bool cpython)
    {
        var ir = Gen(IsrFlag + "def main():\n    global flag\n    while True:\n        if flag == 1:\n            flag = 0\n", cpython);
        Assert.DoesNotContain("main.flag", Written(ir));
        Assert.Contains("flag", Written(ir));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMainThatAssignsFirstAndReadsLater_CompilesWithTheLocal(bool cpython)
    {
        var ir = Gen(IsrFlag + "def main():\n    flag = 0\n    if flag == 1:\n        flag = 2\n", cpython);
        Assert.Contains("main.flag", Written(ir));
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AugmentedAssignmentOfMainsLocalBeforeAnyAssignment_IsRefused(bool cpython)
    {
        Assert.Throws<CompilerError>(() => Gen(IsrFlag + "def main():\n    flag += 1\n", cpython));
    }
}
