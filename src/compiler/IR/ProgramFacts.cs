/*
 * -----------------------------------------------------------------------------
 * PyMCU Compiler (pymcuc)
 * Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
 *
 * SPDX-License-Identifier: MIT
 *
 * -----------------------------------------------------------------------------
 * SAFETY WARNING / HIGH RISK ACTIVITIES:
 * THE SOFTWARE IS NOT DESIGNED, MANUFACTURED, OR INTENDED FOR USE IN HAZARDOUS
 * ENVIRONMENTS REQUIRING FAIL-SAFE PERFORMANCE, SUCH AS IN THE OPERATION OF
 * NUCLEAR FACILITIES, AIRCRAFT NAVIGATION OR COMMUNICATION SYSTEMS, AIR
 * TRAFFIC CONTROL, DIRECT LIFE SUPPORT MACHINES, OR WEAPONS SYSTEMS.
 * -----------------------------------------------------------------------------
 */

using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

/// <summary>
/// What the whole-program scans learned about the tree before any function is lowered. The
/// lowering only reads these answers; nothing it does adds to them, which is why they are
/// held behind read-only members and not as fields of the generator next to the tables the
/// lowering does mutate. Computed in two stages because one scan reads syntax the async and
/// namedtuple transforms erase and another reads the tree they leave.
/// </summary>
public sealed record ProgramFacts
{
    /// Whether ANY handler in the program binds a name with `as`. One input to the generator's
    /// programRecordsRaiseMessages -- the store itself is gated on that.
    public bool BindsExceptionObject { get; init; }

    /// Whether a handler that binds `as e` catches everything (a bare `except`, `Exception`,
    /// `BaseException`). A runtime-raised exception records the text CPython gives it only
    /// when something can read it: this, <see cref="BoundHandlerTypes"/>, or the
    /// unhandled-exception report.
    public bool BoundHandlersCatchAll { get; init; }

    /// The exception types a handler that binds `as e` can catch.
    public IReadOnlySet<string> BoundHandlerTypes { get; init; } = new HashSet<string>();

    /// The functions an interrupt service routine can reach: the ones decorated as interrupts,
    /// the handlers registered with `compile_isr`, and everything they call. An ISR has no
    /// caller to receive an exception, and neither has anything it calls: CanFailAnalyzer
    /// rejects an ISR that can raise. The standard library's ring buffers are indexed in ISRs,
    /// so code reachable from an ISR is not index-checked -- the contract it already had. The
    /// set is computed from the call names in the source, so it errs on the side of leaving a
    /// function unchecked rather than refusing the build.
    public IReadOnlySet<FunctionDef> IsrReachableFunctions { get; init; } = new HashSet<FunctionDef>();

    /// How many times each bare name is WRITTEN anywhere in the program: a subscript store, a
    /// slice store, a rebinding to something that is not a table literal, a loop variable, or
    /// being handed to a call that could store through it. Counted once over the whole program
    /// and deliberately unscoped, because a table that is written anywhere must not become flash
    /// anywhere. The assignment that creates the table is not one of these: it is a definition,
    /// and two classes may each define a field of the same name.
    public IReadOnlyDictionary<string, int> NameWriteCounts { get; init; } = new Dictionary<string, int>();

    /// Stores INTO a name's storage -- `t[i] = v`, `t[i] += v` -- counted apart from
    /// <see cref="NameWriteCounts"/>, which also counts handing the name to a call. A table passed read-only
    /// to a helper (`pulse.send(signal, n)` sending a sequence that lives nowhere but this
    /// scan) is "written" by the broad count and not by this one, and a run-time subscript's
    /// flash read needs the narrow answer: the sequence has no SRAM slot to keep fresh, so only
    /// a real element store could contradict the table (PyMCU#258).
    public IReadOnlyDictionary<string, int> NameStoreCounts { get; init; } = new Dictionary<string, int>();

    /// Names whose declaration is an annotated binding with a value -- `t: uint8[16] = [...]`.
    /// That one AnnAssign is counted in <see cref="NameWriteCounts"/> like every other write, but it is the
    /// binding that CREATES the constant elements, so a name in this set may show one more
    /// "write" than a table veto allows.
    public IReadOnlySet<string> AnnAssignValueNames { get; init; } = new HashSet<string>();

    /// Names that appear as a `for` loop's target somewhere in the program. The target is
    /// counted in <see cref="NameWriteCounts"/> like every other write, but for a compile-time-unrolled
    /// loop that "write" IS the binding the const-sequence fold resolves through -- `for p in
    /// [(1, 2), (3, 4)]` binds `p` to each pair in turn, so `p[0]` in the body must read the
    /// binding, not be vetoed by it. A real store or a second counted use still pushes the
    /// name past its allowance and keeps the veto.
    public IReadOnlySet<string> ForLoopVarNames { get; init; } = new HashSet<string>();

    /// `Cls.ATTR` used as an assignment target ANYWHERE in the program, as "Cls.ATTR".
    /// An ALL-CAPS class attribute folds at its reads and has no storage, so the write had
    /// nowhere to land and was dropped without a word: `Dev.LIMIT = 9` then reading it gave 7
    /// (#272). Module level already knows this rule -- its own isAllUpper is gated on
    /// `reassigned` -- and a name this program writes is not a constant whatever it is called.
    ///
    /// Collected program-wide BEFORE the first ScanGlobals, because the entry file is scanned
    /// last: `from cfg import Dev` in main.py writing `Dev.LIMIT` has not been read yet when
    /// cfg's own class body is scanned.
    ///
    /// Keyed by the written spelling and NOT by module, because the write and the class
    /// routinely live in different files -- which is also why two same-named classes in two
    /// modules share an entry. That over-reach only ever costs a fold.
    public IReadOnlySet<string> WrittenClassAttributes { get; init; } = new HashSet<string>();

