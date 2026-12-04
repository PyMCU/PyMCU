using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using FluentAssertions;
using PyMCU.IR.IRGenerator;
using Xunit;

namespace PyMCU.UnitTests;

/// <summary>
/// An inline expansion forgets every binding fact it recorded when the next expansion reuses
/// its prefix (CleanCtState). The list it forgets from is derived from the snapshot's
/// tables; a table added to the snapshot must be scoped or named here as deliberately kept.
/// </summary>
public class ScopedFactTablesTests
{
    // Not scoped, with the reason in BranchState.ScopedFactMaps' summary.
    private static readonly string[] Kept = { "MultiStrCandidates", "OptionalTagSlots" };

    [Fact]
    public void EverySnapshotTableIsScopedOrNamedAsKept()
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.NonPublic;
        var gen = new IRGenerator();
        int Count(string method) =>
            ((IEnumerable)typeof(IRGenerator).GetMethod(method, all)!.Invoke(gen, null)!)
            .Cast<object>().Count();
        int snapshot = typeof(IRGenerator).GetNestedType("BranchState", BindingFlags.NonPublic)!
            .GetFields().Length;

        (Count("ScopedFactMaps") + Count("ScopedFactSets") + Kept.Length).Should().Be(snapshot);
    }

    // Two callees whose names share a stem (`f` and `f_helper`) expand at the same depth. The
    // frame of `f` is forgotten as `inline1.f.` and as the fields of an instance `inline1.f_`;
    // the frame of `f_helper` is neither, and its facts are not `f`'s to forget.
    [Fact]
    public void ForgettingAnExpansionFrame_KeepsTheFactsOfASiblingFrameWhoseNameStartsWithIt()
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.NonPublic;
        var gen = new IRGenerator();
        var seqs = (IDictionary)typeof(IRGenerator).GetField("constSequenceBindings", all)!.GetValue(gen)!;
        seqs["inline1.f.seq"] = new List<PyMCU.Frontend.Expression>();
        seqs["inline1.f_helper.seq"] = new List<PyMCU.Frontend.Expression>();
        seqs["main.p_x"] = new List<PyMCU.Frontend.Expression>();

        typeof(IRGenerator).GetMethod("CleanCtState", all)!.Invoke(gen, new object[] { "inline1.f" });
        seqs.Contains("inline1.f.seq").Should().BeFalse();
        seqs.Contains("inline1.f_helper.seq").Should().BeTrue();

        // The fields of an instance are still forgotten with it.
        typeof(IRGenerator).GetMethod("CleanCtState", all)!.Invoke(gen, new object[] { "main.p" });
        seqs.Contains("main.p_x").Should().BeFalse();
    }
}
