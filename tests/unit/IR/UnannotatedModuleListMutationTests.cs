using System.Collections.Generic;
using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using PyMCU.IR;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// A method that changes the length or the order of an unannotated module-level list literal
/// from a function has no run-time list to act on: it is refused with a located error, never
/// compiled against a copy the other readers do not see. The forms that fold at compile time
/// (`L.extend(...)` in straight-line code) keep compiling. Read under both front ends.
/// </summary>
public class UnannotatedModuleListMutationTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramIR Gen(string src, bool cpython)
    {
        var ast = cpython
            ? PythonAstReader.ParseSource(src, "main.py")
            : new Parser(new Lexer(src).Tokenize()).ParseProgram();
        return new IRGenerator().Generate(ast, new Dictionary<string, ProgramNode>(),
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private static string Program(string stmt) =>
        "L = [3, 1, 2]\ndef f():\n    global L\n    " + stmt + "\ndef main():\n    f()\n    x: uint8 = L[0]\nmain()\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AMethodThatResizesOrReordersTheListFromAFunctionIsRefused(bool cpython)
    {
        foreach (var stmt in new[] { "L.append(9)", "L.insert(0, 9)", "del L[0]", "L.pop()", "L.remove(2)",
                                     "L.clear()", "L.reverse()", "L.sort()", "L += [4]" })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(Program(stmt), cpython));
            Assert.True(ex.Line > 0, stmt);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ExtendInStraightLineCodeStillCompiles(bool cpython)
    {
        Assert.NotEmpty(Gen("L = [3, 1, 2]\ndef f():\n    L.extend([4, 5])\ndef main():\n    f()\n    f()\n"
                            + "    x: uint8 = L[6]\nmain()\n", cpython).Functions);
    }
}
