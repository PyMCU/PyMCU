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

using System.Text;
using PyMCU.Common;
using PyMCU.IR.CFG;

namespace PyMCU.IR;

public static class Optimizer
{
    public static ProgramIR Optimize(ProgramIR program, PgoProfile? profile = null)
    {
        // PyMCU lays out locals in a static (overlay) frame, so a function that can
        // reach itself through synchronous calls would alias its own storage. Reject
        // it up front with a clear diagnostic instead of emitting silently-broken code.
        DetectRecursion(program);

        var optimized = new ProgramIR
        {
            // The optimizer rebuilds the program rather than mutating it, so anything
            // not named here is dropped. Geometry dropped here would resurface as a
            // refused build, not as a miscompile, because ProgramIR.Device is null
            // rather than zeroed.
            Device = program.Device,
            Globals = [..program.Globals],
            GlobalArrays = new Dictionary<string, int>(program.GlobalArrays),
            // Same "rebuild drops anything not named here" trap the AutomaticLocals
            // comment below already documents -- this one bit a function-local fixed
            // array whose only surviving reference was its address taken for a call
            // argument (#511): the backend needs a size for it when ArrayStore/
            // ArrayLoad gave it none, and with this absent it always had none.
            ArrayByteSizes = new Dictionary<string, int>(program.ArrayByteSizes),
            Functions = program.Functions.Select(CloneFunction).ToList(),
            ExternSymbols = new List<string>(program.ExternSymbols),
            ExternSignatures = new List<ExternSignature>(program.ExternSignatures),
            // Preserve class hierarchy for the devirt pass and downstream codegen.
            ClassChildren = new Dictionary<string, HashSet<string>>(
                program.ClassChildren.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value))),
            ClassDirectMethods = new Dictionary<string, HashSet<string>>(
                program.ClassDirectMethods.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value))),
            CompileTimeNames = new List<string>(program.CompileTimeNames),
            CanonicalTemps = new Dictionary<string, string>(program.CanonicalTemps),
            // RFC 0013 phase 0c ("static by exclusion"): AutomaticLocals was not
            // named in this rebuild before, so it was silently dropped -- every
            // build served an empty set to the backend regardless of what the
            // frontend's boundNames recorded (measured: PYMCU_DIAG_BOUND showed
            // 132 entries at the frontend's own flush, the same build's .mir
            // showed 0 in "automaticLocals"). This is the fix.
            //
            // NOTE for whoever picks this up: program.StaticFields has the
            // exact same bug (also absent from this list, also always empty by
            // the time any backend reads it) and predates this commit -- it
            // was already broken under phase 0, unrelated to phase 0c. Copying
            // it here too (tried during this work) makes it correct, which
            // uncovers a previously-invisible cost: compat-mp-blink-toggle's
            // `led.pin.bit`/`led.pin.pull_up` (module-level Pin fields
            // Scan.cs's chain-walk already resolves) start reading as real
            // static storage needing a boot-time clear instead of silently
            // never being covered by StaticFields at all, +22 B (138 -> 160).
            // Whether that is a correctness fix this RFC's own zero-cost gate
            // (section 6) must simply pay for, or `_bit` failing to constant-
            // fold the way HAL fields are meant to, is not decided here --
            // left OUT of this commit so it ships at the agreed cost, with
            // this note for the next person.
            AutomaticLocals = new HashSet<string>(program.AutomaticLocals, StringComparer.Ordinal),
        };

        // Build the set of global variable names so EliminateDeadVariableStores
        // never removes stores to module-level globals (they are read by other functions).
        var globalNames = new HashSet<string>(optimized.Globals.Select(g => g.Name));
        foreach (var arrName in optimized.GlobalArrays.Keys)
            globalNames.Add(arrName);

        // Globals shared between ISR and non-ISR context carry volatile semantics:
        // an ISR may rewrite them between any two instructions, so PropagateCopies
        // must never fold a read to a previously stored constant. Computed before
        // the per-function passes run so they see the full, unoptimized bodies.
        var isrShared = ComputeIsrSharedGlobals(optimized);

        foreach (var func in optimized.Functions)
            OptimizeFunction(func, globalNames, isrShared);

        // Parameterized outlining of @inline expansions. Runs after the cleanup
        // passes so the folded constants are visible (addresses/flags are baked,
        // not live-in locals) and the regions are already dead-store-free; the
        // freshly synthesised subroutines are then optimised individually.
        // See OutlineInlineExpansions for the full contract.
        if (profile != null && !profile.MatchesProgram(optimized))
        {
            Logger.Warning("pgo",
                "profile shares no block names with this program's labels -- " +
                "it was captured from a different program or a different build. " +
                "Ignoring it.");
            profile = null;
        }
        var preOutline = new HashSet<string>(optimized.Functions.Select(f => f.Name));
        var hadTags = OutlineInlineExpansions(optimized, globalNames, profile);
        foreach (var func in optimized.Functions)
            if (!preOutline.Contains(func.Name))
                OptimizeFunction(func, globalNames, isrShared);
            else if (hadTags.Contains(func))
                // The markers sat between a producer and the copy that binds its result
                // to an expansion's parameter, which kept the pair from folding the first
                // time round; with them gone it folds.
                OptimizeFunction(func, globalNames, isrShared, unroll: false);

        // Identical constant-argument calls share one marshalling subroutine.
        // Runs after outlining so calls inside freshly lifted regions count too;
        // before reachability so the synthesized stubs are walked by DFE/DGE.
        DeduplicateConstantCalls(optimized);

        // Dead Function Elimination (DFE): remove functions that are never reachable
        // from main or any ISR.
        var reachable = ComputeReachableFunctions(optimized);

        // Prune functions unreachable from main / any ISR. Only do this when a "main"
        // root exists, so passes that optimize a function in isolation (no entry point)
        // keep their functions. Edges come from Call and FunctionRef uses, matching the
        // reachability the DGE below already trusts; the per-target backend runs its own
        // call-graph DCE on top, so this is a conservative early prune.
        if (optimized.Functions.Any(f => f.Name == "main"))
            optimized.Functions.RemoveAll(f => !reachable.Contains(f.Name));

        // --- Dead FlashData elimination ---
        // IR generation collects every materialised table -- a constant sequence an
        // expensive loop lowered onto, an interned const[str], an embedded romfs blob --
        // into the main body before reachability is decided. When the function that
        // needed the table is pruned above, its FlashData stays behind with no reader
        // left, and the backend still emits the bytes. A table is live iff a remaining
        // body still names it.
        {
            var fdataNames = new HashSet<string>();
            foreach (var func in optimized.Functions)
            foreach (var instr in func.Body)
                if (instr is FlashData fd) fdataNames.Add(fd.Name);

            if (fdataNames.Count > 0)
            {
                var liveTables = new HashSet<string>();
                foreach (var func in optimized.Functions)
                foreach (var instr in func.Body)
                {
                    switch (instr)
                    {
                        case ArrayLoad al: liveTables.Add(al.ArrayName); break;
                        case ArrayLoadFlash alf: liveTables.Add(alf.ArrayName); break;
                        case ArrayStore ast: liveTables.Add(ast.ArrayName); break;
                    }
                    RegisterUses(instr, val =>
                    {
                        string? n = val switch
                        {
                            Variable v => v.Name,
                            ArrayBase ab => ab.ArrayName,
                            FlashStrAddr fsa => fsa.Name,
                            _ => null,
                        };
                        if (n != null && fdataNames.Contains(n)) liveTables.Add(n);
                    });
                }
                foreach (var func in optimized.Functions)
                    func.Body.RemoveAll(i => i is FlashData fd && !liveTables.Contains(fd.Name));
            }
        }

        // --- Dead Global Elimination (DGE) ---
        // A global is live only if a Variable with that name is referenced
        // (read OR written) inside a reachable function body.  Globals that
        // come from transitively-imported stdlib modules but are never touched
        // by reachable code (e.g. pymcu.exceptions.* when no raise/except is
        // used, _millis_count when millis_init() is never called) are removed
        // so they do not inflate _bssSize and trigger the BSS-zeroing loop.
        {
            var globalVarNames = new HashSet<string>(optimized.Globals.Select(g => g.Name));
            globalVarNames.UnionWith(optimized.GlobalArrays.Keys);

            var referencedGlobals = new HashSet<string>();
            // The subset of referencedGlobals that something READS (or that naked asm
            // names), and the subset written by an instruction that is not a pure
            // definition. A scalar global in neither is write-only: no reachable
            // instruction can observe the value its stores leave, so it is dead too.
            var readGlobals = new HashSet<string>();
            var impureWrites = new HashSet<string>();
            foreach (var func in optimized.Functions.Where(f => reachable.Contains(f.Name)))
            {
                foreach (var instr in func.Body)
                {
                    // Collect all Val uses (reads)
                    RegisterUses(instr, val =>
                    {
                        if (val is Variable v && globalVarNames.Contains(v.Name))
                        {
                            referencedGlobals.Add(v.Name);
                            readGlobals.Add(v.Name);
                        }
                        // ArrayBase (address-of) keeps a global array alive even when it is
                        // only ever passed by address -- e.g. a ZCA SRAM slot whose fields are
                        // written/read through a self pointer inside a factory/method, never by
                        // a direct ArrayStore in this function. (RFC 0001 Model B sret.)
                        else if (val is ArrayBase ab && globalVarNames.Contains(ab.ArrayName))
                            referencedGlobals.Add(ab.ArrayName);
                    });
                    // An array reached only through a SUBSCRIPT is referenced by name on the
                    // load and store instructions, not by any Variable or ArrayBase operand.
                    // Without this it looked unreferenced and dead-global elimination removed
                    // its reservation while leaving the loads and stores in place, so the
                    // program kept using bytes that were no longer reserved and the allocator
                    // handed them to other slots: a module-level `buf: uint8[8]` was silently
                    // overwritten by a temporary and an outlined call's parameter.
                    if (instr is ArrayLoad al && globalVarNames.Contains(al.ArrayName))
                        referencedGlobals.Add(al.ArrayName);
                    if (instr is ArrayStore ast && globalVarNames.Contains(ast.ArrayName))
                        referencedGlobals.Add(ast.ArrayName);

                    // Also capture write destinations (Copy, AugAssign, etc.)
                    var dst = GetDst(instr);
                    if (dst is Variable vDst && globalVarNames.Contains(vDst.Name))
                    {
                        referencedGlobals.Add(vDst.Name);
                        if (!IsPureDefinition(instr)) impureWrites.Add(vDst.Name);
                    }
                    if (instr is Call { TagDst: Variable tagDst } && globalVarNames.Contains(tagDst.Name))
                    {
                        referencedGlobals.Add(tagDst.Name);
                        impureWrites.Add(tagDst.Name);
                    }
                    if (instr is AugAssign { Target: Variable aaDst } && globalVarNames.Contains(aaDst.Name))
                        referencedGlobals.Add(aaDst.Name);

                    // Conservative: if a naked InlineAsm string literally contains
                    // a global's mangled name, keep that global alive.  This handles
                    // rare cases where raw asm references a global by its .equ symbol
                    // name without going through an IR Variable operand.
                    // Note: standard delay-loop asm ("PUSH R24", "DEC R25", etc.)
                    // never contains global variable names, so DGE still fires.
                    if (instr is InlineAsm { Operands: null or { Count: 0 }, Code: var asmStr })
                    {
                        // The asm string references globals two ways: by their full
                        // mangled name, or via a {placeholder} the backend interpolates.
                        // A placeholder uses the BARE name (e.g. {_tick}) while the global
                        // key is module-prefixed (rtos__tick), so also match a global whose
                        // name equals or ends with "_<placeholder>". Missing this dropped
                        // asm-only globals as dead, leaving {_tick} unresolved in the output.
                        var placeholders = new HashSet<string>();
                        foreach (System.Text.RegularExpressions.Match pm in
                                 System.Text.RegularExpressions.Regex.Matches(asmStr, @"\{([A-Za-z_][A-Za-z0-9_]*)\}"))
                            placeholders.Add(pm.Groups[1].Value);

                        foreach (var gName in globalVarNames)
                        {
                            if (asmStr.Contains(gName.Replace('.', '_')))
                            {
                                referencedGlobals.Add(gName);
                                readGlobals.Add(gName);
                                continue;
                            }
                            foreach (var ph in placeholders)
                                if (gName == ph || gName.EndsWith("_" + ph, StringComparison.Ordinal))
                                {
                                    referencedGlobals.Add(gName);
                                    readGlobals.Add(gName);
                                    break;
                                }
                        }
                    }
                }
            }

            var deadGlobals = globalVarNames.Except(referencedGlobals).ToHashSet();

            // Write-only scalar globals: stored by pure definitions and read by nothing
            // (pymcu.arena's arena_high_water when no one calls high_water(), an arena
            // buffer's offset when the buffer is never indexed). A library build or an
            // @export_c entry hands its globals to a caller the IR cannot see, and a
            // GC_REF global is a collector root, so neither is ever dropped this way. pymcu_arena_*
            // stays: RFC 0004 names arena_high_water as readable from the map or a debugger.
            // The stores are purged below.
            var writeOnly = new HashSet<string>();
            if (!program.IsLibrary && !program.Functions.Any(f => f.IsExportC))
                foreach (var g in optimized.Globals)
                    if (referencedGlobals.Contains(g.Name) && !readGlobals.Contains(g.Name)
                        && !impureWrites.Contains(g.Name) && g.Type != DataType.GC_REF
                        && !g.Name.StartsWith("pymcu_arena_", StringComparison.Ordinal)
                        && !optimized.GlobalArrays.ContainsKey(g.Name))
                        writeOnly.Add(g.Name);
            deadGlobals.UnionWith(writeOnly);

            if (deadGlobals.Count > 0)
            {
                optimized.Globals.RemoveAll(g => deadGlobals.Contains(g.Name));
                foreach (var k in deadGlobals.Where(k => optimized.GlobalArrays.ContainsKey(k)).ToList())
                    optimized.GlobalArrays.Remove(k);

                // Purge every instruction that references a dead global from ALL
                // function bodies (reachable and non-reachable alike).  This is
                // necessary so the StackAllocator never sees dead-global Variable
                // names and creates phantom SRAM slots for them — which would
                // otherwise cause spurious .equ symbols in the backend.
                //
                // For reachable functions: the global was never read, so stores
                // to it have no effect and are safe to remove.
                // For non-reachable functions: the whole body is dead code.
                foreach (var func in optimized.Functions)
                {
                    var before = func.Body.Count;
                    func.Body.RemoveAll(instr =>
                    {
                        // Remove any instruction whose sole destination is a dead global.
                        var dst = GetDst(instr);
                        if (dst is Variable dv && deadGlobals.Contains(dv.Name)) return true;
                        if (instr is AugAssign { Target: Variable aav } && deadGlobals.Contains(aav.Name)) return true;
                        // Remove Copy stores to dead globals.
                        if (instr is Copy { Dst: Variable cv } && deadGlobals.Contains(cv.Name)) return true;
                        return false;
                    });
                    if (writeOnly.Count > 0 && func.Body.Count != before)
                        OptimizeFunction(func, globalNames, isrShared, unroll: false);
                }
            }
        }
        // --- End DGE ---

        // --- Devirtualization pass ---
        // Convert VirtualCall nodes to direct Call when static analysis proves
        // the target is unambiguous.  For every current PyMCU program this pass
        // eliminates ALL VirtualCall nodes (Rule 2: instanceClasses always holds
        // the exact concrete type).
        foreach (var func in optimized.Functions)
            DevirtualizeCalls(func, optimized.ClassChildren, optimized.ClassDirectMethods);

        // --- Dead union-tag elimination ---
        // A field's tag byte is minted from static evidence (the class has a write
        // that could store a non-None member), but that evidence lives in methods
        // the program may never emit. When no instruction reads the tag -- no
        // branch, no read, no call argument -- it is a written-only global byte,
        // and the RFC's own guarantee applies: a value whose member is provable at
        // compile time carries no tag. Strip the global and every store to it.
        {
            var readTags = new HashSet<string>();
            foreach (var func in optimized.Functions)
            foreach (var instr in func.Body)
                RegisterUses(instr, v =>
                {
                    if (v is Variable rv && rv.Name.EndsWith("$tag", StringComparison.Ordinal))
                        readTags.Add(rv.Name);
                    else if (v is Temporary rt && rt.Name.EndsWith("$tag", StringComparison.Ordinal))
                        readTags.Add(rt.Name);
                });

            var deadTags = new HashSet<string>(
                optimized.Globals.Select(g => g.Name)
                    .Where(n => n.EndsWith("$tag", StringComparison.Ordinal)
                                && !readTags.Contains(n)
                                && !isrShared.Contains(n)));
            if (deadTags.Count > 0)
            {
                optimized.Globals.RemoveAll(g => deadTags.Contains(g.Name));
                foreach (var func in optimized.Functions)
                {
                    func.Body.RemoveAll(i =>
                        i is Copy dc && dc.Dst is Variable dv && deadTags.Contains(dv.Name));
                    for (int i = 0; i < func.Body.Count; i++)
                        if (func.Body[i] is Call { TagDst: Variable td } cl
                            && deadTags.Contains(td.Name))
                            func.Body[i] = cl with { TagDst = null };
                }

                // A stripped tag's payload is demotable too: the union-field
                // promotion made it module storage before the tag's deadness
                // was provable, but a name every mention of which sits in one
                // function's body homes itself in that frame -- the layout the
                // same field had without a union. A name read or written from
                // two functions keeps its global: frames cannot share a slot.
                var deadPayloads = deadTags.Select(t => t[..^4])
                    .Where(p => !isrShared.Contains(p)).ToList();
                if (deadPayloads.Count > 0)
                {
                    var demotable = new List<string>();
                    foreach (var payload in deadPayloads)
                    {
                        int useFns = 0;
                        foreach (var func in optimized.Functions)
                        {
                            bool hit = false;
                            foreach (var instr in func.Body)
                            {
                                RegisterUses(instr, v => hit |=
                                    (v is Variable uv && uv.Name == payload)
                                    || (v is Temporary ut && ut.Name == payload));
                                RegisterWrites(instr, v => hit |=
                                    (v is Variable wv && wv.Name == payload)
                                    || (v is Temporary wt && wt.Name == payload));
                                if (hit) break;
                            }
                            if (hit && ++useFns > 1) break;
                        }
                        if (useFns <= 1) demotable.Add(payload);
                    }
                    if (demotable.Count > 0)
                        optimized.Globals.RemoveAll(g => demotable.Contains(g.Name));
                }
            }
        }

        // Build vtable specs for VirtualCall nodes that survived devirtualization.
        // In the common case this list is empty (no vtable flash overhead).
        optimized.Vtables = BuildVtableSpecs(optimized);

        // Publish the ISR-shared set for the backend (e.g. AVR GPIOR promotion),
        // keeping only globals that survived DGE.
        var survivingGlobals = new HashSet<string>(optimized.Globals.Select(g => g.Name));
        optimized.IsrSharedGlobals = isrShared.Where(survivingGlobals.Contains).OrderBy(n => n, StringComparer.Ordinal).ToList();

        return optimized;
    }

    // Functions reachable from main, any ISR, or any @export_c entry point.
    // Edges come from Call and from FunctionRef uses, so a function captured as a
    // Callable pointer counts as reached. Internal so the IRGenerator can ask the
    // same question about its just-lowered program (the deferred NEEDS_EXNMSG
    // report keys on it).
    internal static HashSet<string> ComputeReachableFunctions(ProgramIR program)
    {
        var callGraph = new Dictionary<string, HashSet<string>>();
        foreach (var func in program.Functions)
        {
            var callees = new HashSet<string>();
            foreach (var instr in func.Body)
            {
                if (instr is Call call) callees.Add(call.FunctionName);
                RegisterUses(instr, val =>
                {
                    if (val is FunctionRef fref) callees.Add(fref.FunctionName);
                });
            }
            callGraph[func.Name] = callees;
        }

        var reachable = new HashSet<string>();
        var worklist = new Queue<string>();
        void Enqueue(string name)
        {
            if (reachable.Add(name)) worklist.Enqueue(name);
        }

        void Drain()
        {
            while (worklist.Count > 0)
            {
                if (!callGraph.TryGetValue(worklist.Dequeue(), out var callees)) continue;
                foreach (var callee in callees) Enqueue(callee);
            }
        }

        Enqueue("main");
        foreach (var func in program.Functions.Where(f => f.IsInterrupt || f.IsExportC))
            Enqueue(func.Name);
        // Drained BEFORE the __pymcu_exn_tail root below is decided: that decision asks
        // whether a message survives in code the program already reaches, and a function
        // that is itself unreachable (busio.I2C's error helpers when nothing ever builds
        // a busio.I2C) must not count just because it still carries a raise with a
        // message. Counting it would re-root the tail through the back door for every
        // program that merely IMPORTS a module whose unused code happens to raise one.
        Drain();

        // __pymcu_exn_tail is reached only from raw asm the backend emits on the
        // unhandled-exception path -- no IR instruction calls it, so without this
        // root the report's ": <msg>" would be pruned here before codegen sees it.
        //
        // Rooted only when a message actually survives in code the program already
        // reaches, not merely because the function exists: it used to be rooted by name
        // alone, so a raise inside a function nothing calls -- board.py's `from busio
        // import I2C as _board_i2c` pulls in busio.I2C's `_i2c_fail_io`/`_i2c_fail_nodev`,
        // which raise OSError with a message, even though `import board` never calls
        // I2C() -- still paid for the whole report. Measured: blink under CircuitPython's
        // digitalio (which imports pymcu.hal.gpio via `board`) paid 30 bytes of report
        // machinery for a message no reachable raise ever recorded.
        if (ProgramStillRecordsRaiseMessage(program, reachable))
        {
            foreach (var func in program.Functions.Where(f => f.Name == "__pymcu_exn_tail"))
                Enqueue(func.Name);
            Drain();
        }

        return reachable;
    }

    // Whether some function OTHER than the report machinery itself still writes a real
    // exception message: a literal raise stores the flash address of its interned text
    // in __exn_msg (IRGenerator.State.ExceptionMessageVar), and a dynamic one (f-string,
    // concatenation, call) stores a non-zero site id in __exn_site
    // (IRGenerator.State.ExceptionSiteVar). Both names are duplicated here as literals,
    // the same way the AVR backend already names __pymcu_exn_tail as a literal across
    // the repo boundary -- Optimizer.cs cannot see IRGenerator's internal consts without
    // a namespace that collides with the class of the same name.
    //
    // Asked only after OptimizeFunction has run per function (the loop above) AND only
    // about functions the program already reaches WITHOUT the tail (the `reachable` set
    // ComputeReachableFunctions has built so far): a message store sitting in a branch
    // that pass just proved unreachable no longer counts, and neither does one sitting in
    // a whole function nothing calls -- both would just re-root __pymcu_exn_tail through
    // the back door for a message no run of this program can ever produce.
    private static bool ProgramStillRecordsRaiseMessage(ProgramIR program, HashSet<string> reachable)
    {
        const string exceptionMessageVar = "__exn_msg";
        const string exceptionSiteVar = "__exn_site";
        foreach (var func in program.Functions)
        {
            if (!reachable.Contains(func.Name)) continue;
            if (func.Name is "__pymcu_exn_tail" or "__pymcu_print_exn_msg")
                continue;
            foreach (var instr in func.Body)
            {
                if (instr is not Copy c) continue;
                if (c.Dst is Variable { Name: exceptionMessageVar } && c.Src is not Constant { Value: 0 })
                    return true;
                if (c.Dst is Variable { Name: exceptionSiteVar } && c.Src is Constant { Value: not 0 })
                    return true;
            }
        }
        return false;
    }