    /// Type aliases recorded where an optional-import try folded away the assignment that
    /// bound them (`ColorUnion = Union[int, Tuple[int, int, int]]` next to a failed
    /// `from typing import Union`). The value is the rendered annotation text.
    public IReadOnlyDictionary<string, string> TypeAliases { get; init; } = new Dictionary<string, string>();

    /// The names each module binds only INSIDE a block of its top level (or through a function's
    /// `global`) that are module globals, with the annotation text of the binding, in the order
    /// they register. A name nobody outside the top level reads keeps its function-scoped key.
    /// Keyed by the module's tree. The generator registers these as mutable globals and the
    /// name-resolution pass reads the same answer.
    public IReadOnlyDictionary<ProgramNode, IReadOnlyList<(string Name, string Type)>> NestedModuleBindings { get; init; }
        = new Dictionary<ProgramNode, IReadOnlyList<(string Name, string Type)>>(ReferenceEqualityComparer.Instance);

    /// The names each module's top level binds as module globals: those bound by a statement
    /// written directly at the top level (a for, with, try or match there binds like a block
    /// does and is not counted here), plus <see cref="NestedModuleBindings"/>. Every other name
    /// the top level binds is a local of main (or of the module's init function).
    public IReadOnlyDictionary<ProgramNode, IReadOnlySet<string>> ModuleGlobalNames { get; init; }
        = new Dictionary<ProgramNode, IReadOnlySet<string>>(ReferenceEqualityComparer.Instance);

    /// The names a function or method of each module reads as free names (not its own locals,
    /// or declared `global`). A module-level binding in this set has a reader outside the top
    /// level, which is why its value has to be stored even when the top level could fold it.
    public IReadOnlyDictionary<ProgramNode, IReadOnlySet<string>> FreeReadNames { get; init; }
        = new Dictionary<ProgramNode, IReadOnlySet<string>>(ReferenceEqualityComparer.Instance);

    /// The scans that read the tree as the parser and the frontend left it, before the
    /// AST-to-AST transforms run.
    public static ProgramFacts ScanSyntax(ProgramNode main, IEnumerable<ProgramNode> imported)
    {
        var modules = imported.ToList();
        var (catchAll, types) = IRGenerator.BoundHandlerTypes(main, modules);
        var (writes, stores, annAssigned, forVars) = IRGenerator.ScanNameWrites(main, modules);
        return new ProgramFacts
        {
            BindsExceptionObject = IRGenerator.ProgramBindsExceptionObject(main, modules),
            BoundHandlersCatchAll = catchAll,
            BoundHandlerTypes = types,
            NameWriteCounts = writes,
            NameStoreCounts = stores,
            AnnAssignValueNames = annAssigned,
            ForLoopVarNames = forVars,
            IsrReachableFunctions = IRGenerator.ComputeIsrReachableFunctions(main, modules),
        };
    }

    /// The scans that read the tree the transforms leave, finishing what <see cref="ScanSyntax"/>
    /// started.
    public ProgramFacts ScanTransformed(ProgramNode main, IEnumerable<ProgramNode> imported)
    {
        var modules = imported.ToList();

        var written = new HashSet<string>();
        foreach (var st in main.GlobalStatements) IRGenerator.CollectWrittenClassAttributes(st, written);
        foreach (var fn in main.Functions) IRGenerator.CollectWrittenClassAttributes(fn.Body, written);
        foreach (var m in modules)
        {
            foreach (var st in m.GlobalStatements) IRGenerator.CollectWrittenClassAttributes(st, written);
            foreach (var fn in m.Functions) IRGenerator.CollectWrittenClassAttributes(fn.Body, written);
        }

        var aliases = new Dictionary<string, string>();
        foreach (var (alias, text) in main.TypeAliases) aliases[alias] = text;
        foreach (var m in modules)
            foreach (var (alias, text) in m.TypeAliases) aliases[alias] = text;

        var nested = new Dictionary<ProgramNode, IReadOnlyList<(string Name, string Type)>>(
            ReferenceEqualityComparer.Instance);
        foreach (var m in modules.Prepend(main))
            nested[m] = IRGenerator.NestedModuleBindingsOf(m);

        var moduleGlobals = new Dictionary<ProgramNode, IReadOnlySet<string>>(
            ReferenceEqualityComparer.Instance);
        foreach (var m in modules.Prepend(main))
        {
            var names = nested[m].Select(b => b.Name).ToHashSet();
            foreach (var st in m.GlobalStatements)
                if (st is not (ForStmt or WithStmt or TryStmt or MatchStmt))
                    foreach (var (name, _) in NameResolution.BoundNames(st))
                        if (!string.IsNullOrEmpty(name) && name != "_") names.Add(name);
            moduleGlobals[m] = names;
        }

        var freeReads = new Dictionary<ProgramNode, IReadOnlySet<string>>(ReferenceEqualityComparer.Instance);
        foreach (var m in modules.Prepend(main)) freeReads[m] = IRGenerator.FreeReadsOf(m);

        return this with { WrittenClassAttributes = written, TypeAliases = aliases,
                           NestedModuleBindings = nested, ModuleGlobalNames = moduleGlobals,
                           FreeReadNames = freeReads };
    }
}
