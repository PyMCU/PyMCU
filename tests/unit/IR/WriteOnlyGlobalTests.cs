using FluentAssertions;
using PyMCU.IR;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// Dead-global elimination also drops a scalar global that is only ever stored to by
/// pure definitions and read by nothing (arena_high_water when no one asks for it, an
/// arena buffer's offset when the buffer is never indexed). Every case below that must
/// keep the global pins down one way something can still observe it.
/// </summary>
public class WriteOnlyGlobalTests
{
    private static readonly Variable G = new("g", DataType.UINT16);
    private static readonly MemoryAddress Port = new(0x25);

    private static ProgramIR Program(Function main, params Function[] others)
    {
        var prog = new ProgramIR();
        prog.Globals.Add(G);
        prog.Functions.Add(main);
        prog.Functions.AddRange(others);
        return prog;
    }

    private static Function Main(params Instruction[] body) =>
        new() { Name = "main", Body = [..body, new Return(new NoneVal())] };

    private static Function Isr(params Instruction[] body) =>
        new() { Name = "isr", IsInterrupt = true, Body = [..body, new Return(new NoneVal())] };

    [Fact]
    public void StoredButNeverRead_GlobalAndStoresAreRemoved()
    {
        var prog = Program(Main(
            new Copy(new Constant(7), G),
            new Copy(new Constant(1), Port)));

        var optimized = Optimizer.Optimize(prog);

        optimized.Globals.Any(g => g.Name == "g").Should().BeFalse();
        optimized.Functions.Single(f => f.Name == "main").Body
            .OfType<Copy>().Any(c => c.Dst is Variable { Name: "g" }).Should().BeFalse();
    }

    [Fact]
    public void ReadByAnInterruptHandler_IsKept()
    {
        var prog = Program(
            Main(new Copy(new Constant(7), G)),
            Isr(new Copy(G, Port)));

        var optimized = Optimizer.Optimize(prog);

        optimized.Globals.Any(g => g.Name == "g").Should().BeTrue();
        optimized.Functions.Single(f => f.Name == "main").Body
            .OfType<Copy>().Any(c => c.Dst is Variable { Name: "g" }).Should().BeTrue();
    }

    [Fact]
    public void ReadByAnotherFunction_IsKept()
    {
        var reader = new Function
        {
            Name = "reader",
            Body = [new Copy(G, Port), new Return(new NoneVal())],
        };
        var prog = Program(
            Main(new Copy(new Constant(7), G), new Call("reader", new List<Val>(), new NoneVal())),
            reader);

        var optimized = Optimizer.Optimize(prog);

        optimized.Globals.Any(g => g.Name == "g").Should().BeTrue();
    }

    [Fact]
    public void AugmentedInPlace_IsKept()
    {
        var prog = Program(Main(
            new AugAssign(BinaryOp.Add, G, new Constant(1))));

        var optimized = Optimizer.Optimize(prog);

        optimized.Globals.Any(g => g.Name == "g").Should().BeTrue();
    }

    [Fact]
    public void WrittenByACall_KeepsTheCallAndTheGlobal()
    {
        var callee = new Function
        {
            Name = "side", Body = [new Copy(new Constant(1), Port), new Return(new Constant(3))],
            ReturnType = DataType.UINT16,
        };
        var prog = Program(
            Main(new Call("side", new List<Val>(), G)),
            callee);

        var optimized = Optimizer.Optimize(prog);

        optimized.Globals.Any(g => g.Name == "g").Should().BeTrue();
        optimized.Functions.Single(f => f.Name == "main").Body
            .OfType<Call>().Should().ContainSingle(c => c.FunctionName == "side");
    }

    [Fact]
    public void StoreFromAHardwareRegister_IsKept()
    {
        // The read of the register is the effect (it can clear a flag), not the store.
        var prog = Program(Main(new Copy(new MemoryAddress(0xC6), G)));

        var optimized = Optimizer.Optimize(prog);

        optimized.Functions.Single(f => f.Name == "main").Body
            .OfType<Copy>().Any(c => c.Src is MemoryAddress).Should().BeTrue();
    }

    [Fact]
    public void ThePurgeLeavesTheSurvivingUseOfItsSourceFolded()
    {
        // `t` feeds the write-only global and `y`; while the store to `g` stands, `t` has
        // two readers and the Binary cannot adopt `y` as its destination. Once the purge
        // takes the store away, the function is cleaned again and the copy folds.
        var t = new Temporary("t", DataType.UINT8);
        var a = new Variable("main.a", DataType.UINT8);
        var y = new Variable("main.y", DataType.UINT8);
        var prog = Program(Main(
            new Copy(new MemoryAddress(0xC6), a),
            new Binary(BinaryOp.Add, a, new Constant(1), t),
            new Copy(t, G),
            new Copy(t, y),
            new Copy(y, Port)));

        var optimized = Optimizer.Optimize(prog);

        optimized.Functions.Single(f => f.Name == "main").Body
            .OfType<Copy>().Any(c => c.Src is Temporary).Should().BeFalse();
    }

    [Fact]
    public void AnInlineMarkerBetweenAProducerAndItsCopy_DoesNotSurviveTheOutliner()
    {
        // `op t; <marker>; copy t -> y` cannot fold while the marker stands between the
        // pair. The outliner strips the markers after the per-function pipeline, and the
        // functions that held one are cleaned again.
        var t = new Temporary("t", DataType.UINT32);
        var a = new Variable("main.a", DataType.UINT16);
        var y = new Variable("main.y", DataType.UINT16);
        var tag = Optimizer.InlineMarkerTag + "read8";
        var prog = Program(Main(
            new Copy(new MemoryAddress(0xC6), a),
            new Binary(BinaryOp.Add, a, new Constant(1), t),
            new InlineExpansionMarker(tag, false),
            new Copy(t, y),
            new Copy(y, Port),
            new InlineExpansionMarker(tag, true)));

        var optimized = Optimizer.Optimize(prog);

        optimized.Functions.Single(f => f.Name == "main").Body
            .OfType<Copy>().Any(c => c.Src is Temporary).Should().BeFalse();
    }

    [Fact]
    public void TheArenaHighWaterMark_IsKeptForTheMapAndTheDebugger()
    {
        var hw = new Variable("pymcu_arena_arena_high_water", DataType.UINT16);
        var prog = Program(Main(new Copy(new Constant(7), hw)));
        prog.Globals.Add(hw);

        var optimized = Optimizer.Optimize(prog);

        optimized.Globals.Any(g => g.Name == hw.Name).Should().BeTrue();
    }

    [Fact]
    public void LibraryBuild_KeepsItsGlobals()
    {
        var prog = Program(Main(new Copy(new Constant(7), G)));
        prog.IsLibrary = true;

        var optimized = Optimizer.Optimize(prog);

        optimized.Globals.Any(g => g.Name == "g").Should().BeTrue();
    }
}