// Detects a synchronous-call cycle (direct or mutual recursion) in the call graph.
// Only Call edges count: a FunctionRef (a function pointer handed to a scheduler or
// irq registration) is not a synchronous self-call, so callback/RTOS patterns are not
// flagged. Throws RecursionError on the first back edge found.
private static void DetectRecursion(ProgramIR program)
{
    var byName = new Dictionary<string, Function>();
    foreach (var f in program.Functions) byName.TryAdd(f.Name, f);

    var callees = new Dictionary<string, List<string>>();
    foreach (var f in program.Functions)
    {
        var list = new List<string>();
        foreach (var instr in f.Body)
            if (instr is Call c && byName.ContainsKey(c.FunctionName))
                list.Add(c.FunctionName);
        callees[f.Name] = list;
    }

    // DFS three-coloring: 0 = unvisited, 1 = on the current path, 2 = done. The
    // active path is kept so the diagnostic can show the whole cycle (f -> g -> f),
    // which is what makes INDIRECT recursion findable from the message alone.
    var color = new Dictionary<string, int>();
    foreach (var f in program.Functions) color[f.Name] = 0;
    var path = new List<string>();

    void Visit(string u)
    {
        color[u] = 1;
        path.Add(u);
        foreach (var v in callees[u])
        {
            if (color[v] == 1) ReportRecursion(v);   // back edge into the active path
            if (color[v] == 0) Visit(v);
        }
        path.RemoveAt(path.Count - 1);
        color[u] = 2;
    }

    void ReportRecursion(string fn)
    {
        var f = byName[fn];
        string Display(string n) =>
            byName.TryGetValue(n, out var df) && !string.IsNullOrEmpty(df.OriginalName)
                ? df.OriginalName! : n;
        string name = Display(fn);
        int line = 0;
        foreach (var instr in f.Body)
            if (instr is DebugLine dl) { line = dl.Line; break; }
        // Show the cycle: the active path from the first occurrence of fn, closed on fn.
        int start = path.IndexOf(fn);
        string cycle = start >= 0
            ? string.Join(" -> ", path.Skip(start).Select(Display)) + " -> " + name
            : name;
        throw new RecursionError(
            $"recursive call cycle: {cycle}. PyMCU uses a static stack layout " +
            "(no per-call frames), so recursion is not supported — rewrite it as a loop",
            line);
    }

    foreach (var f in program.Functions)
        if (color[f.Name] == 0) Visit(f.Name);
}

