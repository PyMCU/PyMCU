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
}
