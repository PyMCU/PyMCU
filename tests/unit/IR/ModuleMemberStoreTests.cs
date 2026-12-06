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
/// A store into another module's global (`q.x = 3`, `q.L[1] = 5`, through `import m as q` or
/// not) reaches the module's own storage: the module's functions read what the store wrote. A
/// store into a compile-time constant of the module cannot, and is refused by name. Read off
/// the IR under both front ends.
/// </summary>
public class ModuleMemberStoreTests
{
    public static IEnumerable<object[]> FrontEnds() => new[] { new object[] { false }, new object[] { true } };

    private static ProgramNode Parse(string src, string file, bool cpython) =>
        cpython ? PythonAstReader.ParseSource(src, file)
                : new Parser(new Lexer(src).Tokenize()).ParseProgram();

    private static ProgramIR Gen(bool cpython, string main, string ma)
    {
        var mm = new Dictionary<string, ProgramNode> { ["ma"] = Parse(ma, "ma.py", cpython) };
        return new IRGenerator().Generate(Parse(main, "main.py", cpython), mm,
            new DeviceConfig { Arch = "avr", Chip = "atmega328p" });
    }

    private const string Ma = "L = [1, 2, 3]\nx = 0\nX = 5\ndef getx():\n    return x\ndef getl():\n    return L[1]\ndef getX():\n    return X\n";

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreThroughAnAliasIntoAModuleListLandsInTheModulesArray(bool cpython)
    {
        foreach (var imp in new[] { "import ma as q\nq", "import ma\nma" })
        {
            var ir = Gen(cpython, imp + ".L[1] = 5\nz: uint16 = " + imp.Split('\n')[1] + ".getl()\n", Ma);
            var st = ir.Functions.SelectMany(f => f.Body).OfType<ArrayStore>().Single(s => s.ArrayName == "ma_L" && s.Index is Constant { Value: 1 });
            Assert.Equal(5, ((Constant)st.Src).Value);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreIntoAModuleGlobalIsEmittedNotDropped(bool cpython)
    {
        foreach (var imp in new[] { "import ma as q\nq", "import ma\nma" })
        {
            var ir = Gen(cpython, imp + ".x = 3\nz: uint16 = " + imp.Split('\n')[1] + ".getx()\n", Ma);
            Assert.Contains(ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body).OfType<Copy>(),
                c => c.Dst is Variable { Name: "ma_x" } && c.Src is Constant { Value: 3 });
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AStoreIntoAModuleConstantIsRefused(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "import ma as q\nq.X = 3\n", Ma));
        Assert.Contains("compile-time constant", ex.Message);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AValueTheSlotCannotHoldIsRefusedNotDropped(bool cpython)
    {
        // None is not here: a None stored into a number global makes it an optional module global,
        // which keeps a tag byte for it (OptionalModuleGlobalModuleTests).
        foreach (var v in new[] { "2.5", "\"s\"", "(1, 2)", "[1, 2]" })
        {
            var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "import ma as q\nq.x = " + v + "\n", Ma));
            Assert.Contains("q.x", ex.Message);
        }
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void ACallResultOrASubscriptIsStored(bool cpython)
    {
        var ir = Gen(cpython, "import ma\ndef g() -> uint8:\n    return 4\nma.x = g()\nma.x = ma.L[1]\n", Ma);
        var stores = ir.Functions.Where(f => f.Name == "main").SelectMany(f => f.Body)
            .OfType<Copy>().Count(c => c.Dst is Variable { Name: "ma_x" });
        Assert.Equal(2, stores);
    }

    [Theory, MemberData(nameof(FrontEnds))]
    public void AnAttributeTheModuleNeverBoundIsRefusedAtTheStore(bool cpython)
    {
        var ex = Assert.ThrowsAny<CompilerError>(() => Gen(cpython, "import ma\nma.nonexistent = 3\n", Ma));
        Assert.Contains("cannot be created from another module", ex.Message);
        Assert.Equal(2, ex.Line);
    }
}