private static Function CloneFunction(Function f)
{
    return new Function
    {
        Name = f.Name,
        OriginalName = f.OriginalName,
        Params = [..f.Params],
        ReturnType = f.ReturnType,
        Body = [..f.Body],
        IsInline = f.IsInline,
        IsInterrupt = f.IsInterrupt,
        IsNaked = f.IsNaked,
        InterruptVector = f.InterruptVector,
        CanFail = f.CanFail,
        IsExtern = f.IsExtern,
        IsExportC = f.IsExportC,
        ReturnMembers = f.ReturnMembers,
        TagParams = f.TagParams,
    };
}

    /// <summary>
    /// Computes the module-level scalar globals that are referenced both in ISR
    /// context (an ISR body or any function reachable from one) and in non-ISR
    /// context (main, @export_c entry points, or functions reachable from them
    /// without traversing into an ISR — a FunctionRef passed to an irq()
    /// registration call is not a synchronous call). These globals behave like
    /// C <c>volatile</c>: the optimizer must not cache their value, and backends
    /// may promote single-byte entries to always-volatile storage (AVR GPIORn).
    /// </summary>
    private static HashSet<string> ComputeIsrSharedGlobals(ProgramIR program)
    {
        var globalNames = new HashSet<string>(program.Globals.Select(g => g.Name));
        if (globalNames.Count == 0 || !program.Functions.Any(f => f.IsInterrupt))
            return [];

        var byName = new Dictionary<string, Function>();
        foreach (var f in program.Functions)
            byName.TryAdd(f.Name, f);

        var callGraph = new Dictionary<string, HashSet<string>>();
        foreach (var func in program.Functions)
        {
            var callees = new HashSet<string>();
            foreach (var instr in func.Body)
            {
                if (instr is Call call) callees.Add(call.FunctionName);
                RegisterUses(instr, val =>
                {
                    if (val is FunctionRef fref) callees.Add(fref.FunctionName);
                });
            }
            callGraph[func.Name] = callees;
        }

        HashSet<string> Reach(IEnumerable<string> roots, bool enterIsrs)
        {
            var seen = new HashSet<string>();
            var work = new Queue<string>();
            foreach (var r in roots)
                if (seen.Add(r)) work.Enqueue(r);
            while (work.Count > 0)
            {
                if (!callGraph.TryGetValue(work.Dequeue(), out var callees)) continue;
                foreach (var c in callees)
                {
                    if (!enterIsrs && byName.TryGetValue(c, out var cf) && cf.IsInterrupt) continue;
                    if (seen.Add(c)) work.Enqueue(c);
                }
            }
            return seen;
        }

        var isrFns = Reach(
            program.Functions.Where(f => f.IsInterrupt).Select(f => f.Name),
            enterIsrs: true);
        var mainFns = Reach(
            program.Functions.Where(f => !f.IsInterrupt && (f.Name == "main" || f.IsExportC)).Select(f => f.Name),
            enterIsrs: false);

        HashSet<string> RefsIn(HashSet<string> fns)
        {
            var refs = new HashSet<string>();
            foreach (var func in program.Functions.Where(f => fns.Contains(f.Name)))
                foreach (var instr in func.Body)
                {
                    RegisterUses(instr, val =>
                    {
                        if (val is Variable v && globalNames.Contains(v.Name)) refs.Add(v.Name);
                    });
                    if (GetDst(instr) is Variable d && globalNames.Contains(d.Name)) refs.Add(d.Name);
                }
            return refs;
        }

        var shared = RefsIn(isrFns);
        shared.IntersectWith(RefsIn(mainFns));
        return shared;
    }

    // `unroll: false` is for a function that already went through this once. Unrolling is a
    // size decision made on the first look at a loop; taking it again after later passes
    // reshaped the body unrolled loops the first run had judged too heavy.
    private static void OptimizeFunction(Function func, HashSet<string>? globalNames = null, HashSet<string>? volatileNames = null, bool unroll = true)
    {
        for (var i = 0; i < 10; ++i)
        {
            RemoveRedundantControlFlow(func);
            PropagateCopies(func, globalNames, volatileNames);
            PropagateVarCopies(func, globalNames);
            FoldConstants(func);
            EliminateRedundantMasks(func);
            EliminateRedundantArrayLoads(func, volatileNames);
            EliminateLocalDeadStores(func, globalNames);
            EliminateDeadVariableStores(func, globalNames);
            CoalesceInstructions(func);

            var cfg = BuildCfg(func);
            EliminateDeadCodeCfg(cfg);

            func.Body = cfg.Blocks.SelectMany(b => b.Instructions).ToList();
        }

        if (unroll && UnrollConstantLoops(func))
        {
            for (var i = 0; i < 10; ++i)
            {
                PropagateCopies(func, globalNames, volatileNames);
                FoldConstants(func);
                EliminateDeadVariableStores(func, globalNames);
                CoalesceInstructions(func);
                var cfg2 = BuildCfg(func);
                EliminateDeadCodeCfg(cfg2);
                func.Body = cfg2.Blocks.SelectMany(b => b.Instructions).ToList();
            }
        }

        CollapseBoolJumps(func);
        CollapseBitChecks(func);

        var finalCfg = BuildCfg(func);
        EliminateDeadCodeCfg(finalCfg);
        func.Body = finalCfg.Blocks.SelectMany(b => b.Instructions).ToList();

        ClearDeadGcRootSlots(func, globalNames);
        ClearExpansionEndRoots(func);
    }

    /// <summary>
    /// An inline expansion's locals die when the expansion does: the prefix is
    /// reused by the next call at the same depth, and nothing inside the
    /// finished body can run again. Function-scope rooting keeps every object
    /// its slots last held reachable until the OUTER function returns anyway,
    /// so `d.decode_bits(p); d.decode_bits(p)` carries call 1's ~1KB working
    /// set through call 2's allocations and OOMs on real work.
    ///
    /// Clear each expansion's rooted slots at its end marker. The caller's
    /// result copy-out reads some of them AFTER the marker (a namedtuple
    /// return's field slots, a `x = f()` that names the field directly), so a
    /// slot read between the marker and the next marker is exempt -- it is
    /// still live. Everything else gets a `Copy(0, slot)` right after the
    /// marker; the next galloc then collects the dead objects.
    ///
    /// Marker pairing is by stack depth: the expansion at depth d owns the
    /// `inline{d}.` prefix, and only its own expansion writes depth-d slots
    /// inside its region (nested calls are deeper). Runs after
    /// ClearDeadGcRootSlots so a var already cleared at its last in-region
    /// mention simply gets a redundant zero here.
    /// </summary>
    private static void ClearExpansionEndRoots(Function func)
    {
        var body = func.Body;
        var nextMarker = new int[body.Count];
        int nm = body.Count;
        for (int i = body.Count - 1; i >= 0; i--)
        {
            nextMarker[i] = nm;
            if (body[i] is InlineExpansionMarker) nm = i;
        }

        var inserts = new List<(int pos, Val dst)>();
        var stack = new Stack<(int beg, int depth)>();
        int depth = 0;
        for (int i = 0; i < body.Count; i++)
        {
            if (body[i] is not InlineExpansionMarker) continue;
            if (((InlineExpansionMarker)body[i]).IsEnd)
            {
                if (stack.Count == 0) break;
                var (beg, d) = stack.Pop();
                depth--;
                string prefix = $"inline{d}.";

                // Slots this expansion wrote. Only Variables carry the
                // inlineN prefix; result temps are caller-side `tmp_*`.
                var slots = new HashSet<string>();
                for (int j = beg + 1; j < i; j++)
                    RegisterWrites(body[j], v =>
                    {
                        if (v is Variable vv
                            && vv.Type == DataType.GC_REF
                            && vv.Name.StartsWith(prefix, StringComparison.Ordinal))
                            slots.Add(vv.Name);
                    });
                if (slots.Count == 0) continue;

                // Result carriers: a slot the caller still reads before it is
                // next written is live -- the result copy-out (or a `x = f()`
                // naming the field) escapes the expansion's end. A write
                // first means the next use-cycle already overwrote it, so the
                // question for that slot is settled either way.
                var pending = new HashSet<string>(slots);
                for (int j = i + 1; j < body.Count && pending.Count > 0; j++)
                {
                    var ins = body[j];
                    RegisterUses(ins, v =>
                    {
                        if (v is Variable vv && pending.Remove(vv.Name))
                            slots.Remove(vv.Name);
                    });
                    if (pending.Count == 0) break;
                    RegisterWrites(ins, v =>
                    {
                        if (v is Variable vv) pending.Remove(vv.Name);
                    });
                }
                foreach (var slotName in slots)
                    inserts.Add((i + 1, new Variable(slotName, DataType.GC_REF)));
            }
            else
            {
                depth++;
                stack.Push((i, depth));
            }
        }
        if (inserts.Count == 0) return;

        inserts.Sort(static (a, b) => a.pos.CompareTo(b.pos));
        var merged = new List<Instruction>(body.Count + inserts.Count);
        int n = 0;
        for (int i = 0; i <= body.Count; i++)
        {
            while (n < inserts.Count && inserts[n].pos == i)
                merged.Add(new Copy(new Constant(0), inserts[n++].dst));
            if (i < body.Count) merged.Add(body[i]);
        }
        func.Body = merged;
    }

    /// <summary>
    /// A rooted slot keeps whatever object it last held reachable until the
    /// function returns -- the shadow stack has no scoped-pop -- so a call to a
    /// heap-heavy helper leaves its whole working set live for the rest of the
    /// CALLER's extent. Two sequential calls then OOM on real work, not on any
    /// object still in use: an inlined decode_bits retains ~1KB of dead
    /// intermediates and the second call's first copy has nowhere to go.
    ///
    /// Clear each rooted local's slot once its last mention has passed. The GC
    /// then collects the dead object at the next galloc; the slot itself stays
    /// rooted (a null root marks nothing). Globals are excluded -- their last
    /// mention in one function says nothing about the next.
    ///
    /// Runs last: the clearing stores would themselves look dead to the passes
    /// above (the slot is never read again), so they are appended after them.
    /// </summary>
    private static void ClearDeadGcRootSlots(Function func, HashSet<string>? globalNames)
    {
        var rooted = new HashSet<string>();
        foreach (var ins in func.Body)
            if (ins is GcRoot gr)
            {
                string? rn = gr.Var switch
                { Variable v => v.Name, Temporary t => t.Name, _ => null };
                if (rn != null && !(globalNames?.Contains(rn) ?? false)) rooted.Add(rn);
            }
        if (rooted.Count == 0) return;

        var labelAt = new Dictionary<string, int>();
        for (int i = 0; i < func.Body.Count; i++)
            if (func.Body[i] is Label lb) labelAt[lb.Name] = i;

        // Backward jumps bound loop bodies. A clear placed inside one would run
        // every iteration -- and kill a variable still carried around the
        // back-edge -- so clears always move to after the outermost enclosing
        // back-edge instead.
        var loops = new List<(int head, int tail)>();
        for (int i = 0; i < func.Body.Count; i++)
            if (JumpTargetOf(func.Body[i]) is string t && labelAt.TryGetValue(t, out var h) && h < i)
                loops.Add((h, i));

        // Last real mention per rooted var. GcRoot/GcUnroot are GC bookkeeping,
        // not data flow -- counting them would pin every last-use at the
        // epilogue and clear nothing. Write positions count too: a var written
        // but never read (an exception-path message tuple, say) still holds an
        // object worth releasing.
        var lastUse = new Dictionary<string, (Val v, int pos)>();
        for (int i = 0; i < func.Body.Count; i++)
        {
            if (func.Body[i] is GcRoot or GcUnroot) continue;
            RegisterUses(func.Body[i], v =>
            {
                if (v switch { Variable vv => vv.Name, Temporary tt => tt.Name, _ => null }
                        is { } n && rooted.Contains(n))
                    lastUse[n] = (v, i);
            });
            RegisterWrites(func.Body[i], v =>
            {
                if (v switch { Variable vv => vv.Name, Temporary tt => tt.Name, _ => null }
                        is { } n && rooted.Contains(n))
                    lastUse[n] = (v, i);
            });
        }

        var inserts = new List<(int pos, Val dst)>();
        foreach (var (v, use) in lastUse.Values)
        {
            int pos = use + 1;
            bool moved = true;
            while (moved)
            {
                moved = false;
                foreach (var (head, tail) in loops)
                    if (pos > head && pos <= tail) { pos = tail + 1; moved = true; }
            }
            Val dst = v switch
            {
                Variable vv => new Variable(vv.Name, DataType.GC_REF),
                Temporary tt => new Temporary(tt.Name, DataType.GC_REF),
                _ => v,
            };
            inserts.Add((pos, dst));
        }
        if (inserts.Count == 0) return;

        inserts.Sort(static (a, b) => a.pos.CompareTo(b.pos));
        var body = new List<Instruction>(func.Body.Count + inserts.Count);
        int n = 0;
        for (int i = 0; i <= func.Body.Count; i++)
        {
            while (n < inserts.Count && inserts[n].pos == i)
                body.Add(new Copy(new Constant(0), inserts[n++].dst));
            if (i < func.Body.Count) body.Add(func.Body[i]);
        }
        func.Body = body;
    }

    /// <summary>
    /// The write-side operand census matching RegisterUses: every Val an
    /// instruction stores into. Read-modify-write targets (AugAssign, bit ops)
    /// are already counted as uses and are not repeated here.
    /// </summary>
    private static void RegisterWrites(Instruction instr, Action<Val> register)
    {
        switch (instr)
        {
            case Copy c: register(c.Dst); break;
            case Unary u: register(u.Dst); break;
            case Binary b: register(b.Dst); break;
            case Bitcast bc: register(bc.Dst); break;
            case BitCheck bck: register(bck.Dst); break;
            case Call cl:
                register(cl.Dst);
                if (cl.TagDst != null) register(cl.TagDst);
                break;
            case IndirectCall ic: register(ic.Dst); break;
            case LoadIndirect li: register(li.Dst); break;
            case ArrayLoad al: register(al.Dst); break;
            case ArrayLoadFlash alf: register(alf.Dst); break;
            case FlashLoadPtr flp: register(flp.Dst); break;
            case BytearrayLoad bld: register(bld.Dst); break;
            case GcAlloc ga: register(ga.Dst); break;
        }
    }

    /// <summary>
    /// Removes Copy instructions whose destination is a Variable that is never
    /// read anywhere in the function body. This catches dead stores that arise
    /// from @inline expansion (e.g. compiler-generated bit-number temporaries
    /// like "main.led__bit") after PropagateCopies has replaced all reads with
    /// the folded constant.
    ///
    /// Only Copy-to-Variable is considered: MemoryAddress targets represent
    /// hardware I/O and must never be removed. AugAssign targets appear as
    /// uses in RegisterUses so they are never mistakenly eliminated.
    /// </summary>
    private static void EliminateDeadVariableStores(Function func, HashSet<string>? globalNames = null)
    {
        var readVars = new HashSet<string>();
        foreach (var instr in func.Body)
            RegisterUses(instr, v => { if (v is Variable vr) readVars.Add(vr.Name); });

        // If the function contains inline asm with no IR operands, float results may be
        // read via the AVR register convention (R22:R25) without any IR-level use.
        // Conservatively keep all Copy-to-Variable instructions whose source is a float
        // Temporary so that the preceding float computation (CALL __mulsf3 etc.) is not
        // eliminated by the subsequent dead-code pass.
        bool hasNakedAsm = func.Body.Any(i => i is InlineAsm { Operands: null or { Count: 0 } });

        func.Body = func.Body
            .Where(instr =>
            {
                if (instr is not Copy { Dst: Variable vDst }) return true;
                if (readVars.Contains(vDst.Name)) return true;
                if (hasNakedAsm && instr is Copy { Src: Temporary { Type: DataType.FLOAT } }) return true;
                // Never eliminate stores to FUNCREF variables — function pointer assignments
                // are observable side effects read by asm or cross-function via SRAM.
                if (instr is Copy cp2 && cp2.Dst is Variable dv2 && dv2.Type == DataType.FUNCREF)
                    return true;
                // Never eliminate stores to module-level globals — they are observable
                // side effects read by other functions in the program (e.g. randomSeed
                // writing to _state which is read by random()).
                if (globalNames != null && globalNames.Contains(vDst.Name)) return true;
                return false;
            })
            .ToList();
    }

    // Removes "Jump L" immediately followed by "Label L" (a jump to the next
    // instruction is a no-op) and then drops labels that no branch targets. The
    // @inline expander leaves dead skip-jumps from statically-taken `if`s (e.g.
    // move_to's `if row == 1` when row is constant), which split a straight-line
    // computation into separate basic blocks; PropagateCopies conservatively
    // clears variable constants at every Label, so the split blocks the constant
    // folding that would otherwise collapse the whole inline-expanded chain.
    // Merging the blocks lets the linear propagation flow across.
    private static void RemoveRedundantControlFlow(Function func)
    {
        var body = func.Body;

        // 1. Jump-to-next removal (skip over interleaved debug lines).
        for (int i = 0; i < body.Count; i++)
        {
            if (body[i] is not Jump j) continue;
            int k = i + 1;
            while (k < body.Count && body[k] is DebugLine) k++;
            if (k < body.Count && body[k] is Label lab && lab.Name == j.Target)
            {
                body.RemoveAt(i);
                i--;
            }
        }

        // 2. Drop labels no remaining branch / error-edge targets. Collect every
        //    label reference: jumps (incl. JumpIfBit*) and BranchOnError edges.
        var targets = new HashSet<string>();
        foreach (var instr in body)
        {
            if (JumpTargetOf(instr) is string t) targets.Add(t);
            if (instr is BranchOnError boe) targets.Add(boe.ErrorLabel);
            // A locally-caught `raise` (SignalError with a CatchLabel) jumps to the catch
            // dispatcher. Without counting it, a try whose body has no Call (so no BranchOnError
            // edge) — e.g. `try: raise X` or `try: x // y` — would drop the catch label here and
            // leave a dangling jump (link error: undefined reference).
            if (instr is SignalError { CatchLabel: { } cl }) targets.Add(cl);
        }
        body.RemoveAll(instr => instr is Label l && !targets.Contains(l.Name));
    }

    // Known-bits (masked-value) analysis that removes a redundant `x & m` when x's
    // value already has every bit outside m clear. The @inline driver composition
    // produces these constantly: _byte passes `val & 0xF0` into _nibble, which does
    // `(nib & 0xF0) | ...` -> `(val & 0xF0) & 0xF0`. Constant folding can't touch it
    // because val is a runtime char; a C compiler eliminates it via known-bits.
    // Linear, per-basic-block (facts cleared at every label join); soundness rests
    // on tracking an over-approximation of possibly-set bits and only rewriting an
    // AND that provably removes nothing.
    private static void EliminateRedundantMasks(Function func)
    {
        const long ALL = 0xFFFFFFFFL;
        var bits = new Dictionary<string, long>();   // name -> possibly-set bits

        long WidthMask(DataType t) => t switch
        {
            DataType.UINT8 or DataType.INT8 => 0xFF,
            DataType.UINT16 or DataType.INT16 => 0xFFFF,
            _ => ALL,
        };
        long Bits(Val v) => v switch
        {
            Constant c => (uint)c.Value,
            Variable va => bits.TryGetValue(va.Name, out var m) ? m : ALL,
            Temporary t => bits.TryGetValue(t.Name, out var m) ? m : ALL,
            _ => ALL,
        };
        void Set(Val? dst, long m)
        {
            if (NameOf(dst) is string n) bits[n] = m & WidthMask(GetDataType(dst!));
        }
        void Clear(Val? dst) { if (NameOf(dst) is string n) bits.Remove(n); }

        for (int i = 0; i < func.Body.Count; i++)
        {
            switch (func.Body[i])
            {
                case Label:
                case Call { Args: var a } when a.Any(x => x is ArrayBase):
                    bits.Clear();
                    break;
                case Copy c: Set(c.Dst, Bits(c.Src)); break;
                case Binary b:
                {
                    // Redundant mask: `x & c` (c constant) where x's bits are a subset of c.
                    if (b.Op == BinaryOp.BitAnd && (b.Src1 is Constant || b.Src2 is Constant))
                    {
                        bool leftC = b.Src1 is Constant;
                        long c = (uint)((Constant)(leftC ? b.Src1 : b.Src2)).Value;
                        Val x = leftC ? b.Src2 : b.Src1;
                        long xm = Bits(x);
                        if ((xm & ~c) == 0) { func.Body[i] = new Copy(x, b.Dst); Set(b.Dst, xm); break; }
                        Set(b.Dst, xm & c);
                        break;
                    }
                    long bm = b.Op switch
                    {
                        BinaryOp.BitOr => Bits(b.Src1) | Bits(b.Src2),
                        BinaryOp.BitXor => Bits(b.Src1) | Bits(b.Src2),
                        BinaryOp.BitAnd => Bits(b.Src1) & Bits(b.Src2),
                        BinaryOp.LShift when b.Src2 is Constant s => Bits(b.Src1) << s.Value,
                        BinaryOp.RShift when b.Src2 is Constant s => Bits(b.Src1) >> s.Value,
                        _ => ALL,
                    };
                    Set(b.Dst, bm);
                    break;
                }
                case AugAssign aa: Clear(aa.Target); break;
                case BitSet bs: Clear(bs.Target); break;
                case BitClear bc: Clear(bc.Target); break;
                case BitWrite bw: Clear(bw.Target); break;
                case InlineAsm { Operands: not null } ia:
                    foreach (var op in ia.Operands) Clear(op);
                    break;
                default:
                    if (GetDst(func.Body[i]) is Val d) Set(d, ALL);
                    break;
            }
        }
    }

    // Local dead-store elimination: a pure store to a local that is overwritten
    // later in the same basic block before any read is dead. The @inline expander
    // reuses names across sibling expansions (e.g. the two `nib`/`base` of _byte's
    // two _nibble calls), so the first write is dead every iteration — but the
    // global "never read" DCE keeps it because the name *is* read after the later
    // write. Once a value is overwritten within the block it cannot reach a
    // successor, so no live-out analysis is needed.
    private static void EliminateLocalDeadStores(Function func, HashSet<string>? globalNames)
    {
        bool IsGlobal(string n) => globalNames != null && globalNames.Contains(n);
        var remove = new HashSet<int>();
        var pending = new Dictionary<string, int>();   // local -> index of its unread pure store

        void KillRead(Val v) { if (NameOf(v) is string n) pending.Remove(n); }

        for (int i = 0; i < func.Body.Count; i++)
        {
            var instr = func.Body[i];
            // Any control transfer ends the straight-line segment: a pending store
            // may be read at a branch target (or after a backward edge), so it is
            // NOT dead. Clearing here — not only at labels — keeps the pass sound
            // when a conditional jump sits between two writes of the same name.
            if (instr is Label or Jump or Return
                or BranchOnError or SignalError or SignalSuccess
                || JumpTargetOf(instr) != null)
            {
                pending.Clear();
                continue;
            }

            // Reads consume any pending store of the read name.
            RegisterUses(instr, KillRead);
            // In-place ops read their target too.
            switch (instr)
            {
                case AugAssign aa: KillRead(aa.Target); break;
                case BitSet bs: KillRead(bs.Target); break;
                case BitClear bc: KillRead(bc.Target); break;
                case BitWrite bw: KillRead(bw.Target); break;
            }

            // Definitions.
            bool pure = instr is Copy or Binary or Unary or Bitcast;
            if (NameOf(GetDst(instr)) is string d && !IsGlobal(d))
            {
                if (pending.TryGetValue(d, out int prev)) remove.Add(prev);  // overwritten unread
                if (pure) pending[d] = i; else pending.Remove(d);
            }
        }

        if (remove.Count == 0) return;
        var kept = new List<Instruction>(func.Body.Count);
        for (int i = 0; i < func.Body.Count; i++)
            if (!remove.Contains(i)) kept.Add(func.Body[i]);
        func.Body = kept;
    }

    private static int? GetConstant(Val val) => val is Constant c ? c.Value : null;

    /// <summary>
    /// The operations whose answer depends on reading a 32-bit pattern as signed or unsigned
    /// (`>>`, the divisions, the comparisons), folded on the unsigned reading when the pattern
    /// stands for a uint32: a result declared uint32, or a constant marked Unsigned. Folding
    /// the int reading made `0xFFFFFFFF >> 24` -1 and `0x80000000 // 2` negative. Null for
    /// every other case, which the int fold below keeps answering.
    /// </summary>
    private static Constant? FoldUnsigned32(Binary b, int v1, int v2)
    {
        bool u1 = b.Src1 is Constant { Unsigned: true }, u2 = b.Src2 is Constant { Unsigned: true };
        bool dstU32 = GetDataType(b.Dst) == DataType.UINT32;
        switch (b.Op)
        {
            case BinaryOp.RShift when (dstU32 || u1) && v2 is >= 0 and < 32:
                return Constant.Of((long)(uint)v1 >> v2);
            case BinaryOp.Div or BinaryOp.FloorDiv when (dstU32 || u1 || u2) && v2 != 0:
                if (!(dstU32 || (u1 || v1 >= 0) && (u2 || v2 > 0))) return null;
                return Constant.Of((long)(uint)v1 / (uint)v2);
            case BinaryOp.Mod when (dstU32 || u1 || u2) && v2 != 0:
                if (!(dstU32 || (u1 || v1 >= 0) && (u2 || v2 > 0))) return null;
                return Constant.Of((long)(uint)v1 % (uint)v2);
            case BinaryOp.Equal or BinaryOp.NotEqual or BinaryOp.LessThan or BinaryOp.LessEqual
                or BinaryOp.GreaterThan or BinaryOp.GreaterEqual when u1 || u2:
            {
                long a = u1 ? (uint)v1 : v1, c = u2 ? (uint)v2 : v2;
                bool r = b.Op switch
                {
                    BinaryOp.Equal => a == c, BinaryOp.NotEqual => a != c,
                    BinaryOp.LessThan => a < c, BinaryOp.LessEqual => a <= c,
                    BinaryOp.GreaterThan => a > c, _ => a >= c,
                };
                return new Constant(r ? 1 : 0);
            }
            default: return null;
        }
    }

    // Algebraic identities for a Binary with exactly one constant operand. These
    // collapse the redundant masking/OR-ing the @inline driver expansions emit on
    // runtime values (e.g. (c & 0xF0) | 0 | _BL in the LCD nibble path), which
    // constant folding cannot touch because the other operand is not constant.
    // Returns a replacement Copy, or null when no identity applies.
    private static Instruction? SimplifyBinary(Binary b)
    {
        bool leftConst = b.Src1 is Constant;
        bool rightConst = b.Src2 is Constant;
        if (leftConst == rightConst) return null;          // need exactly one constant
        int k = (leftConst ? (Constant)b.Src1 : (Constant)b.Src2).Value;
        Val other = leftConst ? b.Src2 : b.Src1;

        Instruction Keep() => new Copy(other, b.Dst);
        Instruction Zero() => new Copy(new Constant(0), b.Dst);

        // Full-width mask for the destination type (an AND with it is identity).
        DataType dt = GetDataType(b.Dst);
        int fullMask = dt switch { DataType.UINT8 or DataType.INT8 => 0xFF,
                                   DataType.UINT16 or DataType.INT16 => 0xFFFF, _ => -1 };

        // Several rewrites below are integer identities and integer identities only. A
        // float's bit pattern is not its magnitude, so halving it is not a shift, and its
        // floored division by 1 is not itself. Applied to a float they were:
        //
        //   x * 2^n  -> x << n      reached AvrCodeGen as a float LShift, which it refuses
        //   x // 2^n -> x >> n      same, as a float RShift        (pymcu-avr#5)
        //   x %  2^n -> x & (2^n-1) same, as a float BitAnd
        //   x // 1   -> x           3.5 // 1 printed 3.5, not 3.0  (PyMCU#128)
        //   x %  1   -> 0           3.5 %  1 printed 0.0, not 0.5
        //
        // The last two are the ones that mattered: no diagnostic, just a different number.
        // The constant here is an integer literal, so the float may sit on either side of
        // the operator; the destination and the non-constant operand are both checked.
        bool isFloat = dt == DataType.FLOAT || GetDataType(other) == DataType.FLOAT;

        switch (b.Op)
        {
            // Commutative: the constant may be on either side.
            case BinaryOp.Add when k == 0: return Keep();
            case BinaryOp.BitOr when k == 0: return Keep();
            case BinaryOp.BitXor when k == 0: return Keep();
            case BinaryOp.Mul when k == 1: return Keep();
            case BinaryOp.Mul when k == 0: return Zero();
            // Strength-reduce a power-of-two multiply to a shift: x * 2^n -> x << n.
            // The backend lowers a constant shift to byte moves for multiples of 8
            // (e.g. hi * 256 in the ADC read becomes a high-byte placement instead
            // of a 16-bit MUL chain).
            case BinaryOp.Mul when !isFloat && k > 1 && (k & (k - 1)) == 0:
                return new Binary(BinaryOp.LShift, other, new Constant(System.Numerics.BitOperations.TrailingZeroCount(k)), b.Dst);
            case BinaryOp.BitAnd when k == 0: return Zero();
            case BinaryOp.BitAnd when fullMask >= 0 && (k & fullMask) == fullMask: return Keep();
            // Strength-reduce power-of-two floored division and modulo. PyMCU's // and %
            // are FLOORED (Python semantics), which shift/mask implement exactly for
            // signed AND unsigned operands when the divisor is a positive power of two:
            // the arithmetic right shift rounds toward -inf and x & (2^n - 1) is the
            // non-negative residue -- both ARE the floored results. Dropping the divide
            // also un-links the software division runtime when nothing else divides.
            case BinaryOp.FloorDiv when !isFloat && rightConst && k == 1: return Keep();
            case BinaryOp.FloorDiv when !isFloat && rightConst && k > 1 && (k & (k - 1)) == 0:
                return new Binary(BinaryOp.RShift, other,
                    new Constant(System.Numerics.BitOperations.TrailingZeroCount(k)), b.Dst);
            case BinaryOp.Mod when !isFloat && rightConst && k == 1: return Zero();
            case BinaryOp.Mod when !isFloat && rightConst && k > 1 && (k & (k - 1)) == 0:
                return new Binary(BinaryOp.BitAnd, other, new Constant(k - 1), b.Dst);
            // Non-commutative: identity only when the constant is the right operand.
            case BinaryOp.Sub when rightConst && k == 0: return Keep();
            case BinaryOp.LShift when rightConst && k == 0: return Keep();
            case BinaryOp.RShift when rightConst && k == 0: return Keep();
            default: return null;
        }
    }

    private static void FoldConstants(Function func)
    {
        int curLine = 0;
        for (var i = 0; i < func.Body.Count; ++i)
        {
            var instr = func.Body[i];
            if (instr is DebugLine dbg) curLine = dbg.Line;
            switch (instr)
            {
                case Binary binary:
                {
                    var c1 = GetConstant(binary.Src1);
                    var c2 = GetConstant(binary.Src2);
                    if (c1.HasValue && c2.HasValue
                        && FoldUnsigned32(binary, c1.Value, c2.Value) is { } u32)
                    {
                        func.Body[i] = new Copy(u32, binary.Dst);
                    }
                    else if (c1.HasValue && c2.HasValue)
                    {
                        var result = 0;
                        var foldable = true;
                        switch (binary.Op)
                        {
                            case BinaryOp.Add: result = c1.Value + c2.Value; break;
                            case BinaryOp.Sub: result = c1.Value - c2.Value; break;
                            case BinaryOp.Mul: result = c1.Value * c2.Value; break;
                            // Division/modulo by a divisor that constant propagation has
                            // proven to be zero is a guaranteed fault. VisitBinary catches
                            // literal `x / 0`, but a zero that only becomes visible here
                            // (a folded local/param, e.g. `z = 0; x // z`) would otherwise be
                            // left as a runtime Binary with a const-0 divisor and miscompile.
                            case BinaryOp.Div or BinaryOp.FloorDiv or BinaryOp.Mod when c2.Value == 0:
                                throw new ValueError("integer division or modulo by zero",
                                    curLine > 0 ? curLine : 1);
                            // The three below divide in long, not int. C# throws
                            // OverflowException on int.MinValue / -1 and on int.MinValue % -1,
                            // the two cases whose true quotient is 2147483648 and so does not
                            // fit the int it is being computed in. Unhandled, it reached the
                            // user as `InternalCompilerError: OverflowException` at line 1:1
                            // (#223). int8 and int16 never hit it: their quotients, 128 and
                            // 32768, fit an int and then wrap correctly in WrapToType below.
                            //
                            // long is wide enough for every int pair (its own MinValue / -1 is
                            // unreachable from int operands), and WrapToType already narrows to
                            // the declared width, which is what makes the folded answer agree
                            // with the executed one: int32 MIN // -1 wraps back to MIN, and
                            // MIN % -1 is 0, both measured on hardware.
                            case BinaryOp.Div:
                                result = unchecked((int)((long)c1.Value / c2.Value));
                                break;
                            case BinaryOp.FloorDiv:
                            {
                                long q = (long)c1.Value / c2.Value;
                                if ((c1.Value ^ c2.Value) < 0 && q * c2.Value != c1.Value) q--;
                                result = unchecked((int)q);
                                break;
                            }
                            case BinaryOp.Mod:
                            {
                                // Python's % follows the sign of the divisor (floor-mod),
                                // not C#'s truncating remainder which follows the dividend.
                                // Mirror the FloorDiv adjustment above so -7 % 2 folds to 1,
                                // not -1. (For non-negative operands — all unsigned values —
                                // the adjustment never triggers.)
                                long r = (long)c1.Value % c2.Value;
                                if (r != 0 && (r < 0) != (c2.Value < 0)) r += c2.Value;
                                result = unchecked((int)r);
                                break;
                            }
                            case BinaryOp.Equal: result = c1.Value == c2.Value ? 1 : 0; break;
                            case BinaryOp.NotEqual: result = c1.Value != c2.Value ? 1 : 0; break;
                            case BinaryOp.LessThan: result = c1.Value < c2.Value ? 1 : 0; break;
                            case BinaryOp.LessEqual: result = c1.Value <= c2.Value ? 1 : 0; break;
                            case BinaryOp.GreaterThan: result = c1.Value > c2.Value ? 1 : 0; break;
                            case BinaryOp.GreaterEqual: result = c1.Value >= c2.Value ? 1 : 0; break;
                            case BinaryOp.BitAnd: result = c1.Value & c2.Value; break;
                            case BinaryOp.BitOr: result = c1.Value | c2.Value; break;
                            case BinaryOp.BitXor: result = c1.Value ^ c2.Value; break;
                            case BinaryOp.LShift: result = c1.Value << c2.Value; break;
                            case BinaryOp.RShift: result = c1.Value >> c2.Value; break;
                            default: foldable = false; break;
                        }

                        if (foldable)
                        {
                            var dstType = GetDataType(binary.Dst);
                            if (dstType != DataType.UNKNOWN) result = WrapToType(result, dstType);
                            func.Body[i] = new Copy(new Constant(result), binary.Dst);
                        }
                    }
                    else if (SimplifyBinary(binary) is Instruction simplified)
                    {
                        func.Body[i] = simplified;
                    }

                    break;
                }
                case JumpIfEqual je:
                {
                    var c1 = GetConstant(je.Src1);
                    var c2 = GetConstant(je.Src2);
                    if (c1.HasValue && c2.HasValue)
                    {
                        if (c1.Value == c2.Value) func.Body[i] = new Jump(je.Target);
                        else func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                    }
                    break;
                }
                case JumpIfNotEqual jne:
                {
                    var c1 = GetConstant(jne.Src1);
                    var c2 = GetConstant(jne.Src2);
                    if (c1.HasValue && c2.HasValue)
                    {
                        if (c1.Value != c2.Value) func.Body[i] = new Jump(jne.Target);
                        else func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                    }
                    break;
                }
                case JumpIfLessThan jlt:
                {
                    var c1 = GetConstant(jlt.Src1);
                    var c2 = GetConstant(jlt.Src2);
                    if (c1.HasValue && c2.HasValue)
                    {
                        if (c1.Value < c2.Value) func.Body[i] = new Jump(jlt.Target);
                        else func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                    }
                    break;
                }
                case JumpIfLessOrEqual jle:
                {
                    var c1 = GetConstant(jle.Src1);
                    var c2 = GetConstant(jle.Src2);
                    if (c1.HasValue && c2.HasValue)
                    {
                        if (c1.Value <= c2.Value) func.Body[i] = new Jump(jle.Target);
                        else func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                    }
                    break;
                }
                case JumpIfGreaterThan jgt:
                {
                    var c1 = GetConstant(jgt.Src1);
                    var c2 = GetConstant(jgt.Src2);
                    if (c1.HasValue && c2.HasValue)
                    {
                        if (c1.Value > c2.Value) func.Body[i] = new Jump(jgt.Target);
                        else func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                    }
                    break;
                }
                case JumpIfGreaterOrEqual jge:
                {
                    var c1 = GetConstant(jge.Src1);
                    var c2 = GetConstant(jge.Src2);
                    if (c1.HasValue && c2.HasValue)
                    {
                        if (c1.Value >= c2.Value) func.Body[i] = new Jump(jge.Target);
                        else func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                    }
                    break;
                }
                case JumpIfZero jz:
                {
                    var c1 = GetConstant(jz.Condition);
                    if (c1.HasValue)
                    {
                        if (c1.Value == 0) func.Body[i] = new Jump(jz.Target);
                        else func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                    }
                    break;
                }
                case JumpIfNotZero jnz:
                {
                    var c1 = GetConstant(jnz.Condition);
                    if (c1.HasValue)
                    {
                        if (c1.Value != 0) func.Body[i] = new Jump(jnz.Target);
                        else
                        {
                            // The runtime divide/modulo zero-guard is JumpIfNotZero(divisor, ok)
                            // followed by SignalError(ZeroDivisionError). If the divisor proved to
                            // be 0 here, the guard would always fault at runtime — but a provably-
                            // zero divisor is better caught at compile time (same diagnostic as the
                            // literal `x // 0`), so report it instead of leaving the dead guard.
                            int n = i + 1;
                            while (n < func.Body.Count && func.Body[n] is DebugLine) n++;
                            if (n < func.Body.Count && func.Body[n] is SignalError { Code: Constant { Value: 6 } })
                                throw new ValueError("integer division or modulo by zero",
                                    curLine > 0 ? curLine : 1);
                            func.Body[i] = new Copy(new Constant(0), new Temporary("__dead_jmp__"));
                        }
                    }
                    break;
                }
                case Unary unary:
                {
                    var c = GetConstant(unary.Src);
                    if (c.HasValue)
                    {
                        int result = 0;
                        bool foldable = true;
                        switch (unary.Op)
                        {
                            case UnaryOp.Neg: result = -c.Value; break;
                            case UnaryOp.Not: result = c.Value == 0 ? 1 : 0; break;
                            case UnaryOp.BitNot: result = ~c.Value; break;
                            default: foldable = false; break;
                        }

                        if (foldable)
                        {
                            var dstType = GetDataType(unary.Dst);
                            if (dstType != DataType.UNKNOWN) result = WrapToType(result, dstType);
                            func.Body[i] = new Copy(new Constant(result), unary.Dst);
                        }
                    }

                    break;
                }
            }
        }
    }

    private static DataType GetDataType(Val val)
    {
        if (val is Variable v) return v.Type;
        if (val is Temporary t) return t.Type;
        if (val is MemoryAddress m) return m.Type;
        return DataType.UNKNOWN;
    }

    // True if forwarding `src` in place of a value of type `dstType` would change the
    // value's representation — a different byte width or signedness. Such a copy is a
    // numeric cast / reinterpret whose type must be preserved (it governs sign/zero
    // extension, signed comparisons, and the print formatter); copy propagation must not
    // forward through it. Unknown types are treated as non-changing to avoid over-blocking.
    // Float<->integer at equal width is also a repr change: uint32(float_var) emits
    // Copy(FLOAT -> UINT32 temp) and forwarding the float source through it made the
    // conversion vanish entirely (the call/print then received raw float bits).
    private static bool ChangesRepr(Val src, DataType dstType)
    {
        DataType st = GetDataType(src);
        if (st == DataType.UNKNOWN || dstType == DataType.UNKNOWN) return false;
        return st.SizeOf() != dstType.SizeOf() || st.IsSigned() != dstType.IsSigned()
            || (st == DataType.FLOAT) != (dstType == DataType.FLOAT);
    }

    private static int WrapToType(int value, DataType type)
    {
        switch (type)
        {
            case DataType.UINT8: return value & 0xFF;
            case DataType.INT8: return (sbyte)(value & 0xFF);
            case DataType.UINT16: return value & 0xFFFF;
            case DataType.INT16: return (short)(value & 0xFFFF);
            default: return value;
        }
    }

    private static void EliminateDeadCodeCfg(ControlFlowGraph cfg)
    {
        var liveOut = new Dictionary<BasicBlock, HashSet<string>>();
        var liveIn = new Dictionary<BasicBlock, HashSet<string>>();

        foreach (var block in cfg.Blocks)
        {
            liveOut[block] = [];
            liveIn[block] = [];
        }

        var changed = true;
        while (changed)
        {
            changed = false;
            for (var i = cfg.Blocks.Count - 1; i >= 0; i--)
            {
                var block = cfg.Blocks[i];
                var oldInCount = liveIn[block].Count;

                var newOut = new HashSet<string>();
                foreach (var succ in block.Successors)
                    newOut.UnionWith(liveIn[succ]);
                liveOut[block] = newOut;

                var currentLive = new HashSet<string>(newOut);

                for (var j = block.Instructions.Count - 1; j >= 0; j--)
                {
                    var instr = block.Instructions[j];
                    var dst = GetDst(instr);

                    if (dst is Temporary tDst)
                        currentLive.Remove(tDst.Name);
                    // Call.TagDst is a second def GetDst does not reach (RFC 0009).
                    if (instr is Call { TagDst: Temporary td }) currentLive.Remove(td.Name);

                    RegisterUses(instr, val =>
                    {
                        if (val is Temporary tUse) currentLive.Add(tUse.Name);
                    });
                    // bald/bast hold the pointer-holder name as a raw string; the
                    // Temporary filter above never sees it, so a lind/ld into that
                    // name looked dead and the load was dropped under a live bald.
                    if (instr is BytearrayLoad blL) currentLive.Add(blL.PtrName);
                    else if (instr is BytearrayStore bsL) currentLive.Add(bsL.PtrName);
                }

                liveIn[block] = currentLive;
                if (liveIn[block].Count != oldInCount) changed = true;
            }
        }

        foreach (var block in cfg.Blocks)
        {
            var currentLive = new HashSet<string>(liveOut[block]);
            var newInstructions = new List<Instruction>();

            for (var j = block.Instructions.Count - 1; j >= 0; j--)
            {
                var instr = block.Instructions[j];
                var isDead = false;

                var dst = GetDst(instr);
                if (dst is Temporary tDst)
                {
                    if (!currentLive.Contains(tDst.Name))
                    {
                        if (instr is Call or IndirectCall or VirtualCall)
                        {
                            // The call must run for its side effects, but a result nobody
                            // reads is a name that still claims a static slot. An unrolled
                            // `for i, b in enumerate(buf): port.write(b)` leaves one such
                            // temp per iteration, which is SRAM the program does not have.
                            instr = ReplaceDst(instr, new NoneVal());
                        }
                        else
                        {
                            isDead = true;
                        }
                    }
                    else
                    {
                        currentLive.Remove(tDst.Name);
                    }
                }
                // The same dead-dst rule for the tag byte (RFC 0009): a tag nobody
                // reads does not need storing, but the call still runs.
                if (!isDead && instr is Call { TagDst: Temporary tdg } && !currentLive.Contains(tdg.Name))
                    instr = instr is Call cl2 ? cl2 with { TagDst = new NoneVal() } : instr;
                else if (!isDead && instr is Call { TagDst: Temporary tdg2 })
                    currentLive.Remove(tdg2.Name);

                if (isDead) continue;
                newInstructions.Add(instr);
                RegisterUses(instr, val =>
                {
                    if (val is Temporary tUse) currentLive.Add(tUse.Name);
                });
                if (instr is BytearrayLoad blE) currentLive.Add(blE.PtrName);
                else if (instr is BytearrayStore bsE) currentLive.Add(bsE.PtrName);
            }

            newInstructions.Reverse();
            block.Instructions = newInstructions;
        }
    }

    private static void PropagateCopies(Function func, HashSet<string>? globalNames = null, HashSet<string>? volatileNames = null)
    {
        var tempCopies = new Dictionary<string, Val>();
        var blacklistedTemps = new HashSet<string>();
        var varConsts = new Dictionary<string, int>();
        // ISR-shared globals: never track a stored constant (an ISR may rewrite the
        // value between the store and a later read in the same basic block), and
        // never forward a temp that holds their value (each source-level read must
        // stay a single load — forwarding would duplicate or reorder reads).
        // A register read is volatile the same way: a temp holding `GPIOR0.value` is the value
        // at the load, and forwarding the register into its uses moved the read past whatever
        // sits in between -- a call that writes the register, an @inline body.
        bool IsVolatile(Val v) => v is MemoryAddress
            || v is Variable vv && volatileNames != null && volatileNames.Contains(vv.Name);

        for (var i = 0; i < func.Body.Count; ++i)
        {
            // 1. Substitute uses — but NOT InlineAsm operands, which are
            //    read+write and must remain as Variables for backend writeback.
            if (func.Body[i] is InlineAsm { Operands: not null })
            {
                // Leave InlineAsm operands as-is (no constant propagation).
            }
            else
            {
                func.Body[i] = ReplaceUses(func.Body[i], v =>
                {
                    return v switch
                    {
                        Temporary t when tempCopies.TryGetValue(t.Name, out var replacement) => replacement,
                        Variable var2 when varConsts.TryGetValue(var2.Name, out int cv) => new Constant(cv),
                        _ => v
                    };
                });
            }

            // 2. Track new copies
            var instr = func.Body[i];
            switch (instr)
            {
                case Copy { Dst: Temporary tDst } copy:
                {
                    if (IsVolatile(copy.Src))
                    {
                        // The temp holds a snapshot of a volatile global; forwarding the
                        // global name to later uses would re-read it. Keep the load as-is.
                        tempCopies.Remove(tDst.Name);
                        blacklistedTemps.Add(tDst.Name);
                    }
                    else if (!blacklistedTemps.Contains(tDst.Name))
                    {
                        if (tempCopies.Remove(tDst.Name))
                            blacklistedTemps.Add(tDst.Name);
                        else
                        {
                            // Float constant to non-float temp: fold to integer constant.
                            if (copy.Src is FloatConstant fcTmp && tDst.Type != DataType.FLOAT)
                            {
                                var intConst = new Constant(WrapToType((int)fcTmp.Value, tDst.Type));
                                func.Body[i] = new Copy(intConst, tDst);
                                tempCopies[tDst.Name] = intConst;
                            }
                            // A width- or signedness-changing copy is a numeric cast/reinterpret
                            // (e.g. int8(uint8_var) emits Copy(uint8 -> int8 temp)). Forwarding
                            // the source would discard the cast's type, so later sign/zero
                            // extension at a call boundary, a signed comparison, or the print
                            // formatter would read the source's signedness instead of the cast's.
                            // Keep the temp materialized.
                            // An int constant into a FLOAT temp is the same change in disguise:
                            // a Constant's type is UNKNOWN, so ChangesRepr passes and the raw
                            // integer constant reached float argument slots as its bit pattern
                            // (`f"{x:.1f}"` on a name the const-pass had folded printed 0.0).
                            else if (ChangesRepr(copy.Src, tDst.Type)
                                     || (copy.Src is Constant && tDst.Type == DataType.FLOAT))
                                blacklistedTemps.Add(tDst.Name);
                            else
                                tempCopies[tDst.Name] = copy.Src;
                        }
                    }

                    break;
                }
                case Copy copy:
                {
                    if (copy.Dst is Variable vDst)
                    {
                        ForgetCopiesOf(vDst.Name);
                        if (IsVolatile(vDst))
                            varConsts.Remove(vDst.Name);
                        else if (copy.Src is Constant c)
                        {
                            // Narrow at the store: a variable physically cannot hold more than its
                            // declared width, so mask the tracked constant to it. With arithmetic
                            // promotion, `e: uint16 = 65535 + 1` folds to 65536; without masking,
                            // `e == 0` then folded to false even though the stored uint16 is 0.
                            int wrapped = WrapToType(c.Value, vDst.Type);
                            varConsts[vDst.Name] = wrapped;
                            if (wrapped != c.Value) func.Body[i] = new Copy(new Constant(wrapped), vDst);
                        }
                        else if (copy.Src is FloatConstant fcVar && vDst.Type != DataType.FLOAT)
                        {
                            // Float constant to integer variable: fold at optimizer time.
                            int folded = WrapToType((int)fcVar.Value, vDst.Type);
                            varConsts[vDst.Name] = folded;
                            func.Body[i] = new Copy(new Constant(folded), vDst);
                        }
                        else
                            varConsts.Remove(vDst.Name);
                    }

                    break;
                }
                // AugAssign writes through its Target, which is not a Dst and so is not one of
                // the definitions GetDst knows; every other plain definition is, and the
                // default arm below retires it.
                case AugAssign aug:
                    InvalidateVar(aug.Target);
                    break;
                // InlineAsm with operands may modify variables; invalidate them.
                case InlineAsm { Operands: not null } ia:
                    foreach (var op in ia.Operands) InvalidateVar(op);
                    break;
                case Label:
                    // A label is a basic-block boundary (a control-flow join). Tracked temp
                    // copies are only valid along the straight-line path that produced them:
                    // a temp assigned on one incoming edge and differently on another (e.g. a
                    // ternary/min/max/abs result temp, or a value returned by a call on one
                    // path and a constant on the other) must NOT forward one edge's value past
                    // the join. varConsts was already cleared here; tempCopies was not, which
                    // leaked a branch-local constant across the merge (`big() if c else 7`
                    // collapsed to a constant 7). RemoveRedundantControlFlow merges trivial
                    // straight-line blocks first, so genuine single-def forwarding survives.
                    varConsts.Clear();
                    tempCopies.Clear();
                    break;
                case Call callInstr:
                    // The call's result is a runtime value, so the dst no longer holds its
                    // previously-tracked constant. Without this, `x = 0; x = f(x); g(x)` folds
                    // g's argument to the pre-call 0 -- which silently breaks write-back
                    // mutators (`c = Counter(); c.inc(1); c.inc(1)` keeps reading 0).
                    InvalidateVar(callInstr.Dst);
                    // The tag dst is a second result of the same call (RFC 0009).
                    if (callInstr.TagDst != null) InvalidateVar(callInstr.TagDst);
                    // A call with ArrayBase args may modify variables through the pointer;
                    // conservatively invalidate all tracked variable constants.
                    if (callInstr.Args.Any(a => a is ArrayBase))
                        varConsts.Clear();
                    // Any other call may still reassign a module-level global (via `global x`),
                    // so its tracked constant is no longer valid past the call -- otherwise a
                    // read after the call folds to the pre-call value (e.g. a global seeded in
                    // main then bumped inside a callee). Locals cannot be touched by a callee,
                    // so only the globals are dropped.
                    else if (globalNames is { Count: > 0 })
                        foreach (var g in varConsts.Keys.Where(globalNames.Contains).ToList())
                            varConsts.Remove(g);
                    // The same holds for a temporary that holds a global's value: it was read
                    // before the call, and forwarding the global into a use after the call
                    // reads what the call left there (`print(count, bump())`).
                    if (globalNames is { Count: > 0 })
                        foreach (var gname in tempCopies.Values
                                     .OfType<Variable>().Select(v => v.Name)
                                     .Where(globalNames.Contains).Distinct().ToList())
                            ForgetCopiesOf(gname);
                    break;
                default:
                    // Every other instruction that DEFINES a value retires whatever was tracked
                    // for it. Listing the kinds by hand is what made this wrong: the list held
                    // Copy, AugAssign, Binary, Unary, Bitcast, InlineAsm and Call, and left out
                    // every load -- so `acc = 0` followed by `acc = buf[2]` kept the 0 and every
                    // later read of acc folded to it, with no diagnostic (PyMCU#359). The six
                    // kinds missing were BitCheck, LoadIndirect, ArrayLoad, ArrayLoadFlash,
                    // FlashLoadPtr and BytearrayLoad, which is the whole of the register-decode
                    // accumulator `reg = (reg << 8) | buf[i]`.
                    //
                    // Asking GetDst closes the class rather than those six: an instruction kind
                    // added later is retired here the day it becomes a definition, and cannot
                    // reopen this by being forgotten in a second place.
                    InvalidateVar(GetDst(instr));
                    break;
            }
        }

        return;

        void InvalidateVar(Val? dst)
        {
            switch (dst)
            {
                case Variable v:
                    varConsts.Remove(v.Name);
                    ForgetCopiesOf(v.Name);
                    break;
                case Temporary t:
                    tempCopies.Remove(t.Name);
                    break;
            }
        }

        // A temp that holds a variable's value from BEFORE the variable is written again
        // cannot be forwarded to that variable past the write: the temp is the old value.
        // `(0 + x) + (x := 2)` read the new x on both sides once `0 + x` had become a copy.
        void ForgetCopiesOf(string name)
        {
            foreach (var stale in tempCopies.Where(kv => kv.Value is Variable fv && fv.Name == name)
                         .Select(kv => kv.Key).ToList())
            {
                tempCopies.Remove(stale);
                blacklistedTemps.Add(stale);
            }
        }
    }

    /// <summary>
    /// Global (CFG-aware) copy propagation for variable-to-variable copies — the alias
    /// copies @inline expansion leaves behind, e.g. <c>inlineN.foo.result = inlineM.bar.result</c>.
    /// The linear <see cref="PropagateCopies"/> stops at basic-block boundaries; this pass runs
    /// an available-copies dataflow so a copy that dominates a use is propagated even when the
    /// use sits in a later block (after which dead alias copies fall to EliminateDeadVariableStores).
    ///
    /// Soundness: only plain scalar locals are tracked. A variable is excluded if it is global,
    /// GC_REF, modified in place (bit ops / inline asm), or address-taken (ArrayBase / pointer
    /// store target) — so the value held by dst and src can never diverge between the copy and a
    /// use where the copy is available, and only read positions are rewritten.
    /// </summary>
    private static void PropagateVarCopies(Function func, HashSet<string>? globalNames)
    {
        bool IsGlobal(string n) => globalNames != null && globalNames.Contains(n);

        // Variables whose identity must not be rewritten: modified in place or address-taken.
        var untrackable = new HashSet<string>();
        void Mark(Val v) { if (v is Variable vv) untrackable.Add(vv.Name); }
        foreach (var instr in func.Body)
        {
            switch (instr)
            {
                case BitSet bs: Mark(bs.Target); break;
                case BitClear bc: Mark(bc.Target); break;
                case BitWrite bw: Mark(bw.Target); break;
                case StoreIndirect si: Mark(si.DstPtr); break;
                case InlineAsm { Operands: not null } ia:
                    foreach (var op in ia.Operands) Mark(op);
                    break;
            }
            // ArrayBase(X) takes X's address; never propagate through it.
            RegisterUses(instr, v => { if (v is ArrayBase ab) untrackable.Add(ab.ArrayName); });
        }

        bool Trackable(string dstName, DataType dstType, Val srcVal, out Variable src)
        {
            src = null!;
            if (srcVal is not Variable s) return false;
            if (dstType == DataType.GC_REF || s.Type == DataType.GC_REF) return false;
            if (IsGlobal(dstName) || IsGlobal(s.Name)) return false;
            if (untrackable.Contains(dstName) || untrackable.Contains(s.Name)) return false;
            if (dstName == s.Name) return false;
            // A width-/signedness-changing copy is a cast/reinterpret; forwarding the
            // source would discard the type the cast established (see ChangesRepr).
            if (ChangesRepr(s, dstType)) return false;
            src = s;
            return true;
        }

        // Universal set of facts "dst holds src's value", keyed by (dst, src).
        var factId = new Dictionary<(string, string), int>();
        var factSrc = new List<Variable>();
        var factDst = new List<string>();
        int FactOf(string d, Variable s)
        {
            var key = (d, s.Name);
            if (!factId.TryGetValue(key, out int id))
            {
                id = factSrc.Count;
                factId[key] = id;
                factSrc.Add(s);
                factDst.Add(d);
            }
            return id;
        }
        foreach (var instr in func.Body)
            if (instr is Copy { Dst: Variable d } c && Trackable(d.Name, d.Type, c.Src, out var s))
                FactOf(d.Name, s);

        int n = factSrc.Count;
        if (n == 0) return;

        // The variable (if any) this instruction redefines — kills facts about it.
        string? DefVar(Instruction instr)
        {
            if (GetDst(instr) is Variable dv) return dv.Name;
            return instr switch
            {
                AugAssign { Target: Variable v } => v.Name,
                BitSet { Target: Variable v } => v.Name,
                BitClear { Target: Variable v } => v.Name,
                BitWrite { Target: Variable v } => v.Name,
                _ => null
            };
        }
        // Non-creating: the fact universe is frozen at `n` after the enumeration below, so
        // this only ever returns an id already in factId. A copy formed by substitution
        // (ReplaceUses can rewrite `d = a` into `d = b`) may key a fact that was never
        // enumerated; tracking it here would index the fixed-size avail/gen arrays out of
        // bounds. Returning null leaves it for the next optimizer iteration to enumerate.
        int? CopyFact(Instruction instr)
            => instr is Copy { Dst: Variable d } c && Trackable(d.Name, d.Type, c.Src, out var s)
               && factId.TryGetValue((d.Name, s.Name), out int id)
                ? id : null;

        var cfg = BuildCfg(func);
        var blocks = cfg.Blocks;
        var idx = new Dictionary<BasicBlock, int>();
        for (int i = 0; i < blocks.Count; i++) idx[blocks[i]] = i;
        // BuildCfg drops unreachable blocks from cfg.Blocks but leaves them in the
        // Predecessors lists of the survivors; keep only predecessors still present.
        var predsOf = blocks
            .Select(b => b.Predecessors.Where(p => idx.ContainsKey(p)).ToList())
            .ToList();

        // gen[B] = facts generated in B that survive to its end; kill[B] = facts B invalidates.
        var gen = new bool[blocks.Count][];
        var kill = new bool[blocks.Count][];
        for (int b = 0; b < blocks.Count; b++)
        {
            var g = new bool[n];
            var k = new bool[n];
            foreach (var instr in blocks[b].Instructions)
            {
                var x = DefVar(instr);
                if (x != null)
                    for (int f = 0; f < n; f++)
                        if (factDst[f] == x || factSrc[f].Name == x) { g[f] = false; k[f] = true; }
                if (CopyFact(instr) is int cf) g[cf] = true;
            }
            gen[b] = g;
            kill[b] = k;
        }

        // Forward "must" dataflow: out = gen ∪ (in − kill), in = ∩ out[preds]. Init out = all-true.
        var outS = new bool[blocks.Count][];
        var inS = new bool[blocks.Count][];
        for (int b = 0; b < blocks.Count; b++)
        {
            outS[b] = new bool[n];
            inS[b] = new bool[n];
            for (int f = 0; f < n; f++) outS[b][f] = true;
        }
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int b = 0; b < blocks.Count; b++)
            {
                var preds = predsOf[b];
                var inb = inS[b];
                if (preds.Count == 0)
                {
                    for (int f = 0; f < n; f++) inb[f] = false;
                }
                else
                {
                    for (int f = 0; f < n; f++) inb[f] = true;
                    foreach (var p in preds)
                    {
                        var op = outS[idx[p]];
                        for (int f = 0; f < n; f++) inb[f] &= op[f];
                    }
                }
                var ob = outS[b];
                for (int f = 0; f < n; f++)
                {
                    bool nv = gen[b][f] || (inb[f] && !kill[b][f]);
                    if (nv != ob[f]) { ob[f] = nv; changed = true; }
                }
            }
        }

        // Substitution: walk each block with the locally-available facts, rewriting reads.
        foreach (var block in blocks)
        {
            var avail = (bool[])inS[idx[block]].Clone();
            var instrs = block.Instructions;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (avail.Any(x => x))
                {
                    var map = new Dictionary<string, Val>();
                    var conflict = new HashSet<string>();
                    for (int f = 0; f < n; f++)
                    {
                        if (!avail[f]) continue;
                        if (conflict.Contains(factDst[f])) continue;
                        if (map.TryGetValue(factDst[f], out var prev) && !prev.Equals(factSrc[f]))
                        {
                            map.Remove(factDst[f]);
                            conflict.Add(factDst[f]);
                        }
                        else map[factDst[f]] = factSrc[f];
                    }
                    if (map.Count > 0)
                        instrs[i] = ReplaceUses(instrs[i],
                            v => v is Variable var && map.TryGetValue(var.Name, out var rep) ? rep : v);
                }

                var instr = instrs[i];
                var x = DefVar(instr);
                if (x != null)
                    for (int f = 0; f < n; f++)
                        if (factDst[f] == x || factSrc[f].Name == x) avail[f] = false;
                if (CopyFact(instr) is int cf) avail[cf] = true;
            }
        }

        func.Body = blocks.SelectMany(b => b.Instructions).ToList();
    }

    private static void CoalesceInstructions(Function func)
    {
        var useCount = new Dictionary<string, int>();

        foreach (var instr in func.Body)
        {
            RegisterUses(instr, RegisterUse);
            // bald/bast carry the pointer-holder name as a raw string -- RegisterUses
            // wraps it as a Variable, which RegisterUse's Temporary filter drops, so a
            // name read only that way counted once and the fold retargeted its def.
            if (instr is BytearrayLoad blU) RegisterUsePtr(blU.PtrName);
            else if (instr is BytearrayStore bsU) RegisterUsePtr(bsU.PtrName);
        }

        var newBody = new List<Instruction>();
        for (var i = 0; i < func.Body.Count; ++i)
        {
            if (i + 1 < func.Body.Count && func.Body[i + 1] is Copy { Src: Temporary tSrc } nextCopy)
            {
                useCount.TryGetValue(tSrc.Name, out var count);
                if (count == 1)
                {
                    var dst = GetDst(func.Body[i]);
                    if (dst is Temporary tDst && tDst.Name == tSrc.Name)
                    {
                        // Retargeting the producer onto the copy's dst is unsound when it changes
                        // the value's representation. Two cases:
                        //  (a) the producer is itself a reinterpret/convert Copy and the second
                        //      copy converts again -- a two-step conversion that must not collapse
                        //      (`copy u8 -> i8; copy i8 -> i16` is sign-extend; `copy u8 -> i16` is
                        //      zero-extend).
                        //  (b) the producer is a fixed-width load or a call (its result width is
                        //      the element/pointee/return type, not its dst). Retargeting to a
                        //      wider/narrower/differently-signed dst leaves it mismatched (an int8
                        //      element/return loaded into an int16 temp never sign-extends the high
                        //      byte -> garbage; e.g. `print(neg_of(x))` for an int8-returning fn).
                        // Binary/Unary adopt their dst type as the compute width, so they are fine
                        // -- but only while the retarget keeps the floatness. `i | j` computed
                        // into a FLOAT dst asks the backend for a float bitwise op (none exists),
                        // and even the ops that do exist on float change meaning when the copy
                        // they replace was the int->float conversion of `/`'s operand. The
                        // reverse (a float tmp stored into an int dst) is the truncating store
                        // the copy already was, so it keeps the old single-instruction shape.
                        DataType newDstT = GetDataType(nextCopy.Dst);
                        bool blockCoalesce =
                            (func.Body[i] is Copy prod
                                && ChangesRepr(prod.Src, GetDataType(tDst))
                                && ChangesRepr(tDst, newDstT))
                            || (func.Body[i] is ArrayLoad or ArrayLoadFlash or BytearrayLoad
                                    or LoadIndirect or Call
                                && ChangesRepr(tDst, newDstT))
                            || (func.Body[i] is Binary or Unary
                                && GetDataType(tDst) != DataType.FLOAT
                                && newDstT == DataType.FLOAT);
                        if (!blockCoalesce)
                        {
                            newBody.Add(ReplaceDst(func.Body[i], nextCopy.Dst));
                            i++; // skip the copy
                            continue;
                        }
                    }
                }
            }

            newBody.Add(func.Body[i]);
        }

        func.Body = newBody;
        return;

        void RegisterUse(Val v)
        {
            if (v is not Temporary t) return;
            useCount.TryGetValue(t.Name, out var count);
            useCount[t.Name] = count + 1;
        }

        void RegisterUsePtr(string name)
        {
            useCount.TryGetValue(name, out var count);
            useCount[name] = count + 1;
        }
    }

    private static void CollapseBitChecks(Function func)
    {
        for (var i = 0; i + 1 < func.Body.Count; ++i)
        {
            if (func.Body[i] is not BitCheck bc) continue;
            if (bc.Dst is not Temporary dstTmp) continue;

            var j = i + 1;
            while (j < func.Body.Count && func.Body[j] is Label) j++;
            if (j >= func.Body.Count) continue;

            bool replaced = false;

            if (func.Body[j] is JumpIfEqual je)
            {
                (Temporary? s, Constant? c) = MatchTmpConst(je.Src1, je.Src2, dstTmp.Name);
                if (s == null) (s, c) = MatchTmpConst(je.Src2, je.Src1, dstTmp.Name);
                if (s != null && c != null)
                {
                    if (c.Value == 1) func.Body[j] = new JumpIfBitSet(bc.Source, bc.Bit, je.Target);
                    else if (c.Value == 0) func.Body[j] = new JumpIfBitClear(bc.Source, bc.Bit, je.Target);
                    replaced = true;
                }
            }
            else if (func.Body[j] is JumpIfNotEqual jne)
            {
                (Temporary? s, Constant? c) = MatchTmpConst(jne.Src1, jne.Src2, dstTmp.Name);
                if (s == null) (s, c) = MatchTmpConst(jne.Src2, jne.Src1, dstTmp.Name);
                if (s != null && c != null)
                {
                    if (c.Value == 0) func.Body[j] = new JumpIfBitSet(bc.Source, bc.Bit, jne.Target);
                    else if (c.Value == 1) func.Body[j] = new JumpIfBitClear(bc.Source, bc.Bit, jne.Target);
                    replaced = true;
                }
            }

            if (replaced)
                func.Body[i] = new Copy(new Constant(0), bc.Dst);
        }
    }

    private static void CollapseBoolJumps(Function func)
    {
        // Labels that some jump can land on. Fusing a comparison into a jump that sits AFTER such
        // a label is unsound: control reaching the jump via the label never executed the
        // comparison, yet the fused compare-branch would re-test the (now unrelated) operands.
        // This is exactly the `a or b` short-circuit shape -- `jnz a, end; ...; end: jz orResult`
        // -- where folding the `b` comparison into the post-`end` jump drops the `a`-true path.
        var jumpTargets = new HashSet<string>();
        foreach (var instr in func.Body)
            if (JumpTargetOf(instr) is string tgt) jumpTargets.Add(tgt);

        for (var i = 0; i + 1 < func.Body.Count; ++i)
        {
            if (func.Body[i] is not Binary bin) continue;
            if (bin.Dst is not Temporary dstTmp) continue;

            var j = i + 1;
            // Skip only labels that are NOT jump targets; a target label is a barrier (the jump
            // past it has another predecessor, so the comparison does not dominate it).
            while (j < func.Body.Count && func.Body[j] is Label lbl && !jumpTargets.Contains(lbl.Name)) j++;
            if (j >= func.Body.Count) continue;

            string target;
            bool isZeroCheck;

            switch (func.Body[j])
            {
                case JumpIfZero { Condition: Temporary t1 } jiz when t1.Name == dstTmp.Name:
                    target = jiz.Target;
                    isZeroCheck = true;
                    break;
                case JumpIfNotZero { Condition: Temporary t2 } jinz when t2.Name == dstTmp.Name:
                    target = jinz.Target;
                    isZeroCheck = false;
                    break;
                default:
                    continue;
            }

            var replaced = true;
            switch (bin.Op)
            {
                case BinaryOp.Equal:
                    func.Body[j] = isZeroCheck
                        ? new JumpIfNotEqual(bin.Src1, bin.Src2, target)
                        : new JumpIfEqual(bin.Src1, bin.Src2, target);
                    break;
                case BinaryOp.NotEqual:
                    func.Body[j] = isZeroCheck
                        ? new JumpIfEqual(bin.Src1, bin.Src2, target)
                        : new JumpIfNotEqual(bin.Src1, bin.Src2, target);
                    break;
                case BinaryOp.LessThan:
                    func.Body[j] = isZeroCheck
                        ? new JumpIfGreaterOrEqual(bin.Src1, bin.Src2, target)
                        : new JumpIfLessThan(bin.Src1, bin.Src2, target);
                    break;
                case BinaryOp.LessEqual:
                    func.Body[j] = isZeroCheck
                        ? new JumpIfGreaterThan(bin.Src1, bin.Src2, target)
                        : new JumpIfLessOrEqual(bin.Src1, bin.Src2, target);
                    break;
                case BinaryOp.GreaterThan:
                    func.Body[j] = isZeroCheck
                        ? new JumpIfLessOrEqual(bin.Src1, bin.Src2, target)
                        : new JumpIfGreaterThan(bin.Src1, bin.Src2, target);
                    break;
                case BinaryOp.GreaterEqual:
                    func.Body[j] = isZeroCheck
                        ? new JumpIfLessThan(bin.Src1, bin.Src2, target)
                        : new JumpIfGreaterOrEqual(bin.Src1, bin.Src2, target);
                    break;
                case BinaryOp.Add:
                case BinaryOp.Sub:
                case BinaryOp.Mul:
                case BinaryOp.Div:
                case BinaryOp.FloorDiv:
                case BinaryOp.Mod:
                case BinaryOp.BitAnd:
                case BinaryOp.BitOr:
                case BinaryOp.BitXor:
                case BinaryOp.LShift:
                case BinaryOp.RShift:
                default:
                    replaced = false;
                    break;
            }

            if (replaced)
                func.Body[i] = new Copy(new Constant(0), bin.Dst);
        }
    }

    private static ControlFlowGraph BuildCfg(Function func)
    {
        var cfg = new ControlFlowGraph();
        var blocks = new List<BasicBlock>();
        var labelToBlock = new Dictionary<string, BasicBlock>();

        var currentBlock = new BasicBlock("entry");
        blocks.Add(currentBlock);
        cfg.Entry = currentBlock;

        foreach (var instr in func.Body)
        {
            if (instr is Label lbl)
            {
                currentBlock = new BasicBlock(lbl.Name);
                blocks.Add(currentBlock);
                labelToBlock[lbl.Name] = currentBlock;
                currentBlock.Instructions.Add(instr);
            }
            else
            {
                currentBlock.Instructions.Add(instr);

                if (!IsTerminator(instr)) continue;
                currentBlock = new BasicBlock($"bb_{blocks.Count}");
                blocks.Add(currentBlock);
            }
        }

        blocks.RemoveAll(b => b.Instructions.Count == 0);
        cfg.Blocks = blocks;

        // The synthetic "entry" block is EMPTY when the body's first instruction is a
        // Label -- e.g. a while loop as the first statement of a GENERATED function
        // (no DebugLines pad the front; parsed functions survive by accident). The
        // RemoveAll above drops it, leaving cfg.Entry dangling with no edges, so the
        // reachability sweep saw every real block as unreachable and deleted the whole
        // body (an async poll() with a while-True dispatch compiled to an empty stub).
        // Re-anchor the entry at the first real block, which is where an empty entry
        // falls through to anyway.
        if (cfg.Entry != null && cfg.Entry.Instructions.Count == 0)
            cfg.Entry = blocks.FirstOrDefault();

        for (int i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var lastInstr = block.Instructions.LastOrDefault();

            if (lastInstr == null) continue;

            if (lastInstr is Jump jmp)
            {
                if (labelToBlock.TryGetValue(jmp.Target, out var targetBlock))
                    Connect(block, targetBlock);
            }
            else if (IsConditionalJump(lastInstr, out var target))
            {
                if (labelToBlock.TryGetValue(target, out var targetBlock))
                {
                    Connect(block, targetBlock);
                }

                if (i + 1 < blocks.Count)
                    Connect(block, blocks[i + 1]);
            }
            else if (lastInstr is SignalError sigErr)
            {
                // A locally-caught raise (CatchLabel set) is an unconditional jump to the catch
                // dispatcher — connect there, no fall-through. A propagating SignalError compiles
                // to RET, so it is terminal with no successor. Without this edge the catch block
                // looked unreachable and was deleted, leaving a dangling jump (link error).
                if (sigErr.CatchLabel != null && labelToBlock.TryGetValue(sigErr.CatchLabel, out var catchBlock))
                    Connect(block, catchBlock);
            }
            else if (lastInstr is not Return)
            {
                if (i + 1 < blocks.Count)
                    Connect(block, blocks[i + 1]);
            }
        }

        // Eliminate unreachable blocks
        var reachable = new HashSet<BasicBlock>();
        var queue = new Queue<BasicBlock>();
        if (cfg.Entry != null)
        {
            reachable.Add(cfg.Entry);
            queue.Enqueue(cfg.Entry);
        }
        while (queue.Count > 0)
        {
            var b = queue.Dequeue();
            foreach (var s in b.Successors)
            {
                if (reachable.Add(s)) queue.Enqueue(s);
            }
        }
        cfg.Blocks.RemoveAll(b => !reachable.Contains(b));

        return cfg;
    }

    private static bool IsTerminator(Instruction instr) =>
        instr is Jump || instr is Return || instr is SignalError || IsConditionalJump(instr, out _);

    private static bool IsConditionalJump(Instruction instr, out string target)
    {
        target = string.Empty;
        switch (instr)
        {
            case JumpIfZero j:
                target = j.Target;
                return true;
            case JumpIfNotZero j:
                target = j.Target;
                return true;
            case JumpIfEqual j:
                target = j.Target;
                return true;
            case JumpIfNotEqual j:
                target = j.Target;
                return true;
            case JumpIfLessThan j:
                target = j.Target;
                return true;
            case JumpIfLessOrEqual j:
                target = j.Target;
                return true;
            case JumpIfGreaterThan j:
                target = j.Target;
                return true;
            case JumpIfGreaterOrEqual j:
                target = j.Target;
                return true;
            case JumpIfBitSet j:
                target = j.Target;
                return true;
            case JumpIfBitClear j:
                target = j.Target;
                return true;
            case BranchOnError b:
                target = b.ErrorLabel;
                return true;
            default: return false;
        }
    }

    private static void Connect(BasicBlock from, BasicBlock to)
    {
        if (!from.Successors.Contains(to)) from.Successors.Add(to);
        if (!to.Predecessors.Contains(from)) to.Predecessors.Add(from);
    }

    // --- Helpers ---

    private static (Temporary?, Constant?) MatchTmpConst(Val a, Val b, string tmpName)
    {
        if (a is Temporary t && t.Name == tmpName && b is Constant c)
            return (t, c);
        return (null, null);
    }

    // Within-block redundant array-load elimination (common-subexpression elimination).
    // Two identical ArrayLoad / ArrayLoadFlash of the same array and index, with no intervening
    // write that could change the result, collapse: the later load becomes a Copy of the
    // earlier load's destination (the existing copy-propagation/DCE then cleans up). Conservative
    // by construction — the availability table is cleared at every control-flow boundary, call,
    // indirect/opaque store or unrecognized instruction; a store to an array drops that array's
    // cached loads; writing a register drops entries holding or indexing on it. Volatile
    // (ISR-shared) arrays are never cached. Pure-flash loads are immutable so only their index
    // can invalidate them.
    private static void EliminateRedundantArrayLoads(Function func, HashSet<string>? volatileNames)
    {
        var avail = new Dictionary<(string Arr, string Idx), Val>();

        static string? ValKey(Val v) => v switch
        {
            Constant c  => "c" + c.Value,
            Variable vv => "v" + vv.Name,
            Temporary t => "t" + t.Name,
            _ => null,
        };
        static string? ValName(Val v) => v switch
        {
            Variable vv => vv.Name,
            Temporary t => t.Name,
            _ => null,
        };

        bool IsVol(string arr) => volatileNames != null && volatileNames.Contains(arr);

        for (int i = 0; i < func.Body.Count; i++)
        {
            var instr = func.Body[i];

            // (1) Invalidate based on the instruction's memory/control effect — BEFORE recording
            // this load, so a load never invalidates the very entry it is about to create.
            switch (instr)
            {
                case ArrayStore ast:
                    foreach (var k in avail.Keys.Where(k => k.Arr == ast.ArrayName).ToList()) avail.Remove(k);
                    break;
                case ArrayLoad or ArrayLoadFlash or Binary or Unary or Copy or Bitcast or BitCheck:
                    break; // side-effect-free data ops; register effects handled next
                default:
                    avail.Clear(); // call / branch / label / indirect store / GC / asm / unknown
                    break;
            }

            // (2) A register write invalidates entries that hold that value or index on it.
            string? wn = GetDst(instr) is { } w ? ValName(w) : null;
            if (wn != null && avail.Count > 0)
                foreach (var k in avail.Keys
                             .Where(k => ValName(avail[k]) == wn || k.Idx == "v" + wn || k.Idx == "t" + wn)
                             .ToList())
                    avail.Remove(k);

            // (3) Reuse a previously loaded value, or record this one.
            string? arr = instr switch { ArrayLoad al => al.ArrayName, ArrayLoadFlash alf => alf.ArrayName, _ => null };
            if (arr != null)
            {
                Val idx = instr is ArrayLoad a ? a.Index : ((ArrayLoadFlash)instr).Index;
                Val dst = instr is ArrayLoad a2 ? a2.Dst : ((ArrayLoadFlash)instr).Dst;
                string? ik = ValKey(idx);
                if (ik != null && !IsVol(arr))
                {
                    var key = (arr, ik);
                    if (avail.TryGetValue(key, out var prev) && !Equals(prev, dst))
                        func.Body[i] = new Copy(prev, dst);
                    else
                        avail[key] = dst;
                }
            }
        }
    }

    // A definition with no effect besides its destination: deleting it cannot change what
    // the program does unless something reads that destination. An instruction touching a
    // memory-mapped register stays, because the access itself is the effect.
    private static bool IsPureDefinition(Instruction instr)
    {
        if (instr is not (Copy or Binary or Unary or Bitcast or BitCheck)) return false;
        var touchesHardware = false;
        RegisterUses(instr, v => touchesHardware |= v is MemoryAddress);
        return !touchesHardware;
    }

    private static Val? GetDst(Instruction instr) => instr switch
    {
        Binary b => b.Dst,
        Unary u => u.Dst,
        Copy c => c.Dst,
        Bitcast bc => bc.Dst,
        Call cl => cl.Dst,
        BitCheck bck => bck.Dst,
        LoadIndirect li => li.Dst,
        ArrayLoad al => al.Dst,
        ArrayLoadFlash alf => alf.Dst,
        FlashLoadPtr flp => flp.Dst,
        BytearrayLoad bld => bld.Dst,
        // Both of these define a value and were missing here, which is the same shape as
        // #359 one level up: this switch IS the exhaustive set the other passes delegate to,
        // so a kind absent from it is absent from every one of them at once. `GcAlloc` is
        // the one that was measurably wrong -- see RegisterUses below.
        IndirectCall ic => ic.Dst,
        GcAlloc ga => ga.Dst,
        _ => null,
    };

    /// One type per variable name, program-wide. The IR generator types a name at each site
    /// from what it knows there: a range loop sizes its counter from its bounds, an array
    /// walk types the element variable from the array, an assignment from its value. When one
    /// name goes through two of those the backend receives a variable that is two bytes at one
    /// site and one byte at another, and the register allocator sizes it once: `for k, v in
    /// enumerate(range(lo, lo + 3))` followed by `for v in xs` put `main.v` in R8:R9 for the
    /// first loop and handed R9 to a callee, so the counter printed 12288 (PyMCU#284).
    ///
    /// Widening every occurrence of such a name to the narrowest type that covers all of them
    /// keeps every value the program computes (a narrower copy into it is extended, a wider
    /// read of it sees the same number) and costs a byte only where two widths already met.
    /// Non-integer types (float, references) are left alone.
    public static void UnifyVariableWidths(ProgramIR program)
    {
        var lo = new Dictionary<string, long>();
        var hi = new Dictionary<string, long>();
        var seen = new Dictionary<string, HashSet<DataType>>();
        var skip = new HashSet<string>();

        void Note(Val? v)
        {
            if (v is not Variable var) return;
            if (!IsIntegerWidthType(var.Type)) { skip.Add(var.Name); return; }
            var (tLo, tHi) = IRGenerator.IRGenerator.RangeOfType(var.Type);
            lo[var.Name] = lo.TryGetValue(var.Name, out var l) ? Math.Min(l, tLo) : tLo;
            hi[var.Name] = hi.TryGetValue(var.Name, out var h) ? Math.Max(h, tHi) : tHi;
            if (!seen.TryGetValue(var.Name, out var set)) seen[var.Name] = set = new HashSet<DataType>();
            set.Add(var.Type);
        }

        foreach (var g in program.Globals) Note(g);
        foreach (var f in program.Functions)
            foreach (var ins in f.Body)
            {
                RegisterUses(ins, Note);
                Note(GetDst(ins));
                if (ins is Call { TagDst: { } td }) Note(td);
                if (ins is AugAssign aa) Note(aa.Target);
            }

        var unified = new Dictionary<string, DataType>();
        foreach (var (name, set) in seen)
            if (set.Count > 1 && !skip.Contains(name))
                unified[name] = IRGenerator.IRGenerator.NarrowestTypeFor(lo[name], hi[name]);
        if (unified.Count == 0) return;

        Val Fix(Val v) => v is Variable var && unified.TryGetValue(var.Name, out var t) && var.Type != t
            ? var with { Type = t } : v;

        program.Globals = program.Globals.Select(g => (Variable)Fix(g)).ToList();
        foreach (var f in program.Functions)
            for (int i = 0; i < f.Body.Count; i++)
            {
                var ins = ReplaceUses(f.Body[i], Fix);
                if (GetDst(ins) is Variable dv) ins = ReplaceDst(ins, Fix(dv));
                if (ins is AugAssign aa && aa.Target is Variable at) ins = aa with { Target = Fix(at) };
                f.Body[i] = ins;
            }
    }

    private static bool IsIntegerWidthType(DataType t) => t is DataType.UINT8 or DataType.INT8
        or DataType.UINT16 or DataType.INT16 or DataType.UINT32 or DataType.INT32;

    private static Instruction ReplaceDst(Instruction instr, Val newDst) => instr switch
    {
        Binary b => b with { Dst = newDst },
        Unary u => u with { Dst = newDst },
        Copy c => c with { Dst = newDst },
        Bitcast bc => bc with { Dst = newDst },
        Call cl => cl with { Dst = newDst },
        BitCheck bck => bck with { Dst = newDst },
        LoadIndirect li => li with { Dst = newDst },
        ArrayLoad al => al with { Dst = newDst },
        ArrayLoadFlash alf => alf with { Dst = newDst },
        FlashLoadPtr flp => flp with { Dst = newDst },
        BytearrayLoad bld => bld with { Dst = newDst },
        IndirectCall ic => ic with { Dst = newDst },
        VirtualCall vc => vc with { Dst = newDst },
        GcAlloc ga => ga with { Dst = newDst },
        _ => instr,
    };

    private static void RegisterUses(Instruction instr, Action<Val> register)
    {
        switch (instr)
        {
            // The tag operand is a READ like the payload (RFC 0009): leaving it out
            // lets dead-temp elimination delete the Copy that wrote it.
            case Return r:
                register(r.Value);
                if (r.Tag != null) register(r.Tag);
                break;
            case Unary u: register(u.Src); break;
            case Binary b:
                register(b.Src1);
                register(b.Src2);
                break;
            case Copy c: register(c.Src); break;
            case Bitcast bc: register(bc.Src); break;
            case JumpIfZero j: register(j.Condition); break;
            case JumpIfNotZero j: register(j.Condition); break;
            case Call cl:
                foreach (var a in cl.Args) register(a);
                break;
            case IndirectCall ic:
                register(ic.FuncAddr);
                foreach (var a in ic.Args) register(a);
                break;
            case BitCheck bc: register(bc.Source); break;
            case BitWrite bw:
                register(bw.Target);
                register(bw.Src);
                break;
            case BitSet bs: register(bs.Target); break;
            case BitClear bcl: register(bcl.Target); break;
            case JumpIfEqual je:
                register(je.Src1);
                register(je.Src2);
                break;
            case JumpIfNotEqual jne:
                register(jne.Src1);
                register(jne.Src2);
                break;
            case JumpIfLessThan jlt:
                register(jlt.Src1);
                register(jlt.Src2);
                break;
            case JumpIfLessOrEqual jle:
                register(jle.Src1);
                register(jle.Src2);
                break;
            case JumpIfGreaterThan jgt:
                register(jgt.Src1);
                register(jgt.Src2);
                break;
            case JumpIfGreaterOrEqual jge:
                register(jge.Src1);
                register(jge.Src2);
                break;
            case JumpIfBitSet jbs: register(jbs.Source); break;
            case JumpIfBitClear jbc: register(jbc.Source); break;
            case AugAssign aa:
                register(aa.Target);
                register(aa.Operand);
                break;
            case LoadIndirect li: register(li.SrcPtr); break;
            case StoreIndirect si:
                register(si.Src);
                register(si.DstPtr);
                break;
            case ArrayLoad al: register(al.Index); break;
            case ArrayLoadFlash alf: register(alf.Index); break;
            case FlashLoadPtr flp: register(flp.Ptr); register(flp.Index); break;
            case InlineAsm ia when ia.Operands != null:
                foreach (var op in ia.Operands) register(op);
                break;
            case ArrayStore ast:
                register(ast.Index);
                register(ast.Src);
                break;
            // The pointer is READ, by name: a parameter rebound inside the body
            // (`b = bytearray(8)` on an Optional[bytearray] parameter) is written by a
            // Copy the load has to keep alive.
            case BytearrayStore bst:
                register(new Variable(bst.PtrName, DataType.UINT16));
                register(bst.Index);
                register(bst.Src);
                break;
            case BytearrayLoad bld:
                register(new Variable(bld.PtrName, DataType.UINT16));
                register(bld.Index);
                break;
            case SignalError se:
                register(se.Code);   // a bare-raise's saved code var must count as read, not be DCE'd
                break;
            // A GC allocation READS its size, and this case was missing, so a name whose only
            // reader was an allocation counted as dead. Measured on atmega328p:
            //
            //     n: uint16 = 7
            //     sz: uint16 = n * 4 + 2
            //     p: gc_ref = gc_alloc(sz)
            //
            // optimised down to a bare `galloc size=main.sz`, with every instruction that
            // computes `main.sz` deleted -- so the allocation asked for whatever the frame
            // held, and the build said [BUILD_OK]. `PYMCU_NO_OPT=1` computes 30. A list that
            // outgrows its capacity reaches the same allocation with a size that two Binary
            // instructions produce, which is the form a program hits without asking for it.
            case GcAlloc ga:
                register(ga.Size);
                break;
            // GcRoot/GcUnroot read the variable's SLOT (the collector rewrites it on a
            // move), so a rooted name must count as read: without these cases the
            // dead-store pass deleted the Copy that planted the pointer in the slot,
            // and the backend rooted a frame slot that no instruction had initialised
            // ("GcRoot: variable 'main.xs' not found in stack layout").
            case GcRoot gr:
                register(gr.Var);
                break;
            case GcUnroot gu:
                register(gu.Var);
                break;
        }
    }

    // Bytes needed to represent a constant by magnitude (the width backends marshal it at).
    private static int NaturalWidth(int v) => v switch
    {
        >= 0 and <= 255 => 1,
        >= -128 and <= 127 => 1,
        >= 0 and <= 65535 => 2,
        >= -32768 and <= 32767 => 2,
        _ => 4,
    };

    /// <summary>
    /// One argument of a call or allocation, after substitution.
    ///
    /// Arguments marshal by each Val's own width in the backends, and a Constant's width is its
    /// MAGNITUDE (65535 -> 2 bytes). Folding a wider variable into a narrower-looking constant
    /// under-marshals it: a uint32 parameter given `const 65535` read only two valid bytes and
    /// took register garbage for the rest. So the variable is kept when the constant would
    /// narrow it.
    /// </summary>
    private static Val ReplaceArg(Val arg, Func<Val, Val> replace)
    {
        var r = replace(arg);
        if (arg is Variable av && r is Constant rc && NaturalWidth(rc.Value) < av.Type.SizeOf())
            return arg;
        return r;
    }

    private static Instruction ReplaceUses(Instruction instr, Func<Val, Val> replace)
    {
        return instr switch
        {
            Return r => r with { Value = replace(r.Value), Tag = r.Tag == null ? null : replace(r.Tag) },
            Unary u => u with { Src = replace(u.Src) },
            Binary b => b with { Src1 = replace(b.Src1), Src2 = replace(b.Src2) },
            Copy c => c with { Src = replace(c.Src) },
            Bitcast bc => bc with { Src = replace(bc.Src) },
            JumpIfZero j => j with { Condition = replace(j.Condition) },
            JumpIfNotZero j => j with { Condition = replace(j.Condition) },
            // Call args marshal by each Val's own width in the backends, and a Constant's
            // width is its MAGNITUDE (65535 -> 2 bytes). Folding a wider variable into a
            // narrower-looking constant argument under-marshals it -- the callee's high
            // bytes arrive as register garbage (a uint32 param receiving const 65535 read
            // only 2 valid bytes). Keep the variable when the constant would narrow it.
            Call cl => cl with { Args = cl.Args.Select(a => ReplaceArg(a, replace)).ToList() },
            // Same marshalling, so the same guard, and by the same helper rather than by a
            // second copy of the rule. Neither was replaced here at all before: conservative
            // rather than wrong, but it left two instruction kinds out of every substitution
            // the optimizer makes.
            IndirectCall ic => ic with
            {
                FuncAddr = replace(ic.FuncAddr),
                Args = ic.Args.Select(a => ReplaceArg(a, replace)).ToList(),
            },
            GcAlloc ga => ga with { Size = ReplaceArg(ga.Size, replace) },
            BitCheck bc => bc with { Source = replace(bc.Source) },
            BitWrite bw => bw with { Target = replace(bw.Target), Src = replace(bw.Src) },
            BitSet bs => bs with { Target = replace(bs.Target) },
            BitClear bcl => bcl with { Target = replace(bcl.Target) },
            JumpIfEqual je => je with { Src1 = replace(je.Src1), Src2 = replace(je.Src2) },
            JumpIfNotEqual jne => jne with { Src1 = replace(jne.Src1), Src2 = replace(jne.Src2) },
            JumpIfLessThan jlt => jlt with { Src1 = replace(jlt.Src1), Src2 = replace(jlt.Src2) },
            JumpIfLessOrEqual jle => jle with { Src1 = replace(jle.Src1), Src2 = replace(jle.Src2) },
            JumpIfGreaterThan jgt => jgt with { Src1 = replace(jgt.Src1), Src2 = replace(jgt.Src2) },
            JumpIfGreaterOrEqual jge => jge with { Src1 = replace(jge.Src1), Src2 = replace(jge.Src2) },
            JumpIfBitSet jbs => jbs with { Source = replace(jbs.Source) },
            JumpIfBitClear jbc => jbc with { Source = replace(jbc.Source) },
            AugAssign aa => aa with { Operand = replace(aa.Operand) }, // Do NOT replace target
            LoadIndirect li => li with { SrcPtr = replace(li.SrcPtr) },
            StoreIndirect si => si with { Src = replace(si.Src), DstPtr = replace(si.DstPtr) },
            ArrayLoad al => al with { Index = replace(al.Index) },
            ArrayLoadFlash alf => alf with { Index = replace(alf.Index) },
            FlashLoadPtr flp => flp with { Ptr = replace(flp.Ptr), Index = replace(flp.Index) },
            InlineAsm ia when ia.Operands != null => ia with { Operands = ia.Operands.Select(replace).ToList() },
            ArrayStore ast => ast with { Index = replace(ast.Index), Src = replace(ast.Src) },
            // PtrName is a slot READ spelled as a string, not a Val -- a rename or
            // coalescing that only visited Val fields left the load/store reading
            // the dead name while the surviving slot went by its new one.
            BytearrayStore bst => bst with { Index = replace(bst.Index), Src = replace(bst.Src),
                PtrName = ReplacePtrName(bst.PtrName, replace) },
            BytearrayLoad bld => bld with { Index = replace(bld.Index),
                PtrName = ReplacePtrName(bld.PtrName, replace) },
            _ => instr,
        };
    }

    // A string-spelled slot name goes through the same replacement a Val would:
    // wrapped as a Variable, replaced, unwrapped. A replacement that is not a
    // Variable (a folded Constant) keeps the name -- a pointer slot cannot fold
    // to a literal.
    private static string ReplacePtrName(string name, Func<Val, Val> replace) =>
        replace(new Variable(name, DataType.UINT16)) is Variable rv ? rv.Name : name;

    private const int MaxUnrollTripCount = 16;

    // Max size increase (in IR instructions) allowed when unrolling a constant loop.
    // Tiny bodies still unroll (loop overhead dominates); heavy bodies stay as loops.
    private const int UnrollSizeBudget = 64;

    private static bool UnrollConstantLoops(Function func)
    {
        bool anyUnrolled = false;
        bool changed = true;
        while (changed)
        {
            changed = false;
            var body = func.Body;
            for (int i = 0; i < body.Count - 1; i++)
            {
                if (body[i] is not Label { Name: var lStart }) continue;
                if (body[i + 1] is not JumpIfGreaterOrEqual {
                    Src1: Variable { Name: var loopVar, Type: var loopType },
                    Src2: Constant { Value: var tripN },
                    Target: var lEnd }) continue;
                if (tripN <= 0 || tripN > MaxUnrollTripCount) continue;

                int backJumpIdx = -1, endLabelIdx = -1;
                for (int j = i + 2; j < body.Count - 1; j++)
                {
                    if (body[j] is Jump { Target: var jt } && jt == lStart &&
                        body[j + 1] is Label { Name: var lt } && lt == lEnd)
                    { backJumpIdx = j; endLabelIdx = j + 1; break; }
                }
                if (backJumpIdx < 0) continue;

                var loopBody = body.GetRange(i + 2, backJumpIdx - (i + 2));

                if (loopBody.Any(instr => instr is Jump { Target: var t } && t == lEnd)) continue;
                if (loopBody.Any(instr => instr is Jump { Target: var t2 } && t2 == lStart)) continue;

                // The increment must be the last non-DebugLine instruction in the loop body.
                // This prevents matching conditional increments inside if-blocks.
                int incrIdx = -1;
                for (int bi = loopBody.Count - 1; bi >= 0; bi--)
                {
                    if (loopBody[bi] is DebugLine) continue;
                    if (loopBody[bi] is AugAssign { Op: BinaryOp.Add, Target: Variable { Name: var tv }, Operand: Constant { Value: 1 } }
                        && tv == loopVar)
                        incrIdx = bi;
                    break;
                }
                if (incrIdx < 0) continue;

                int initValue = -1;
                for (int j = i - 1; j >= Math.Max(0, i - 20); j--)
                {
                    if (body[j] is Copy { Src: Constant { Value: var cv }, Dst: Variable { Name: var dv } } && dv == loopVar)
                    { initValue = cv; break; }
                    if (body[j] is Label) break;
                }
                if (initValue < 0) continue;

                int tripCount = tripN - initValue;
                if (tripCount <= 0 || tripCount > MaxUnrollTripCount) continue;

                // Size guard: unrolling replaces a (body + ~5 instr overhead) loop with
                // tripCount copies of the body, so the size delta is ~(tripCount-1)*body.
                // Only unroll when that increase is small — duplicating a heavy body (e.g.
                // a per-iteration I2C/SPI write) explodes flash, the opposite of the intent.
                int realBody = loopBody.Count(instr => instr is not (Label or DebugLine));
                if ((tripCount - 1) * realBody > UnrollSizeBudget) continue;

                var bodyLabels = new HashSet<string>(loopBody.OfType<Label>().Select(l => l.Name));
                var unrolled = new List<Instruction>();
                for (int k = initValue; k < tripN; k++)
                {
                    unrolled.Add(new Copy(new Constant(k), new Variable(loopVar, loopType)));
                    for (int bi = 0; bi < loopBody.Count; bi++)
                    {
                        if (bi == incrIdx) continue;
                        unrolled.Add(RenameBodyLabels(loopBody[bi], bodyLabels, k));
                    }
                }
                unrolled.Add(new Copy(new Constant(tripN), new Variable(loopVar, loopType)));

                body.RemoveRange(i, endLabelIdx - i + 1);
                body.InsertRange(i, unrolled);
                func.Body = body;
                anyUnrolled = true;
                changed = true;
                break;
            }
        }
        return anyUnrolled;
    }

    // -------------------------------------------------------------------------
    // Devirtualization helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Replace VirtualCall instructions with direct Calls wherever the target
    /// can be proven unambiguous.
    /// </summary>
    private static void DevirtualizeCalls(
        Function func,
        Dictionary<string, HashSet<string>> classChildren,
        Dictionary<string, HashSet<string>> classDirectMethods)
    {
        for (int i = 0; i < func.Body.Count; i++)
        {
            if (func.Body[i] is not VirtualCall vc) continue;

            bool devirt =
                // Rule 1: declared class is a leaf (no known subclasses).
                !classChildren.TryGetValue(vc.DeclaredClass, out var ch) || ch.Count == 0
                // Rule 3: no subclass in the subtree overrides the method.
                || IsMethodNeverOverriddenOpt(vc.DeclaredClass, vc.MethodName, classChildren, classDirectMethods);

            if (!devirt) continue;

            // Direct call: self is passed as the first argument per the PyMCU ABI.
            string target = vc.DefiningClass + "_" + vc.MethodName;
            var callArgs = new List<Val> { vc.Self };
            callArgs.AddRange(vc.Args);
            func.Body[i] = new Call(target, callArgs, vc.Dst);
        }
    }

    private static bool IsMethodNeverOverriddenOpt(
        string cls, string methodName,
        Dictionary<string, HashSet<string>> classChildren,
        Dictionary<string, HashSet<string>> classDirectMethods)
    {
        if (!classChildren.TryGetValue(cls, out var children)) return true;
        foreach (var child in children)
        {
            if (classDirectMethods.TryGetValue(child, out var dm) && dm.Contains(methodName))
                return false;
            if (!IsMethodNeverOverriddenOpt(child, methodName, classChildren, classDirectMethods))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Build vtable specs for classes that still have residual VirtualCall nodes
    /// after devirtualization.  Returns an empty list for all current programs.
    /// </summary>
    private static List<VtableSpec> BuildVtableSpecs(ProgramIR program)
    {
        // Collect (declaredClass, methodName) pairs that survived devirtualization.
        var needsVtable = new Dictionary<string, HashSet<string>>();
        foreach (var func in program.Functions)
        {
            foreach (var instr in func.Body)
            {
                if (instr is not VirtualCall vc) continue;
                if (!needsVtable.TryGetValue(vc.DeclaredClass, out var ms))
                    needsVtable[vc.DeclaredClass] = ms = new HashSet<string>();
                ms.Add(vc.MethodName);
            }
        }

        var specs = new List<VtableSpec>();
        foreach (var (cls, methods) in needsVtable)
        {
            // Build vtable: one entry per virtual method.
            var entries = methods
                .Select(m => new VtableEntry
                {
                    MethodName    = m,
                    DefiningClass = WalkMROForMethodOpt(cls, m, program.ClassDirectMethods,
                                                        program.ClassChildren),
                })
                .ToList();

            specs.Add(new VtableSpec { ClassName = cls, Entries = entries });
        }
        return specs;
    }

    private static string WalkMROForMethodOpt(
        string cls, string methodName,
        Dictionary<string, HashSet<string>> classDirectMethods,
        Dictionary<string, HashSet<string>> classChildren)
    {
        // We don't have classBasePrefixes here; do a BFS over classChildren inverse to find
        // the declaring class.  For the common case (leaf class or not overridden) the
        // DevirtualizeCalls pass already handled this; this path is rarely reached.
        string? current = cls;
        // Build a reverse map on the fly: child → parent via classChildren values.
        var childToParent = new Dictionary<string, string>();
        foreach (var (parent, children) in classChildren)
            foreach (var child in children)
                childToParent[child] = parent;

        while (current != null)
        {
            if (classDirectMethods.TryGetValue(current, out var dm) && dm.Contains(methodName))
                return current;
            childToParent.TryGetValue(current, out current);
        }
        return cls;
    }

    private static Instruction RenameBodyLabels(Instruction instr, HashSet<string> bodyLabels, int iteration)
    {
        string R(string lbl) => bodyLabels.Contains(lbl) ? $"{lbl}_u{iteration}" : lbl;
        return instr switch
        {
            Label l when bodyLabels.Contains(l.Name) => new Label($"{l.Name}_u{iteration}"),
            Jump j => new Jump(R(j.Target)),
            JumpIfZero j => new JumpIfZero(j.Condition, R(j.Target)),
            JumpIfNotZero j => new JumpIfNotZero(j.Condition, R(j.Target)),
            JumpIfEqual j => new JumpIfEqual(j.Src1, j.Src2, R(j.Target)),
            JumpIfNotEqual j => new JumpIfNotEqual(j.Src1, j.Src2, R(j.Target)),
            JumpIfLessThan j => new JumpIfLessThan(j.Src1, j.Src2, R(j.Target)),
            JumpIfLessOrEqual j => new JumpIfLessOrEqual(j.Src1, j.Src2, R(j.Target)),
            JumpIfGreaterThan j => new JumpIfGreaterThan(j.Src1, j.Src2, R(j.Target)),
            JumpIfGreaterOrEqual j => new JumpIfGreaterOrEqual(j.Src1, j.Src2, R(j.Target)),
            JumpIfBitSet j => new JumpIfBitSet(j.Source, j.Bit, R(j.Target)),
            JumpIfBitClear j => new JumpIfBitClear(j.Source, j.Bit, R(j.Target)),
            _ => instr,
        };
    }

    // =====================================================================
    //  Parameterized outlining of @inline expansions  (generic / target-agnostic)
    //
    //  An @inline method on a zero-cost-abstraction object must be inlined (the
    //  receiver has no runtime representation), so a driver that issues e.g.
    //  command(0x28), command(0x0C), ... force-inlines one copy per call, each
    //  copy differing only in the *folded* constant.  This pass detects those
    //  repeated copies and collapses them into a single real subroutine whose
    //  parameters are exactly the constants that vary across the call sites; every
    //  site becomes an ordinary Call.
    //
    //  The frontend brackets each @inline expansion with a marker whose FuncName
    //  carries InlineMarkerTag.  For each *innermost* tagged region this pass:
    //    1. canonicalises it (drops debug lines and unreferenced labels, runs
    //       region-local dead-store elimination, alpha-renames region-internal
    //       variables and labels) so two expansions of the same method become
    //       byte-identical modulo constants;
    //    2. groups structurally-identical regions and turns the constants that
    //       vary across the group into parameters (invariant ones stay baked);
    //    3. synthesises a void subroutine and rewrites each region to a Call.
    //  It iterates to a fixpoint so that collapsing an inner expansion can expose
    //  an outer one, then strips every remaining tagged marker.
    //
    //  Region-internal control flow is allowed as long as the region is
    //  single-entry / single-exit: every jump inside it targets a label inside it,
    //  and no label inside it is targeted from outside.  Liveness is then computed
    //  over the region's CFG (not textually), so a value defined on one branch and
    //  read on another is classified correctly.
    //
    //  Contracts:
    //   * Conservative — anything it cannot prove safe (control flow that leaves or
    //     re-enters the region, non-empty loop bodies, InlineAsm timing,
    //     memory-aliasing loads/stores, GC, error signalling, non-global live-in,
    //     any live-out, >4 varying constants, or a net size increase) is left
    //     exactly as the inliner produced it.
    //   * Cycle-preserving — the region's instruction sequence is moved verbatim,
    //     so a loop kept inside a subroutine still costs the same per iteration.
    //     Only loops with an *empty* body (hardware-ready polling) are accepted:
    //     a loop that does work per iteration is calibrated timing (bit-banged
    //     protocols, pulse counting) and the fixed CALL/RET added around it is not
    //     provably harmless, so such regions are rejected.
    //   * Error-model-safe — a region that can signal an error (SignalError, or a
    //     BranchOnError left by a call into a CanFail function) is rejected: the
    //     T-flag protocol aborts the *enclosing function*, and moving the raise
    //     into a subroutine would only abort the subroutine and then resume the
    //     caller's happy path.
    //   * Idempotent — afterwards no tagged markers remain, so re-running is a
    //     no-op.
    //   * Target-independent — emits only standard Function/Call IR; no backend
    //     needs to know this pass ran.
    // =====================================================================
    public const string InlineMarkerTag = "@inl:";

    private static bool IsInlineTag(Instruction i) =>
        i is InlineExpansionMarker m &&
        m.FuncName.StartsWith(InlineMarkerTag, StringComparison.Ordinal);

    // Side-effect-free arithmetic, Call, and region-internal control flow may be
    // moved into a subroutine. Everything else (asm, GC, error signalling,
    // pointer/array indirection, Return) disqualifies the region.
    private static bool IsOutlineable(Instruction i) =>
        i is Copy or Binary or Unary or Bitcast or Call ||
        // MMIO bit ops on ABSOLUTE addresses move safely into a subroutine: the
        // region is relocated verbatim (order preserved) and a MemoryAddress means
        // the same register from any function. This is what peripheral expansions
        // are made of -- an ADC read starts with BitSet(ADCSRA, ADSC), and its
        // exclusion kept every such region inline (4 unrolled sensor reads = 4
        // copies, ~320 B). Variable-targeted bit ops stay inline: their def/use
        // is not modeled by GetDst/RegisterUses, so liveness could misclassify.
        i is BitSet { Target: MemoryAddress } or BitClear { Target: MemoryAddress }
          or BitCheck { Source: MemoryAddress } ||
        i is Label || JumpTargetOf(i) != null;

    private static string? NameOf(Val? v) => v switch
    {
        Variable va => va.Name,
        Temporary t => t.Name,
        _ => null,
    };

    private static string? JumpTargetOf(Instruction i) => i switch
    {
        Jump j => j.Target,
        JumpIfZero j => j.Target,
        JumpIfNotZero j => j.Target,
        JumpIfEqual j => j.Target,
        JumpIfNotEqual j => j.Target,
        JumpIfLessThan j => j.Target,
        JumpIfLessOrEqual j => j.Target,
        JumpIfGreaterThan j => j.Target,
        JumpIfGreaterOrEqual j => j.Target,
        JumpIfBitSet j => j.Target,
        JumpIfBitClear j => j.Target,
        _ => null,
    };

    private sealed class RegionCanon
    {
        public required Function Func;
        public required int Start;          // index of the begin marker
        public required int End;            // index of the end marker
        public required string Callee;
        public required List<Instruction> Core;          // post-DCE region body
        public required Dictionary<string, int> Rename;  // local name -> canonical id
        public required Dictionary<string, int> LabelRename;  // label name -> canonical id
        public required HashSet<string> Inputs;          // names that are live-in locals
        public required List<Val> InputVals;             // live-in vals, canonical order
        public required string Signature;                // constants blanked
        public required List<long> HoleValues;           // one per blanked constant
        public required List<DataType> HoleTypes;        // inferred slot type
        public Val? LiveOutSite;                         // this site's produced value, if any
    }

    private static HashSet<Function> OutlineInlineExpansions(ProgramIR program, HashSet<string> globalNames,
        PgoProfile? profile)
    {
        int counter = 0;
        // Functions that held an @inline marker going in: the ones this pass strips.
        var hadTags = program.Functions.Where(f => f.Body.Any(IsInlineTag)).ToHashSet();
        // Sites inside functions that DFE is about to drop must not be counted:
        // a group that looks shared across eight dead call sites and one live one
        // would pay for a subroutine nobody but that single site calls. The live
        // set does not change here (the synthesised subroutines carry no markers).
        var live = program.Functions.Any(f => f.Name == "main")
            ? ComputeReachableFunctions(program)
            : null;
        // Fixpoint. Each step either outlines a viable group (rewriting its sites
        // to Calls) or, when no group is viable, "promotes" the current innermost
        // regions by dropping their boundary markers — which de-nests them and
        // exposes the enclosing expansion as the next innermost candidate. Both
        // operations strictly reduce the tagged-marker count, so this terminates;
        // the bound is a safety net.
        // Regions the profile vetoed are recorded per function and marked once,
        // after the fixpoint: inserting mid-round would shift the region indices
        // the round is still using.
        var hotKept = new Dictionary<Function, int>();
        int budget = 100000;
        while (budget-- > 0)
        {
            if (OutlineOneRound(program, globalNames, live, ref counter, profile, hotKept)) continue;
            if (PromoteInnermostRegions(program)) continue;
            break;
        }

        // Strip any stragglers; un-outlined @inline regions simply stay inline.
        // After this the IR holds no tagged markers (idempotent) and backends only
        // ever see the untouched non-@inline markers.
        foreach (var func in program.Functions)
            func.Body.RemoveAll(IsInlineTag);

        foreach (var (func, kept) in hotKept)
            func.Body.Insert(0, new DebugLine(0,
                $"pgo: kept {kept} region(s) inline -- hot under the workload", ""));

        return hadTags;
    }

    private static bool OutlineOneRound(
        ProgramIR program, HashSet<string> globalNames, HashSet<string>? live, ref int counter,
        PgoProfile? profile, Dictionary<Function, int> hotKept)
    {
        // How often each label is jumped to program-wide, so a region can tell its
        // own internal edges from an edge that crosses its boundary.
        var jumpTargetCounts = new Dictionary<string, int>();
        foreach (var func in program.Functions)
            foreach (var instr in func.Body)
                if (JumpTargetOf(instr) is string t)
                    jumpTargetCounts[t] = jumpTargetCounts.GetValueOrDefault(t) + 1;

        var paramTypeMemo = new Dictionary<string, List<DataType>>();
        var livenessMemo = new Dictionary<Function, List<HashSet<string>>?>();
        var groups = new Dictionary<string, List<RegionCanon>>();
        foreach (var func in program.Functions)
        {
            if (live != null && !live.Contains(func.Name)) continue;
            foreach (var (start, end, callee) in FindInnermostTaggedRegions(func))
            {
                var canon = TryCanonicalizeRegion(program, func, start, end, callee,
                    globalNames, jumpTargetCounts, paramTypeMemo, livenessMemo);
                if (canon == null) continue;
                string key = callee + "" + canon.Signature;
                if (!groups.TryGetValue(key, out var list))
                    groups[key] = list = new List<RegionCanon>();
                list.Add(canon);
            }
        }

        foreach (var kv in groups)
            if (kv.Value.Count >= 2 &&
                TryOutlineGroup(program, kv.Value, ref counter, profile, hotKept))
                return true;
        return false;
    }

    // Drop the boundary markers of every innermost tagged region, promoting its
    // body into the enclosing expansion (which becomes innermost next round).
    // Returns whether anything was removed.
    private static bool PromoteInnermostRegions(ProgramIR program)
    {
        bool any = false;
        foreach (var func in program.Functions)
        {
            var regions = FindInnermostTaggedRegions(func);
            if (regions.Count == 0) continue;
            var drop = new List<int>();
            foreach (var (start, end, _) in regions) { drop.Add(start); drop.Add(end); }
            drop.Sort();
            for (int i = drop.Count - 1; i >= 0; i--)
                func.Body.RemoveAt(drop[i]);
            any = true;
        }
        return any;
    }

    // Tagged regions that contain no nested tagged region (process these first;
    // outlining them exposes the enclosing ones on the next fixpoint round).
    private static List<(int start, int end, string callee)> FindInnermostTaggedRegions(Function func)
    {
        var body = func.Body;
        var open = new List<int>();                       // stack of begin indices
        var calleeOf = new Dictionary<int, string>();
        var hasNested = new HashSet<int>();               // begin had a nested begin
        var regions = new List<(int, int, string)>();
        for (int i = 0; i < body.Count; i++)
        {
            if (body[i] is not InlineExpansionMarker m) continue;
            if (!m.FuncName.StartsWith(InlineMarkerTag, StringComparison.Ordinal)) continue;
            if (!m.IsEnd)
            {
                if (open.Count > 0) hasNested.Add(open[^1]);
                open.Add(i);
                calleeOf[i] = m.FuncName.Substring(InlineMarkerTag.Length);
            }
            else
            {
                if (open.Count == 0) continue;            // unbalanced; skip defensively
                int start = open[^1];
                open.RemoveAt(open.Count - 1);
                if (!hasNested.Contains(start))
                    regions.Add((start, i, calleeOf[start]));
            }
        }
        return regions;
    }

    private static RegionCanon? TryCanonicalizeRegion(
        ProgramIR program, Function func, int start, int end, string callee,
        HashSet<string> globalNames, Dictionary<string, int> jumpTargetCounts,
        Dictionary<string, List<DataType>> paramTypeMemo,
        Dictionary<Function, List<HashSet<string>>?> livenessMemo)
    {
        var body = func.Body;
        var raw = new List<Instruction>();
        for (int i = start + 1; i < end; i++)
        {
            switch (body[i])
            {
                case DebugLine: continue;
                case InlineExpansionMarker: return null;
                default:
                    if (!IsOutlineable(body[i])) return null;
                    if (RegionHasUnsupportedVal(body[i])) return null;
                    // The T-flag error model aborts the *enclosing function*: a
                    // raise reached from inside a subroutine would unwind only the
                    // subroutine and resume the caller's happy path.
                    if (body[i] is Call c && CanFail(program, c.FunctionName)) return null;
                    // A tagged call has TWO dsts (RFC 0009) and the region machinery
                    // has one live-out channel. Phase 1 keeps such regions whole.
                    if (body[i] is Call { TagDst: not null }) return null;
                    raw.Add(body[i]);
                    break;
            }
        }
        if (raw.Count == 0) return null;

        // Single entry, single exit. Every jump in the region must land on a label
        // in the region, and no jump outside it may land on one of those labels —
        // otherwise moving the code into a subroutine would break a control-flow
        // edge that crosses the boundary.
        var labelsInside = new HashSet<string>();
        foreach (var ins in raw)
            if (ins is Label lab && !labelsInside.Add(lab.Name)) return null;   // duplicate
        var targetedInside = new Dictionary<string, int>();
        foreach (var ins in raw)
            if (JumpTargetOf(ins) is string t)
            {
                if (!labelsInside.Contains(t)) return null;                     // jump leaves
                targetedInside[t] = targetedInside.GetValueOrDefault(t) + 1;
            }
        foreach (var l in labelsInside)
            if (jumpTargetCounts.GetValueOrDefault(l) > targetedInside.GetValueOrDefault(l))
                return null;
        // Labels nothing jumps to carry no meaning; dropping them keeps the
        // canonical form of a straight-line region what it was before.
        raw.RemoveAll(ins => ins is Label l && !targetedInside.ContainsKey(l.Name));
        if (raw.Count == 0) return null;

        if (!LoopBodiesAreEmpty(raw)) return null;

        // Live-in / closed-region classification over the region's CFG.
        // A local live on entry is an *input*: it becomes a parameter passed by
        // value at each call site. A local defined in the region whose value is
        // read after the region is a live-out — the region is not closed, so we
        // bail. Globals flow in and out by name and are referenced directly.
        var defined = new HashSet<string>();
        foreach (var ins in raw)
            if (NameOf(GetDst(ins)) is string d) defined.Add(d);
        var liveInVal = new Dictionary<string, Val>();
        foreach (var ins in raw)
            RegisterUses(ins, v => { if (NameOf(v) is string n) liveInVal.TryAdd(n, v); });

        var inputs = new HashSet<string>();
        foreach (var n in Liveness(raw)[0])
        {
            if (globalNames.Contains(n)) continue;     // read-only global, referenced directly
            if (defined.Contains(n)) return null;      // mixed role
            inputs.Add(n);
        }
        // A region def escapes only if some path after the region reads it before
        // redefining it. The inliner reuses names (e.g. inline2._nibble.base) across
        // sibling expansions, so a plain "read anywhere outside" test gives false
        // positives — the next expansion rewrites the name before reading it. Walk
        // forward from the region end and decide per name.
        var after = FunctionLiveness(func, livenessMemo);
        var escaping = new List<string>();
        foreach (var d in defined)
        {
            if (globalNames.Contains(d)) return null;
            bool escapes = after != null ? after[end + 1].Contains(d) : IsLiveAfter(body, end, d);
            if (escapes) escaping.Add(d);
        }
        // Exactly ONE escaping def: the region PRODUCES a value (a sensor read, a
        // computed checksum) -- outline it as a returning subroutine. The Return
        // appended here anchors the def through the region DCE, the canonical
        // rename and the signature; TryOutlineGroup keeps it as the subroutine's
        // return and each call site receives the value in its Call dst.
        Val? liveOutSite = null;
        if (escaping.Count == 1)
        {
            string lo = escaping[0];
            for (int i = raw.Count - 1; i >= 0 && liveOutSite == null; i--)
                if (NameOf(GetDst(raw[i])) == lo) liveOutSite = GetDst(raw[i]);
            if (liveOutSite is not (Temporary or Variable)) return null;
            raw.Add(new Return(liveOutSite));
        }
        else if (escaping.Count > 1) return null;

        // Region-local dead-store elimination (removes folded-but-unused copies
        // the inliner leaves behind, so sibling expansions canonicalise alike).
        var core = new List<Instruction>(raw);
        for (bool removed = true; removed;)
        {
            removed = false;
            var live = Liveness(core);
            var labelAt = LabelIndex(core);
            for (int i = 0; i < core.Count; i++)
            {
                if (core[i] is not (Copy or Binary or Unary or Bitcast)) continue;
                if (NameOf(GetDst(core[i])) is not string dn) continue;
                bool liveOut = false;
                foreach (int s in Successors(core, labelAt, i))
                    if (live[s].Contains(dn)) { liveOut = true; break; }
                if (liveOut) continue;
                core.RemoveAt(i);
                removed = true;
                break;
            }
        }
        if (core.Count == 0) return null;

        // Canonical local rename: id by first appearance (uses before dst, so an
        // input gets a lower id than the value it feeds — and the ordering is
        // identical for two structurally-equal regions).
        var rename = new Dictionary<string, int>();
        int next = 0;
        void See(Val? v)
        {
            if (NameOf(v) is string n && !globalNames.Contains(n) && !rename.ContainsKey(n))
                rename[n] = next++;
        }
        foreach (var ins in core)
        {
            RegisterUses(ins, See);
            See(GetDst(ins));
            // Call.TagDst is a second dst GetDst does not reach (RFC 0009).
            if (ins is Call { TagDst: { } td }) See(td);
        }
        // Same for labels, so two copies of the same expansion — whose labels the
        // inliner numbered differently — canonicalise to the same signature.
        var labelRename = new Dictionary<string, int>();
        foreach (var ins in core)
        {
            string? l = ins is Label lb ? lb.Name : JumpTargetOf(ins);
            if (l != null && !labelRename.ContainsKey(l)) labelRename[l] = labelRename.Count;
        }

        // An input whose only uses were dead-store-eliminated no longer appears;
        // keep only inputs that survive in the canonical body.
        inputs.RemoveWhere(n => !rename.ContainsKey(n));
        // Inputs in canonical (id) order, with the actual val each site passes.
        var inputOrder = inputs.OrderBy(n => rename[n]).ToList();
        var inputVals = inputOrder.Select(n => liveInVal[n]).ToList();

        var sig = new StringBuilder();
        var holeVals = new List<long>();
        var holeTypes = new List<DataType>();
        foreach (var ins in core)
            EmitCanon(program, ins, rename, labelRename, inputs, sig, holeVals, holeTypes, paramTypeMemo);

        return new RegionCanon
        {
            Func = func, Start = start, End = end, Callee = callee,
            Core = core, Rename = rename, LabelRename = labelRename,
            Inputs = inputs, InputVals = inputVals,
            Signature = sig.ToString(), HoleValues = holeVals, HoleTypes = holeTypes,
            LiveOutSite = liveOutSite,
        };
    }

    private static bool CanFail(ProgramIR program, string funcName) =>
        program.Functions.FirstOrDefault(f => f.Name == funcName)?.CanFail ?? false;

    private static Dictionary<string, int> LabelIndex(List<Instruction> code)
    {
        var map = new Dictionary<string, int>();
        for (int i = 0; i < code.Count; i++)
            if (code[i] is Label l) map[l.Name] = i;
        return map;
    }

    // CFG successors of instruction i, as indices into `code`. An index equal to
    // code.Count is the fall-through exit. Error-model edges (a local catch label,
    // a BranchOnError handler) are added *on top of* the fall-through rather than
    // replacing it, so the liveness built on this is never an underestimate.
    private static IEnumerable<int> Successors(
        List<Instruction> code, Dictionary<string, int> labelAt, int i)
    {
        switch (code[i])
        {
            case Return: yield break;
            case Jump j: yield return labelAt[j.Target]; yield break;
            case SignalError { CatchLabel: string cl } when labelAt.ContainsKey(cl):
                yield return labelAt[cl];
                break;
            case BranchOnError b when labelAt.ContainsKey(b.ErrorLabel):
                yield return labelAt[b.ErrorLabel];
                break;
            default:
                if (JumpTargetOf(code[i]) is string t) yield return labelAt[t];
                break;
        }
        yield return i + 1;
    }

    // Backward liveness over a CFG. Entry [i] holds the set of names live *before*
    // instruction i; index code.Count is the exit, where nothing is live. Computed
    // to a fixpoint so back-edges are handled.
    private static List<HashSet<string>> Liveness(List<Instruction> code)
    {
        var labelAt = LabelIndex(code);
        int n = code.Count;
        var live = new List<HashSet<string>>(n + 1);
        for (int i = 0; i <= n; i++) live.Add(new HashSet<string>());
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = n - 1; i >= 0; i--)
            {
                var set = new HashSet<string>();
                foreach (int s in Successors(code, labelAt, i)) set.UnionWith(live[s]);
                if (NameOf(GetDst(code[i])) is string d) set.Remove(d);
                RegisterUses(code[i], v => { if (NameOf(v) is string u) set.Add(u); });
                if (set.SetEquals(live[i])) continue;
                live[i] = set;
                changed = true;
            }
        }
        return live;
    }

    // In this codebase @inline also means "do not change my cycle count": a loop
    // that does work per iteration is calibrated timing (bit-banged protocols,
    // pulse counting). Outlining preserves the per-iteration cost but adds a fixed
    // CALL/RET, which is not provably harmless there, so only loops whose body is
    // empty — a bare "wait until the hardware is ready" poll — are accepted.
    private static bool LoopBodiesAreEmpty(List<Instruction> code)
    {
        var labelAt = LabelIndex(code);
        for (int i = 0; i < code.Count; i++)
        {
            if (JumpTargetOf(code[i]) is not string t) continue;
            int back = labelAt[t];
            if (back >= i) continue;                       // forward jump: not a loop
            for (int k = back; k <= i; k++)
                if (code[k] is not Label && JumpTargetOf(code[k]) == null) return false;
        }
        return true;
    }

    // Liveness for a whole function body, or null when its CFG cannot be resolved
    // (a jump to a label defined elsewhere) and callers must fall back to the
    // textual walk. Cached per outlining round: a round inspects every region
    // before it rewrites anything, so the bodies do not move underneath it.
    private static List<HashSet<string>>? FunctionLiveness(
        Function func, Dictionary<Function, List<HashSet<string>>?> memo)
    {
        if (memo.TryGetValue(func, out var cached)) return cached;
        var labelAt = LabelIndex(func.Body);
        foreach (var ins in func.Body)
            if (JumpTargetOf(ins) is string t && !labelAt.ContainsKey(t))
                return memo[func] = null;
        return memo[func] = Liveness(func.Body);
    }

    // True if `name` may be read after `endIdx` before being redefined. A straight
    // forward walk suffices for the straight-line driver sequences we outline; any
    // control flow before resolution is treated conservatively as live.
    private static bool IsLiveAfter(List<Instruction> body, int endIdx, string name)
    {
        for (int i = endIdx + 1; i < body.Count; i++)
        {
            var ins = body[i];
            bool reads = false;
            RegisterUses(ins, v => { if (NameOf(v) == name) reads = true; });
            if (reads) return true;
            if (NameOf(GetDst(ins)) == name) return false;     // redefined before any read
            if (JumpTargetOf(ins) != null) return true;        // branch -> conservative
        }
        return false;
    }

    // Reject vals the outliner does not model (floats, flash/array/funcref refs).
    private static bool RegionHasUnsupportedVal(Instruction ins)
    {
        bool bad = false;
        void Check(Val? v)
        {
            if (v is FloatConstant or ArrayBase or FunctionRef or FlashStrAddr) bad = true;
        }
        Check(GetDst(ins));
        RegisterUses(ins, Check);
        return bad;
    }

    // Serialise one instruction with constants blanked to '#'.  EmitCanon and
    // RebuildOutlined MUST visit constant-bearing slots in the SAME order.
    private static void EmitCanon(
        ProgramIR program, Instruction ins, Dictionary<string, int> rename,
        Dictionary<string, int> labelRename, HashSet<string> inputs,
        StringBuilder sig, List<long> holeVals, List<DataType> holeTypes,
        Dictionary<string, List<DataType>> paramTypeMemo)
    {
        void Slot(Val v, DataType ctx)
        {
            if (v is Constant c) { sig.Append('#'); holeVals.Add(c.Value); holeTypes.Add(ctx); }
            else sig.Append(CanonTok(v, rename, inputs));
        }

        // Control flow is matched structurally, never parameterised: a jump
        // operand stays a literal in the signature, so two regions only group
        // when they branch on the same constants.
        if (ins is Label or Jump || JumpTargetOf(ins) != null)
        {
            void Cmp(Val v) =>
                sig.Append(v is Constant k ? "k" + k.Value : CanonTok(v, rename, inputs)).Append(',');
            switch (ins)
            {
                case Label l: sig.Append("L").Append(labelRename[l.Name]).Append(":;"); return;
                case Jump: break;
                case JumpIfZero j: sig.Append("jz,"); Cmp(j.Condition); break;
                case JumpIfNotZero j: sig.Append("jnz,"); Cmp(j.Condition); break;
                case JumpIfEqual j: sig.Append("jeq,"); Cmp(j.Src1); Cmp(j.Src2); break;
                case JumpIfNotEqual j: sig.Append("jne,"); Cmp(j.Src1); Cmp(j.Src2); break;
                case JumpIfLessThan j: sig.Append("jlt,"); Cmp(j.Src1); Cmp(j.Src2); break;
                case JumpIfLessOrEqual j: sig.Append("jle,"); Cmp(j.Src1); Cmp(j.Src2); break;
                case JumpIfGreaterThan j: sig.Append("jgt,"); Cmp(j.Src1); Cmp(j.Src2); break;
                case JumpIfGreaterOrEqual j: sig.Append("jge,"); Cmp(j.Src1); Cmp(j.Src2); break;
                case JumpIfBitSet j: sig.Append("jbs,"); Cmp(j.Source); sig.Append(j.Bit).Append(','); break;
                case JumpIfBitClear j: sig.Append("jbc,"); Cmp(j.Source); sig.Append(j.Bit).Append(','); break;
            }
            sig.Append("->L").Append(labelRename[JumpTargetOf(ins)!]).Append(';');
            return;
        }

        // MMIO bit ops and the live-out Return: encoded literally (an MMIO address
        // and bit are structural -- two regions touching different registers must
        // NEVER group), no constant holes.
        switch (ins)
        {
            case BitSet bs:
                sig.Append("bset,").Append(CanonTok(bs.Target, rename, inputs))
                   .Append('.').Append(bs.Bit).Append(';');
                return;
            case BitClear bcl:
                sig.Append("bclr,").Append(CanonTok(bcl.Target, rename, inputs))
                   .Append('.').Append(bcl.Bit).Append(';');
                return;
            case BitCheck bck:
                sig.Append(CanonTok(bck.Dst, rename, inputs)).Append("=bchk,")
                   .Append(CanonTok(bck.Source, rename, inputs)).Append('.').Append(bck.Bit).Append(';');
                return;
            case Return r:
                sig.Append("ret,").Append(CanonTok(r.Value, rename, inputs))
                   .Append(CanonTok(r.Tag, rename, inputs)).Append(';');
                return;
        }

        sig.Append(CanonTok(GetDst(ins), rename, inputs)).Append('=');
        switch (ins)
        {
            case Copy c: sig.Append("cp,"); Slot(c.Src, GetDataType(c.Dst)); break;
            case Bitcast bc: sig.Append("bc,"); Slot(bc.Src, GetDataType(bc.Dst)); break;
            case Unary u: sig.Append("un").Append((int)u.Op).Append(','); Slot(u.Src, GetDataType(u.Dst)); break;
            case Binary b:
                sig.Append("bin").Append((int)b.Op).Append(',');
                Slot(b.Src1, GetDataType(b.Dst));
                Slot(b.Src2, GetDataType(b.Dst));
                break;
            case Call cl:
                // A tagged call is a different instruction shape from an untagged
                // call to the same callee (RFC 0009) -- the tag dst is part of the
                // signature so the two never share an outlined body.
                sig.Append("call:").Append(cl.FunctionName).Append('/').Append(cl.Args.Count).Append(',')
                   .Append(CanonTok(cl.TagDst, rename, inputs)).Append(',');
                for (int i = 0; i < cl.Args.Count; i++)
                    Slot(cl.Args[i], CalleeParamType(program, cl.FunctionName, i, paramTypeMemo));
                break;
        }
        sig.Append(';');
    }

    private static string CanonTok(Val? v, Dictionary<string, int> rename, HashSet<string> inputs)
    {
        string Tok(string name) =>
            rename.TryGetValue(name, out int id) ? (inputs.Contains(name) ? "p" + id : "t" + id)
                                                 : "G:" + name;   // read-only global
        return v switch
        {
            null => "_",
            NoneVal => "_",
            Variable va => Tok(va.Name),
            Temporary t => Tok(t.Name),
            MemoryAddress m => "M" + m.Address + "." + (int)m.Type,
            _ => "?" + v.GetType().Name,
        };
    }

    private static DataType CalleeParamType(
        ProgramIR program, string callee, int idx, Dictionary<string, List<DataType>> memo)
    {
        if (!memo.TryGetValue(callee, out var types))
        {
            types = new List<DataType>();
            var f = program.Functions.FirstOrDefault(x => x.Name == callee);
            if (f != null)
                foreach (var pn in f.Params)
                {
                    DataType t = DataType.UNKNOWN;
                    foreach (var ins in f.Body)
                    {
                        if (NameOf(GetDst(ins)) == pn) { t = GetDataType(GetDst(ins)); if (t != DataType.UNKNOWN) break; }
                        DataType found = DataType.UNKNOWN;
                        RegisterUses(ins, v => { if (NameOf(v) == pn) { var dt = GetDataType(v); if (dt != DataType.UNKNOWN) found = dt; } });
                        if (found != DataType.UNKNOWN) { t = found; break; }
                    }
                    types.Add(t);
                }
            memo[callee] = types;
        }
        return idx < types.Count ? types[idx] : DataType.UNKNOWN;
    }

    // Is the parameter at position `idx` of `callee` an address -- used as a
    // bytearray load/store base or an indirect pointer, directly or by being
    // forwarded to another pointer parameter? The declared Variable tag cannot
    // answer this: a bytearray field's flat var records the element type (u8),
    // not the address width, so the only truthful signal is how the body uses it.
    // `memo` memoizes by callee/index; `visiting` guards the forwarding recursion.
    private static bool CalleeParamIsPointer(
        ProgramIR program, string callee, int idx, Dictionary<string, bool> memo,
        HashSet<string>? visiting = null)
    {
        string key = callee + "/" + idx;
        if (memo.TryGetValue(key, out bool memoized)) return memoized;
        var f = program.Functions.FirstOrDefault(x => x.Name == callee);
        if (f == null || idx >= f.Params.Count) { memo[key] = false; return false; }
        string pn = f.Params[idx];
        visiting ??= new HashSet<string>();
        if (!visiting.Add(key)) return false;              // cycle: not provably a pointer
        bool result = false;
        foreach (var ins in f.Body)
        {
            bool direct = ins switch
            {
                BytearrayLoad bl => bl.PtrName == pn,
                BytearrayStore bs => bs.PtrName == pn,
                LoadIndirect li => NameOf(li.SrcPtr) == pn,
                StoreIndirect si => NameOf(si.DstPtr) == pn,
                _ => false,
            };
            if (direct) { result = true; break; }
            // Forwarded: the param is passed positionally to another callee whose
            // matching parameter is itself a pointer.
            if (ins is Call cl)
                for (int a = 0; a < cl.Args.Count; a++)
                    if (NameOf(cl.Args[a]) == pn
                        && CalleeParamIsPointer(program, cl.FunctionName, a, memo, visiting))
                    { result = true; break; }
            if (result) break;
        }
        visiting.Remove(key);
        memo[key] = result;
        return result;
    }

    // ── Constant-argument call dedup ────────────────────────────────────────────────
    // A void call whose arguments are all compile-time constants marshals those
    // constants at every site -- an init sequence like the SSD1306's calls
    // writeto(addr, temp, 2) dozens of times, each copy loading the same five
    // bytes of immediates (~10 bytes of LDI) before the RCALL. When two or more
    // sites call the same callee with structurally identical constant arguments,
    // the marshalling is shared: one synthesized zero-arg subroutine holds the
    // single constant-bearing call and each site collapses to a bare RCALL.
    //
    // The stub is an ordinary CanFail function when the callee can fail, so the
    // T-flag protocol survives intact: the stub's own BranchOnError re-signals T
    // to the caller, and the site's original BranchOnError still reads it. Nothing
    // about the call's semantics changes -- the sites still execute the call, they
    // just no longer each carry the argument loads.
    private static bool IsConstCallArg(Val v) =>
        v is Constant or ArrayBase or MemoryAddress;

    private static string ConstArgKey(Val v) => v switch
    {
        Constant c        => "c" + c.Value,
        ArrayBase ab      => "a" + ab.ArrayName,
        MemoryAddress mem => "m" + mem.Address,
        _                 => "?",
    };

    // Bytes a constant argument costs to marshal at a call site: one LDI per
    // register byte. Used only as the dedup win estimate -- small enough that a
    // single-byte argument repeated a few times is not worth a stub.
    private static int ArgMarshalBytes(Val v) => v switch
    {
        Constant c        => c.Value is >= 0 and <= 255 ? 2
                           : c.Value is >= -32768 and <= 65535 ? 4 : 8,
        ArrayBase         => 4,
        MemoryAddress     => 4,
        _                 => 4,
    };

    private static void DeduplicateConstantCalls(ProgramIR program)
    {
        var canFail = program.Functions
            .GroupBy(f => f.Name)
            .ToDictionary(g => g.Key, g => g.Any(f => f.CanFail));

        // Key = callee + serialized constant args. Sites grouped program-wide so
        // identical calls in different functions still share one stub.
        var groups = new Dictionary<string, (Call proto, List<(Function fn, int idx)> sites)>();
        foreach (var fn in program.Functions)
        {
            for (int i = 0; i < fn.Body.Count; i++)
            {
                if (fn.Body[i] is not Call c) continue;
                if (c.Dst is not NoneVal) continue;            // void calls only
                if (c.Args.Count == 0) continue;
                if (!c.Args.All(IsConstCallArg)) continue;
                if (!canFail.ContainsKey(c.FunctionName)) continue; // unknown callee
                string key = c.FunctionName + "\x1f"
                    + string.Join("\x1f", c.Args.Select(ConstArgKey));
                if (!groups.TryGetValue(key, out var g))
                    groups[key] = g = (c, new List<(Function, int)>());
                g.sites.Add((fn, i));
            }
        }

        int counter = 0;
        foreach (var (proto, sites) in groups.Values)
        {
            int marshal = proto.Args.Sum(ArgMarshalBytes);
            bool calleeFails = canFail[proto.FunctionName];
            // Net win = marshal saved at every site minus the stub's own
            // marshal + RCALL + RET (+ the propagation edge when it can fail).
            int stubCost = marshal + 4 + (calleeFails ? 8 : 0);
            if ((long)sites.Count * marshal - stubCost <= 4) continue;

            string stubName = $"__pymcu_callstub_{counter++}";
            var body = new List<Instruction>
            {
                new Call(proto.FunctionName,
                         proto.Args.Select(CloneValForStub).ToList(),
                         new NoneVal()),
            };
            if (calleeFails)
            {
                string prop = $"__exn_prop_{stubName}";
                body.Add(new BranchOnError(prop));
                body.Add(new Return(new NoneVal()));
                body.Add(new Label(prop));
                body.Add(new SignalError(new Constant(0)));
            }
            else
            {
                body.Add(new Return(new NoneVal()));
            }
            program.Functions.Add(new Function
            {
                Name = stubName,
                Params = new List<string>(),
                ReturnType = DataType.VOID,
                Body = body,
                IsInline = false,
                CanFail = calleeFails,
            });
            foreach (var (fn, idx) in sites)
                fn.Body[idx] = new Call(stubName, new List<Val>(), new NoneVal());
        }
    }

    // Clone a constant Val for reuse inside the synthesized stub body. Records are
    // immutable so sharing is safe, but a copy keeps the IR's one-node-one-site
    // convention and guards against a later pass mutating an operand in place.
    private static Val CloneValForStub(Val v) => v switch
    {
        Constant c        => new Constant(c.Value, c.Text),
        ArrayBase ab      => new ArrayBase(ab.ArrayName),
        MemoryAddress mem => new MemoryAddress(mem.Address, mem.Type),
        _                 => v,
    };

    // Target-agnostic word-cost proxy for the size guard. A call is a long
    // (2-word) instruction plus one setup instruction per argument, and every
    // absolute-address memory operand costs an extra word (LDS/STS on AVR, a
    // literal address elsewhere) — without that the guard badly underestimates
    // MMIO-heavy driver code and refuses profitable groups.
    private static int InstrCost(Instruction i)
    {
        if (i is Label) return 0;
        int words = i is Call c ? 2 + c.Args.Count + (c.TagDst != null ? 1 : 0) : 1;
        if (GetDst(i) is MemoryAddress) words++;
        RegisterUses(i, v => { if (v is MemoryAddress) words++; });
        return words;
    }

    // PGO veto for a group of identical regions. A region's blocks are its own
    // internal labels plus the block that falls through into it (the last Label
    // before the region, else the function entry). ANY region hot (>= 1% of the
    // workload's cycles) means outlining it would put a CALL/RET inside timed
    // code the profile shows matters.
    private static bool GroupIsHotByProfile(
        List<RegionCanon> regions, PgoProfile profile)
    {
        ulong total = profile.TotalCycles;
        if (total == 0) return false;
        foreach (var r in regions)
        {
            string enclosing = r.Func.Name;
            for (int i = r.Start - 1; i >= 0; i--)
                if (r.Func.Body[i] is Label l) { enclosing = l.Name; break; }
            ulong cycles = profile.BlockCycles(enclosing);
            foreach (var lab in r.Core.OfType<Label>())
                cycles += profile.BlockCycles(lab.Name);
            if (cycles * 100 >= total) return true;
        }
        return false;
    }

    private static bool TryOutlineGroup(ProgramIR program, List<RegionCanon> regions, ref int counter,
        PgoProfile? profile, Dictionary<Function, int>? hotKept)
    {
        var r0 = regions[0];
        int nHoles = r0.HoleValues.Count;

        // Which blanked constants actually vary across the call sites.
        var variant = new List<int>();
        for (int k = 0; k < nHoles; k++)
        {
            long v0 = r0.HoleValues[k];
            if (regions.Any(r => r.HoleValues[k] != v0)) variant.Add(k);
        }
        // Live-in inputs (one parameter each) come first, then the varying
        // constants.  Inputs and structure are identical across the group by
        // construction (the signature encodes them), so r0 defines the layout.
        var inputNames = r0.InputVals.Select(NameOf).ToList();
        int nInputs = inputNames.Count;
        int nParams = nInputs + variant.Count;
        // nParams == 0 is the ideal case (byte-identical copies), not a failure.
        if (nParams > 4) return false;                        // argument limit

        int nSites = regions.Count;
        if (r0.Core.Count < 2) return false;
        // Net size proof.  Cost is a target-agnostic word proxy: a Call costs
        // 2 + argc (load each argument, then a long call), every other
        // instruction 1, a Label 0.
        //   inline  = nSites * bodyCost
        //   outline = bodyCost + 1 (ret) + nParams (prologue) + nSites * call
        // The live-out Return (when present) exists only in the outlined form --
        // exclude it from the per-site inline cost; the formula's +1 covers the ret.
        long bodyCost = r0.Core.Sum(i => i is Return ? 0 : InstrCost(i));
        long inlineTotal = (long)nSites * bodyCost;
        long outlineTotal = bodyCost + 1 + nParams + (long)nSites * (nParams + 2);
        // PGO: the workload vetoes the size proof but never overrides it. A group
        // any scenario shows hot is never outlined: the CALL/RET would land inside
        // timed code. Only a flipped decision counts as the profile's work -- a
        // veto that merely agrees with the cost model gets no marker.
        if (profile != null
                && outlineTotal < inlineTotal
                && GroupIsHotByProfile(regions, profile))
        {
            if (hotKept != null)
                foreach (var r in regions)
                    hotKept[r.Func] = hotKept.GetValueOrDefault(r.Func) + 1;
            return false;
        }
        if (outlineTotal >= inlineTotal) return false;

        // Parameter types.  Inputs take their val's type; varying constants take
        // the inferred slot type widened to cover the actual values.
        var inputParamIndex = new Dictionary<string, int>();
        for (int i = 0; i < nInputs; i++)
        {
            string? n = inputNames[i];
            if (n == null) return false;
            inputParamIndex[n] = i;
        }
        // Each input's parameter width. A live-in that carries an address -- used as a
        // bytearray/indirect pointer base, or passed on to a pointer-typed callee
        // parameter -- must stay pointer-wide even when its own Variable tag says u8:
        // a bytearray instance field's flat var records the element type, and typing the
        // parameter u8 made the call site marshal only the low address byte, so the
        // subroutine dereferenced 0x00xx. Seen as `i2c.writeto` writing 0x00 0x00 for a
        // bytearray field's real contents (the SSD1306 init stream).
        var inputTypes = new DataType[nInputs];
        var ptrMemo = new Dictionary<string, bool>();
        for (int i = 0; i < nInputs; i++)
        {
            inputTypes[i] = GetDataType(r0.InputVals[i]);
            string? n = inputNames[i];
            if (n == null) continue;
            foreach (var ins in r0.Core)
            {
                bool ptr = ins switch
                {
                    BytearrayLoad bl => bl.PtrName == n,
                    BytearrayStore bs => bs.PtrName == n,
                    LoadIndirect li => NameOf(li.SrcPtr) == n,
                    StoreIndirect si => NameOf(si.DstPtr) == n,
                    Call cl => cl.Args.Select((a, ai) => (a, ai))
                        .Any(x => NameOf(x.a) == n
                                  && CalleeParamIsPointer(program, cl.FunctionName, x.ai, ptrMemo)),
                    _ => false,
                };
                if (ptr) { inputTypes[i] = DataTypeExtensions.StringToDataType("bytearray"); break; }
            }
        }
        var variantParamIndexOf = new Dictionary<int, int>();
        var finalHoleTypes = new DataType[nHoles];
        for (int k = 0; k < nHoles; k++) finalHoleTypes[k] = r0.HoleTypes[k];
        for (int pi = 0; pi < variant.Count; pi++)
        {
            int k = variant[pi];
            variantParamIndexOf[k] = pi;
            DataType t = r0.HoleTypes[k];
            long mx = regions.Max(r => Math.Abs(r.HoleValues[k]));
            DataType vt = mx <= 0xFF ? DataType.UINT8 : mx <= 0xFFFF ? DataType.UINT16 : DataType.UINT32;
            if (t is DataType.UNKNOWN or DataType.VOID) t = vt;
            else if (t.SizeOf() < vt.SizeOf()) t = vt;
            finalHoleTypes[k] = t;
        }

        string gName = "__pymcu_outline_" + counter++;
        // A region with a live-out ends in Return(<local>) (see TryCanonicalizeRegion):
        // the subroutine returns that value and each call site's Call receives it.
        var retVal = r0.Core.OfType<Return>()
            .Select(rr => rr.Value).FirstOrDefault(v => v is not NoneVal);
        var g = new Function
        {
            Name = gName,
            ReturnType = retVal != null ? GetDataType(retVal) : DataType.VOID,
            IsInline = false,
        };
        for (int p = 0; p < nParams; p++) g.Params.Add(gName + ".p" + p);

        var variantSet = new HashSet<int>(variant);
        int ctr = 0;
        foreach (var ins in r0.Core)
            g.Body.Add(RebuildOutlined(ins, gName, r0.Rename, r0.LabelRename,
                inputParamIndex, nInputs, inputTypes,
                variantSet, variantParamIndexOf, finalHoleTypes, ref ctr));
        if (retVal == null) g.Body.Add(new Return(new NoneVal()));
        program.Functions.Add(g);

        // Replace each region with a Call; splice high->low so indices stay valid.
        // Args = [live-in vals at this site] ++ [varying constant values].
        foreach (var byFunc in regions.GroupBy(r => r.Func))
            foreach (var r in byFunc.OrderByDescending(r => r.Start))
            {
                var args = new List<Val>(nParams);
                args.AddRange(r.InputVals);
                args.AddRange(variant.Select(k => (Val)new Constant((int)r.HoleValues[k])));
                r.Func.Body.RemoveRange(r.Start, r.End - r.Start + 1);
                r.Func.Body.Insert(r.Start, new Call(gName, args, r.LiveOutSite ?? new NoneVal()));
            }
        return true;
    }

    // Rebuild one instruction for the synthesised subroutine: live-in inputs and
    // varying constants become parameter references; region-internal locals get a
    // g-qualified canonical name; invariant constants stay as-is.  Visits constant
    // slots in EmitCanon order.
    private static Instruction RebuildOutlined(
        Instruction ins, string gName, Dictionary<string, int> rename,
        Dictionary<string, int> labelRename,
        Dictionary<string, int> inputParamIndex, int nInputs, DataType[] inputTypes,
        HashSet<int> variantSet, Dictionary<int, int> variantParamIndexOf,
        DataType[] holeTypes, ref int ctr)
    {
        // Region-internal labels are renamed per subroutine: the sites they came
        // from are gone, and every group member contributed its own numbering.
        string L(string name) => gName + ".L" + labelRename[name];
        switch (ins)
        {
            case Label l: return new Label(L(l.Name));
            case Jump j: return new Jump(L(j.Target));
            case JumpIfZero j: return new JumpIfZero(MapName(j.Condition), L(j.Target));
            case JumpIfNotZero j: return new JumpIfNotZero(MapName(j.Condition), L(j.Target));
            case JumpIfEqual j: return new JumpIfEqual(MapName(j.Src1), MapName(j.Src2), L(j.Target));
            case JumpIfNotEqual j: return new JumpIfNotEqual(MapName(j.Src1), MapName(j.Src2), L(j.Target));
            case JumpIfLessThan j: return new JumpIfLessThan(MapName(j.Src1), MapName(j.Src2), L(j.Target));
            case JumpIfLessOrEqual j: return new JumpIfLessOrEqual(MapName(j.Src1), MapName(j.Src2), L(j.Target));
            case JumpIfGreaterThan j: return new JumpIfGreaterThan(MapName(j.Src1), MapName(j.Src2), L(j.Target));
            case JumpIfGreaterOrEqual j: return new JumpIfGreaterOrEqual(MapName(j.Src1), MapName(j.Src2), L(j.Target));
            case JumpIfBitSet j: return new JumpIfBitSet(MapName(j.Source), j.Bit, L(j.Target));
            case JumpIfBitClear j: return new JumpIfBitClear(MapName(j.Source), j.Bit, L(j.Target));
            // The MMIO source/target stays literal; only BitCheck's dst is a local.
            case BitCheck bck: return new BitCheck(bck.Source, bck.Bit, MapName(bck.Dst));
            // The live-out Return: its operand is the region-defined local, and its
            // tag (RFC 0009) is the same kind of operand.
            case Return r: return new Return(MapName(r.Value), r.Tag == null ? null : MapName(r.Tag));
        }

        Val MapName(Val v)
        {
            string? n = NameOf(v);
            if (n == null || !rename.ContainsKey(n)) return v;             // global / none / mem
            DataType ty = GetDataType(v);
            if (inputParamIndex.TryGetValue(n, out int pi))
                return new Variable(gName + ".p" + pi, pi < inputTypes.Length ? inputTypes[pi] : ty);
            return v is Temporary ? new Temporary(gName + ".v" + rename[n], ty)
                                  : new Variable(gName + ".v" + rename[n], ty);
        }

        int hk = ctr;     // capture for closure ordering
        Val MapSlot(Val v)
        {
            if (v is Constant)
            {
                int k = hk++;
                if (variantSet.Contains(k))
                    return new Variable(gName + ".p" + (nInputs + variantParamIndexOf[k]), holeTypes[k]);
                return v;     // invariant -> keep original constant
            }
            return MapName(v);
        }

        Instruction result = ins switch
        {
            Copy c => new Copy(MapSlot(c.Src), MapName(c.Dst)),
            Bitcast bc => new Bitcast(MapSlot(bc.Src), MapName(bc.Dst)),
            Unary u => new Unary(u.Op, MapSlot(u.Src), MapName(u.Dst)),
            Binary b => new Binary(b.Op, MapSlot(b.Src1), MapSlot(b.Src2), MapName(b.Dst)),
            Call cl => new Call(cl.FunctionName, cl.Args.Select(MapSlot).ToList(), MapName(cl.Dst),
                cl.TagDst == null ? null : MapName(cl.TagDst)),
            _ => ins,
        };
        ctr = hk;
        return result;
    }
}