using System.Collections.Generic;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// The "this name is bound" bookkeeping files a binding under the binding's own key: a name a
/// function declares `global`, and a top-level name of the entry file, under the module-global
/// spelling every read uses. The undefined-name check must still find them, and the backend's
/// automatic-locals set must keep its frame-qualified spelling and never gain a global's key.
/// </summary>
public class BoundNameBookkeepingKeyTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramIR Gen(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr" });
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AGlobalDeclaredInAFunction_IsFoundByTheUndefinedNameCheck(bool cpython)
    {
        var ir = Gen("def setit():\n    global t\n    t = 5\n    u: uint8 = t\n"
                     + "def rd() -> uint8:\n    return t\nsetit()\ny: uint8 = rd()\n", cpython);
        Assert.Contains("setit.t", ir.AutomaticLocals);
        Assert.DoesNotContain("t", ir.AutomaticLocals);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ATopLevelNameOfAScript_IsFoundByTheUndefinedNameCheck(bool cpython)
    {
        var ir = Gen("a = 3\nif a:\n    b = a + 1\nc: uint8 = b\n", cpython);
        // The set keeps the frame-qualified spelling it always had.
        Assert.Contains("main.a", ir.AutomaticLocals);
        Assert.Contains("main.b", ir.AutomaticLocals);
    }

    // A caller's `global x` must not make an inlined callee's own local `x` look like the
    // module's: the callee binds `x` in its own frame, and a read of `x` elsewhere is still
    // an undefined name.
    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallersGlobalDeclaration_DoesNotLeakIntoAnInlinedCalleesLocal(bool cpython)
    {
        string src = "@inline\ndef f() -> uint8:\n    x: uint8 = 3\n    return x\n"
                     + "def caller() -> uint8:\n    global x\n    return f()\n"
                     + "def other() -> uint8:\n    return x\n"
                     + "a: uint8 = caller()\nb: uint8 = other()\n";
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(src, cpython));
        Assert.Contains("'x'", ex.Message);
    }

    // Control for the test above: without the caller's `global x` the read in other() is refused.
    [Theory, MemberData(nameof(FrontEnds))]
    public void AnInlinedCalleesLocal_IsNotVisibleToAnotherFunction(bool cpython)
    {
        string src = "@inline\ndef f() -> uint8:\n    x: uint8 = 3\n    return x\n"
                     + "def caller() -> uint8:\n    return f()\n"
                     + "def other() -> uint8:\n    return x\n"
                     + "a: uint8 = caller()\nb: uint8 = other()\n";
        var ex = Assert.ThrowsAny<System.Exception>(() => Gen(src, cpython));
        Assert.Contains("'x'", ex.Message);
    }
}
