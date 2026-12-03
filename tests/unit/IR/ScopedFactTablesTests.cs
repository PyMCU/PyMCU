using System.Collections;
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
    private static readonly string[] Kept =
    {
        "MultiStrCandidates", "OptionalTagSlots", "LocalConstantValues", "RuntimeStrVars",
        "BufferLogicalLen", "DictLiteralBindings", "SetLiteralBindings", "ListLiteralParams",
        "ArrayLiteralElements", "NamedTupleElements", "SlotInstances", "InstanceArrayClass",
    };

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
}
