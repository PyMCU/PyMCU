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

using PyMCU.Common;
using PyMCU.Common.Models;
using PyMCU.Frontend;
using AstBinOp = PyMCU.Frontend.BinaryOp;
using AstUnOp = PyMCU.Frontend.UnaryOp;

namespace PyMCU.IR.IRGenerator;

// RFC 0009 phase 1 -- Optional[X] / Union[X, None] as a payload-plus-tag value on real
// subroutines. The tag byte is the union-member index (None is always last); on the wire
// it rides the register after the payload, and in storage it lives in the sibling slot
// "<name>$tag". Everything in this file is compile-time bookkeeping for that byte: which
// functions need one, which locals carry one, and which reads are safe.
public partial class IRGenerator
{
    // ── function-level state ────────────────────────────────────────────────

    // Resolved name -> member list for every function whose return can carry a
    // run-time None. Filled by ResolveOptionalReturns before any body lowers, so a
    // call site can ask it while its own function is still being generated.
    private readonly Dictionary<string, List<string>> functionReturnMembers = new();

    // The FunctionDef's declared/inferred member list, tagged or not -- needed by the
    // resolve pass itself and by diagnostics that name the annotation.
    private readonly Dictionary<string, List<string>> functionDeclaredMembers = new();

    // ── per-value tag state (the current function being lowered) ───────────

    // Qualified payload name -> the Val holding its tag byte right now. Membership
    // means the name is a LIVE run-time optional: a `v is None` test must read the
    // byte. Cleared (re-seated) by assignments, merged at control-flow joins.
    private readonly Dictionary<string, Val> optionalTagSlots = new();

    // Qualified payload name -> its union member list, for diagnostics and the None index.
    private readonly Dictionary<string, List<string>> optionalMembersByName = new();

    // Live-optional names proven to hold ONE member on the path being lowered:
    // qualified payload name -> the member index it provably is (inside
    // `if v is not None:` -- member 0 for the phase-1 [X, None] shape -- and inside
    // `if isinstance(v, int):` / a matching `case` arm for a multi-member union).
    // Payload reads are safe, and they read at the member's width.
    private readonly Dictionary<string, int> narrowedOptionals = new();

    // ── union fields (RFC 0009 phase 3: the field half of the tag) ──────────

    // classKey -> the fields its writes hold BOTH None and a scalar: those fields
    // are tagged unions -- a payload at the widest member's width plus a tag byte,
    // exactly the local Optional shape at field scope. DeriveFieldLayout fills the
    // two evidence sets below; IsUnionField merges them over the MRO (a base ctor's
    // `self.f = None` and a subclass helper's scalar write are one field).
    private readonly Dictionary<string, HashSet<string>> fieldNoneWrites = new();
    private readonly Dictionary<string, HashSet<string>> fieldScalarWrites = new();

    // `cls|field` -> the member list an `self.f: Union[...]`/`Optional[...]`
    // annotation on a write declared; absent for fields the writes alone made
    // unions (their member list grows as the writes expand, None pinned first).
    private readonly Dictionary<string, List<string>> fieldDeclaredUnionMembers = new();

    // Flattened field names whose member list is the declared one -- a write's
    // member must already be in it, not join it.
    private readonly HashSet<string> unionFieldDeclared = new();

    // Qualified names (locals, module globals, parameters) whose member list came
    // from the name's OWN `Union[...]`/`Optional[...]` spelling: a write whose
    // member is not in it is a diagnostic, where an evidence-built list would
    // simply grow. Seeded at every declared-list registration site.
    private readonly HashSet<string> unionNameDeclared = new();

    // Names the precompute proved CAN hold a run-time optional somewhere in this
    // function (or module top level). Only such names get the tag write on a
    // non-optional assignment, which is what keeps the tag honest across arms.
    private readonly HashSet<string> optionalCapable = new();

    // Names whose member list in optionalMembersByName was INFERRED (the phase-1
    // default minted by EmitOptionalTagWrite), not written in an annotation. An
    // inferred member-0 is a placeholder: the first definite write renames it to
    // the member the value actually is -- `x = None` then `x = 570` stores a u16,
    // and a `uint8` member-0 would narrow every read of x to the low byte.
    private readonly HashSet<string> optionalInferredMembers = new();

    // >0 while lowering a reader that knows about the tag (is-None operands, `or`
    // left operand, truth tests, return values, the payload copy of `x = v`, the
    // print dispatch). Every other read of an unnarrowed optional is a CompileError.
    private int optionalReadAllowed;

    /// The union-member index of None -- always the last member when present
    /// (RFC 0009 section 4), -1 when the union has no None member.
    private static int NoneIndex(List<string> members) => members.IndexOf("None");

    /// The DataType a member name stores its payload in. `bool` is one byte.
    private static DataType MemberDataType(string member) =>
        member == "bool" ? DataType.UINT8 : DataTypeExtensions.StringToDataType(member);

    /// Whether a parameter's union members are all payloads a tag byte can guard on a
    /// real subroutine (RFC 0009 phase 2): every member a scalar, or None. A member
    /// that is a class, a Callable, or an unknown name reports UNKNOWN through
    /// MemberDataType and keeps the union refusal; a buffer or pointer member has a
    /// real DataType (the pointer) but still is not a payload byte, so the
    /// ValidateUnionMembers exclusion is mirrored here by name. The member count and
    /// the per-parameter tag-vs-proven split are ResolveOptionalParams' later call.
    private static bool ParamUnionMembersTaggable(Param prm) =>
        prm.UnionMembers != null
        && prm.UnionMembers.All(m =>
            m == "None"
            || (MemberDataType(m) != DataType.UNKNOWN
                && m is not ("bytearray" or "bytes" or "str" or "const[str]")
                && !m.Contains('[')));

    /// Whether a spelled member list is `Optional[X]` -- exactly one payload
    /// member plus None -- whose payload is not a scalar the tag can carry.
    /// Such a list is not a union at all: `Optional[str]` is a string that is
    /// sometimes absent and `Optional[Cls]` an instance slot that is sometimes
    /// None, the same decision-4 line the field scan and the parameter gate
    /// already draw. The declared type is X (Normalize's answer), so dropping
    /// the member list hands the position back its pre-union semantics: the
    /// payload travels as itself and None rides the compile-time marks.
    private static bool IsNullableNonScalar(List<string> members) =>
        members is [var only, "None"]
        && !(MemberDataType(only) != DataType.UNKNOWN
            && only is not ("bytearray" or "bytes" or "str" or "const[str]")
            && !only.Contains('['));

    /// Whether the member name is an integer-kind scalar (not bool, not float).
    private static bool IsIntMember(string member) =>
        member is "int" or "int8" or "int16" or "int32"
            or "uint8" or "uint16" or "uint32" or "char";

    /// The payload type a union's storage slot carries: the widest member, with a
    /// float member winning a width tie (its register order differs from an int's).
    private static DataType UnionPayloadType(List<string> members)
    {
        DataType widest = DataType.UINT8;
        foreach (var m in members)
        {
            if (m == "None") continue;
            var dt = MemberDataType(m);
            if (dt.SizeOf() > widest.SizeOf()
                || (dt == DataType.FLOAT && widest != DataType.FLOAT && dt.SizeOf() == widest.SizeOf()))
                widest = dt;
        }
        return widest;
    }

    /// The widest member's NAME, where a union field's storage width is recorded
    /// as annotation text (the class field layout's Type). Mirrors UnionPayloadType.
    private static string WidestUnionMemberName(List<string> members)
    {
        string widest = "uint8";
        foreach (var m in members)
        {
            if (m == "None") continue;
            var dt = MemberDataType(m);
            if (dt.SizeOf() > MemberDataType(widest).SizeOf()
                || (dt == DataType.FLOAT && widest != "float"
                    && dt.SizeOf() == MemberDataType(widest).SizeOf()))
                widest = m;
        }
        return widest;
    }

    /// <summary>
    /// The member index a returned/stored value takes in <paramref name="members"/>:
    /// literal kinds pick their Python type's member, a constant integer picks the
    /// first int member that can hold it, a run-time Val matches its DataType
    /// (exact member first, then the first int-family member). Returns null when no
    /// member can represent the value -- the caller turns that into the diagnostic.
    /// </summary>
    private int? MemberIndexFor(Expression? expr, Val? val, List<string> members)
    {
        // Literal evidence first: it carries the author's intended type even where
        // the lowered Val would read as a narrower DataType.
        if (expr is FloatLiteral || val is FloatConstant)
            return members.IndexOf("float") >= 0 ? members.IndexOf("float") : null;
        if (expr is BooleanLiteral)
        {
            int bIdx = members.IndexOf("bool");
            return bIdx >= 0 ? bIdx : FirstIntMemberThatFits(members,
                ((BooleanLiteral)expr!).Value ? 1 : 0);
        }
        if (expr is StringLiteral or FStringExpr) return members.IndexOf("str") >= 0 ? members.IndexOf("str") : null;

        if (val is Constant c)
        {
            long v = c.Value;
            for (int i = 0; i < members.Count; ++i)
                if (IsIntMember(members[i]) && IntMemberFits(members[i], v)) return i;
            return null;
        }

        DataType dt = val != null ? GetValType(val) : DataType.UNKNOWN;
        if (dt == DataType.FLOAT) return members.IndexOf("float") >= 0 ? members.IndexOf("float") : null;
        if (dt is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16
            or DataType.UINT32 or DataType.INT32)
        {
            // Exact-width member first (`return u16` under Union[uint8, uint16]
            // is the uint16 member), else the first int member that holds it.
            for (int i = 0; i < members.Count; ++i)
                if (MemberDataType(members[i]) == dt && members[i] != "bool") return i;
            for (int i = 0; i < members.Count; ++i)
                if (IsIntMember(members[i]) && MemberDataType(members[i]).SizeOf() >= dt.SizeOf())
                    return i;
            return null;
        }
        if (dt == DataType.FUNCREF)
        {
            for (int i = 0; i < members.Count; ++i)
                if (members[i].StartsWith("Callable")) return i;
            return null;
        }
        return null;
    }

    /// Whether the integer member can hold the constant value.
    private static bool IntMemberFits(string member, long v) => member switch
    {
        "uint8" or "char" => v is >= 0 and <= 0xFF,
        "uint16" => v is >= 0 and <= 0xFFFF,
        "uint32" => v is >= 0 and <= 0xFFFFFFFFL,
        "int8" => v is >= sbyte.MinValue and <= sbyte.MaxValue,
        "int16" or "int" => v is >= short.MinValue and <= short.MaxValue,
        "int32" => v is >= int.MinValue and <= int.MaxValue,
        _ => false,
    };

    private static int FirstIntMemberThatFits(List<string> members, long v)
    {
        for (int i = 0; i < members.Count; ++i)
            if (IsIntMember(members[i]) && IntMemberFits(members[i], v)) return i;
        return -1;
    }

    /// The member indices of <paramref name="members"/> an `isinstance(r, T)`
    /// candidate name matches: an int-family name matches every int member, float
    /// and bool their own, a class name none (a scalar union never holds one).
    private List<int> IsinstanceMemberIndices(Expression typeExpr, List<string> members)
    {
        var names = new List<string>();
        if (typeExpr is TupleExpr tup)
            foreach (var e in tup.Elements)
                if (e is VariableExpr v) names.Add(v.Name);
        if (typeExpr is VariableExpr single) names.Add(single.Name);
        if (names.Count == 0) return new List<int>();

        var hits = new List<int>();
        for (int i = 0; i < members.Count; ++i)
        {
            string m = members[i];
            foreach (var n in names)
            {
                string bare = n.Contains('.') ? n[(n.LastIndexOf('.') + 1)..] : n;
                bool hit = bare == m
                    || (bare is "NoneType" && m == "None")
                    || (IsIntMember(bare) && IsIntMember(m))
                    || (bare == "int" && IsIntMember(m));
                if (hit) { hits.Add(i); break; }
            }
        }
        return hits;
    }

    /// The member list of a call target, when it is a runtime-tagged Optional return.
    private List<string>? OptionalMembersOfCallee(string resolvedName)
        => functionReturnMembers.TryGetValue(resolvedName, out var m) ? m : null;

    /// Whether the resolved function name returns a runtime-tagged Optional.
    private bool CalleeIsOptional(string resolvedName) => functionReturnMembers.ContainsKey(resolvedName);

    /// The member list the function currently being lowered returns with a tag,
    /// or null when it is an ordinary (or inline) function.
    private List<string>? CurrentReturnMembers =>
        inlineStack.Count > 0 ? null
        : (functionReturnMembers.TryGetValue(currentFunction, out var m) ? m : null);

    /// The tag slot <paramref name="val"/> carries right now, or null.
    private Val? TagOfVal(Val val) => val switch
    {
        Variable v when optionalTagSlots.TryGetValue(v.Name, out var t) => t,
        Temporary t when optionalTagSlots.TryGetValue(t.Name, out var tg) => tg,
        _ => null,
    };

    /// Every storage-name spelling a source name can resolve to in the current
    /// context -- the inline-prefixed one, the function-qualified one, the
    /// module-global one and the bare name. Tag state is keyed on the name the
    /// emitted Variable carries, so lookups must ask all of them.
    private IEnumerable<string> OptionalNameKeys(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)) yield return currentInlinePrefix + name;
        if (!string.IsNullOrEmpty(currentFunction)) yield return currentFunction + "." + name;
        if (!string.IsNullOrEmpty(currentModulePrefix)) yield return currentModulePrefix + name;
        yield return name;
    }

    /// The key under which a source name is a live optional, when it is one.
    private string? OptionalKeyOf(string name)
    {
        foreach (var k in OptionalNameKeys(name))
        {
            if (optionalTagSlots.ContainsKey(k)) return k;
            // The first scope that binds the name owns it. An @inline body's own
            // `n: uint16 = 0` is not the caller's `n = uart.readinto(buf)`: asking
            // past it answered with the caller's tag and refused `if n == 0:`
            // inside the body as "'n' may be None here". The same holds for a body
            // compiled once as a subroutine (a method bound to a module-level
            // instance); the synthesized main is the module scope itself, whose
            // globals carry their tag under the bare name.
            if (IsOwnScopeKey(k, name) && FrameKeyBinds(k)) return null;
        }
        return null;
    }

    /// Whether <paramref name="k"/> is the inline-prefixed or function-local spelling of
    /// <paramref name="name"/> in a scope of its own -- not the module-level replay in main.
    private bool IsOwnScopeKey(string k, string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)) return k == currentInlinePrefix + name;
        return !string.IsNullOrEmpty(currentFunction) && k == currentFunction + "." + name
            && currentFunction != "main"
            && !currentFunction.EndsWith("___module_init", StringComparison.Ordinal);
    }

    /// The live-optional key a condition subject resolves to: a bare name for a
    /// tagged local, a member access for a tagged field (its flattened name is
    /// the key).
    private string? OptionalKeyOfExpr(Expression e) => e switch
    {
        VariableExpr ve => OptionalKeyOf(ve.Name),
        MemberAccessExpr ma => FlatOptionalKeyOf(ma),
        _ => null,
    };

    /// Whether the source name is a live optional whose payload is unsafe to read
    /// here (not narrowed on this path).
    private bool IsUnnarrowedOptional(string name)
    {
        string? key = OptionalKeyOf(name);
        return key != null && !narrowedOptionals.ContainsKey(key);
    }

    /// The RFC 0009 section-8 refusal, from the point a payload read would use it.
    private void RefuseIfUnnarrowedOptional(VariableExpr expr)
    {
        if (optionalReadAllowed > 0) return;
        if (OptionalKeyOf(expr.Name) is { } key && !narrowedOptionals.ContainsKey(key))
            throw UserError(
                $"'{expr.Name}' may be None here; narrow it first " +
                $"(`if {expr.Name} is not None:`).", expr);
    }

    /// Storing a still-tagged value somewhere that has no tag byte -- a field, an
    /// array element, a real subroutine's concrete parameter -- drops the tag
    /// silently. Refuse it; a narrowed name is a definite payload and stores fine.
    private void RefuseOptionalPayloadStore(Val v, Expression src)
    {
        if (TagOfVal(v) == null) return;
        if (ValNameOf(v) is { } nm
            && (narrowedOptionals.ContainsKey(nm) || noneValuedNames.Contains(nm))) return;
        // When the stored value is a composite (`v + 1`) its result temp names nothing the
        // user wrote; name the live-optional operand inside it instead of the temp.
        string who = DescribeOperand(src) ?? OptionalOperandName(src)
                     ?? ValNameOf(v) ?? "the value";
        // A union with no None member can't be None -- the honest statement is that the
        // value is still a union, not that it may be absent.
        if (TagOfVal(v) is not null
            && ValNameOf(v) is { } tnm
            && optionalMembersByName.TryGetValue(tnm, out var vmembers)
            && NoneIndex(vmembers) < 0)
            throw UserError(
                $"'{who}' is still a union ({UnionDisplay(vmembers)}); " +
                "narrow it to one member first.", src);
        throw UserError(
            $"'{who}' may be None here; narrow it first (`if {who} is not None:`).", src);
    }

    /// The name of a live-optional VariableExpr reachable inside <paramref name="e"/> --
    /// the operand whose tag makes a composite result (`v + 1`) still tagged.
    private string? OptionalOperandName(Expression? e)
    {
        switch (e)
        {
            case VariableExpr ve when OptionalNameKeys(ve.Name).Any(optionalTagSlots.ContainsKey):
                return ve.Name;
            case BinaryExpr b: return OptionalOperandName(b.Left) ?? OptionalOperandName(b.Right);
            case UnaryExpr u: return OptionalOperandName(u.Operand);
            case CallExpr c: return OptionalOperandName(c.Callee);
            case MemberAccessExpr m: return OptionalOperandName(m.Object);
            case IndexExpr ix: return OptionalOperandName(ix.Target) ?? OptionalOperandName(ix.Index);
            default: return null;
        }
    }

    /// Evaluate an expression whose bare-name read is a tag CARRY, not a payload use:
    /// `x = r`, `return r`, an `if r:`/`r or d` operand, an inline parameter bind.
    /// Only the bare variable is exempted -- `x = r + 1` still refuses at the `+`.
    private Val EvalOptionalCarry(Expression e)
    {
        if (e is not VariableExpr) return VisitExpression(e);
        optionalReadAllowed++;
        try { return VisitExpression(e); }
        finally { optionalReadAllowed--; }
    }

    /// The tag Val for a storage name: the existing slot if there is one, else a new
    /// "<name>$tag" byte. A module global's tag is itself a global byte; a local's tag
    /// is a sibling Variable the backend allocates like any other local.
    private Variable TagStorageFor(string storageName)
    {
        if (optionalTagSlots.TryGetValue(storageName, out var existing) && existing is Variable ev)
            return ev;
        string tagName = storageName + "$tag";
        if (mutableGlobals.ContainsKey(storageName))
            mutableGlobals[tagName] = DataType.UINT8;
        return new Variable(tagName, DataType.UINT8);
    }

    /// Record that the storage name now holds a runtime optional whose tag lives in
    /// <paramref name="tagVal"/>.
    private void MarkOptional(string storageName, Val tagVal, List<string> members)
    {
        optionalTagSlots[storageName] = tagVal;
        optionalMembersByName[storageName] = members;
        narrowedOptionals.Remove(storageName);
        noneValuedNames.Remove(storageName);
    }

    /// Record that the storage name holds a definite member (its tag is that
    /// member's index at run time). The tag slot stays -- a name that is optional
    /// on ANY path keeps its byte on every path -- but the read side is safe on
    /// this one, and reads take the member's width.
    private void MarkOptionalDefinite(string storageName, int memberIdx = 0)
    {
        narrowedOptionals[storageName] = memberIdx;
        noneValuedNames.Remove(storageName);
    }

    /// Record that the storage name holds None (tag == None index at run time).
    private void MarkOptionalNone(string storageName)
    {
        narrowedOptionals.Remove(storageName);
        // A module global another function may rewrite is never None at compile time.
        NoteNoneValued(storageName);
    }

    // ── the decision-2 gate ─────────────────────────────────────────────────

    /// <summary>
    /// Decide, for every function that COULD return Optional (declared `-> Optional[X]`
    /// or inferred by TypeInference's N=2 rule), whether a run-time None can actually
    /// reach a return. Only those get a tag; a function whose None is provable at
    /// compile time -- a `return None` behind a folded guard -- keeps the exact code
    /// it had before (RFC 0009 decision 2, which is the gate this pass exists for).
    ///
    /// Runs after all scans and TypeInference, before any body lowers, so the answer
    /// is stable no matter which order the callsites and callees are visited in.
    /// </summary>
    private void ResolveOptionalReturns()
    {
        // Seed the declared/inferred member tables and refuse the member shapes the
        // tag cannot carry BEFORE any reachability question is asked.
        var candidates = new List<(string key, string prefix, FunctionDef fn, List<string> members)>();
        foreach (var entry in functionsToCompile)
        {
            var fn = entry.Func;
            if (fn.ReturnMembers == null) continue;
            // Functions whose return value nobody reads stay tag-free whatever their
            // returns look like: main, the module-init bodies and interrupt handlers
            // have no caller to hand a tag to.
            if (fn.Name is "main" or "__module_init" || fn.IsInterrupt || fn.IsNaked) continue;
            string key = (entry.Prefix ?? "") + fn.Name;
            var members = fn.ReturnMembers;

            if (fn.IsExportC || fn.IsExtern)
                throw UserError(
                    $"an exported function cannot return Union[{string.Join(", ", members)}]; " +
                    "a C caller has no tag to read.", fn);

            // `-> Optional[str]` / `-> Optional[Cls]` is not a union candidate:
            // the payload is a name or a storage slot, so None stays the
            // absence marker the marks already track (RFC 0009 decision 4).
            if (IsNullableNonScalar(members))
            {
                fn.ReturnMembers = null;
                continue;
            }

            // The four-member ceiling applies to a declared union as spelled; for an
            // inferred one it applies to the members returns can actually reach --
            // a member that only appears in dead code does not count (6.1).
            ValidateUnionMembers(fn, members, checkCeiling: !fn.ReturnMembersInferred);

            candidates.Add((key, entry.Prefix ?? "", fn, members));
            functionDeclaredMembers[key] = members;
        }

        // The same member shapes are validated on functions that will INLINE:
        // a union-returning body force-inlined out of functionsToCompile (a
        // `return A()` factory, a ZCA method expanded at its call sites) still
        // spells members a tag cannot carry, and refusing at the declaration is
        // the same located diagnostic either way.
        foreach (var (name, ifn) in inlineFunctions)
            if (ifn?.ReturnMembers is { } im)
            {
                if (ifn.IsExportC || ifn.IsExtern)
                    throw UserError(
                        $"an exported function cannot return Union[{string.Join(", ", im)}]; " +
                        "a C caller has no tag to read.", ifn);
                if (IsNullableNonScalar(im))
                {
                    ifn.ReturnMembers = null;
                    continue;
                }
                ValidateUnionMembers(ifn, im, checkCeiling: !ifn.ReturnMembersInferred);
            }
        if (candidates.Count == 0) return;

        // The tag exists only for members a return can actually reach at run time
        // (RFC 0009 decision 2, generalized to N members): a union provably decidable
        // at compile time -- every reachable return is the same member -- keeps the
        // plain-type code it had before. `return g()` contributes g's reachable
        // members, and g's set is what this pass is deciding -- close to a fixpoint.
        // A cycle of functions that only ever return each other converges to
        // untagged, which is the correct answer for it.
        var reachableSets = new Dictionary<string, HashSet<int>>();
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (key, prefix, fn, members) in candidates)
            {
                if (functionReturnMembers.ContainsKey(key)) continue;
                string prevPrefix = currentModulePrefix;
                string prevFn = currentFunction;
                currentModulePrefix = prefix;
                currentFunction = key;
                HashSet<int>? reach = ReachableReturnMembers(fn, members);
                var lines = memberReturnLines;
                currentModulePrefix = prevPrefix;
                currentFunction = prevFn;
                // Null = a return the scan cannot pin to a member; it could be any
                // of them, so the function is tagged with its full member list.
                if (reach == null || reach.Count >= 2)
                {
                    // An inferred union keeps only the members a return can reach --
                    // the tag's domain IS the evidence. The declared list keeps its
                    // spelling (the author asked for those members).
                    var live = members;
                    if (fn.ReturnMembersInferred && reach != null)
                        live = reach.OrderBy(i => i).Select(i => members[i]).ToList();
                    if (fn.ReturnMembersInferred && live.Count > 4)
                    {
                        string detail = string.Join(", ", live.Select(m =>
                            lines.TryGetValue(members.IndexOf(m), out int ln)
                                ? $"{m} (return at line {ln})" : m));
                        throw UserError(
                            $"'{fn.Name}' infers a union of {live.Count} members ({detail}); " +
                            "PyMCU tagged unions carry at most 4 -- a value with that many " +
                            "possible types makes every reader dispatch that many ways. " +
                            "Return one type, or split the function.", fn);
                    }
                    if (fn.ReturnMembersInferred)
                    {
                        fn.ReturnMembers = live;
                        functionDeclaredMembers[key] = live;
                    }
                    functionReturnMembers[key] = live;
                    changed = true;
                }
                else
                {
                    reachableSets[key] = reach;
                }
            }
        }

        // A candidate still undecided reaches at most one member: it is that member
        // (or plain None) to its caller, at zero tag cost -- byte-identical.
        foreach (var (key, _, fn, members) in candidates)
        {
            if (functionReturnMembers.ContainsKey(key)) continue;
            if (reachableSets.TryGetValue(key, out var set) && set.Count == 1
                && set.First() != NoneIndex(members))
                fn.ReturnType = members[set.First()];
            else
                fn.ReturnType = "void";
        }
    }

    /// The members of <paramref name="members"/> a `Union[...]` spelled out, for diagnostics.
    private static string UnionDisplay(List<string> members)
        => "Union[" + string.Join(", ", members) + "]";

    // ── tuple-return buffer-Optional slots (RFC 0009 section 11, open question 2) ──

    /// <summary>
    /// Which tuple-return element positions a function's own body returns a literal
    /// `None` for, on a slot the declaration types `bytearray`/`bytes` --
    /// `adafruit_onewire.bus.OneWireBus._search_rom(self, l_rom, diff) -> Tuple[bytearray, int]`,
    /// whose `if not self.reset(): return None, 0` alongside `return rom, next_diff` is the
    /// demandant. Independent of compile order and of the scalar `ResolveOptionalReturns`
    /// pass above (a plain `Tuple[bytearray, int]` return has no `ReturnMembers` at all --
    /// the tuple machinery already lets a slot answer `None` on some path without one, RFC
    /// 0009 decision 4's buffer exclusion turned the OTHER way: a payload the tag cannot
    /// carry needs no tag validation, only a companion presence byte). Reads only the AST,
    /// so it runs once, before anything lowers, exactly like <see cref="ResolveOptionalReturns"/>
    /// but without that pass's tag/reachability machinery -- there is no register run to
    /// widen here, only a sibling byte a caller's tuple-unpack target picks up.
    /// </summary>
    private void ResolveTupleReturnBufferOptionalSlots(ProgramNode mainAst,
        Dictionary<string, ProgramNode> importedModules)
    {
        var allDefs = new List<(string key, FunctionDef fn)>();
        var seenDefs = new HashSet<FunctionDef>();
        foreach (var entry in functionsToCompile)
        {
            string key = (entry.Prefix ?? "") + entry.Func.Name;
            if (seenDefs.Add(entry.Func)) allDefs.Add((key, entry.Func));
        }
        foreach (var kv in inlineFunctions)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, kv.Value));
        foreach (var kv in methodAstByName)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, kv.Value));
        foreach (var kv in instanceMethodDefs)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, kv.Value));
        foreach (var fn in mainAst.Functions)
            if (seenDefs.Add(fn)) allDefs.Add((fn.Name, fn));
        foreach (var mod in importedModules.Values)
            foreach (var fn in mod.Functions)
                if (seenDefs.Add(fn)) allDefs.Add((fn.Name, fn));

        foreach (var (key, fn) in allDefs)
        {
            var declared = TupleType.ElementTypes(fn.ReturnType);
            if (declared.Count == 0) continue;
            HashSet<int>? slots = null;
            foreach (var s in TypeInference.WalkStatements(fn.Body.Statements))
            {
                if (s is ReturnStmt { Value: TupleExpr tup })
                    for (int k = 0; k < tup.Elements.Count && k < declared.Count; ++k)
                        if (declared[k] is "bytearray" or "bytes" && tup.Elements[k] is NoneLiteral)
                            (slots ??= new HashSet<int>()).Add(k);
            }
            if (slots != null) tupleReturnBufferOptionalSlots[key] = slots;
        }
    }

    /// <summary>
    /// The class prefix a self-call inside <paramref name="func"/> resolves against: strip
    /// this function's own bare name off the END of its qualified <paramref name="callee"/>
    /// key, the same convention every method of one class shares (`currentModulePrefix` at
    /// scan time). Null when the key does not end with the function's own name -- an
    /// unqualified top-level function's key already equals its bare name, so this only
    /// applies to a real class method.
    /// </summary>
    private static string? SelfCallClassPrefix(string callee, FunctionDef func)
        => callee.EndsWith(func.Name, StringComparison.Ordinal)
            ? callee[..^func.Name.Length] : null;

    /// <summary>
    /// Pre-registers a tuple-unpack target inside <paramref name="func"/>'s OWN body
    /// (`rom, diff = self._search_rom(rom, diff)` inside `scan()`) as buffer-Optional,
    /// under <paramref name="prefix"/> + the target's bare name -- the SAME qualified
    /// spelling the name resolves to once the expansion's statements actually lower
    /// (`currentInlinePrefix` at the point this runs, or the real-function qualifier for
    /// a callee that stays a real subroutine). Must run BEFORE the body's own statements
    /// are visited: the call inside `scan()`'s loop reads `rom`'s tag on ITS OWN first
    /// visit (the loop compiles once; the back-edge is what makes it run every real
    /// iteration), so the registration has to already exist the first time that argument
    /// is bound, not only after the unpack that follows it in program order.
    /// </summary>
    private void CollectExpansionTupleReturnBufferOptionalTargets(FunctionDef func, string callee,
        string prefix)
    {
        if (tupleReturnBufferOptionalSlots.Count == 0) return;
        string? classPrefix = SelfCallClassPrefix(callee, func);
        foreach (var s in TypeInference.WalkStatements(func.Body.Statements))
        {
            if (s is not TupleUnpackStmt { Value: CallExpr { Callee: MemberAccessExpr
                { Object: VariableExpr { Name: "self" }, Member: string m } } } tu)
                continue;
            if (classPrefix == null) continue;
            string calleeKey = classPrefix + m;
            if (!tupleReturnBufferOptionalSlots.TryGetValue(calleeKey, out var slots)) continue;
            var calleeElems = functionReturnTypes.TryGetValue(calleeKey, out var calleeRt)
                ? TupleType.ElementTypes(calleeRt) : new List<string>();
            foreach (int k in slots)
            {
                if (k >= tu.Targets.Count || k >= calleeElems.Count) continue;
                string targetQ = prefix + tu.Targets[k];
                bytearrayParams.Add(targetQ);
                optionalTagSlots[targetQ] = new Variable(targetQ + "$tag", DataType.UINT8);
                optionalMembersByName[targetQ] = new List<string> { calleeElems[k], "None" };
            }
        }
    }

    /// <summary>
    /// The loop-carried counterpart of <see cref="CollectExpansionTupleReturnBufferOptionalTargets"/>
    /// for a run-time loop in the scope being lowered: `rom, diff = bus.search(rom, diff)` reads
    /// `rom` as the call's argument on the loop's first visit, before the unpack that gives it a
    /// buffer member has run. A counter loop compiles once, so the target has to be a
    /// buffer-Optional already, or the callee's `if not l_rom: l_rom = bytearray(8)` finds the
    /// name's inferred members (`uint8 | None`) and is refused. An unrolled loop never gets here:
    /// each copy sees the state the one before left.
    /// </summary>
    private void PreRegisterLoopCarriedBufferOptionalTargets(Statement? body)
    {
        if (tupleReturnBufferOptionalSlots.Count == 0 || body == null) return;
        foreach (var s in TypeInference.WalkStatements(body))
        {
            if (s is not TupleUnpackStmt { Value: CallExpr call } tu) continue;
            string? key = null;
            if (call.Callee is MemberAccessExpr { Object: VariableExpr recv } mem
                && InstanceClassOfName(recv.Name) is { } cls)
                key = ResolveMROMethod(cls, mem.Member) + "_" + mem.Member;
            else if (call.Callee is VariableExpr fn)
                key = ResolveCallee(fn.Name);
            if (key == null || !tupleReturnBufferOptionalSlots.TryGetValue(key, out var slots)) continue;
            var calleeElems = functionReturnTypes.TryGetValue(key, out var rt)
                ? TupleType.ElementTypes(rt) : new List<string>();
            foreach (int k in slots)
            {
                if (k >= tu.Targets.Count || k >= calleeElems.Count) continue;
                string targetQ = QualifyBoundName(tu.Targets[k]);
                // Only a name already holding a presence byte the buffer member is missing from
                // (`rom = None` ahead of the loop), or one with none yet.
                if (optionalMembersByName.TryGetValue(targetQ, out var have)
                    && have.Any(m => m is "bytearray" or "bytes")) continue;
                if (!optionalTagSlots.ContainsKey(targetQ))
                    optionalTagSlots[targetQ] = new Variable(targetQ + "$tag", DataType.UINT8);
                optionalMembersByName[targetQ] = new List<string> { calleeElems[k], "None" };
            }
        }
    }

    // ── transitive closure of a forwarded buffer parameter's own run-time length ──

    /// <summary>
    /// `ParamNeedsRuntimeLen` (Scan.cs) only sees a parameter's OWN body: `len(p)` or
    /// `for x in p:`, written there. A parameter that only FORWARDS its buffer onward
    /// unchanged -- `adafruit_onewire.device`'s own `write(self, buf, *, start=0,
    /// end=None): self._bus.write(buf, start=start, end=end)`, never itself calling
    /// `len(buf)` -- answers false, even though the callee it forwards to (`OneWireBus.
    /// write`) genuinely does. The forwarding parameter then has no `bufferLengthParams`
    /// entry of its own for `ForwardRuntimeLenToInlineParam` (Call.cs) to read when ITS
    /// caller inlines through it, and the chain breaks wherever a parameter is a pure
    /// pass-through with no fixed array behind it at that point (an unmodified library
    /// two layers of forwarding away from the one that measures).
    ///
    /// A fixpoint over every definition's own body: a bytearray/bytes parameter not yet
    /// marked joins `runtimeLenParams` when the body passes it, unchanged and
    /// positionally, as the SAME argument position of a call whose own parameter is
    /// already marked -- directly, or (because this repeats until nothing changes)
    /// through any number of further forwarding layers. Self-calls only (`self.m(...)`,
    /// resolved the same way `CollectExpansionTupleReturnBufferOptionalTargets` resolves
    /// one); a bare-name top-level function call is tried by its own name for the same
    /// reason `WithParamLens` already answers a top-level callee without a class prefix.
    /// Independent of compile order (reads only the AST), and run to a fixpoint since one
    /// forwarding layer's own answer can turn ANOTHER layer's forward true on a later pass.
    /// </summary>
    private void ResolveTransitiveRuntimeLenParams(ProgramNode mainAst,
        Dictionary<string, ProgramNode> importedModules)
    {
        var allDefs = new List<(string key, FunctionDef fn)>();
        var seenDefs = new HashSet<FunctionDef>();
        foreach (var entry in functionsToCompile)
        {
            string key = (entry.Prefix ?? "") + entry.Func.Name;
            if (seenDefs.Add(entry.Func)) allDefs.Add((key, entry.Func));
        }
        foreach (var kv in inlineFunctions)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, kv.Value));
        foreach (var kv in methodAstByName)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, kv.Value));
        foreach (var kv in instanceMethodDefs)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, kv.Value));
        foreach (var fn in mainAst.Functions)
            if (seenDefs.Add(fn)) allDefs.Add((fn.Name, fn));
        foreach (var mod in importedModules.Values)
            foreach (var fn in mod.Functions)
                if (seenDefs.Add(fn)) allDefs.Add((fn.Name, fn));

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (key, fn) in allDefs)
            {
                string? classPrefix = null;
                bool classPrefixComputed = false;
                foreach (var p in fn.Params)
                {
                    if (p.Type is not ("bytearray" or "bytes")) continue;
                    string pKey = key + "." + p.Name;
                    if (runtimeLenParams.Contains(pKey)) continue;
                    if (!classPrefixComputed)
                    {
                        classPrefix = SelfCallClassPrefix(key, fn);
                        classPrefixComputed = true;
                    }
                    foreach (var e in TypeInference.WalkExpressions(fn.Body.Statements))
                    {
                        if (e is not CallExpr ce) continue;
                        string? calleeKey = ce.Callee switch
                        {
                            MemberAccessExpr { Object: VariableExpr { Name: "self" }, Member: var m }
                                when classPrefix != null => classPrefix + m,
                            // `self._bus.write(...)`, `with self._device as dev: dev.write(...)`
                            // (the with-bound name resolves through the same field, since
                            // __enter__ returns self): a call on a FIELD, not on self directly.
                            // fieldClasses maps "classKey|fieldName" -> the field's own class
                            // key at scan time; the field's class key already carries its
                            // module prefix (the same spelling `functionParams` keys methods
                            // under), so the sibling method joins with "_" the same way a
                            // bare classPrefix does.
                            MemberAccessExpr { Object: MemberAccessExpr
                                { Object: VariableExpr { Name: "self" }, Member: var fld }, Member: var m2 }
                                when classPrefix != null
                                    && fieldClasses.TryGetValue(classPrefix[..^1] + "|" + fld, out var fcls)
                                => fcls + "_" + m2,
                            VariableExpr { Name: var bn } => bn,
                            _ => null,
                        };
                        if (calleeKey == null || !functionParams.TryGetValue(calleeKey, out var calleeParams))
                            continue;
                        bool isSelfCall = ce.Callee is MemberAccessExpr;
                        for (int ai = 0; ai < ce.Args.Count; ++ai)
                        {
                            if (ce.Args[ai] is not VariableExpr { Name: var an } || an != p.Name) continue;
                            int calleeIdx = ai + (isSelfCall ? 1 : 0);
                            if (calleeIdx < calleeParams.Count
                                && runtimeLenParams.Contains(calleeKey + "." + calleeParams[calleeIdx]))
                            {
                                runtimeLenParams.Add(pKey);
                                changed = true;
                                goto nextParam;
                            }
                        }
                    }
                    nextParam: ;
                }
            }
        }
    }

    // ── phase 2: union parameters on real subroutines ───────────────────────

    /// <summary>
    /// RFC 0009 section 10: decide which union-annotated parameters of a REAL
    /// subroutine carry a run-time member tag -- a byte staged after the payload
    /// in the argument run, the mirror of the return tag. The gate is the same
    /// decision-2 rule turned around: a parameter is tagged only when the call
    /// sites can actually hand it more than one member. A parameter every caller
    /// provably fills with one member keeps the exact code it had before.
    ///
    /// Runs after <see cref="ResolveOptionalReturns"/> so an argument expression
    /// that is itself a call can ask what its callee returns.
    /// </summary>
    private void ResolveOptionalParams(ProgramNode mainAst,
        Dictionary<string, ProgramNode> importedModules,
        Dictionary<ProgramNode, string> astToCanonicalPrefix)
    {
        // Spelled member lists per callable name, aligned with functionParams.
        // Every definition contributes its list (a call site needs the members no
        // matter how the callee is emitted); the tag itself is decided only for
        // functions lowered as real subroutines.
        var unionParamsOf = new Dictionary<string, List<List<string>?>>(StringComparer.Ordinal);
        var realFns = new HashSet<string>(StringComparer.Ordinal);
        var allDefs = new List<(string key, string prefix, FunctionDef fn)>();
        var seenDefs = new HashSet<FunctionDef>();
        foreach (var entry in functionsToCompile)
        {
            string key = (entry.Prefix ?? "") + entry.Func.Name;
            realFns.Add(key);
            if (seenDefs.Add(entry.Func)) allDefs.Add((key, entry.Prefix ?? "", entry.Func));
        }
        foreach (var kv in inlineFunctions)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, "", kv.Value));
        foreach (var kv in methodAstByName)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, "", kv.Value));
        foreach (var kv in instanceMethodDefs)
            if (kv.Value != null && seenDefs.Add(kv.Value)) allDefs.Add((kv.Key, "", kv.Value));
        // A fixed-ABI definition lands in NONE of the registries above -- an @extern
        // function is a declaration the linker resolves, not a body compiled here --
        // so sweep the module function lists too, or its union parameter slips past
        // the ABI refusal below entirely.
        foreach (var fn in mainAst.Functions)
            if (seenDefs.Add(fn)) allDefs.Add((fn.Name, "", fn));
        foreach (var mod in importedModules.Values)
            foreach (var fn in mod.Functions)
                if (seenDefs.Add(fn)) allDefs.Add((fn.Name, "", fn));

        foreach (var (key, _, fn) in allDefs)
        {
            var list = fn.Params.Select(p => p.UnionMembers).ToList();
            // `Optional[bytearray]`/`Optional[bytes]` (or a Union with one and None) is not
            // a scalar tagged union at all -- RFC 0009 decision 4, the same exclusion
            // ResolveOptionalReturns applies to a return of this shape. Nulled out HERE,
            // before it ever reaches `unionParamsOf`/`reach`/`functionParamTags`, so this
            // pass never claims the parameter regardless of whether `realFns.Contains(key)`
            // happens to be true yet (a class method reaches this loop through
            // `instanceMethodDefs` even before the inline-vs-real decision is final, so the
            // `ValidateUnionMembers` throw below -- gated on `realFns` -- is not a reliable
            // backstop for a method). Statements.cs's `bufferOptionalParams` is the real
            // mechanism for this parameter; this pass must leave it alone.
            for (int li = 0; li < list.Count; ++li)
                if (list[li] is { } lm && IsNullableNonScalar(lm))
                    list[li] = null;
            if (list.All(m => m == null)) continue;
            // A fixed-ABI callable never grows a tag byte -- an extern declaration is
            // not in functionsToCompile at all, so this check stands outside realFns.
            if (fn.IsExtern || fn.IsExportC || fn.IsInterrupt || fn.IsNaked)
                throw UserError(
                    $"parameter of '{fn.Name}' is a tagged union, but '{fn.Name}' has a fixed "
                    + "ABI (extern, export, interrupt or @naked): a caller outside PyMCU code "
                    + "has no tag byte to give. Keep the parameter a plain scalar and carry "
                    + "the member choice in a second argument.", fn);
            if (realFns.Contains(key))
            {
                for (int i = 0; i < list.Count; ++i)
                    if (list[i] is { } pm)
                        ValidateUnionMembers($"parameter '{fn.Params[i].Name}' of '{fn.Name}'",
                            pm, fn);
            }
            unionParamsOf[key] = list;
        }
        if (unionParamsOf.Count == 0) return;

        // Name evidence, deliberately program-wide and unqualified: a wrong "yes"
        // costs a tag byte, a wrong "no" drops it -- so these sets err wide.
        var maybeUnion = new HashSet<string>(StringComparer.Ordinal);
        var maybeNone = new HashSet<string>(StringComparer.Ordinal);
        var fnAsValue = new HashSet<string>(StringComparer.Ordinal);
        var assigns = new List<(string name, Expression? value)>();
        foreach (var (_, _, fn) in allDefs)
        {
            foreach (var p in fn.Params)
            {
                if (p.UnionMembers != null) maybeUnion.Add(p.Name);
                if (p.DefaultValue is NoneLiteral) maybeNone.Add(p.Name);
            }
            CollectUnionParamEvidence(fn.Body.Statements, assigns, maybeUnion, maybeNone,
                fnAsValue, unionParamsOf, ScanLocallyBoundNames(fn.Params, fn.Body.Statements));
        }
        CollectUnionParamEvidence(mainAst.GlobalStatements, assigns, maybeUnion, maybeNone,
            fnAsValue, unionParamsOf, ScanLocallyBoundNames(null, mainAst.GlobalStatements));
        foreach (var mod in importedModules.Values)
            CollectUnionParamEvidence(mod.GlobalStatements, assigns, maybeUnion, maybeNone,
                fnAsValue, unionParamsOf, ScanLocallyBoundNames(null, mod.GlobalStatements));
        foreach (var kv in fieldDeclaredUnionMembers)
            maybeUnion.Add(kv.Key[(kv.Key.IndexOf('|') + 1)..]);

        // Propagate through plain assignments until stable: `x = y`, `x = f()`,
        // `x = <expr that touches y>` inherit y's evidence.
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var (name, value) in assigns)
            {
                if (value == null) continue;
                if (!maybeNone.Contains(name) && ScanExprMaybeNone(value, maybeNone, maybeUnion))
                    { maybeNone.Add(name); grew = true; }
                if (!maybeUnion.Contains(name) && ScanExprMentionsName(value, maybeUnion))
                    { maybeUnion.Add(name); grew = true; }
            }
        }

        // Walk every body that can contain a call; for each call to a function with
        // union parameters, accumulate the member indexes each union parameter can
        // receive. Null contribution = the argument cannot be pinned.
        var reach = new Dictionary<(string callee, int pidx), HashSet<int>>();
        foreach (var (key, prefix, fn) in allDefs)
        {
            // `self`/`super` inside a method resolves against the enclosing class.
            methodInstanceTypes.TryGetValue(key, out var ctxClass);
            ScanParamCallArgs(fn.Body.Statements, prefix, ctxClass, unionParamsOf,
                maybeUnion, maybeNone, reach);
        }
        ScanParamCallArgs(mainAst.GlobalStatements, "", null, unionParamsOf,
            maybeUnion, maybeNone, reach);
        foreach (var mod in importedModules.Values)
        {
            string mp = astToCanonicalPrefix.TryGetValue(mod, out var cp) ? cp : "";
            ScanParamCallArgs(mod.GlobalStatements, mp, null, unionParamsOf,
                maybeUnion, maybeNone, reach);
        }

        // Decide per parameter.
        foreach (var (callee, list) in unionParamsOf)
        {
            // A force-inline instance method is not lowered standalone, but a call
            // that binds it to a module-level instance becomes a real subroutine
            // (bound-instance outlining) and needs the same tag decision.
            bool isReal = realFns.Contains(callee);
            if (!isReal && !instanceMethodDefs.ContainsKey(callee)) continue;
            List<List<string>?>? tags = null;
            Dictionary<string, int>? proven = null;
            functionParams.TryGetValue(callee, out var pnames);
            for (int i = 0; i < list.Count; ++i)
            {
                if (list[i] is not { } members) continue;
                if (!reach.TryGetValue((callee, i), out var set)) set = new HashSet<int>();
                if (set.Count == 1)
                {
                    if (pnames != null && i < pnames.Count)
                        (proven ??= new Dictionary<string, int>())[pnames[i]] = set.First();
                    continue;
                }
                (tags ??= new List<List<string>?>(new List<string>?[list.Count]))[i] = members;
                // A union payload carries the widest member; an argument narrowed by
                // the signature's declared width must marshal at that width instead.
                if (functionParamTypes.TryGetValue(callee, out var pt) && i < pt.Count)
                    pt[i] = UnionPayloadType(members);
            }
            if (tags != null)
            {
                // A function referenced as a value is called through ICALL, whose
                // staging has no tag byte -- refuse rather than silently drop it.
                // A force-inline method is never called by name, so the check does
                // not apply to it.
                string bare = callee.Contains('_') ? callee[(callee.LastIndexOf('_') + 1)..] : callee;
                if (isReal && fnAsValue.Any(n => callee == n || callee.EndsWith("_" + n) || n == bare))
                    throw UserError(
                        $"'{bare}' is called through a function reference, which cannot carry "
                        + "the tag byte its union parameter needs. Call it by name, or keep the "
                        + "parameter a plain scalar.");
                functionParamTags[callee] = tags;
            }
            if (proven != null) functionParamProven[callee] = proven;
        }
    }

    /// Whether parameter <paramref name="pIdx"/> of <paramref name="callee"/> carries
    /// a run-time member tag (RFC 0009 section 10). False for an ordinary parameter
    /// and for a callee the resolve pass never tagged.
    private bool IsTaggedParam(string callee, int pIdx)
        => functionParamTags.TryGetValue(callee, out var pt)
           && pIdx >= 0 && pIdx < pt.Count && pt[pIdx] != null;

    /// A name-resolution spelling worth trying for <paramref name="name"/>:
    /// the name itself or any registered function ending at a `_{name}` boundary.
    private bool ResolvesToUnionParamFn(string name,
        Dictionary<string, List<List<string>?>> unionParamsOf)
    {
        foreach (var k in unionParamsOf.Keys)
            if (k == name || k.EndsWith("_" + name)) return true;
        return false;
    }

    /// Whether <paramref name="e"/> can evaluate to None under the scan's name
    /// evidence: a None literal, a name that can hold None or a union, a union
    /// field read, a call returning a tagged union or void, or a composite that
    /// mentions any of those.
    private bool ScanExprMaybeNone(Expression? e, HashSet<string> maybeNone,
        HashSet<string> maybeUnion)
    {
        switch (e)
        {
            case null: return false;
            case NoneLiteral: return true;
            case VariableExpr v: return maybeNone.Contains(v.Name) || maybeUnion.Contains(v.Name);
            case MemberAccessExpr ma:
                return maybeUnion.Contains(ma.Member) || maybeNone.Contains(ma.Member)
                    || ScanExprMaybeNone(ma.Object, maybeNone, maybeUnion);
            case CallExpr c:
            {
                bool resolved = false;
                foreach (var g in ScanCalleeReturnNames(c, ""))
                {
                    resolved = true;
                    if (functionReturnMembers.TryGetValue(g, out var rm) && NoneIndex(rm) >= 0)
                        return true;
                    if (functionReturnTypes.TryGetValue(g, out var crt)
                        && (crt == "void" || crt == "None"))
                        return true;
                }
                // An unresolved callee is a builtin or unmodelled call: conservatively
                // tainted only when its arguments mention a tainted name.
                return !resolved
                    && (ScanExprMentionsName(c, maybeNone) || ScanExprMentionsName(c, maybeUnion));
            }
            case TernaryExpr t:
                return ScanExprMaybeNone(t.TrueVal, maybeNone, maybeUnion)
                    || ScanExprMaybeNone(t.FalseVal, maybeNone, maybeUnion);
            case KeywordArgExpr kw: return ScanExprMaybeNone(kw.Value, maybeNone, maybeUnion);
            case WalrusExpr w: return ScanExprMaybeNone(w.Value, maybeNone, maybeUnion);
            default:
                // Any composite mentioning a maybe-None/maybe-union name can yield it
                // (`x or default`, arithmetic on a narrowed name is refused anyway).
                return ScanExprMentionsName(e, maybeNone) || ScanExprMentionsName(e, maybeUnion);
        }
    }

    /// Whether <paramref name="e"/> mentions any of the names in <paramref name="names"/>.
    private static bool ScanExprMentionsName(Expression? e, HashSet<string> names)
    {
        bool hit = false;
        WalkScanExpr(e, x =>
        {
            if (x is VariableExpr v && names.Contains(v.Name)) hit = true;
            if (x is MemberAccessExpr ma && names.Contains(ma.Member)) hit = true;
        });
        return hit;
    }

    /// Generic expression walker for the scan passes: visits every node. The
    /// callback sees each expression; children are always walked too.
    private static void WalkScanExpr(Expression? e, Action<Expression> visit)
    {
        if (e == null) return;
        visit(e);
        switch (e)
        {
            case BinaryExpr b: WalkScanExpr(b.Left, visit); WalkScanExpr(b.Right, visit); break;
            case UnaryExpr u: WalkScanExpr(u.Operand, visit); break;
            case CallExpr c:
                WalkScanExpr(c.Callee, visit);
                foreach (var a in c.Args) WalkScanExpr(a, visit);
                break;
            case MemberAccessExpr ma: WalkScanExpr(ma.Object, visit); break;
            case IndexExpr ix: WalkScanExpr(ix.Target, visit); WalkScanExpr(ix.Index, visit); break;
            case SliceExpr sl: WalkScanExpr(sl.Start, visit); WalkScanExpr(sl.Stop, visit); WalkScanExpr(sl.Step, visit); break;
            case TupleExpr t: foreach (var x in t.Elements) WalkScanExpr(x, visit); break;
            case ListExpr l: foreach (var x in l.Elements) WalkScanExpr(x, visit); break;
            case SetExpr s: foreach (var x in s.Elements) WalkScanExpr(x, visit); break;
            case DictExpr d: foreach (var (k, v) in d.Entries) { WalkScanExpr(k, visit); WalkScanExpr(v, visit); } break;
            case FStringExpr f: foreach (var p in f.Parts) if (p.Expr != null) WalkScanExpr(p.Expr, visit); break;
            case TernaryExpr t:
                WalkScanExpr(t.Condition, visit); WalkScanExpr(t.TrueVal, visit); WalkScanExpr(t.FalseVal, visit); break;
            case KeywordArgExpr kw: WalkScanExpr(kw.Value, visit); break;
            case StarArgExpr st: WalkScanExpr(st.Value, visit); break;
            case DoubleStarArgExpr ds: WalkScanExpr(ds.Value, visit); break;
            case WalrusExpr w: WalkScanExpr(w.Value, visit); break;
            case YieldExpr y: WalkScanExpr(y.Value, visit); break;
            case AwaitExpr a: WalkScanExpr(a.Operand, visit); break;
            case ListCompExpr lc:
                WalkScanExpr(lc.Element, visit); WalkScanExpr(lc.Iterable, visit);
                WalkScanExpr(lc.Iterable2, visit); WalkScanExpr(lc.Filter, visit); break;
            case GeneratorExpr g:
                WalkScanExpr(g.Element, visit); WalkScanExpr(g.Iterable, visit);
                WalkScanExpr(g.Iterable2, visit); WalkScanExpr(g.Filter, visit); break;
            case LambdaExpr lm:
                foreach (var p in lm.Params) WalkScanExpr(p.DefaultValue, visit);
                WalkScanExpr(lm.Body, visit); break;
        }
    }

    /// Generic statement walker: visits every nested statement and calls
    /// <paramref name="exprSink"/> on every expression position.
    private static void WalkScanStmts(IEnumerable<Statement>? stmts, Action<Expression?> exprSink,
        Action<Statement>? stmtSink = null)
    {
        if (stmts == null) return;
        foreach (var s in stmts)
        {
            stmtSink?.Invoke(s);
            switch (s)
            {
                case AssignStmt a: exprSink(a.Target); exprSink(a.Value); break;
                case AugAssignStmt a: exprSink(a.Target); exprSink(a.Value); break;
                case VarDecl vd: exprSink(vd.Init); break;
                case AnnAssign aa: exprSink(aa.Value); break;
                case ReturnStmt r: exprSink(r.Value); break;
                case ExprStmt es: exprSink(es.Expr); break;
                case IfStmt i:
                    exprSink(i.Condition);
                    WalkScanStmts(new[] { i.ThenBranch }, exprSink, stmtSink);
                    foreach (var (c2, b2) in i.ElifBranches) { exprSink(c2); WalkScanStmts(new[] { b2 }, exprSink, stmtSink); }
                    if (i.ElseBranch != null) WalkScanStmts(new[] { i.ElseBranch }, exprSink, stmtSink);
                    break;
                case WhileStmt w: exprSink(w.Condition); WalkScanStmts(new[] { w.Body }, exprSink, stmtSink); break;
                case ForStmt f:
                    exprSink(f.RangeStart); exprSink(f.RangeStop); exprSink(f.RangeStep); exprSink(f.Iterable);
                    WalkScanStmts(new[] { f.Body }, exprSink, stmtSink); break;
                case TryStmt t:
                    WalkScanStmts(t.Body, exprSink, stmtSink);
                    foreach (var (_, h) in t.Handlers) WalkScanStmts(h, exprSink, stmtSink);
                    WalkScanStmts(t.ElseBody, exprSink, stmtSink);
                    WalkScanStmts(t.Finally, exprSink, stmtSink);
                    break;
                case WithStmt wi: exprSink(wi.ContextExpr); WalkScanStmts(new[] { wi.Body }, exprSink, stmtSink); break;
                case MatchStmt m:
                    exprSink(m.Target);
                    foreach (var br in m.Branches)
                    { exprSink(br.Pattern); exprSink(br.Guard); if (br.Body != null) WalkScanStmts(new[] { br.Body }, exprSink, stmtSink); }
                    break;
                case Block b: WalkScanStmts(b.Statements, exprSink, stmtSink); break;
                case TupleUnpackStmt tu: exprSink(tu.Value); break;
                case AssertStmt a2: exprSink(a2.Condition); break;
                case RaiseStmt r2: exprSink(r2.MessageExpr); break;
                case FunctionDef fd:
                    foreach (var p in fd.Params) exprSink(p.DefaultValue);
                    WalkScanStmts(fd.Body.Statements, exprSink, stmtSink); break;
                case ClassDef cd:
                    if (cd.Body is Block cb) WalkScanStmts(cb.Statements, exprSink, stmtSink);
                    break;
            }
        }
    }

    /// <summary>
    /// Evidence collection for <see cref="ResolveOptionalParams"/>: assignment pairs
    /// for the fixpoint, union-annotated names, names bound to None, and function
    /// names used as values (a tagged parameter cannot ride an indirect call).
    /// </summary>
    private void CollectUnionParamEvidence(IEnumerable<Statement>? stmts,
        List<(string name, Expression? value)> assigns,
        HashSet<string> maybeUnion, HashSet<string> maybeNone, HashSet<string> fnAsValue,
        Dictionary<string, List<List<string>?>> unionParamsOf, HashSet<string> locals)
    {
        WalkScanStmts(stmts, e =>
        {
            // A bare function name anywhere but callee position is an address-taken
            // function; check it against the union-param name set. A name the scope
            // binds itself is a variable, not the function: the float `f` local of
            // the stdlib's decimal printer refused every program whose union-param
            // function was also called `f`.
            if (e is VariableExpr v && !locals.Contains(v.Name)
                && ResolvesToUnionParamFn(v.Name, unionParamsOf))
                fnAsValue.Add(v.Name);
            if (e is MemberAccessExpr mav)
            {
                foreach (var k in unionParamsOf.Keys)
                    if (k.EndsWith("_" + mav.Member)) { fnAsValue.Add(mav.Member); break; }
            }
        }, s =>
        {
            switch (s)
            {
                case AssignStmt { Target: VariableExpr tv } a:
                    assigns.Add((tv.Name, a.Value));
                    if (a.Value is NoneLiteral) maybeNone.Add(tv.Name);
                    break;
                case AssignStmt { Target: MemberAccessExpr mt } am:
                    if (am.Value is NoneLiteral) maybeNone.Add(mt.Member);
                    assigns.Add((mt.Member, am.Value));
                    break;
                case VarDecl vd:
                    if (vd.UnionMembers != null) maybeUnion.Add(vd.Name);
                    assigns.Add((vd.Name, vd.Init));
                    if (vd.Init is NoneLiteral) maybeNone.Add(vd.Name);
                    break;
                case AnnAssign aa:
                    if (aa.UnionMembers != null)
                    {
                        maybeUnion.Add(aa.Target);
                        int dot = aa.Target.LastIndexOf('.');
                        if (dot >= 0) maybeUnion.Add(aa.Target[(dot + 1)..]);
                    }
                    assigns.Add((aa.Target, aa.Value));
                    if (aa.Value is NoneLiteral) maybeNone.Add(aa.Target);
                    break;
                case TupleUnpackStmt tu:
                    foreach (var t in tu.Targets) assigns.Add((t, tu.Value));
                    break;
            }
        });
    }

    /// The names a scope binds for itself -- parameters, assignment and loop
    /// targets -- which shadow a function of the same name inside that scope.
    private static HashSet<string> ScanLocallyBoundNames(IEnumerable<Param>? ps,
        IEnumerable<Statement>? stmts)
    {
        var bound = new HashSet<string>(StringComparer.Ordinal);
        if (ps != null) foreach (var p in ps) bound.Add(p.Name);
        WalkScanStmts(stmts, _ => { }, s =>
        {
            switch (s)
            {
                case AssignStmt { Target: VariableExpr tv }: bound.Add(tv.Name); break;
                case AugAssignStmt { Target: VariableExpr av }: bound.Add(av.Name); break;
                case VarDecl vd: bound.Add(vd.Name); break;
                case AnnAssign aa when !aa.Target.Contains('.'): bound.Add(aa.Target); break;
                case TupleUnpackStmt tu: foreach (var t in tu.Targets) bound.Add(t); break;
                case ForStmt fs:
                    bound.Add(fs.VarName);
                    if (fs.Var2Name.Length > 0) bound.Add(fs.Var2Name);
                    break;
            }
        });
        return bound;
    }

    /// <summary>
    /// Call-site walk for <see cref="ResolveOptionalParams"/>: every CallExpr in the
    /// body contributes the member indexes its arguments can carry to each
    /// union-annotated parameter of the resolved callee.
    /// </summary>
    private void ScanParamCallArgs(IEnumerable<Statement>? stmts, string ctxPrefix,
        string? ctxClass, Dictionary<string, List<List<string>?>> unionParamsOf,
        HashSet<string> maybeUnion, HashSet<string> maybeNone,
        Dictionary<(string callee, int pidx), HashSet<int>> reach)
    {
        // Local constructor tracking: `x = C(...)` teaches `x.m(...)` the class.
        var varClass = new Dictionary<string, string>(StringComparer.Ordinal);
        WalkScanStmts(stmts, e => { }, s =>
        {
            if (s is AssignStmt { Target: VariableExpr tv, Value: CallExpr { Callee: VariableExpr cn } }
                && ClassKeyForScan(cn.Name, ctxPrefix) is { } ck)
                varClass[tv.Name] = ck;
        });
        WalkScanStmts(stmts, e =>
        {
            if (e is not CallExpr call) return;
            foreach (var (callee, selfCount, recvArgs) in
                     ScanCalleeHits(call, ctxPrefix, ctxClass, varClass, unionParamsOf))
            {
                if (!unionParamsOf.TryGetValue(callee, out var list)) continue;
                functionParams.TryGetValue(callee, out var pnames);
                functionParamDefaults.TryGetValue(callee, out var pdefaults);
                bool star = call.Args.Any(a => a is StarArgExpr or DoubleStarArgExpr);
                var byName = new Dictionary<string, Expression>(StringComparer.Ordinal);
                foreach (var a in call.Args)
                    if (a is KeywordArgExpr kw) byName[kw.Key] = kw.Value;
                for (int p = 0; p < list.Count; ++p)
                {
                    if (list[p] is not { } members) continue;
                    // bound: param p <- arg index p - selfCount; unbound (the
                    // receiver itself is an argument): arg index p - selfCount + 1.
                    int argIdx = p - selfCount + recvArgs;
                    Expression? argExpr = null;
                    if (star) argExpr = null;   // positions unknown: unpinnable below
                    else if (argIdx >= 0 && argIdx < call.Args.Count(a => a is not KeywordArgExpr))
                    {
                        int seen = -1;
                        foreach (var a in call.Args)
                        {
                            if (a is KeywordArgExpr) continue;
                            if (++seen == argIdx) { argExpr = a; break; }
                        }
                    }
                    if (argExpr == null && pnames != null && p < pnames.Count
                        && byName.TryGetValue(pnames[p], out var kwv))
                        argExpr = kwv;
                    if (argExpr == null && pdefaults != null && p < pdefaults.Count)
                        argExpr = pdefaults[p];
                    var key = (callee, p);
                    if (!reach.TryGetValue(key, out var set))
                        reach[key] = set = new HashSet<int>();
                    var add = ScanArgMemberSet(star ? null : argExpr, members, ctxPrefix,
                        maybeUnion, maybeNone);
                    if (add == null || star)
                        for (int mi = 0; mi < members.Count; ++mi) set.Add(mi);
                    else
                        set.UnionWith(add);
                }
            }
        });
    }

    /// The class key a name resolves to at scan time -- a class in this module or
    /// an imported one, both spelled in <c>classFieldLayout</c>/instance key form.
    private string? ClassKeyForScan(string name, string ctxPrefix)
    {
        if (classNames.Contains(name)) return ctxPrefix + name;
        if (classModuleMap.TryGetValue(name, out var cm) && cm != null) return cm + name;
        if (classNames.Contains(ctxPrefix + name)) return ctxPrefix + name;
        return classNames.Contains(name) ? name : null;
    }

    /// <summary>
    /// The callees a call site can resolve to, each with the number of leading
    /// self-derived parameters and receiver-arguments that shift the positional
    /// mapping. Unknown receivers widen to every method of the same name.
    /// </summary>
    private IEnumerable<(string callee, int selfCount, int recvArgs)> ScanCalleeHits(
        CallExpr call, string ctxPrefix, string? ctxClass,
        Dictionary<string, string> varClass,
        Dictionary<string, List<List<string>?>> unionParamsOf)
    {
        int SelfCount(string key)
            => functionParamSelfCount.TryGetValue(key, out var sc) ? sc
             : (functionParams.TryGetValue(key, out var pn) && pn.Count > 0 && pn[0] == "self" ? 1 : 0);

        var hits = new List<(string, int, int)>();
        switch (call.Callee)
        {
            case VariableExpr v:
                foreach (var k in unionParamsOf.Keys)
                    if (k == v.Name || k == ctxPrefix + v.Name || k.EndsWith("_" + v.Name))
                        hits.Add((k, 0, 0));
                if (ClassKeyForScan(v.Name, ctxPrefix) is { } ck)
                {
                    string init = ck + "___init__";
                    foreach (var k in unionParamsOf.Keys)
                        if (k == init || k.EndsWith("_" + init))
                            hits.Add((k, Math.Max(1, SelfCount(k)), 0));
                }
                break;
            case MemberAccessExpr ma:
            {
                int recvArgs = 0;
                var classes = new List<string>();
                switch (ma.Object)
                {
                    case VariableExpr { Name: "self" or "cls" } when ctxClass != null:
                        classes.Add(ctxClass); break;
                    case VariableExpr rv:
                        if (modules.ContainsKey(rv.Name))
                        {
                            // `mod.f(...)`: the member is a module-level function.
                            foreach (var k in unionParamsOf.Keys)
                                if (k == rv.Name + "_" + ma.Member
                                    || k.EndsWith("_" + rv.Name + "_" + ma.Member))
                                    hits.Add((k, 0, 0));
                            break;
                        }
                        if (varClass.TryGetValue(rv.Name, out var vc)) classes.Add(vc);
                        if (instanceClasses.TryGetValue(ctxPrefix + rv.Name, out var ic) && ic != null)
                            classes.Add(ic);
                        if (instanceClasses.TryGetValue(rv.Name, out var ic2) && ic2 != null)
                            classes.Add(ic2);
                        if (classes.Count == 0 && ClassKeyForScan(rv.Name, ctxPrefix) is { } rk)
                        { classes.Add(rk); recvArgs = 1; }   // unbound spelling: C.m(recv, ...)
                        break;
                    case CallExpr { Callee: VariableExpr { Name: "super" } }:
                        for (string? c = ctxClass;
                             c != null && classBasePrefixes.TryGetValue(c, out var bp)
                                 && !string.IsNullOrEmpty(bp);
                             c = bp.EndsWith("_") ? bp[..^1] : bp)
                            classes.Add(bp.EndsWith("_") ? bp[..^1] : bp);
                        break;
                }
                foreach (var clsKey in classes.Distinct())
                    foreach (var k in unionParamsOf.Keys)
                        if (k == clsKey + "_" + ma.Member || k.EndsWith("_" + clsKey + "_" + ma.Member))
                            hits.Add((k, SelfCount(k), recvArgs));
                if (classes.Count == 0 && hits.Count == 0)
                    // Receiver the scan cannot pin: any method of this name may be it.
                    foreach (var k in unionParamsOf.Keys)
                        if (k.EndsWith("_" + ma.Member))
                            hits.Add((k, SelfCount(k), 0));
                break;
            }
        }
        return hits;
    }

    /// <summary>
    /// The member-index set a call argument can carry into <paramref name="members"/>.
    /// Null = unpinnable (could be any member). An empty set = the argument position
    /// contributes nothing (missing arg without a default is an arity error elsewhere).
    /// </summary>
    private HashSet<int>? ScanArgMemberSet(Expression? e, List<string> members,
        string ctxPrefix, HashSet<string> maybeUnion, HashSet<string> maybeNone)
    {
        var set = new HashSet<int>();
        HashSet<int> NonNone() { var s = new HashSet<int>();
            for (int i = 0; i < members.Count; ++i) if (members[i] != "None") s.Add(i); return s; }
        switch (e)
        {
            case null: return set;
            case NoneLiteral:
            {
                int ni = NoneIndex(members);
                if (ni >= 0) set.Add(ni); else return null;
                return set;
            }
            case KeywordArgExpr kw: return ScanArgMemberSet(kw.Value, members, ctxPrefix, maybeUnion, maybeNone);
            case StarArgExpr or DoubleStarArgExpr: return null;
            case VariableExpr v:
                if (maybeUnion.Contains(v.Name) || maybeNone.Contains(v.Name)) return null;
                return NonNone();
            case MemberAccessExpr ma:
                if (maybeUnion.Contains(ma.Member) || maybeNone.Contains(ma.Member)) return null;
                return NonNone();
            case CallExpr c:
            {
                bool resolved = false;
                foreach (var g in ScanCalleeReturnNames(c, ctxPrefix))
                {
                    resolved = true;
                    if (functionReturnMembers.TryGetValue(g, out var rm))
                        foreach (var m in rm) { int mi = members.IndexOf(m); if (mi >= 0) set.Add(mi); }
                    else if (functionReturnTypes.TryGetValue(g, out var rt)
                             && (rt == "void" || rt == "None"))
                        { int ni = NoneIndex(members); if (ni >= 0) set.Add(ni); }
                    else set.UnionWith(NonNone());
                }
                if (!resolved) return null;
                return set;
            }
            case TernaryExpr t:
            {
                var a = ScanArgMemberSet(t.TrueVal, members, ctxPrefix, maybeUnion, maybeNone);
                var b = ScanArgMemberSet(t.FalseVal, members, ctxPrefix, maybeUnion, maybeNone);
                if (a == null || b == null) return null;
                a.UnionWith(b); return a;
            }
            case IntegerLiteral or FloatLiteral or BooleanLiteral or StringLiteral or FStringExpr:
            {
                if (MemberIndexFor(e, null, members) is { } idx) { set.Add(idx); return set; }
                // A literal that fits no member still can't be None.
                return NonNone();
            }
            default:
                // Composite: could still be None if it mentions a maybe-None name.
                if (ScanExprMaybeNone(e, maybeNone, maybeUnion)) return null;
                return NonNone();
        }
    }

    /// The function names a call expression can resolve to, for return-type lookup.
    private IEnumerable<string> ScanCalleeReturnNames(CallExpr c, string ctxPrefix)
    {
        if (c.Callee is VariableExpr v)
        {
            if (functionReturnTypes.ContainsKey(v.Name) || functionReturnMembers.ContainsKey(v.Name))
                yield return v.Name;
            foreach (var k in functionReturnTypes.Keys.Concat(functionReturnMembers.Keys))
                if (k != null && (k == ctxPrefix + v.Name || k.EndsWith("_" + v.Name)))
                    yield return k;
        }
        else if (c.Callee is MemberAccessExpr ma)
        {
            foreach (var k in functionReturnTypes.Keys.Concat(functionReturnMembers.Keys))
                if (k != null && k.EndsWith("_" + ma.Member))
                    yield return k;
        }
    }

    /// <summary>
    /// The member shapes a tagged union cannot carry, refused at the function with
    /// the member list named (RFC 0009 section 6/6.1): more than four members (the
    /// tag is one byte holding the member index -- the ceiling is a design one), a
    /// member that is a ZCA instance (decision 4: instances are storage, not
    /// values), a buffer member (travels as a name, not a payload byte), and any
    /// member name that resolves to nothing.
    /// </summary>
    private void ValidateUnionMembers(FunctionDef fn, List<string> members, bool checkCeiling = true)
        => ValidateUnionMembers($"the return union of '{fn.Name}'", members, fn, checkCeiling);

    /// The member checks a declared union gets wherever it is spelled -- return
    /// annotation or field annotation. <paramref name="owner"/> is the possessive
    /// phrase the diagnostics attach the member to ("the return union of 'f'",
    /// "the union field 'C.x'").
    /// </summary>
    private void ValidateUnionMembers(string owner, List<string> members, ASTNode? site,
        bool checkCeiling = true)
    {
        if (checkCeiling && members.Count > 4)
            throw UserError(
                $"{owner} spells {members.Count} members " +
                $"({UnionDisplay(members)}); PyMCU tagged unions carry at most 4. A value " +
                "with that many possible types makes every reader dispatch that many ways; " +
                "PyMCU keeps one type per value.", site);

        foreach (var m in members)
        {
            if (m == "None") continue;
            if (MemberDataType(m) != DataType.UNKNOWN) continue;
            if (m.StartsWith("Callable") || m == "Callable") continue;
            if (m.StartsWith("list[") || m is "bytearray" or "bytes"
                || m.StartsWith("tuple[") || TupleType.IsTupleType(m) || m.Contains('['))
                throw UserError(
                    $"'{m}' in {owner} is not a value this compiler " +
                    "can carry: buffers travel as names (a reference a caller already holds), " +
                    "not as a payload byte the tag can guard.", site);
            string bare = m.Contains('.') ? m[(m.LastIndexOf('.') + 1)..] : m;
            if (classNames.Contains(m) || classNames.Contains(bare)
                || classFieldLayout.ContainsKey(m) || classFieldLayout.ContainsKey(bare)
                || zcaFactoryClasses.ContainsKey(m) || zcaFactoryClasses.ContainsKey(bare)
                || FindClassKey(bare) != null)
                throw UserError(
                    $"a union of instance types is not supported: '{m}' in {owner} " +
                    "is a class, and instances are storage, not values a tag " +
                    "byte can switch between (RFC 0009 decision 4). Keep the instance and give " +
                    "it a field that says which shape it is.", site);
            if (protocolClasses.Any(k => k == m || k == bare || k.EndsWith("_" + bare)))
                throw UserError(
                    $"a union of instance types is not supported: '{m}' in {owner} " +
                    "is a protocol, and instances are storage, not values a tag " +
                    "byte can switch between (RFC 0009 decision 4).", site);
            throw UserError(
                $"unknown type '{m}' in {owner}; a union member must " +
                "be a scalar type name (int, float, bool, uint8, ...) or None.", site);
        }
    }

    /// <summary>
    /// The set of member indices a `return` of <paramref name="fn"/> can carry at
    /// run time -- None's index included when None is reachable. Null when a return
    /// expression cannot be pinned to a member, which the caller reads as "any of
    /// them" (the function is tagged). Statement-level folding is replayed so a
    /// return on a dead arm contributes nothing (RFC 0009 decision 2 / 6.1).
    /// </summary>
    // The scan-time type scope for the function whose returns are being resolved:
    // params and annotated locals -- the variableTypes table is not populated until
    // the body lowers, which is after this pass.
    private Dictionary<string, string>? scanScope;
    // Member index -> source line of the first return that contributes it, for the
    // five-member refusal (RFC 0009 section 6.1 wants the return paths named).
    private readonly Dictionary<int, int> memberReturnLines = new();

    private HashSet<int>? ReachableReturnMembers(FunctionDef fn, List<string> members)
    {
        var noneLocals = new HashSet<string>();
        var optLocals = new HashSet<string>();
        var hits = new HashSet<int>();
        memberReturnLines.Clear();
        scanScope = new Dictionary<string, string>();
        foreach (var p in fn.Params)
            if (p.Type is { Length: > 0 } pt) scanScope[p.Name] = pt;
        try
        {
            if (!ScanStmtsForUnionMembers(fn.Body.Statements, noneLocals, optLocals, hits, members))
                return null;
        }
        finally { scanScope = null; }
        // Reaching the end of the body is an implicit `return None`.
        if (!AlwaysReturns(fn.Body))
        {
            int endNone = NoneIndex(members);
            if (endNone < 0)
                throw UserError(
                    $"'{fn.Name}' is declared to return {UnionDisplay(members)}, but it can reach " +
                    "the end without returning -- an implicit `return None` -- and None is not a " +
                    "member. Add a return on the remaining path, or add None to the union.", fn);
            hits.Add(endNone);
        }
        return hits;
    }

    /// Statement walk behind <see cref="ReachableReturnMembers"/>: the same arm-folding
    /// and local tracking the Optional scan does, collecting member indices instead
    /// of a yes/no. Returns false on the first return that cannot be pinned.
    private bool ScanStmtsForUnionMembers(List<Statement> stmts,
        HashSet<string> noneLocals, HashSet<string> optLocals,
        HashSet<int> hits, List<string> members)
    {
        foreach (var s in stmts)
        {
            switch (s)
            {
                case ReturnStmt r:
                {
                    if (r.Value == null || r.Value is NoneLiteral)
                    {
                        int ni = NoneIndex(members);
                        if (ni < 0)
                            throw UserError(
                                $"'{currentFunction}' returns None here, but its return union " +
                                $"{UnionDisplay(members)} has no None member -- the tag has no " +
                                "index for it. Add None to the union or return a member value.", r);
                        hits.Add(ni);
                        memberReturnLines.TryAdd(ni, r.Line);
                        break;
                    }
                    if (ExprMaybeRuntimeNone(r.Value, noneLocals, optLocals))
                    {
                        int ni = NoneIndex(members);
                        if (ni < 0)
                            throw UserError(
                                $"'{currentFunction}' can return None here, but its return union " +
                                $"{UnionDisplay(members)} has no None member. Add None to the " +
                                "union or return a member value.", r);
                        hits.Add(ni);
                        memberReturnLines.TryAdd(ni, r.Line);
                        break;
                    }
                    if (ReturnMemberIndexOf(r.Value, noneLocals, optLocals, members) is { } idx)
                    {
                        hits.Add(idx);
                        memberReturnLines.TryAdd(idx, r.Line);
                        break;
                    }
                    return false;   // unpinnable: could be any member
                }

                case AssignStmt a when a.Target is VariableExpr av:
                    TrackOptionalAssign(av.Name, a.Value, noneLocals, optLocals);
                    break;
                case VarDecl vd:
                    if (vd.UnionMembers != null)
                    {
                        optLocals.Add(vd.Name);
                        noneLocals.Remove(vd.Name);
                        if (vd.Init == null || vd.Init is NoneLiteral) { optLocals.Remove(vd.Name); noneLocals.Add(vd.Name); }
                        else if (!ExprMaybeRuntimeNone(vd.Init, noneLocals, optLocals)) { optLocals.Remove(vd.Name); }
                    }
                    else if (vd.Init != null)
                        TrackOptionalAssign(vd.Name, vd.Init, noneLocals, optLocals);
                    break;
                case AnnAssign aa:
                    if (aa.UnionMembers != null)
                    {
                        optLocals.Add(aa.Target);
                        noneLocals.Remove(aa.Target);
                        if (aa.Value == null || aa.Value is NoneLiteral) { optLocals.Remove(aa.Target); noneLocals.Add(aa.Target); }
                        else if (!ExprMaybeRuntimeNone(aa.Value, noneLocals, optLocals)) { optLocals.Remove(aa.Target); }
                    }
                    else if (aa.Value != null)
                        TrackOptionalAssign(aa.Target, aa.Value, noneLocals, optLocals);
                    break;

                case IfStmt ifs:
                    if (!ScanIfForUnionMembers(ifs, noneLocals, optLocals, hits, members)) return false;
                    break;

                case WhileStmt w:
                {
                    var bodyNone = new HashSet<string>(noneLocals);
                    var bodyOpt = new HashSet<string>(optLocals);
                    if (!ScanStmtsForUnionMembers(ArmStatements(w.Body), bodyNone, bodyOpt, hits, members)) return false;
                    noneLocals.IntersectWith(bodyNone);
                    optLocals.UnionWith(bodyOpt);
                    break;
                }
                case ForStmt f:
                {
                    var bodyNone = new HashSet<string>(noneLocals);
                    var bodyOpt = new HashSet<string>(optLocals);
                    if (!ScanStmtsForUnionMembers(ArmStatements(f.Body), bodyNone, bodyOpt, hits, members)) return false;
                    noneLocals.IntersectWith(bodyNone);
                    optLocals.UnionWith(bodyOpt);
                    break;
                }

                case TryStmt t:
                {
                    var tNone = new HashSet<string>(noneLocals);
                    var tOpt = new HashSet<string>(optLocals);
                    if (!ScanStmtsForUnionMembers(t.Body, tNone, tOpt, hits, members)) return false;
                    foreach (var (_, h) in t.Handlers)
                        if (!ScanStmtsForUnionMembers(h, noneLocals, optLocals, hits, members)) return false;
                    if (t.ElseBody != null && !ScanStmtsForUnionMembers(t.ElseBody, noneLocals, optLocals, hits, members)) return false;
                    if (t.Finally != null && !ScanStmtsForUnionMembers(t.Finally, noneLocals, optLocals, hits, members)) return false;
                    optLocals.UnionWith(tOpt);
                    break;
                }

                case WithStmt wi:
                    if (!ScanStmtsForUnionMembers(ArmStatements(wi.Body), noneLocals, optLocals, hits, members)) return false;
                    break;
                case Block b:
                    if (!ScanStmtsForUnionMembers(b.Statements, noneLocals, optLocals, hits, members)) return false;
                    break;
                case MatchStmt m:
                {
                    var armNones = new List<HashSet<string>>();
                    var armOpts = new List<HashSet<string>>();
                    foreach (var br in m.Branches)
                    {
                        var bn = new HashSet<string>(noneLocals);
                        var bo = new HashSet<string>(optLocals);
                        if (br.Body != null && !ScanStmtsForUnionMembers(ArmStatements(br.Body), bn, bo, hits, members))
                            return false;
                        armNones.Add(bn); armOpts.Add(bo);
                    }
                    MergeScanSets(noneLocals, optLocals, armNones, armOpts);
                    break;
                }
            }
        }
        return true;
    }

    /// The `if` arm of <see cref="ScanStmtsForUnionMembers"/>: a condition that folds
    /// statically prunes its untaken side; otherwise all arms scan and merge.
    private bool ScanIfForUnionMembers(IfStmt ifs,
        HashSet<string> noneLocals, HashSet<string> optLocals,
        HashSet<int> hits, List<string> members)
    {
        var conds = new List<Expression?> { ifs.Condition };
        conds.AddRange(ifs.ElifBranches.Select(b => (Expression?)b.Condition));
        var arms = new List<Statement?> { ifs.ThenBranch };
        arms.AddRange(ifs.ElifBranches.Select(b => (Statement?)b.Body));
        arms.Add(ifs.ElseBranch);   // null = the no-else fall-through path

        var armNones = new List<HashSet<string>>();
        var armOpts = new List<HashSet<string>>();
        bool alive = true;   // still looking for the first reachable arm
        for (int i = 0; i < arms.Count; ++i)
        {
            var cond = i < conds.Count ? conds[i] : null;
            var arm = arms[i];
            if (!alive) break;
            if (cond != null && TryFoldStatic(cond, noneLocals, optLocals) is { } folded)
            {
                if (!folded) continue;          // arm provably dead: contributes nothing
                var tn = new HashSet<string>(noneLocals);
                var to = new HashSet<string>(optLocals);
                if (arm != null && !ScanStmtsForUnionMembers(ArmStatements(arm), tn, to, hits, members))
                    return false;
                armNones.Add(tn); armOpts.Add(to);
                alive = false;
                break;
            }
            var an = new HashSet<string>(noneLocals);
            var ao = new HashSet<string>(optLocals);
            if (arm != null && !ScanStmtsForUnionMembers(ArmStatements(arm), an, ao, hits, members))
                return false;
            armNones.Add(an); armOpts.Add(ao);
            if (cond == null) alive = false;    // else arm: no later path exists
        }
        if (alive && ifs.ElseBranch == null && armNones.Count > 0)
        {
            armNones.Add(new HashSet<string>(noneLocals));
            armOpts.Add(new HashSet<string>(optLocals));
        }
        if (alive || armNones.Count > 0)
            MergeScanSets(noneLocals, optLocals, armNones, armOpts);
        return true;
    }

    /// <summary>
    /// The member index a return expression carries, decided from the AST alone
    /// (the value is not lowered yet): literal kinds, tracked None/optional locals,
    /// declared local types, and callee member lists remapped by name. Null when
    /// the expression's member cannot be decided statically.
    /// </summary>
    private int? ReturnMemberIndexOf(Expression e,
        HashSet<string> noneLocals, HashSet<string> optLocals, List<string> members)
    {
        switch (e)
        {
            case IntegerLiteral il:
            {
                int idx = FirstIntMemberThatFits(members, il.Value);
                return idx >= 0 ? idx : null;
            }
            case BooleanLiteral b:
            {
                int bIdx = members.IndexOf("bool");
                if (bIdx >= 0) return bIdx;
                int idx = FirstIntMemberThatFits(members, b.Value ? 1 : 0);
                return idx >= 0 ? idx : null;
            }
            case FloatLiteral: return members.IndexOf("float") >= 0 ? members.IndexOf("float") : (int?)null;
            case StringLiteral or FStringExpr:
                return members.IndexOf("str") >= 0 ? members.IndexOf("str") : (int?)null;
            case VariableExpr v:
            {
                if (noneLocals.Contains(v.Name)) return NoneIndex(members);
                if (optLocals.Contains(v.Name)) return null;   // could be any of its members
                if (scanScope != null && scanScope.TryGetValue(v.Name, out var sct))
                    return MemberIndexFor(v, new Variable(v.Name,
                        DataTypeExtensions.StringToDataType(sct)), members);
                foreach (var k in new[] {
                             currentInlinePrefix + v.Name,
                             currentFunction + "." + v.Name,
                             currentModulePrefix + v.Name, v.Name })
                {
                    if (variableTypes.TryGetValue(k, out var dt))
                        return MemberIndexFor(v, new Variable(k, dt), members);
                }
                return null;
            }
            case UnaryExpr { Op: AstUnOp.Negate } un:
                return ExprCouldBeFloat(un)
                    ? (members.Contains("float") ? null : SignedIntOrNull(members))
                    : SignedIntOrNull(members);
            case UnaryExpr { Op: AstUnOp.Not or AstUnOp.BitNot } un2:
                return ReturnMemberIndexOf(un2.Operand, noneLocals, optLocals, members)
                       ?? SignedIntOrNull(members);
            case BinaryExpr b when b.Op is AstBinOp.Equal or AstBinOp.NotEqual
                or AstBinOp.Less or AstBinOp.LessEq or AstBinOp.Greater or AstBinOp.GreaterEq:
            {
                int bIdx = members.IndexOf("bool");
                if (bIdx >= 0) return bIdx;
                int idx = FirstIntMemberThatFits(members, 1);
                return idx >= 0 ? idx : null;
            }
            case BinaryExpr b when b.Op is AstBinOp.And or AstBinOp.Or:
            {
                // `a or b` yields an operand: the member set is the union of both arms'.
                var l = ReturnMemberIndexOf(b.Left, noneLocals, optLocals, members);
                var r = ReturnMemberIndexOf(b.Right, noneLocals, optLocals, members);
                if (l == null || r == null) return null;
                return l == r ? l : null;   // different members possible -> unpinnable
            }
            case BinaryExpr b2:
                // Any other binary expression is an arithmetic result: an int member
                // when no operand can be float (a float operand or a `/` division
                // makes it unpinnable between the int and float members).
                return ExprCouldBeFloat(b2) ? null : SignedIntOrNull(members);
            case TernaryExpr t:
            {
                var a = ReturnMemberIndexOf(t.TrueVal, noneLocals, optLocals, members);
                var c = ReturnMemberIndexOf(t.FalseVal, noneLocals, optLocals, members);
                if (a == null || c == null) return null;
                return a == c ? a : null;
            }
            case CallExpr c:
            {
                string? key = c.Callee switch
                {
                    VariableExpr cv => ResolveCallee(cv.Name),
                    MemberAccessExpr cm => cm.Member,
                    _ => null,
                };
                if (key == null) return null;
                // Width casts are exact: uint8(x) returns the uint8 member.
                if (MemberDataType(key) != DataType.UNKNOWN)
                    return MemberIndexFor(c, new Temporary("", MemberDataType(key)), members);
                if (key == "bool")
                    return members.IndexOf("bool") >= 0 ? members.IndexOf("bool") : (int?)null;
                if (key == "float")
                    return members.IndexOf("float") >= 0 ? members.IndexOf("float") : (int?)null;
                // A tagged callee contributes its own reachable members, remapped by
                // member name into this function's list.
                List<string>? calleeMembers = functionReturnMembers.TryGetValue(key, out var cm2)
                    ? cm2
                    : functionDeclaredMembers.TryGetValue(key, out var dm) ? dm : null;
                if (calleeMembers == null)
                {
                    var matchKey = functionReturnMembers.Keys
                        .Concat(functionDeclaredMembers.Keys)
                        .FirstOrDefault(k => k.EndsWith("_" + key));
                    if (matchKey != null)
                        calleeMembers = functionReturnMembers.TryGetValue(matchKey, out var mm)
                            ? mm : functionDeclaredMembers[matchKey];
                }
                if (calleeMembers != null)
                {
                    // Any member could arrive; the caller cannot pin one.
                    return null;
                }
                if (functionReturnTypes.TryGetValue(key, out var rt) && rt != null)
                    return MemberIndexFor(c, new Temporary("", DataTypeExtensions.StringToDataType(rt)), members);
                return null;
            }
            default:
                return null;
        }
    }

    /// The first signed int member index as a nullable (null = no int member).
    private static int? SignedIntOrNull(List<string> members)
    {
        for (int i = 0; i < members.Count; ++i)
            if (members[i] is "int" or "int8" or "int16" or "int32") return i;
        for (int i = 0; i < members.Count; ++i)
            if (IsIntMember(members[i])) return i;
        return null;
    }

    /// Whether the scan-time expression can produce a float: a float literal or
    /// float-typed name, a `/` division, or a call to `float(...)` -- recursively
    /// through unary/binary wrappers.
    private bool ExprCouldBeFloat(Expression e)
    {
        switch (e)
        {
            case FloatLiteral: return true;
            case VariableExpr v:
                if (scanScope != null && scanScope.TryGetValue(v.Name, out var sct)
                    && sct == "float") return true;
                foreach (var k in new[] {
                             currentInlinePrefix + v.Name,
                             currentFunction + "." + v.Name,
                             currentModulePrefix + v.Name, v.Name })
                    if (variableTypes.TryGetValue(k, out var dt) && dt == DataType.FLOAT)
                        return true;
                return false;
            case UnaryExpr u: return ExprCouldBeFloat(u.Operand);
            case BinaryExpr b:
                return b.Op == AstBinOp.Div
                    || ExprCouldBeFloat(b.Left) || ExprCouldBeFloat(b.Right);
            case TernaryExpr t: return ExprCouldBeFloat(t.TrueVal) || ExprCouldBeFloat(t.FalseVal);
            case CallExpr c:
                return c.Callee is VariableExpr cf && cf.Name == "float";
            default: return false;
        }
    }

    private static List<Statement> ArmStatements(Statement arm)
        => arm is Block b ? b.Statements : new List<Statement> { arm };

    /// Intersect the provably-None sets and union the maybe-optional sets across the
    /// surviving paths -- a name keeps "is None" only if every path proves it, and
    /// keeps "may be optional" if any path can leave it tagged.
    private static void MergeScanSets(HashSet<string> noneLocals, HashSet<string> optLocals,
        List<HashSet<string>> armNones, List<HashSet<string>> armOpts)
    {
        if (armNones.Count == 0) return;
        var newNone = new HashSet<string>(armNones[0]);
        foreach (var s in armNones.Skip(1)) newNone.IntersectWith(s);
        var newOpt = new HashSet<string>(optLocals);
        foreach (var s in armOpts) newOpt.UnionWith(s);
        noneLocals.Clear(); noneLocals.UnionWith(newNone);
        optLocals.Clear(); optLocals.UnionWith(newOpt);
    }

    /// Assignment bookkeeping for the scan: does this write leave the target provably
    /// None, possibly tagged, or neither?
    private void TrackOptionalAssign(string name, Expression value,
        HashSet<string> noneLocals, HashSet<string> optLocals)
    {
        if (value is NoneLiteral || IsNoneLiteralExpr(value))
        {
            noneLocals.Add(name); optLocals.Remove(name);
        }
        else if (ExprMaybeRuntimeNone(value, noneLocals, optLocals))
        {
            optLocals.Add(name); noneLocals.Remove(name);
        }
        else
        {
            noneLocals.Remove(name); optLocals.Remove(name);
        }
    }

    private static bool IsNoneLiteralExpr(Expression e) => e is NoneLiteral;

    /// Whether <paramref name="e"/> can produce a run-time None under the scan's
    /// current local tracking.
    private bool ExprMaybeRuntimeNone(Expression e,
        HashSet<string> noneLocals, HashSet<string> optLocals)
    {
        switch (e)
        {
            case NoneLiteral: return true;
            case VariableExpr v:
                return noneLocals.Contains(v.Name) || optLocals.Contains(v.Name);
            case CallExpr c:
            {
                string? key = c.Callee switch
                {
                    VariableExpr cv => ResolveCallee(cv.Name),
                    // A method's receiver type is a fact the scan cannot always resolve;
                    // any tagged function whose name ends in the member is enough to say
                    // "maybe" (conservative -- it over-tags, never miscompiles).
                    MemberAccessExpr cm => cm.Member,
                    _ => null,
                };
                if (key == null) return false;
                if (functionReturnMembers.ContainsKey(key)) return true;
                return functionReturnMembers.Keys.Any(k => k.EndsWith("_" + key));
            }
            case TernaryExpr t:
            {
                if (TryFoldStatic(t.Condition, noneLocals, optLocals) is { } ct)
                    return ExprMaybeRuntimeNone(ct ? t.TrueVal : t.FalseVal, noneLocals, optLocals);
                return ExprMaybeRuntimeNone(t.TrueVal, noneLocals, optLocals)
                    || ExprMaybeRuntimeNone(t.FalseVal, noneLocals, optLocals);
            }
            case BinaryExpr { Op: AstBinOp.Or or AstBinOp.And } bo:
                return ExprMaybeRuntimeNone(bo.Left, noneLocals, optLocals)
                    || ExprMaybeRuntimeNone(bo.Right, noneLocals, optLocals);
            case UnaryExpr u:
                return ExprMaybeRuntimeNone(u.Operand, noneLocals, optLocals);
            case MemberAccessExpr m:
                return ExprMaybeRuntimeNone(m.Object, noneLocals, optLocals);
            case IndexExpr ix:
                return ExprMaybeRuntimeNone(ix.Target, noneLocals, optLocals);
            default: return false;
        }
    }

    /// <summary>
    /// Statically evaluate a condition the way the IR generator folds it: literals,
    /// `and`/`or`/`not`, comparisons of folded operands, `is None` against the scan's
    /// provably-None set, and names bound to compile-time constants by the global scan.
    /// Null = cannot decide, which the caller treats as "both arms reachable".
    /// </summary>
    private bool? TryFoldStatic(Expression? e,
        HashSet<string> noneLocals, HashSet<string> optLocals)
    {
        switch (e)
        {
            case null: return null;
            case BooleanLiteral b: return b.Value;
            case NoneLiteral: return false;
            case IntegerLiteral i: return i.Value != 0;
            case FloatLiteral f: return f.Value != 0;
            case StringLiteral s: return s.Value.Length > 0;
            case UnaryExpr { Op: AstUnOp.Not } u:
            {
                var inner = TryFoldStatic(u.Operand, noneLocals, optLocals);
                return inner == null ? null : !inner;
            }
            case BinaryExpr { Op: AstBinOp.And } a:
            {
                var l = TryFoldStatic(a.Left, noneLocals, optLocals);
                if (l == false) return false;
                var r = TryFoldStatic(a.Right, noneLocals, optLocals);
                if (l == true) return r;
                return r == false ? false : null;
            }
            case BinaryExpr { Op: AstBinOp.Or } o:
            {
                var l = TryFoldStatic(o.Left, noneLocals, optLocals);
                if (l == true) return true;
                var r = TryFoldStatic(o.Right, noneLocals, optLocals);
                if (l == false) return r;
                return r == true ? true : null;
            }
            case BinaryExpr { Op: AstBinOp.Is or AstBinOp.IsNot or AstBinOp.Equal or AstBinOp.NotEqual } cmp:
            {
                var (noneSide, other) = cmp.Left is NoneLiteral ? (true, cmp.Right)
                    : cmp.Right is NoneLiteral ? (true, cmp.Left) : (false, (Expression?)null);
                bool negated = cmp.Op is AstBinOp.IsNot or AstBinOp.NotEqual;
                if (noneSide && other is VariableExpr ov)
                {
                    bool? r = noneLocals.Contains(ov.Name) ? true
                        : optLocals.Contains(ov.Name) ? null
                        : false;
                    return r == null ? null : negated ? !r : r;
                }
                if (noneSide && other != null) return negated;   // a non-optional is never None
                if (TryConstValue(cmp.Left, noneLocals, optLocals) is { } lv
                    && TryConstValue(cmp.Right, noneLocals, optLocals) is { } rv)
                {
                    bool eq = lv == rv;
                    return negated ? !eq : eq;
                }
                return null;
            }
            case BinaryExpr { Op: AstBinOp.Less or AstBinOp.LessEq or AstBinOp.Greater or AstBinOp.GreaterEq } rel:
            {
                if (TryConstValue(rel.Left, noneLocals, optLocals) is { } lv
                    && TryConstValue(rel.Right, noneLocals, optLocals) is { } rv)
                    return rel.Op switch
                    {
                        AstBinOp.Less => lv < rv,
                        AstBinOp.LessEq => lv <= rv,
                        AstBinOp.Greater => lv > rv,
                        _ => lv >= rv,
                    };
                return null;
            }
            case VariableExpr v:
            {
                if (noneLocals.Contains(v.Name)) return false;
                if (optLocals.Contains(v.Name)) return null;
                if (TryConstValue(v, noneLocals, optLocals) is { } cv) return cv != 0;
                if (strConstantVariables.TryGetValue(v.Name, out var sv)
                    || strConstantVariables.TryGetValue(currentModulePrefix + v.Name, out sv))
                    return sv.Length > 0;
                return null;
            }
            default: return null;
        }
    }

    /// A folded integer value for the scan evaluator: literals and names the module
    /// scan already proved constant.
    private long? TryConstValue(Expression e, HashSet<string> noneLocals, HashSet<string> optLocals)
    {
        switch (e)
        {
            case IntegerLiteral i: return i.Value;
            case BooleanLiteral bl: return bl.Value ? 1 : 0;
            case UnaryExpr { Op: AstUnOp.Negate } n:
                return TryConstValue(n.Operand, noneLocals, optLocals) is { } nv ? -nv : null;
            case UnaryExpr { Op: AstUnOp.Not } un:
                return TryFoldStatic(un.Operand, noneLocals, optLocals) is { } ub ? (ub ? 0 : 1) : null;
            case BinaryExpr bx:
            {
                var l = TryConstValue(bx.Left, noneLocals, optLocals);
                var r = TryConstValue(bx.Right, noneLocals, optLocals);
                if (l == null || r == null) return null;
                return bx.Op switch
                {
                    AstBinOp.Add => l + r, AstBinOp.Sub => l - r, AstBinOp.Mul => l * r,
                    AstBinOp.BitAnd => l & r, AstBinOp.BitOr => l | r, AstBinOp.BitXor => l ^ r,
                    AstBinOp.LShift => l << (int)r, AstBinOp.RShift => l >> (int)r,
                    AstBinOp.Mod => r == 0 ? null : l % r,
                    AstBinOp.Div or AstBinOp.FloorDiv => r == 0 ? null : l / r,
                    _ => null,
                };
            }
            case VariableExpr v:
            {
                foreach (var k in new[] { currentModulePrefix + v.Name, v.Name })
                {
                    if (constantVariables.TryGetValue(k, out int cv)) return cv;
                    if (globals.TryGetValue(k, out var sym) && !sym.IsMemoryAddress) return sym.Value;
                }
                return null;
            }
            default: return null;
        }
    }

    // ── narrowing state across branches ───────────────────────────────────
    //
    // optionalTagSlots and narrowedOptionals ride BranchState (BranchState.cs): the
    // tag storage joins by union -- whichever arm minted the byte, it exists past
    // the merge -- and the member narrowing joins all-agree like every other map
    // there. noneValuedNames is in the same snapshot, so optional names keep the
    // shared membership rule.

    /// The optional name a condition decides, and whether the condition being TRUE
    /// proves it None (`v is None`, `v == None`, `None is v`) or not-None
    /// (`v is not None`, `v != None`). Null when the condition is not a None test
    /// on a live optional.
    private (string key, bool trueMeansNone)? OptionalCondSubject(Expression? cond)
    {
        if (cond is not BinaryExpr { Op: AstBinOp.Is or AstBinOp.IsNot or AstBinOp.Equal or AstBinOp.NotEqual } cmp)
            return null;
        Expression? side = cmp.Left is NoneLiteral ? cmp.Right
            : cmp.Right is NoneLiteral ? cmp.Left : null;
        if (side == null) return null;
        if (OptionalKeyOfExpr(side) is not { } key) return null;
        bool trueMeansNone = cmp.Op is AstBinOp.Is or AstBinOp.Equal;
        return (key, trueMeansNone);
    }

    /// The name an `if v:`-style truth test decides: truthy means the tag says payload,
    /// so the taken arm narrows. Null when the operand is not a live optional.
    private string? OptionalTruthSubject(Expression? cond)
    {
        if (cond == null) return null;
        return OptionalKeyOfExpr(cond);
    }

    /// The tag Val, member list and None member-index of a live optional the
    /// expression reads, when the expression is a bare unnarrowed optional name.
    /// Narrowed and provable-None names answer through the ordinary
    /// truthiness/None folds instead. noneIdx is -1 for a union without None.
    private (Val tag, List<string> members, int noneIdx, string key)? LiveOptionalTag(Expression? e, bool decidesATest = false)
    {
        if (e == null) return null;
        if (OptionalKeyOfExpr(e) is not { } key) return null;
        // A narrowing never decides a TEST of a global another frame may rewrite; reads still use it.
        if ((narrowedOptionals.ContainsKey(key) && !(decidesATest && IsTaggedGlobalKey(key))) || noneValuedNames.Contains(key)) return null;
        if (!optionalTagSlots.TryGetValue(key, out var tag)) return null;
        if (!optionalMembersByName.TryGetValue(key, out var members) || members.Count == 0)
            return null;
        return (tag, members, NoneIndex(members), key);
    }

    /// The union member list an arm's value contributes: `["None"]` for a provable
    /// None, the narrowed member alone for a name narrowed on that arm, the
    /// source's own member list for a live (unnarrowed-on-that-arm) optional, or
    /// the payload's type name alone for a definite value.
    private List<string> UnionMembersOf(Val v, Expression src, BranchState? arm)
    {
        if (src is NoneLiteral || v is NoneVal || IsNoneValued(src))
            return new List<string> { "None" };
        if (TagOfVal(v) != null && ValNameOf(v) is { } nm)
        {
            if (arm?.NarrowedOptionals.TryGetValue(nm, out var armIdx) ?? false)
            {
                // The arm proved one member: contribute THAT member's declared name,
                // not the val's storage type -- `int` and `int16` are the same width
                // and only the member spelling keeps the joined list deduplicated.
                if (optionalMembersByName.TryGetValue(nm, out var nm2)
                    && armIdx >= 0 && armIdx < nm2.Count)
                    return new List<string> { nm2[armIdx] };
                return new List<string> { TypeNameFor(v) };
            }
            if (!noneValuedNames.Contains(nm))
            {
                if (optionalMembersByName.TryGetValue(nm, out var m)) return new List<string>(m);
                return new List<string> { TypeNameFor(v), "None" };
            }
        }
        return new List<string> { TypeNameFor(v) };
    }

    /// <summary>
    /// The tag an arm's value writes into a joined result: the source's own tag
    /// byte when it is a live optional whose member list matches the result's,
    /// the result's None index for a provable None, the member index for a
    /// definite (or narrowed) value. When the source's member ORDER differs from
    /// the result's the tag is remapped member-by-member -- a copied tag byte
    /// would name the wrong member under the other order.
    /// </summary>
    private Val ArmTagFor(Val v, Expression src, BranchState? arm, List<string> dstMembers,
        string? payloadName = null)
    {
        int noneIdx = NoneIndex(dstMembers);
        if (src is NoneLiteral || v is NoneVal || IsNoneValued(src))
            return new Constant(noneIdx);
        if (TagOfVal(v) is { } t && ValNameOf(v) is { } nm)
        {
            if (arm?.NarrowedOptionals.TryGetValue(nm, out var armIdx) ?? false)
            {
                if (optionalMembersByName.TryGetValue(nm, out var srcM2)
                    && armIdx >= 0 && armIdx < srcM2.Count)
                    return new Constant(dstMembers.IndexOf(srcM2[armIdx]));
                return new Constant(MemberIndexFor(src, v, dstMembers) ?? 0);
            }
            if (!noneValuedNames.Contains(nm))
            {
                var srcMembers = optionalMembersByName.TryGetValue(nm, out var sm)
                    ? sm : null;
                if (srcMembers != null && !srcMembers.SequenceEqual(dstMembers))
                    return EmitTagRemap(t, srcMembers, dstMembers, src, payloadName);
                return t;
            }
        }
        return new Constant(MemberIndexFor(src, v, dstMembers) ?? 0);
    }

    /// <summary>
    /// A run-time tag remapped from <paramref name="srcMembers"/>' order to
    /// <paramref name="dstMembers"/>'s: a select chain over the source's members.
    /// A source member with no image in the destination is a compile-time lie the
    /// union could carry -- refuse the write rather than let a tag point nowhere.
    /// An int-family member the destination only declares by a WIDER name (`uint8`
    /// riding an `int` slot, the adafruit_dht spelling) maps to that member like a
    /// plain value would; <paramref name="payloadName"/> is then widened in place
    /// under the same arm, since the destination reads the member's own width.
    /// </summary>
    private Val EmitTagRemap(Val srcTag, List<string> srcMembers, List<string> dstMembers,
        Expression? src, string? payloadName = null)
    {
        var remap = new List<(int srcIdx, int dstIdx)>();
        for (int i = 0; i < srcMembers.Count; ++i)
        {
            int dstIdx = dstMembers.IndexOf(srcMembers[i]);
            if (dstIdx < 0)
                dstIdx = MemberIndexFor(null,
                    new Temporary("", MemberDataType(srcMembers[i])), dstMembers) ?? -1;
            if (dstIdx < 0)
                throw UserError(
                    $"a member of the source union has no place here: '{srcMembers[i]}' is not " +
                    $"a member of {UnionDisplay(dstMembers)}. Widen the target's union to " +
                    "include it.", src);
            remap.Add((i, dstIdx));
        }
        Temporary remapped = MakeTemp(DataType.UINT8);
        foreach (var (si, di) in remap)
        {
            string skip = MakeLabel();
            Emit(new JumpIfNotEqual(srcTag, new Constant(si), skip));
            Emit(new Copy(new Constant(di), remapped));
            if (payloadName != null
                && MemberDataType(dstMembers[di]).SizeOf()
                    > MemberDataType(srcMembers[si]).SizeOf())
                Emit(new Copy(new Variable(payloadName, MemberDataType(srcMembers[si])),
                              new Variable(payloadName, MemberDataType(dstMembers[di]))));
            Emit(new Label(skip));
        }
        return remapped;
    }

    /// Union-merge two member lists preserving order, with None always last.
    private static List<string> UnionMerge(List<string> a, List<string> b)
    {
        var members = new List<string>();
        foreach (var m in a.Concat(b))
            if (m != "None" && !members.Contains(m)) members.Add(m);
        if (a.Contains("None") || b.Contains("None")) members.Add("None");
        return members;
    }

    private static string? ValNameOf(Val v) => v switch
    {
        Variable vv => vv.Name,
        Temporary tt => tt.Name,
        _ => null,
    };

    private string TypeNameFor(Val v) => DataTypeToSuffixStr(GetValType(v));

    /// Emit the conditional jump for an optional truth test: jump when the value is
    /// truthy (a payload tag AND nonzero payload) or falsy (None tag OR zero
    /// payload), per <paramref name="jumpOnTruthy"/>. A union with several real
    /// members dispatches per member -- each reads the payload at ITS width.
    private void EmitOptionalTruthJump(Val tag, Val payload, List<string> members,
        string target, bool jumpOnTruthy)
    {
        int noneIdx = NoneIndex(members);
        var real = Enumerable.Range(0, members.Count).Where(i => i != noneIdx).ToList();
        if (real.Count == 1 && noneIdx >= 0)
        {
            // A buffer is truthy whenever it is there (its size is fixed and above zero), so
            // the presence byte alone decides; the payload may be nothing a test can read
            // (the array's own name, or a pointer that is only meaningful under the tag).
            if (IsBufferTypeName(members[real[0]]))
            {
                if (jumpOnTruthy) Emit(new JumpIfNotEqual(tag, new Constant(noneIdx), target));
                else Emit(new JumpIfEqual(tag, new Constant(noneIdx), target));
                return;
            }
            // The phase-1 [X, None] shape: the two-jump form, byte-identical.
            if (jumpOnTruthy)
            {
                string skip = MakeLabel();
                Emit(new JumpIfEqual(tag, new Constant(noneIdx), skip));
                Emit(new JumpIfNotZero(payload, target));
                Emit(new Label(skip));
            }
            else
            {
                Emit(new JumpIfEqual(tag, new Constant(noneIdx), target));
                Emit(new JumpIfZero(payload, target));
            }
            return;
        }
        if (jumpOnTruthy)
        {
            // truthy = (tag == i AND payload-as-member-i != 0) for some real member i.
            foreach (var i in real)
            {
                string skip = MakeLabel();
                Emit(new JumpIfNotEqual(tag, new Constant(i), skip));
                Emit(new JumpIfNotZero(MemberRead(payload, i, members), target));
                Emit(new Label(skip));
            }
            return;
        }
        // falsy = (tag == None) OR (tag == i AND payload-as-member-i == 0).
        if (noneIdx >= 0)
            Emit(new JumpIfEqual(tag, new Constant(noneIdx), target));
        string done = MakeLabel();
        foreach (var i in real)
        {
            string skip = MakeLabel();
            Emit(new JumpIfNotEqual(tag, new Constant(i), skip));
            Emit(new JumpIfZero(MemberRead(payload, i, members), target));
            Emit(new Jump(done));
            Emit(new Label(skip));
        }
        Emit(new Label(done));
    }

    /// The payload Val retyped to member <paramref name="idx"/>'s width: narrowed
    /// reads take the member's size from the low payload bytes (RFC 0009 section 6).
    private static Val MemberRead(Val payload, int idx, List<string> members)
    {
        var dt = MemberDataType(members[idx]);
        return payload switch
        {
            Variable v => new Variable(v.Name, dt),
            Temporary t => new Temporary(t.Name, dt),
            _ => payload,
        };
    }

    /// <summary>
    /// The destination a payload write into a union slot must use: a definite
    /// member writes its OWN width into the slot's low bytes -- a widest-typed
    /// `Copy` would convert an int member into the float member's representation
    /// under the int tag (Copy on a FLOAT destination calls __floatsisf). A live
    /// union source moves its whole payload raw at the widest width; a None write
    /// emits no payload copy at all.
    /// </summary>
    private Val UnionPayloadStoreTarget(Variable target, Val src, Expression? srcExpr)
    {
        if (!optionalMembersByName.TryGetValue(target.Name, out var m)) return target;
        if (ValNameOf(src) is { } sn && narrowedOptionals.TryGetValue(sn, out var ni)
            && optionalMembersByName.TryGetValue(sn, out var nm2) && ni >= 0 && ni < nm2.Count)
        {
            int tIdx = m.IndexOf(nm2[ni]);
            if (tIdx >= 0) return MemberRead(target, tIdx, m);
        }
        if (TagOfVal(src) != null) return target;
        if (srcExpr is NoneLiteral || src is NoneVal
            || (srcExpr != null && IsNoneValued(srcExpr))) return target;
        int? idx = MemberIndexFor(srcExpr, src, m);
        if (idx == null && TryGrowUnionMember(target.Name, ref m,
                UnionMemberNameFor(src, srcExpr), src))
            idx = MemberIndexFor(srcExpr, src, m);
        return idx is { } i && i >= 0 && i < m.Count && m[i] != "None"
            ? MemberRead(target, i, m) : target;
    }

    /// Grow <paramref name="members"/> so <paramref name="member"/> joins it, when
    /// the name's union is evidence-built rather than declared. Members only ever
    /// append -- an index a tag constant already emitted keeps meaning the same
    /// member. The copy lands on the target's own registration: a list the
    /// assignment inherited from its source may be shared under other keys.
    /// Returns false for a member a scalar payload cannot hold or a declared
    /// spelling (the caller reports the diagnostic).
    private bool TryGrowUnionMember(string name, ref List<string> members,
        string? member, Val? val)
    {
        if (member == null || unionNameDeclared.Contains(name)
            || val is ArrayBase or MemoryAddress
            || (val != null && !string.IsNullOrEmpty(GetValClass(val))))
            return false;
        var grown = new List<string>(members) { member };
        members = grown;
        optionalMembersByName[name] = grown;
        variableTypes[name] = UnionPayloadType(grown);
        if (mutableGlobals.ContainsKey(name))
            mutableGlobals[name] = UnionPayloadType(grown);
        return true;
    }

    /// Apply the narrowing a condition implies to the current path's state.
    /// `whenTrue` = the arm where the condition held; `whenFalse` = the path where
    /// it did not (the else arm, and the state every later arm inherits).
    private void ApplyOptionalCondEffect(Expression? cond, bool whenTrue)
    {
        switch (cond)
        {
            case null: return;
            case BinaryExpr { Op: AstBinOp.And } a when whenTrue:
                // Both operands held: both of their true-effects apply.
                ApplyOptionalCondEffect(a.Left, true);
                ApplyOptionalCondEffect(a.Right, true);
                return;
            case BinaryExpr { Op: AstBinOp.And } a when !whenTrue:
            {
                // `not (A and B)`: the not-taken path is "the first falsy
                // operand decided it". When every operand but one is
                // statically true, that one decides alone and its
                // false-effect is certain -- `blocking and pulses is None`
                // with blocking bound to a literal True is `pulses is None`
                // to the fall-through (read_pulses' `continue` narrows
                // pulses for the `return` after it). A statically-false
                // operand makes the whole `and` statically false, and two
                // or more runtime operands decide on different paths;
                // nothing is provable in either case.
                var andOperands = new List<Expression>();
                void FlattenAnd(Expression e)
                {
                    if (e is BinaryExpr { Op: AstBinOp.And } inner)
                    {
                        FlattenAnd(inner.Left);
                        FlattenAnd(inner.Right);
                    }
                    else andOperands.Add(e);
                }
                FlattenAnd(a);
                var runtimeOps = new List<Expression>();
                bool decidedStatic = false;
                foreach (var op in andOperands)
                {
                    if (TryFoldConstElement(op, out int cv))
                    {
                        if (cv == 0) { decidedStatic = true; break; }
                        continue;
                    }
                    runtimeOps.Add(op);
                }
                if (!decidedStatic && runtimeOps.Count == 1)
                    ApplyOptionalCondEffect(runtimeOps[0], false);
                return;
            }
            case BinaryExpr { Op: AstBinOp.Or } o when !whenTrue:
                // Neither operand held: both of their false-effects apply.
                ApplyOptionalCondEffect(o.Left, false);
                ApplyOptionalCondEffect(o.Right, false);
                return;
            case UnaryExpr { Op: AstUnOp.Not } n:
                ApplyOptionalCondEffect(n.Operand, !whenTrue);
                return;
            default:
                break;
        }
        if (IsinstanceCondSubject(cond) is { } isa)
        {
            // `isinstance(v, T)` narrows the member set to the candidates T names
            // (true arm) or to everything else (false arm). Only a single-member
            // result narrows the payload read: a two-member remainder stays
            // ambiguous and keeps the refusal.
            var armSet = whenTrue
                ? isa.match
                : Enumerable.Range(0, isa.members.Count).Where(i => !isa.match.Contains(i)).ToList();
            if (armSet.Count == 1)
            {
                int idx = armSet[0];
                if (idx == NoneIndex(isa.members))
                {
                    narrowedOptionals.Remove(isa.key);
                    NoteNoneValued(isa.key);
                }
                else
                {
                    narrowedOptionals[isa.key] = idx;
                    noneValuedNames.Remove(isa.key);
                }
            }
            return;
        }
        if (OptionalCondSubject(cond) is { } subj)
        {
            bool proveNone = subj.trueMeansNone == whenTrue;
            if (proveNone)
            {
                narrowedOptionals.Remove(subj.key);
                NoteNoneValued(subj.key);
            }
            else if (optionalMembersByName.TryGetValue(subj.key, out var sm))
            {
                // `v is not None` on an [X, None] narrows to X; on a union with two
                // or more real members the remainder is still ambiguous and the
                // payload read keeps refusing -- the name is only known not-None.
                var nonNone = Enumerable.Range(0, sm.Count)
                    .Where(i => i != NoneIndex(sm)).ToList();
                if (nonNone.Count == 1)
                {
                    narrowedOptionals[subj.key] = nonNone[0];
                    noneValuedNames.Remove(subj.key);
                }
            }
            return;
        }
        // `if v:` narrows on the taken arm when the union has exactly one real
        // member: truthy means the tag said payload. With two or more real members
        // the tag is still ambiguous, same as the fall-through on every arm.
        if (whenTrue && OptionalTruthSubject(cond) is { } truthKey
            && optionalMembersByName.TryGetValue(truthKey, out var tm))
        {
            var nonNone = Enumerable.Range(0, tm.Count)
                .Where(i => i != NoneIndex(tm)).ToList();
            if (nonNone.Count == 1)
                narrowedOptionals[truthKey] = nonNone[0];
        }
    }

    /// <summary>
    /// Lower the right operand of a short-circuit `and`/`or` under the narrowing the
    /// left operand decides. The right operand runs only when the left was truthy
    /// (`and`) or falsy (`or`), so the left's condition effect holds for it:
    /// `last is None or pos != last` reads the payload on the only path that reaches
    /// it, exactly as `if last is not None:` does one statement later.
    ///
    /// The proof is the operand's alone. It is taken back before the value returns,
    /// so the arms the whole expression guards keep whatever the WHOLE condition
    /// proves and never inherit a fact that only one operand's path established --
    /// the true arm of `if last is None or f():` may still hold None.
    /// </summary>
    private Val VisitShortCircuitRight(Expression left, Expression right, bool leftWasTrue) =>
        UnderShortCircuitNarrowing(left, leftWasTrue, () => VisitExpression(right));

    /// <summary>
    /// The same borrowed proof for a caller that lowers the right operand itself --
    /// the jump chain an `if`/`while` condition becomes never goes through
    /// VisitExpression for its operands.
    /// </summary>
    private T UnderShortCircuitNarrowing<T>(Expression left, bool leftWasTrue, Func<T> lowerRight)
    {
        var savedNarrowed = new Dictionary<string, int>(narrowedOptionals);
        var savedNoneValued = new HashSet<string>(noneValuedNames);
        ApplyOptionalCondEffect(left, leftWasTrue);
        try { return lowerRight(); }
        finally
        {
            RestoreInto(narrowedOptionals, savedNarrowed);
            RestoreInto(noneValuedNames, savedNoneValued);
        }
    }

    /// The live optional name and member list an `isinstance(v, T)` test decides,
    /// with the member indices T names. Null when the call is not an isinstance on
    /// a live optional, or T names no member (the comparison folds to Constant
    /// instead and this path never runs).
    private (string key, List<string> members, List<int> match)? IsinstanceCondSubject(Expression? cond)
    {
        if (cond is not CallExpr { Args.Count: 2 } ic) return null;
        if (ic.Callee is not VariableExpr { Name: "isinstance" }) return null;
        if (OptionalKeyOfExpr(ic.Args[0]) is not { } key) return null;
        if (!optionalMembersByName.TryGetValue(key, out var members)) return null;
        var match = IsinstanceMemberIndices(ic.Args[1], members);
        if (match == null || match.Count == 0) return null;
        return (key, members, match);
    }

    // ── capable-name precompute ─────────────────────────────────────────────

    /// <summary>
    /// The names in <paramref name="stmts"/> that can ever hold a runtime optional:
    /// declared `Optional[T]`, assigned a tagged call result, or copied from another
    /// capable name (closed to a fixpoint). Only capable names get the tag write on a
    /// non-optional assignment -- without the precompute, `v = 5` on the arm that runs
    /// before `v = read()` was ever lowered would leave the tag byte from the other
    /// path stale at the join.
    /// </summary>
    /// The capable names of an @inline body, filed under the expansion's own prefix. The
    /// set holds SOURCE names, so merging the callee's bare names into the caller's let a
    /// caller's `n = uart.readinto(buf)` make the body's unrelated local `n: uint16 = 0`
    /// capable -- it minted a tag and `if n == 0:` in the body was refused as "may be None".
    private void CollectExpansionOptionalCapable(List<Statement> stmts)
    {
        var own = new HashSet<string>(StringComparer.Ordinal);
        CollectOptionalCapable(stmts, own);
        foreach (var n in own) optionalCapable.Add(currentInlinePrefix + n);
    }

    private void CollectOptionalCapable(List<Statement> stmts, HashSet<string> capable)
    {
        // `x = None` alone does not mint a tag slot. The slot exists so runtime
        // code can discriminate a name that is None on one path and a payload
        // on another; a name bound to None and never handed a real value (the
        // `except ImportError: T = None` annotation guard, or an `x = None`
        // whose `is None` check folds against a mark nothing ever clears)
        // stays a compile-time None, and capability would only buy a dead
        // global and its init store. Any binding form that can hand the name a
        // non-None value counts -- not just `x = v`: for-loop and `with as`
        // targets, tuple-unpack targets and walrus binds rebind the name too.
        var reassigned = new HashSet<string>();
        foreach (var s in TypeInference.WalkStatements(stmts))
            switch (s)
            {
                case AssignStmt a2 when a2.Target is VariableExpr av2
                                        && a2.Value is not NoneLiteral:
                    reassigned.Add(av2.Name);
                    break;
                case AnnAssign aa2 when aa2.Value != null
                                        && aa2.Value is not NoneLiteral:
                    reassigned.Add(aa2.Target);
                    break;
                case VarDecl vd2 when vd2.Init != null
                                      && vd2.Init is not NoneLiteral:
                    reassigned.Add(vd2.Name);
                    break;
                case ForStmt f2:
                    reassigned.Add(f2.VarName);
                    if (f2.Var2Name.Length > 0) reassigned.Add(f2.Var2Name);
                    break;
                case TupleUnpackStmt t2 when t2.Value is not NoneLiteral:
                    foreach (var t in t2.Targets) reassigned.Add(t);
                    break;
                case WithStmt w2 when w2.AsName.Length > 0:
                    reassigned.Add(w2.AsName);
                    break;
            }
        foreach (var e in TypeInference.WalkExpressions(stmts))
            if (e is WalrusExpr wz && wz.Value is not NoneLiteral)
                reassigned.Add(wz.VarName);

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var s in TypeInference.WalkStatements(stmts))
            {
                string? name = s switch
                {
                    AssignStmt a when a.Target is VariableExpr av => av.Name,
                    VarDecl vd => vd.Name,
                    AnnAssign aa => aa.Target,
                    _ => null,
                };
                if (name == null || capable.Contains(name)) continue;

                bool isCapable = s switch
                {
                    VarDecl vd => vd.UnionMembers != null
                        || (vd.Init is NoneLiteral
                            && reassigned.Contains(name))
                        || (vd.Init != null && ExprPossiblyOptional(vd.Init, capable)),
                    AnnAssign aa => aa.UnionMembers != null
                        || (aa.Value is NoneLiteral
                            && reassigned.Contains(name))
                        || (aa.Value != null && ExprPossiblyOptional(aa.Value, capable)),
                    AssignStmt a => (a.Value is NoneLiteral
                            && reassigned.Contains(name))
                        || ExprPossiblyOptional(a.Value, capable),
                    _ => false,
                };
                if (isCapable) { capable.Add(name); changed = true; }
            }
        }

        // `x = None` on a name that also gets a real value is a runtime union
        // when a merge can carry the None state: under a runtime guard the arms
        // join, noneValuedNames intersects to "concrete", and the storage still
        // holds the pre-None value -- the name then reads as its stale payload
        // with no tag anywhere (an `x = None` arm followed by `put(x)` passed
        // tag=0 and the call saw the old value). The nested-write test keeps
        // the sequential `x = None; x = f()` shape compile-time: two flat
        // writes in the same statement list cannot reach a join, so the name
        // keeps the provable -- and byte-identical -- code it always had.
        var noneWrites   = new HashSet<string>();
        var valueWrites  = new HashSet<string>();
        var nestedWrites = new HashSet<string>();
        void CollectWrites(IEnumerable<Statement> body, bool nested)
        {
            foreach (var s in body)
            {
                string? wname = s switch
                {
                    AssignStmt { Target: VariableExpr an, Value: NoneLiteral } => an.Name,
                    AssignStmt { Target: VariableExpr av } => av.Name,
                    VarDecl { Init: NoneLiteral } vn => vn.Name,
                    VarDecl vv when vv.Init != null => vv.Name,
                    AnnAssign { Value: NoneLiteral } an2 => an2.Target,
                    AnnAssign av2 when av2.Value != null => av2.Target,
                    _ => null,
                };
                if (wname != null)
                {
                    bool isNone = s is AssignStmt { Value: NoneLiteral }
                        or VarDecl { Init: NoneLiteral } or AnnAssign { Value: NoneLiteral };
                    (isNone ? noneWrites : valueWrites).Add(wname);
                    if (nested) nestedWrites.Add(wname);
                }
                switch (s)
                {
                    // A bare Block is transparent: its statements are the same
                    // linear sequence, so its writes are flat too.
                    case Block b: CollectWrites(b.Statements, nested); break;
                    case IfStmt ifs:
                        CollectWrites(TypeInference.WalkStatements(ifs.ThenBranch), true);
                        foreach (var (_, eb) in ifs.ElifBranches)
                            CollectWrites(TypeInference.WalkStatements(eb), true);
                        if (ifs.ElseBranch != null)
                            CollectWrites(TypeInference.WalkStatements(ifs.ElseBranch), true);
                        break;
                    case WhileStmt w: CollectWrites(TypeInference.WalkStatements(w.Body), true); break;
                    case ForStmt f:   CollectWrites(TypeInference.WalkStatements(f.Body), true); break;
                    case WithStmt ws: CollectWrites(TypeInference.WalkStatements(ws.Body), true); break;
                    case TryStmt t:
                        CollectWrites(TypeInference.WalkStatements(t.Body), true);
                        foreach (var (_, h) in t.Handlers)
                            CollectWrites(TypeInference.WalkStatements(h), true);
                        if (t.Finally != null)
                            CollectWrites(TypeInference.WalkStatements(t.Finally), true);
                        if (t.ElseBody != null)
                            CollectWrites(TypeInference.WalkStatements(t.ElseBody), true);
                        break;
                    case MatchStmt m:
                        foreach (var c in m.Branches)
                            if (c.Body != null)
                                CollectWrites(TypeInference.WalkStatements(c.Body), true);
                        break;
                }
            }
        }
        CollectWrites(stmts, false);
        noneWrites.IntersectWith(valueWrites);
        // A name needs both write kinds AND at least one of them on a branch:
        // otherwise every read still resolves at compile time.
        noneWrites.IntersectWith(nestedWrites);
        capable.UnionWith(noneWrites);
    }

    /// Whether <paramref name="e"/> can evaluate to a runtime-optional value, for the
    /// capable-name precompute.
    private bool ExprPossiblyOptional(Expression e, HashSet<string> capable)
    {
        switch (e)
        {
            case CallExpr c:
            {
                string? key = c.Callee switch
                {
                    VariableExpr cv => ResolveCallee(cv.Name),
                    MemberAccessExpr cm => cm.Member,
                    _ => null,
                };
                if (key == null) return false;
                if (CalleeIsOptional(key)) return true;
                if (functionReturnMembers.Keys.Any(k => k.EndsWith("_" + key))) return true;
                // An @inline callee with declared Optional members also yields a tagged
                // result (the expansion carries a tag temp, not a wire byte).
                if (c.Callee is VariableExpr iv && inlineFunctions.TryGetValue(
                        ResolveCallee(iv.Name), out var ifn) && ifn?.ReturnMembers != null)
                    return true;
                if (c.Callee is MemberAccessExpr im)
                    foreach (var kv in inlineFunctions)
                        if (kv.Key.EndsWith("_" + im.Member) && kv.Value?.ReturnMembers != null)
                            return true;
                return false;
            }
            case VariableExpr v: return capable.Contains(v.Name);
            case TernaryExpr t:
                return ExprPossiblyOptional(t.TrueVal, capable)
                    || ExprPossiblyOptional(t.FalseVal, capable);
            case BinaryExpr { Op: AstBinOp.Or or AstBinOp.And } bo:
                return ExprPossiblyOptional(bo.Left, capable)
                    || ExprPossiblyOptional(bo.Right, capable);
            case UnaryExpr u: return ExprPossiblyOptional(u.Operand, capable);
            default: return false;
        }
    }

    // ── emission helpers ────────────────────────────────────────────────────

    /// Whether the storage name is allowed to carry a tag at all in this function.
    private bool IsOptionalCapableName(string storageName, string sourceName)
        => optionalCapable.Contains(storageName)
           // Inside an expansion the body's names were filed qualified; the bare source
           // name belongs to the function the expansion sits in.
           || (!(currentInlinePrefix.Length > 0
                 && storageName.StartsWith(currentInlinePrefix, StringComparison.Ordinal))
               && optionalCapable.Contains(sourceName))
           || optionalTagSlots.ContainsKey(storageName);

    // ── union fields ────────────────────────────────────────────────────────

    /// Whether <paramref name="cls"/> has <paramref name="field"/> as a union
    /// field: some write stores None and some write stores a scalar, anywhere up
    /// the class's MRO (each link's own writes count -- a subclass method's write
    /// and the base ctor's write land on the same flattened name). A declared
    /// `Union[...]`/`Optional[...]` annotation on the field answers the member
    /// list outright.
    private bool IsUnionField(string cls, string field, out List<string>? declared)
    {
        declared = null;
        bool none = false, scalar = false;
        for (string? c = cls; c != null;)
        {
            if (fieldDeclaredUnionMembers.TryGetValue(c + "|" + field, out declared))
                return true;
            if (fieldNoneWrites.TryGetValue(c, out var ns) && ns.Contains(field)) none = true;
            if (fieldScalarWrites.TryGetValue(c, out var ss) && ss.Contains(field)) scalar = true;
            if (!classBasePrefixes.TryGetValue(c, out var parent) || string.IsNullOrEmpty(parent))
                break;
            c = parent.EndsWith("_") ? parent[..^1] : parent;
        }
        return none && scalar;
    }

    /// The flattened-name tag bookkeeping for a union field, created on first touch:
    /// the payload Variable's widest-member type, the tag byte sibling and the
    /// member list (declared, or seeded [None] and grown by each write's member).
    private bool EnsureUnionField(string flat, string cls, string field, out List<string> members)
    {
        members = null!;
        if (!IsUnionField(cls, field, out var declared)) return false;
        if (!optionalMembersByName.TryGetValue(flat, out members))
        {
            members = ClassUnionMembers(cls, field);
            optionalMembersByName[flat] = members;
            variableTypes[flat] = UnionPayloadType(members);
            // A union field is always runtime storage: never a compile-time fold.
            constantVariables.Remove(flat);
            killedConstants.Add(flat);
            // The payload global must be registered BEFORE TagStorageFor runs -- the
            // tag is itself a global byte only when the payload's name is one.
            if (moduleInstanceMutableFields.Contains(flat) || UnionFieldIsModuleStorage(flat))
                mutableGlobals[flat] = variableTypes[flat];
            optionalTagSlots[flat] = TagStorageFor(flat);
            if (declared != null) unionFieldDeclared.Add(flat);
        }
        else if (declared != null && !unionFieldDeclared.Contains(flat))
        {
            // A pre-seeded flat (a tagged self_<field> parameter bound before the
            // body's first store, say) still answers the declared-member checks.
            unionFieldDeclared.Add(flat);
        }
        return true;
    }

    /// The canonical member list an UNANNOTATED union field carries: [None] plus the
    /// scalar member names the class's writes contribute, in first-seen order across
    /// the MRO (the same convention the [None]-seed plus emit-time growth produced,
    /// fixed at scan time so a write-back subroutine's self_<field> parameter, its
    /// return member list, and the instance's flat storage all agree on tag values).
    private List<string> EvidenceUnionMembers(string cls, string field)
    {
        var members = new List<string> { "None" };
        for (string? c = cls; c != null;)
        {
            if (fieldUnionMemberEvidence.TryGetValue(c + "|" + field, out var ev))
                foreach (var m in ev)
                    if (!members.Contains(m)) members.Add(m);
            if (!classBasePrefixes.TryGetValue(c, out var parent) || string.IsNullOrEmpty(parent))
                break;
            c = parent.EndsWith("_") ? parent[..^1] : parent;
        }
        return members;
    }

    /// <summary>
    /// The ONE member list a union field carries, shared by every storage form:
    /// flattened `<inst>_<field>` names, a slot's payload bytes, the tagged val a
    /// slot read produces, a write-back subroutine's `self_<field>` parameter.
    /// Keyed by the field's DECLARING class -- the topmost ancestor whose layout
    /// still carries the field -- so `self.f` inside an inherited outlined method
    /// (keyed by the method's class) and `obj.f` at the call site (keyed by the
    /// instance's class) land on the same list and read the tag byte identically.
    /// Emit-time writes grow the list in place; append-only means a member's tag
    /// index is fixed the moment it joins.
    /// </summary>
    private List<string> ClassUnionMembers(string cls, string field)
    {
        string anchor = cls;
        for (string? c = cls; c != null;)
        {
            if (!classBasePrefixes.TryGetValue(c, out var parent) || string.IsNullOrEmpty(parent))
                break;
            string p = parent.EndsWith("_") ? parent[..^1] : parent;
            if (p == c) break;
            if (classFieldLayout.TryGetValue(p, out var lay) && lay.Any(f => f.Field == field))
            {
                anchor = p;
                c = p;
            }
            else
                break;
        }

        string key = anchor + "|" + field;
        if (classUnionMembers.TryGetValue(key, out var cached)) return cached;

        IsUnionField(anchor, field, out var declared);
        var members = declared != null
            ? new List<string>(declared)
            : EvidenceUnionMembers(anchor, field);

        // A subclass's own methods can write the inherited field too -- that
        // evidence filed under the subclass's key and joins the shared list.
        var pending = new Queue<string>();
        var seen = new HashSet<string>();
        if (classChildren.TryGetValue(anchor, out var seeds))
            foreach (var k in seeds) pending.Enqueue(k);
        while (pending.Count > 0)
        {
            var c = pending.Dequeue();
            if (!seen.Add(c)) continue;
            if (fieldUnionMemberEvidence.TryGetValue(c + "|" + field, out var ev))
                foreach (var x in ev)
                    if (!members.Contains(x)) members.Add(x);
            if (classChildren.TryGetValue(c, out var kids))
                foreach (var k in kids) pending.Enqueue(k);
        }

        classUnionMembers[key] = members;
        return members;
    }

    /// The payload type a field occupies in a class's slot record. A union field's
    /// payload is its widest member's width: for a declared union that list is
    /// fixed; for an evidence union the scan may not have named every member (an
    /// unannotated local's write joins only at emit time), so the payload reserves
    /// the widest scalar the tag domain can hold.
    private DataType SlotFieldPayloadType(string cls, string field, string layoutType)
    {
        if (IsUnionField(cls, field, out var declared))
            return declared != null ? UnionPayloadType(declared) : DataType.FLOAT;
        return DataTypeExtensions.StringToDataType(layoutType);
    }

    /// The bytes one field occupies in the slot: payload plus, for a union field,
    /// one trailing tag byte. Every offset walk over the layout (construction,
    /// materialization, method access, instance-array stride) uses this footprint
    /// so caller and callee agree on the record's shape.
    private int SlotFieldFootprint(string cls, string field, string layoutType)
    {
        int n = SlotFieldPayloadType(cls, field, layoutType).SizeOf();
        return IsUnionField(cls, field, out _) ? n + 1 : n;
    }

    /// Byte offset, payload type, and tag-byte offset (-1 when not a union field)
    /// of <paramref name="field"/> in <paramref name="cls"/>'s slot record.
    private bool TryGetSlotFieldLayout(string? cls, string field,
        out int offset, out DataType type, out int tagOff)
    {
        offset = 0; type = DataType.UINT8; tagOff = -1;
        if (cls == null || !classFieldLayout.TryGetValue(cls, out var layout)) return false;
        int off = 0;
        foreach (var (f, ty, _) in layout)
        {
            var dt = SlotFieldPayloadType(cls, f, ty);
            bool un = IsUnionField(cls, f, out _);
            if (f == field)
            {
                offset = off; type = dt;
                tagOff = un ? off + dt.SizeOf() : -1;
                return true;
            }
            off += dt.SizeOf() + (un ? 1 : 0);
        }
        return false;
    }

    /// <summary>
    /// Load a union field out of a slot: the payload at the payload width plus the
    /// tag byte, registered on the result temp so `TagOfVal` answers and the value
    /// rides the ordinary tagged-union machinery (member reads, narrowing, the
    /// guarded-op dispatch) exactly like a flattened `<inst>_<field>` load.
    /// </summary>
    private Val EmitSlotUnionFieldLoad(string arrName, bool isPtr, int off, DataType payloadTy,
        int tagOff, string cls, string field, int slotTotal)
    {
        // The payload holds the live member's raw bytes. When no member is a float it is not a float: loading it
        // as one made a target with a float register file convert the integer's bits (a uint8 3 read as 4e-45,
        // printed 0), which the AVR byte-copy hid.
        var members = ClassUnionMembers(cls, field);
        DataType loadTy = payloadTy == DataType.FLOAT && !members.Contains("float") ? DataType.UINT32 : payloadTy;
        Val payload = EmitSlotFieldLoad(arrName, isPtr, off, loadTy, slotTotal);
        Temporary tag = MakeTemp(DataType.UINT8);
        if (isPtr) Emit(new BytearrayLoad(arrName, new Constant(tagOff), tag));
        else Emit(new ArrayLoad(arrName, new Constant(tagOff), tag, DataType.UINT8, slotTotal));
        if (ValNameOf(payload) is { } pn)
            MarkOptional(pn, tag, ClassUnionMembers(cls, field));
        return payload;
    }

    /// <summary>
    /// `self.f = v` / `obj.f = v` where f is a union field living in a slot:
    /// payload bytes at the member's own width plus the tag byte. A None write
    /// stores only the tag. A live-union source copies its payload across at the
    /// full payload width and carries its tag over, remapping member indices when
    /// the source's list differs from the field's.
    /// </summary>
    private void EmitSlotUnionFieldStore(string arrName, bool isPtr, int off, DataType payloadTy,
        int tagOff, string cls, string field, Expression? srcExpr, Val value, int slotTotal,
        bool byteWise = false)
    {
        var members = ClassUnionMembers(cls, field);
        void StoreTagByte(Val tv)
        {
            if (isPtr) Emit(new BytearrayStore(arrName, new Constant(tagOff), tv));
            else Emit(new ArrayStore(arrName, new Constant(tagOff), tv, DataType.UINT8, slotTotal));
        }

        bool noneWrite = srcExpr is NoneLiteral || (srcExpr != null && IsNoneValued(srcExpr))
            || (value is NoneVal && srcExpr is not CallExpr);
        if (noneWrite)
        {
            int ni = NoneIndex(members);
            StoreTagByte(new Constant(ni >= 0 ? ni : 0));
            return;
        }

        // A live-union source forwards its members and its tag.
        if (TagOfVal(value) != null && ValNameOf(value) is { } srcNm
            && !narrowedOptionals.ContainsKey(srcNm) && !noneValuedNames.Contains(srcNm)
            && optionalMembersByName.TryGetValue(srcNm, out var srcMembers))
        {
            foreach (var m in srcMembers)
            {
                if (members.Contains(m)) continue;
                if (IsUnionField(cls, field, out var decl) && decl != null)
                    throw UserError(
                        $"a member of the source union has no place here: '{m}' is not a "
                        + $"member of field '{field}'s {UnionDisplay(members)}. Widen the "
                        + "annotation to include it.", srcExpr);
                members.Add(m);
            }
            if (members.Count > 4)
                throw UserError(
                    $"field '{field}' would need {members.Count} members -- a tagged union "
                    + "carries at most 4 (RFC 0009 section 6.1)", srcExpr);
            // Member bytes ride low in the payload; copying at full payload width
            // moves whichever member is live without a dispatch on the source tag.
            EmitSlotFieldStore(arrName, isPtr, off, payloadTy, value, slotTotal, byteWise);
            Val tagV = TagOfVal(value)!;
            if (ReferenceEquals(srcMembers, members) || srcMembers.SequenceEqual(members))
                StoreTagByte(tagV);
            else
                EmitSlotUnionTagRemap(arrName, isPtr, tagOff, tagV, srcMembers, members, slotTotal);
            return;
        }

        int? idx = MemberIndexFor(srcExpr, value, members);
        if (idx == null)
        {
            string? mn = UnionMemberNameFor(value, srcExpr);
            if (mn == null || value is ArrayBase or MemoryAddress
                || !string.IsNullOrEmpty(GetValClass(value)))
                throw UserError(
                    $"field '{field}' already holds None -- a tagged union member -- and "
                    + "this value is not a scalar the payload can hold (an instance or a "
                    + "buffer has no member slot; RFC 0009 decision 4)", srcExpr);
            if (IsUnionField(cls, field, out var decl2) && decl2 != null)
                throw UserError(
                    $"field '{field}' is declared {UnionDisplay(members)} -- this write's "
                    + $"'{mn}' is not a member of it. Widen the annotation or keep the "
                    + "stored types within it.", srcExpr);
            members.Add(mn);
            idx = members.Count - 1;
        }
        if (members.Count > 4)
            throw UserError(
                $"field '{field}' would need {members.Count} members -- a tagged union "
                + "carries at most 4 (RFC 0009 section 6.1)", srcExpr);

        // Payload at the member's own width; the tag byte tells readers which
        // width is live, so stale high bytes in a wider payload stay unread.
        EmitSlotFieldStore(arrName, isPtr, off, MemberDataType(members[idx.Value]),
            value, slotTotal, byteWise);
        StoreTagByte(new Constant(idx.Value));
    }

    /// Address-based variant of the union slot load: `arr[i].f` on an instance
    /// array, where the field's address is already a computed pointer.
    private Val EmitSlotUnionFieldLoadAddr(Val addr, DataType payloadTy, string cls, string field)
    {
        // Raw member bytes, not a float, unless a member is one (see EmitSlotUnionFieldLoad).
        if (payloadTy == DataType.FLOAT && !ClassUnionMembers(cls, field).Contains("float")) payloadTy = DataType.UINT32;
        Temporary payload = MakeTemp(payloadTy);
        Emit(new LoadIndirect(addr, payload, payloadTy));
        Temporary tagAddr = MakeTemp(FlashPtrType);
        Emit(new Binary(BinaryOp.Add, addr, new Constant(payloadTy.SizeOf()), tagAddr));
        Temporary tag = MakeTemp(DataType.UINT8);
        Emit(new LoadIndirect(tagAddr, tag, DataType.UINT8));
        MarkOptional(payload.Name, tag, ClassUnionMembers(cls, field));
        return payload;
    }

    /// Address-based union field store: payload at the member's width plus the
    /// tag byte at addr + payloadSize. Mirrors EmitSlotUnionFieldStore for the
    /// computed-address case (`arr[i].f = v`).
    private void EmitSlotUnionFieldStoreAddr(Val addr, DataType payloadTy, string cls,
        string field, Expression? srcExpr, Val value)
    {
        var members = ClassUnionMembers(cls, field);
        Temporary tagAddrT = MakeTemp(FlashPtrType);
        Emit(new Binary(BinaryOp.Add, addr, new Constant(payloadTy.SizeOf()), tagAddrT));
        Val tagAddr = tagAddrT;

        bool noneWrite = srcExpr is NoneLiteral || (srcExpr != null && IsNoneValued(srcExpr))
            || (value is NoneVal && srcExpr is not CallExpr);
        if (noneWrite)
        {
            int ni = NoneIndex(members);
            Emit(new StoreIndirect(new Constant(ni >= 0 ? ni : 0), tagAddr, DataType.UINT8));
            return;
        }

        if (TagOfVal(value) != null && ValNameOf(value) is { } srcNm
            && !narrowedOptionals.ContainsKey(srcNm) && !noneValuedNames.Contains(srcNm)
            && optionalMembersByName.TryGetValue(srcNm, out var srcMembers))
        {
            foreach (var m in srcMembers)
                if (!members.Contains(m)) members.Add(m);
            Emit(new StoreIndirect(value, addr, payloadTy));
            Val tagV = TagOfVal(value)!;
            if (ReferenceEquals(srcMembers, members) || srcMembers.SequenceEqual(members))
                Emit(new StoreIndirect(tagV, tagAddr, DataType.UINT8));
            else
            {
                string done = MakeLabel();
                for (int i = 0; i < srcMembers.Count; ++i)
                {
                    string skip = MakeLabel();
                    Emit(new JumpIfNotEqual(tagV, new Constant(i), skip));
                    int di = members.IndexOf(srcMembers[i]);
                    Emit(new StoreIndirect(new Constant(di >= 0 ? di : 0), tagAddr,
                        DataType.UINT8));
                    Emit(new Jump(done));
                    Emit(new Label(skip));
                }
                Emit(new Label(done));
            }
            return;
        }

        int? idx = MemberIndexFor(srcExpr, value, members);
        if (idx == null)
        {
            string? mn = UnionMemberNameFor(value, srcExpr);
            if (mn == null || value is ArrayBase or MemoryAddress
                || !string.IsNullOrEmpty(GetValClass(value)))
                throw UserError(
                    $"field '{field}' already holds None -- a tagged union member -- and "
                    + "this value is not a scalar the payload can hold (RFC 0009 decision 4)",
                    srcExpr);
            members.Add(mn);
            idx = members.Count - 1;
        }
        Emit(new StoreIndirect(value, addr, MemberDataType(members[idx.Value])));
        Emit(new StoreIndirect(new Constant(idx.Value), tagAddr, DataType.UINT8));
    }

    /// The tag store for a live-union source whose member ORDER differs from the
    /// field's: dispatch on the source tag and store the field's index for the
    /// same member. (The payload copy is already unconditional -- member bytes
    /// sit low in the slot either way.)
    private void EmitSlotUnionTagRemap(string arrName, bool isPtr, int tagOff, Val srcTag,
        List<string> srcMembers, List<string> dstMembers, int slotTotal)
    {
        string done = MakeLabel();
        for (int i = 0; i < srcMembers.Count; ++i)
        {
            string skip = MakeLabel();
            Emit(new JumpIfNotEqual(srcTag, new Constant(i), skip));
            int di = dstMembers.IndexOf(srcMembers[i]);
            Val tv = new Constant(di >= 0 ? di : 0);
            if (isPtr) Emit(new BytearrayStore(arrName, new Constant(tagOff), tv));
            else Emit(new ArrayStore(arrName, new Constant(tagOff), tv, DataType.UINT8, slotTotal));
            Emit(new Jump(done));
            Emit(new Label(skip));
        }
        Emit(new Label(done));
    }
    /// a `<inst>_<field>` name where `<inst>` is an instance constructed at module
    /// level. Such a field's writes and reads can live in different functions (a
    /// bound-outlined method writes from its own body), so it must be a global --
    /// the same test the plain field-read path makes, except that it does not
    /// matter WHICH function asks: a union field is runtime storage everywhere.
    /// Nested-instance flats (`<inst>_<inner>_<field>`) qualify through the outer
    /// instance's name.
    private bool UnionFieldIsModuleStorage(string flat)
    {
        foreach (var inst in topLevelInstanceTargets)
            if (instanceClasses.ContainsKey(inst)
                && (flat.StartsWith(inst + "_", StringComparison.Ordinal)
                    || flat.Contains("_" + inst + "_", StringComparison.Ordinal)))
                return true;
        return false;
    }

    /// The class a union-field receiver stands for: `instanceClasses` answers real
    /// instances; `self` inside an OUTLINED non-slot method has no entry there (its
    /// fields ride the `self_<field>` parameters), so fall back to the class the
    /// method belongs to. Keeping this scoped to the union paths is deliberate --
    /// a general `instanceClasses` entry for `self` reroutes every member lookup
    /// through instance-field machinery that the write-back binding already owns.
    private string? UnionOwnerClass(string baseName)
    {
        if (instanceClasses.TryGetValue(baseName, out var cls) && cls != null)
            return cls;
        if ((baseName == "self" || baseName.EndsWith(".self"))
            && !string.IsNullOrEmpty(currentFunction)
            && methodInstanceTypes.TryGetValue(currentFunction, out var mcls))
            return mcls;
        return null;
    }

    /// Whether this member-assign target resolves to a union field -- the
    /// RefuseOptionalPayloadStore exemption asks before the flattened path runs.
    private bool IsUnionFieldTarget(MemberAccessExpr m)
    {
        if (m.Object is not VariableExpr ov) return false;
        // A module-level instance keys `instanceClasses` under its BARE name, so
        // both the function-scoped and bare spellings have to answer here.
        string pfx = !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." : "");
        foreach (var cand in new[] { pfx + ov.Name, ov.Name })
        {
            string b = cand;
            for (int d = 0; d < 20 && variableAliases.TryGetValue(b, out var a); d++) b = a;
            if (UnionOwnerClass(b) is { } cls && IsUnionField(cls, m.Member, out _))
                return true;
        }
        return false;
    }

    /// The member list key a tagged field carries, resolved without emitting -- the
    /// same flattened name the read path hands back. A cond test can be the field's
    /// first touch, so the bookkeeping is minted here when the class resolves.
    private string? FlatOptionalKeyOf(MemberAccessExpr ma)
    {
        if (ma.Object is not VariableExpr ov) return null;
        string pfx = !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." : "");
        foreach (var cand in new[] { pfx + ov.Name, ov.Name })
        {
            string b = cand;
            for (int d = 0; d < 20 && variableAliases.TryGetValue(b, out var a); d++) b = a;
            string flat = b + "_" + ma.Member;
            if (optionalMembersByName.ContainsKey(flat)) return flat;
            if (UnionOwnerClass(b) is { } cls
                && EnsureUnionField(flat, cls, ma.Member, out _))
                return flat;
        }
        // `import m as q; q.x`: a module alias names the module's own flat prefix.
        if (optionalModuleGlobals.Count > 0 && TryImportedAlias(ov.Name, out var realMod) && realMod != null)
        {
            string modFlat = realMod.Replace('.', '_') + "_" + ma.Member;
            if (IsTaggedGlobalKey(modFlat)) return modFlat;
        }
        return null;
    }

    /// The member-name a plain stored Val joins the field's list as.
    private static string? UnionMemberNameFor(Val v, Expression? expr)
    {
        if (expr is FloatLiteral || v is FloatConstant) return "float";
        if (expr is BooleanLiteral) return "bool";
        // A folded scalar (a setter param bound to `Pull.UP`, say) still names an
        // int member -- the same smallest-fit convention TypeOfIntValue uses.
        if (v is Constant cv) return cv.Value switch
        {
            < short.MinValue => "int32", < sbyte.MinValue => "int16", < 0 => "int8",
            <= byte.MaxValue => "uint8", <= ushort.MaxValue => "uint16",
            _ => "uint32",
        };
        return (v != null ? v switch
        {
            Variable vv => vv.Type, Temporary tv => tv.Type, _ => DataType.UNKNOWN,
        } : DataType.UNKNOWN) switch
        {
            DataType.FLOAT => "float",
            DataType.INT8 => "int8", DataType.INT16 => "int16", DataType.INT32 => "int32",
            DataType.UINT8 => "uint8", DataType.UINT16 => "uint16",
            DataType.UINT32 => "uint32",
            _ => null,
        };
    }

    /// `self.f = v` where f is a union field: payload at the member's own width plus
    /// the tag write. A None write writes only the tag. A live-union source forwards
    /// (remapping) its tag and stores its payload bytes at its own width.
    private void EmitUnionFieldStore(string flat, string field, Expression? srcExpr,
        Val value, ASTNode loc)
    {
        var members = optionalMembersByName[flat];
        var tagVar = (Variable)optionalTagSlots[flat];

        bool noneWrite = srcExpr is NoneLiteral || (srcExpr != null && IsNoneValued(srcExpr))
            || (value is NoneVal && srcExpr is not CallExpr);
        if (!noneWrite)
        {
            // The value's kind must be a member: a live union contributes its whole
            // list, a plain value its own type name, and anything else (an instance,
            // a buffer) is a member a scalar payload cannot hold -- decision 4.
            if (TagOfVal(value) is { }
                && ValNameOf(value) is { } srcNm
                && optionalMembersByName.TryGetValue(srcNm, out var srcMembers))
            {
                foreach (var m in srcMembers)
                    if (!members.Contains(m)
                        && MemberIndexFor(null,
                            new Temporary("", MemberDataType(m)), members) == null)
                    {
                        if (unionFieldDeclared.Contains(flat))
                            throw UserError(
                                $"a member of the source union has no place here: '{m}' is " +
                                $"not a member of field '{field}'s {UnionDisplay(members)}. " +
                                "Widen the annotation to include it.", loc);
                        members.Add(m);
                    }
            }
            else if (MemberIndexFor(srcExpr, value, members) == null)
            {
                string? mn = UnionMemberNameFor(value, srcExpr);
                if (mn == null || value is ArrayBase or MemoryAddress
                    || !string.IsNullOrEmpty(GetValClass(value)))
                    throw UserError(
                        $"field '{field}' already holds None -- a tagged union member -- and " +
                        "this value is not a scalar the payload can hold (an instance or a "
                        + "buffer has no member slot; RFC 0009 decision 4)", loc);
                if (unionFieldDeclared.Contains(flat))
                    throw UserError(
                        $"field '{field}' is declared {UnionDisplay(members)} -- this write's " +
                        $"'{mn}' is not a member of it. Widen the annotation or keep the "
                        + "stored types within it.", loc);
                members.Add(mn);
            }
            if (members.Count > 4)
                throw UserError(
                    $"field '{field}' would need {members.Count} members -- a tagged union "
                    + "carries at most 4 (RFC 0009 section 6.1)", loc);
            variableTypes[flat] = UnionPayloadType(members);
            if (moduleInstanceMutableFields.Contains(flat) || UnionFieldIsModuleStorage(flat))
                mutableGlobals[flat] = UnionPayloadType(members);
        }

        if (noneWrite)
        {
            Emit(new Copy(new Constant(NoneIndex(members) >= 0 ? NoneIndex(members) : 0), tagVar));
            MarkOptionalNone(flat);
            strConstantVariables.Remove(flat);
            return;
        }

        // Payload at the member's own width; a still-tagged source stores the bytes
        // it already carries (the runtime member is its tag's, not this write's).
        DataType payTy;
        if (TagOfVal(value) != null && ValNameOf(value) is { } pv
            && !narrowedOptionals.ContainsKey(pv) && !noneValuedNames.Contains(pv))
            payTy = GetValType(value);
        else
        {
            int? idx = MemberIndexFor(srcExpr, value, members);
            payTy = idx is { } i2 ? MemberDataType(members[i2]) : GetValType(value);
        }
        Emit(new Copy(value, new Variable(flat, payTy)));
        EmitOptionalTagWrite(new Variable(flat, payTy), srcExpr, value);
    }

    /// <summary>
    /// Emit the tag write that accompanies a payload write to a capable name, and
    /// update the read-side bookkeeping. The payload copy is emitted by the caller;
    /// this emits ONLY the tag half. <paramref name="valueExpr"/> is the source
    /// expression when there is one (so `x = None` is recognised from its literal,
    /// the same rule noneValuedNames follows), <paramref name="value"/> the Val it
    /// lowered to.
    /// </summary>
    private void EmitOptionalTagWrite(Variable target, Expression? valueExpr, Val value)
    {
        if (optionalModuleGlobals.Count > 0 && IsTaggedGlobalKey(target.Name))
            RefuseNonNumberStoreToSharedGlobal(target, valueExpr, value);
        Variable tagVar = TagStorageFor(target.Name);

        // The member list the target carries: its own declared union when it has
        // one, else the source's list (so `x = tagged_call()` inherits the callee's
        // member order), else the phase-1 default.
        List<string> members;
        if (optionalMembersByName.TryGetValue(target.Name, out var declared)
            && !(optionalInferredMembers.Contains(target.Name)
                 && ValNameOf(value) is { } inhSrcNm
                 && optionalMembersByName.TryGetValue(inhSrcNm, out _)))
            members = declared;
        else if (ValNameOf(value) is { } srcNm
                 && optionalMembersByName.TryGetValue(srcNm, out var srcM))
        {
            // An inferred placeholder steps aside for a tagged source's real
            // member list -- `x = None` then `x = tagged_call()` must carry the
            // callee's member order or the tag remap below mistypes it.
            members = srcM;
            optionalMembersByName[target.Name] = srcM;
            optionalInferredMembers.Remove(target.Name);
        }
        else
        {
            members = new List<string> { "uint8", "None" };
            optionalInferredMembers.Add(target.Name);
        }
        int noneIdx = NoneIndex(members);

        int? srcNarrowedIdx = value is Variable sv2 && narrowedOptionals.TryGetValue(sv2.Name, out var si)
                              ? si
                              : value is Temporary st2 && narrowedOptionals.TryGetValue(st2.Name, out var si2)
                                  ? si2 : null;
        // A NoneVal value alone does NOT mean None -- a constructor call yields one too.
        // The SOURCE expression has to say None, the same rule noneValuedNames follows.
        if (valueExpr is NoneLiteral
            || (valueExpr != null && IsNoneValued(valueExpr))
            // A call whose body returns None on every path stores None: the result carries no tag.
            || (valueExpr is CallExpr && ReferenceEquals(value, lastNoneCallResult) && IsTaggedGlobalKey(target.Name)))
        {
            if (noneIdx < 0)
                throw UserError(
                    $"None is not a member of {UnionDisplay(members)} -- assigning it to " +
                    $"'{target.Name.Split('.').Last()}' would write a tag with no meaning. " +
                    "Add None to the union.", valueExpr);
            Emit(new Copy(new Constant(noneIdx), tagVar));
            optionalTagSlots[target.Name] = tagVar;
            MarkOptionalNone(target.Name);
        }
        else if (TagOfVal(value) is { } srcTag)
        {
            if (srcNarrowedIdx is { } sIdx
                && optionalMembersByName.TryGetValue(ValNameOf(value)!, out var narrowM)
                && sIdx >= 0 && sIdx < narrowM.Count)
            {
                // A narrowed source has a definite member: the tag is that member's
                // index in the TARGET's list, not the runtime byte.
                Emit(new Copy(new Constant(members.IndexOf(narrowM[sIdx])), tagVar));
            }
            else if (ValNameOf(value) is { } rNm
                     && optionalMembersByName.TryGetValue(rNm, out var srcList)
                     && !srcList.SequenceEqual(members))
            {
                if (!unionNameDeclared.Contains(target.Name))
                    foreach (var sm in srcList)
                        if (!members.Contains(sm)
                            && MemberIndexFor(null,
                                new Temporary("", MemberDataType(sm)), members) == null)
                            TryGrowUnionMember(target.Name, ref members, sm, null);
                Emit(new Copy(EmitTagRemap(srcTag, srcList, members, valueExpr,
                    target.Name), tagVar));
            }
            else
            {
                Emit(new Copy(srcTag, tagVar));
            }
            optionalTagSlots[target.Name] = tagVar;
            narrowedOptionals.Remove(target.Name);
            noneValuedNames.Remove(target.Name);
            if (srcNarrowedIdx is { } nIdx
                && optionalMembersByName.TryGetValue(ValNameOf(value)!, out var nm2)
                && nIdx >= 0 && nIdx < nm2.Count)
            {
                int tIdx = members.IndexOf(nm2[nIdx]);
                if (tIdx >= 0) narrowedOptionals[target.Name] = tIdx;
            }
        }
        else
        {
            if (optionalInferredMembers.Contains(target.Name)
                && MemberNameForDefinite(valueExpr, value) is { } inferred0
                && members.Count == 2 && members[1] == "None" && members[0] != inferred0)
            {
                members = new List<string> { inferred0, "None" };
                optionalMembersByName[target.Name] = members;
            }
            int? midx = MemberIndexFor(valueExpr, value, members);
            if (midx == null)
            {
                // A member the list already holds that scalar indexing cannot
                // reach (a `[]` names "list" by expression shape, not by Val
                // type) still indexes by name -- growing here would append a
                // phantom member and write the wrong tag.
                if (MemberNameForDefinite(valueExpr, value) is { } heldMn
                    && members.Contains(heldMn))
                    midx = members.IndexOf(heldMn);
            }
            if (midx == null)
            {
                // The write's member is not in the list so far. A declared
                // spelling refuses; an evidence list grows to hold it (the
                // same rule a union field's store follows).
                string? mn = UnionMemberNameFor(value, valueExpr);
                if (unionNameDeclared.Contains(target.Name))
                    throw UserError(
                        $"'{target.Name.Split('.').Last()}' is declared " +
                        $"{UnionDisplay(members)} -- this write's '{mn ?? "value"}' is " +
                        "not a member of it. Widen the annotation or keep the stored "
                        + "types within it.", valueExpr);
                if (!TryGrowUnionMember(target.Name, ref members, mn, value))
                {
                    throw UserError(
                        $"'{target.Name.Split('.').Last()}' already holds a tagged " +
                        "union and this value is not a scalar the payload can hold "
                        + "(an instance or a buffer has no member slot; RFC 0009 "
                        + "decision 4)", valueExpr);
                }
                midx = MemberIndexFor(valueExpr, value, members)
                    ?? members.IndexOf(mn!);
            }
            Emit(new Copy(new Constant(midx ?? 0), tagVar));
            optionalTagSlots[target.Name] = tagVar;
            MarkOptionalDefinite(target.Name, midx ?? 0);
        }
        optionalMembersByName.TryAdd(target.Name, members);
    }

    /// The union-member name a definite write's value belongs to, for the inferred
    /// member list of an unannotated optional-capable name. Null when the value's
    /// kind does not name a member spelling (plain GC_REF objects, Unknown vals) --
    /// the inferred list then keeps whatever member-0 it already had.
    private string? MemberNameForDefinite(Expression? expr, Val val)
    {
        if (expr is ListExpr or TupleExpr) return "list";
        if (expr is FloatLiteral || val is FloatConstant) return "float";
        if (expr is BooleanLiteral) return "bool";
        return GetValType(val) switch
        {
            DataType.UINT8 => "uint8",
            DataType.INT8 => "int8",
            DataType.UINT16 => "uint16",
            DataType.INT16 => "int16",
            DataType.UINT32 => "uint32",
            DataType.INT32 => "int32",
            DataType.FLOAT => "float",
            _ => null,
        };
    }

    /// RFC 0009: when an @inline argument is a live optional, the parameter it binds to
    /// carries the same tag byte, so `param is None` inside the expansion reads it --
    /// the inline version of the wire tag a real subroutine's return carries.
    private void CarryOptionalTagToParam(string paramName, Val argVal)
    {
        string argName = argVal is Variable av ? av.Name
            : argVal is Temporary at ? at.Name : "";
        optionalTagSlots.Remove(paramName);
        optionalMembersByName.Remove(paramName);
        narrowedOptionals.Remove(paramName);
        bytearrayParams.Remove(paramName);
        // RFC 0015: the pair's pointer half is the same fact -- an argument
        // carrying a buffer length IS a byte pointer whichever union shape the
        // tag check below finds (or does not find). Without it `param[i]` in
        // the expansion kept only the argument's class tag and misdispatched
        // to a `__getitem__` the class never wrote.
        if (BufferLenOfVal(argVal) != null) bytearrayParams.Add(paramName);
        if (argName.Length > 0 && TagOfVal(argVal) is { } srcTag)
        {
            optionalTagSlots[paramName] = srcTag;
            if (optionalMembersByName.TryGetValue(argName, out var am))
            {
                optionalMembersByName[paramName] = am;
                // A buffer-shaped tag (RFC 0009 decision 4's separate mechanism) needs
                // `paramName` in `bytearrayParams` too, or the rebind check a later `if
                // not param: param = bytearray(N)` reaches (Assign.cs) never sees this
                // name as a buffer parameter at all and falls through to the plain
                // "buffer travels as a name" refusal regardless of the tag this method
                // just carried -- the same three dictionaries a real subroutine's own
                // buffer-Optional parameter registers together (Statements.cs), here for
                // the INLINE parameter-forwarding path instead.
                if (am.Any(mm => mm is "bytearray" or "bytes"))
                {
                    bytearrayParams.Add(paramName);
                    // A pointer parameter is read through its own pointer; a name alias left over
                    // from the argument binding sent every read to the caller's variable instead,
                    // past the buffer a rebind pointed the parameter at.
                    variableAliases.Remove(paramName);
                    // The parameter is read through a pointer, and the rebind further down only
                    // sets it on the path that makes a buffer of its own. On the path the caller
                    // passed one, the pointer has to name the caller's buffer from the start, or
                    // the reads go to whatever the pointer held (`l_rom[i]` was always 0).
                    if (bytearrayParams.Contains(argName))
                        Emit(new Copy(new Variable(argName, GcPtrWidth()),
                            new Variable(paramName, GcPtrWidth())));
                    else if (TryResolveConstArrayKeyThroughAliases(argName, out var argArrayKey)
                             && arraySizes.ContainsKey(argArrayKey) && !bytearrayParams.Contains(argArrayKey))
                        Emit(new Copy(new ArrayBase(argArrayKey), new Variable(paramName, GcPtrWidth())));
                    else
                    {
                        // A loop-carried unpack target (`rom, diff = f(rom, diff)`): its buffer is
                        // only registered by the unpack further down the same body, so this call
                        // cannot name it yet. The unpack leaves the base in a companion pointer,
                        // the way it leaves the presence byte in `$tag`; the first turn never
                        // reads it, the tag says None then.
                        string argPtr = argName + "$ptr";
                        variableTypes[argPtr] = GcPtrWidth();
                        Emit(new Copy(new Variable(argPtr, GcPtrWidth()),
                            new Variable(paramName, GcPtrWidth())));
                    }
                }
            }
            if (narrowedOptionals.TryGetValue(argName, out var nIdx)) narrowedOptionals[paramName] = nIdx;
        }
    }

    /// The None member index of the union <paramref name="v"/> is a value of -- 1 for
    /// the phase-1 two-member shape when nothing more precise is recorded.
    private int NoneIndexOfVal(Val v)
    {
        string? n = v is Variable vv ? vv.Name : v is Temporary tv ? tv.Name : null;
        return n != null && optionalMembersByName.TryGetValue(n, out var m) ? NoneIndex(m) : 1;
    }

    /// Whether the callee of <paramref name="c"/> yields a live optional -- a tagged
    /// real subroutine, or an @inline function declared `-> Optional[X]`.
    private bool CalleeMayReturnOptional(CallExpr c)
    {
        if (c.Callee is VariableExpr cv)
        {
            string resolved = ResolveCallee(cv.Name);
            if (functionReturnMembers.ContainsKey(resolved)) return true;
            if (inlineFunctions.TryGetValue(resolved, out var fn) && fn?.ReturnMembers != null)
                return true;
            return functionReturnMembers.Keys.Any(k => k.EndsWith("_" + cv.Name));
        }
        if (c.Callee is MemberAccessExpr cm)
        {
            foreach (var kv in functionReturnMembers)
                if (kv.Key.EndsWith("_" + cm.Member)) return true;
            foreach (var kv in inlineFunctions)
                if (kv.Key.EndsWith("_" + cm.Member) && kv.Value?.ReturnMembers != null) return true;
        }
        return false;
    }

    /// Whether the expression can hand back a runtime-optional value: a provable None,
    /// a live optional name, or a call whose callee is tagged. Used before the operand
    /// is evaluated, so it answers from the AST alone.
    private bool NameHoldsSlotInstance(string name)
    {
        foreach (var start in new[] { ModuleQualifiedLocalKey(name), name })
        {
            string cur = start;
            for (int d = 0; d < 20 && variableAliases.TryGetValue(cur, out var nx) && !string.IsNullOrEmpty(nx); d++) cur = nx;
            if (slotInstances.ContainsKey(cur)) return true;
        }
        return false;
    }

    private bool ExprMayBeOptional(Expression? e) => e switch
    {
        null => false,
        NoneLiteral => true,
        VariableExpr ve => OptionalKeyOf(ve.Name) != null || IsNoneValued(ve),
        CallExpr c => CalleeMayReturnOptional(c),
        TernaryExpr t => ExprMayBeOptional(t.TrueVal) || ExprMayBeOptional(t.FalseVal),
        // A field some class keeps as a tagged union (`objs[0].f`, the element of a list of boxed
        // instances): the probe says maybe, and the operand's own tag decides.
        MemberAccessExpr { Object: IndexExpr } m => classFieldLayout.Keys.Any(c => IsUnionField(c, m.Member, out _)),
        // The same field read through a name that holds a boxed instance (`a.f` after `objs[0].f = 3`).
        MemberAccessExpr { Object: VariableExpr ov } m when slotInstances.Count > 0 && NameHoldsSlotInstance(ov.Name)
            => classFieldLayout.Keys.Any(c => IsUnionField(c, m.Member, out _)),
        BinaryExpr { Op: AstBinOp.Or or AstBinOp.And } b
            => ExprMayBeOptional(b.Left) || ExprMayBeOptional(b.Right),
        _ => false,
    };

    /// `a == b` / `a != b` where one operand is a NAME the compiler knows is None: None equals only None, so
    /// the comparison is the test `other == None` / `other != None` (a tag read, a fold, or a compile-time
    /// answer). Without this the other operand's payload was compared with the None name's, which holds
    /// whatever the slot was last given. Returns the rewritten expression, or null.
    private BinaryExpr? NoneValuedNameComparedForEquality(BinaryExpr expr)
    {
        if (expr.Op is not (AstBinOp.Equal or AstBinOp.NotEqual)
            || expr.Left is NoneLiteral || expr.Right is NoneLiteral) return null;
        bool leftNone = expr.Left is VariableExpr && IsNoneValued(expr.Left);
        bool rightNone = expr.Right is VariableExpr && IsNoneValued(expr.Right);
        if (!leftNone && !rightNone) return null;
        var other = leftNone ? expr.Right : expr.Left;
        return new BinaryExpr(other, expr.Op, new NoneLiteral { Line = expr.Line }) { Line = expr.Line, Column = expr.Column };
    }

    /// RFC 0009 section 5: `v is None` on a live optional is a tag compare -- the tag
    /// byte against the None member index (always the last). A name provably None or
    /// provably narrowed keeps the compile-time answer the caller's fold gives.
    /// Returns null when neither side is a runtime-tagged value.
    private Val? TryEmitOptionalNoneTest(BinaryExpr expr)
    {
        if (expr.Op is not (AstBinOp.Equal or AstBinOp.NotEqual or AstBinOp.Is or AstBinOp.IsNot))
            return null;
        Expression? optSide = expr.Left is NoneLiteral ? expr.Right
            : expr.Right is NoneLiteral ? expr.Left : null;
        if (optSide == null || IsNoneValued(optSide)) return null;
        bool mightBeTagged = optSide switch
        {
            VariableExpr v => OptionalKeyOf(v.Name) != null,
            MemberAccessExpr => true,   // the flattened field name needs the eval
            CallExpr c => CalleeMayReturnOptional(c),
            _ => false,
        };
        if (!mightBeTagged) return null;

        // The operand's payload is not read here -- only its tag -- so the unsafe-read
        // refusal does not apply to the bare-name form (the narrowing operation itself).
        Val optV;
        if (optSide is VariableExpr)
        {
            optionalReadAllowed++;
            try { optV = VisitExpression(optSide); } finally { optionalReadAllowed--; }
        }
        else
            optV = VisitExpression(optSide);
        return EmitNoneTagTest(optV, expr.Op is AstBinOp.Is or AstBinOp.Equal);
    }

    /// The tag half of <see cref="TryEmitOptionalNoneTest"/>, for an operand already
    /// lowered: null when <paramref name="optV"/> carries no live tag.
    private Val? EmitNoneTagTest(Val optV, bool isIs)
    {
        if (TagOfVal(optV) is not { } liveTag) return null;

        string? vName = optV is Variable vv ? vv.Name
            : optV is Temporary tv ? tv.Name : null;
        // A narrowing never decides the test of a global another frame may rewrite: an ISR or a
        // callee can store None between the proof and the test.
        if (vName != null && narrowedOptionals.ContainsKey(vName) && !IsTaggedGlobalKey(vName))
            return new Constant(isIs ? 0 : 1);
        int noneIdx = NoneIndexOfVal(optV);
        if (noneIdx < 0)
            // The union has no None member: the tag can never say None.
            return new Constant(isIs ? 0 : 1);
        var t = MakeTemp(DataType.UINT8);
        Emit(new Binary(isIs ? BinaryOp.Equal : BinaryOp.NotEqual,
            liveTag, new Constant(noneIdx), t));
        return t;
    }

    /// Emit a Call that carries the callee's tag byte when it has one (RFC 0009). The
    /// tag lands in a fresh temp sibling to <paramref name="dst"/> and the dst is
    /// recorded as a live optional so the copy/assign paths propagate it.
    private void EmitMaybeTaggedCall(string callee, List<Val> args, Val dst)
    {
        if (dst is not NoneVal && functionReturnMembers.TryGetValue(callee, out var members))
        {
            Temporary tagDst = MakeTemp(DataType.UINT8);
            Emit(new Call(callee, args, dst, tagDst));
            MarkOptional(dst is Variable dv ? dv.Name : ((Temporary)dst).Name, tagDst, members);
            return;
        }
        Emit(new Call(callee, args, dst));
    }

    /// <summary>
    /// RFC 0009 section 10: splice each tagged union parameter's member byte after
    /// its payload argument. <paramref name="args"/> is the payload argument list
    /// aligned with <c>functionParams[callee]</c>; <paramref name="argOffset"/>
    /// shifts when hidden leading arguments (a sret `__self` pointer) sit in
    /// <paramref name="args"/> but not in the declared parameter list. The tag
    /// stages into the callee's `p$tag` home exactly like the payload stages into
    /// `callee.p`. A callee with no tagged parameters returns <paramref name="args"/>
    /// untouched -- the ordinary call is byte-identical to before.
    /// </summary>
    private List<Val> WithParamTags(string callee, List<Val> args,
        IReadOnlyList<Expression>? argExprs = null, int argOffset = 0)
    {
        if (!functionParamTags.TryGetValue(callee, out var ptags)) return args;
        functionParams.TryGetValue(callee, out var pnames);
        functionParamDefaults.TryGetValue(callee, out var pdefaults);
        var result = new List<Val>(args.Count + 4);
        for (int i = 0; i < args.Count; ++i)
        {
            result.Add(args[i]);
            int p = i - argOffset;
            if (p < 0 || p >= ptags.Count || ptags[p] is not { } pm) continue;
            Expression? ae = argExprs != null && p < argExprs.Count ? argExprs[p] : null;
            if (ae == null && pdefaults != null && p < pdefaults.Count) ae = pdefaults[p];
            Val tagVal = ArgTagVal(ae, args[i], pm);
            if (pnames != null && p < pnames.Count)
                Emit(new Copy(tagVal,
                    new Variable(callee + "." + pnames[p] + "$tag", DataType.UINT8)));
            result.Add(tagVal);
        }
        return result;
    }

    /// The member index an `-> Optional[X]`/union @inline callee's `return` writes
    /// into the expansion's tag temp.
    private Val InlineReturnTagVal(InlineContext ctx, Expression? expr, Val val)
    {
        var members = (inlineFunctions.TryGetValue(ctx.CalleeName, out var fn)
            && fn?.ReturnMembers is { } m) ? m : new List<string> { "uint8", "None" };
        return ReturnTagVal(expr, val, members);
    }

    /// <summary>
    /// Shared tag arithmetic for the two return paths: None reports the None index
    /// (a union without None has no legal `return None` -- the resolve pass already
    /// refused it), a live optional forwards or remaps its runtime tag, a narrowed
    /// or plain value reports its member index.
    /// </summary>
    private Val ReturnTagVal(Expression? expr, Val val, List<string> members)
        => MemberTagVal(expr, val, members, nullExprIsNone: true);

    /// The member-index byte an argument contributes to a tagged union parameter
    /// (RFC 0009 section 10): the same arithmetic as <see cref="ReturnTagVal"/>,
    /// except a missing expression is an arity error elsewhere, not a `return None`.
    private Val ArgTagVal(Expression? expr, Val val, List<string> members)
        => MemberTagVal(expr, val, members, nullExprIsNone: false);

    private Val MemberTagVal(Expression? expr, Val val, List<string> members, bool nullExprIsNone)
    {
        int noneIdx = NoneIndex(members);
        if ((nullExprIsNone && expr == null) || expr is NoneLiteral || val is NoneVal)
            return new Constant(noneIdx >= 0 ? noneIdx : 0);
        if (expr is VariableExpr ve)
        {
            foreach (var k in OptionalNameKeys(ve.Name))
                if (narrowedOptionals.TryGetValue(k, out var nIdx)
                    && optionalMembersByName.TryGetValue(k, out var nm)
                    && nIdx >= 0 && nIdx < nm.Count)
                    return new Constant(members.IndexOf(nm[nIdx]));
            // The argument may have been materialized into a temp (x -> tmp_N)
            // that carries no slot of its own -- the live tag lives under the
            // variable's own key and is the source this arg is a copy of.
            foreach (var k in OptionalNameKeys(ve.Name))
                if (optionalTagSlots.TryGetValue(k, out var veTag))
                {
                    if (optionalMembersByName.TryGetValue(k, out var srcM0)
                        && !srcM0.SequenceEqual(members))
                        return EmitTagRemap(veTag, srcM0, members, expr, k);
                    return veTag;
                }
            if (TagOfVal(val) is { } srcTag)
            {
                if (ValNameOf(val) is { } nm2
                    && optionalMembersByName.TryGetValue(nm2, out var srcM)
                    && !srcM.SequenceEqual(members))
                    return EmitTagRemap(srcTag, srcM, members, expr, nm2);
                return srcTag;
            }
            if (IsNoneValued(ve)) return new Constant(noneIdx >= 0 ? noneIdx : 0);
            return new Constant(MemberIndexFor(expr, val, members) ?? 0);
        }
        if (TagOfVal(val) is { } t)
        {
            if (ValNameOf(val) is { } nm3
                && optionalMembersByName.TryGetValue(nm3, out var srcM2)
                && !srcM2.SequenceEqual(members))
                return EmitTagRemap(t, srcM2, members, expr, nm3);
            return t;
        }
        return new Constant(MemberIndexFor(expr, val, members) ?? 0);
    }

    /// The Tag operand a `Return` instruction needs for this return's value.
    private Val? TagForReturn(Expression? expr, Val val)
    {
        if (CurrentReturnMembers is not { } members) return null;
        return ReturnTagVal(expr, val, members);
    }

    // ── RFC 0009 decision 7, second half: guarded operator reads ────────────
    //
    // An unnarrowed runtime Optional used where CPython faults on None -- the
    // arithmetic ops `+ - * / // % **`, unary - and ~, the ordering
    // comparisons, len(), a subscript, or an argument to a parameter that is
    // not Optional -- lowers to a member dispatch instead of a compile error:
    // each non-None member runs the operation with the payload read at ITS
    // width, and a leaf that lands on the None member raises TypeError with the
    // message CPython prints for that operator and operand types. The fault
    // fires where CPython fires it -- after both operands are evaluated.
    //
    // A name already proven non-None never reaches here (narrowedOptionals
    // filters it out of LiveOptionalTag), so a proven value pays zero bytes,
    // and a program with no runtime Optional emits nothing new.

    /// One operand position of a guarded operation. A live Optional fills Tag /
    /// Members / Key / Payload; a bare-name operand (FromAst) keeps its AST node
    /// and reads its member inside a leaf through a narrowedOptionals mark, while
    /// an already-evaluated operand carries its payload Val for MemberRead. A
    /// non-optional operand stays null in those fields: pure nodes keep their AST
    /// and everything else was evaluated once into Evaluated (so a call inside an
    /// operand still runs exactly once, before the dispatch -- CPython's order).
    private sealed class GuardedOperand
    {
        internal Expression Ast = null!;
        internal Val? Evaluated;
        internal Val? Tag;
        internal List<string>? Members;
        internal string? Key;
        internal Val? Payload;
        internal bool FromAst;
        internal bool AlwaysNone;   // a provable-None operand: every leaf raises
        internal bool IsOptional => Tag != null || AlwaysNone;
    }

    /// <summary>
    /// Classify one operand of a guarded operation. Bare names and union fields
    /// answer through the tag tables; every other non-literal node is evaluated
    /// once here, so the caller must route the returned Evaluated value into the
    /// leaf (or the single re-lowered op) rather than evaluating the node again.
    /// A provable-None operand reports AlwaysNone -- the operation on it is a
    /// compile-time-certain TypeError, still raised at run time where CPython
    /// raises it.
    /// </summary>
    private GuardedOperand ClassifyGuardedOperand(Expression e)
    {
        var g = new GuardedOperand { Ast = e };
        if (e is VariableExpr ve)
        {
            if (IsNoneValued(ve)) { g.AlwaysNone = true; return g; }
            if (LiveOptionalTag(ve) is { } lv)
            {
                g.Tag = lv.tag;
                g.Members = lv.members;
                g.Key = lv.key;
                g.Payload = EvalOptionalCarry(ve);
                g.FromAst = true;
            }
            return g;
        }
        if (e is IntegerLiteral or FloatLiteral or StringLiteral
            or BooleanLiteral or NoneLiteral or PreEvaluatedExpr)
            return g;
        // Member access takes the carry path too: a union field or a getter
        // returning Optional is read through the same refusal VisitVariable has,
        // so it must be read once, here, with the read allowed.
        g.Evaluated = e is MemberAccessExpr ? EvalOptionalCarry(e) : VisitExpression(e);
        if (g.Evaluated is NoneVal)
        {
            g.AlwaysNone = true;
            return g;
        }
        if (TagOfVal(g.Evaluated) is { } t && ValNameOf(g.Evaluated) is { } vn)
        {
            if (noneValuedNames.Contains(vn))
            {
                g.AlwaysNone = true;
                return g;
            }
            if (!narrowedOptionals.ContainsKey(vn)
                && optionalMembersByName.TryGetValue(vn, out var m) && m.Count > 0)
            {
                g.Tag = t;
                g.Members = m;
                g.Key = vn;
                g.Payload = g.Evaluated;
            }
        }
        return g;
    }

    /// Whether lowering <paramref name="e"/> could produce a runtime-tagged
    /// Optional -- the probe a caller runs before ClassifyGuardedOperand so a
    /// program with no Optional in play skips the whole path unchanged.
    private bool CouldBeGuardedOperand(Expression e)
    {
        if (LiveOptionalTag(e) != null) return true;
        return ExprMayBeOptional(e);
    }

    /// <summary>
    /// Emit the member dispatch for an operation over <paramref name="operands"/>.
    /// Each operand position lists its member names -- a live Optional's own list,
    /// a provable-None operand's ["None"], a definite operand's single CPython type
    /// name. For every member combination a leaf is lowered into a scratch buffer:
    /// a combination touching the None member emits the TypeError raise
    /// (<paramref name="raiseMessage"/> computes its text from the per-operand
    /// member names); any other combination calls <paramref name="emitLeaf"/> with
    /// the operand expressions to evaluate -- a kept-AST name runs under a
    /// narrowedOptionals mark, an evaluated operand arrives as a member-typed
    /// PreEvaluatedExpr. emitLeaf returns the leaf's result Val, or null for a
    /// leaf that emits no value (a raise or a stream write).
    ///
    /// The result is collected in a temp of the leaves' widest type; when leaf
    /// results differ in type the temp is itself tagged with the member list the
    /// result can be, so a following read or guarded op still sees member-correct
    /// values. When every non-raise leaf produced the same member the result is a
    /// plain temp. An operand whose only non-None member the dispatch just proved
    /// is marked narrowed for the code that follows -- `r + 1` on Optional[int]
    /// leaves `r` an int on the continuation path, which is why a second guarded
    /// use in the same straight line costs no guard at all.
    /// </summary>
    private Val EmitGuardedOptionalOp(
        List<GuardedOperand> operands,
        List<List<string>> memberNames,
        Func<Expression[], int[], Val?> emitLeaf,
        Func<string?[], string> raiseMessage)
    {
        // Enumerate every member combination, optional operands first so a leaf's
        // check order reads left-to-right the way the operands do.
        var combos = new List<int[]>();
        void Enumerate(int pos, int[] cur)
        {
            if (pos == operands.Count) { combos.Add((int[])cur.Clone()); return; }
            for (int mi = 0; mi < memberNames[pos].Count; ++mi)
            {
                cur[pos] = mi;
                Enumerate(pos + 1, cur);
            }
        }
        Enumerate(0, new int[operands.Count]);

        // Lower each leaf into its own buffer: the result temp's type is only
        // known once every leaf has produced a value, and the messages are
        // per-combination literals.
        var savedInstrs = currentInstructions;
        var leaves = new List<(List<Instruction> Body, Val? Result, List<string>? ResultMembers, bool Raised)>();
        foreach (var combo in combos)
        {
            currentInstructions = new List<Instruction>();
            bool raises = false;
            for (int k = 0; k < operands.Count; ++k)
                if (memberNames[k][combo[k]] == "None") { raises = true; break; }

            Val? result = null;
            List<string>? leafMembers = null;
if (raises)
            {
                var names = new string?[operands.Count];
                for (int k = 0; k < operands.Count; ++k)
                    names[k] = memberNames[k][combo[k]];
                EmitGuardedTypeErrorRaise(raiseMessage(names));
            }
            else
            {
                // Build the leaf's operand expressions and mark the kept-AST
                // names narrowed for exactly this member.
                var leafExprs = new Expression[operands.Count];
                var marked = new List<string>();
                for (int k = 0; k < operands.Count; ++k)
                {
                    var op = operands[k];
                    int mi = combo[k];
                    if (op.Tag == null)
                        leafExprs[k] = op.Evaluated != null
                            ? new PreEvaluatedExpr(op.Evaluated, null) { Line = op.Ast.Line }
                            : op.Ast;
                    else if (op.FromAst)
                    {
                        narrowedOptionals[op.Key!] = mi;
                        marked.Add(op.Key!);
                        leafExprs[k] = op.Ast;
                    }
                    else
                    {
                        // The member read reuses the payload's name -- without
                        // the narrowed mark a re-entered guarded site (a call
                        // arg scan, say) would see the same tag and dispatch
                        // again forever.
                        if (op.Key != null)
                        {
                            narrowedOptionals[op.Key] = mi;
                            marked.Add(op.Key);
                        }
                        leafExprs[k] = new PreEvaluatedExpr(
                            MemberRead(op.Payload!, mi, op.Members!), null) { Line = op.Ast.Line };
                    }
                }
                result = emitLeaf(leafExprs, combo);
                foreach (var key in marked)
                    narrowedOptionals.Remove(key);
                if (result != null)
                    leafMembers = GuardedLeafMembers(result);
            }
            leaves.Add((currentInstructions, result, leafMembers, raises));
        }
        currentInstructions = savedInstrs;

        // The value a non-raise leaf produced, as member names for the result
        // union. All-raise dispatches (len() of a scalar union) produce nothing.
        // None stays the last member so NoneIndex keeps answering right.
        var resultMembers = new List<string>();
        foreach (var leaf in leaves)
            if (leaf.ResultMembers != null)
                foreach (var rm in leaf.ResultMembers)
                    if (!resultMembers.Contains(rm))
                        resultMembers.Add(rm);
        if (resultMembers.Remove("None")) resultMembers.Add("None");

        if (resultMembers.Count == 0)
        {
            // Every path raises: replay the dispatch with no result plumbing. The
            // value this expression "returns" never materializes.
            EmitGuardedDispatchBody(operands, combos, leaves, null, null, null);
            return new Constant(0);
        }

        var dst = MakeTemp(UnionPayloadType(resultMembers));
        Val? resTag = null;
        if (resultMembers.Count > 1 || resultMembers.Contains("None"))
        {
            resTag = TagStorageFor(dst.Name);
            MarkOptional(dst.Name, resTag, resultMembers);
        }
        EmitGuardedDispatchBody(operands, combos, leaves, dst, resTag, resultMembers);

        // A surviving path proved each single-real-member operand's member: mark
        // it narrowed so the next read is unguarded (the raise path is gone).
        foreach (var op in operands)
        {
            if (op.Tag == null || op.Members == null || op.Key == null) continue;
            int noneIdx = NoneIndex(op.Members);
            var real = Enumerable.Range(0, op.Members.Count).Where(i => i != noneIdx).ToList();
            if (real.Count == 1) narrowedOptionals[op.Key] = real[0];
        }
        return dst;
    }

    /// <summary>
    /// Replay the lowered leaves as a tag dispatch: every leaf but the last gets
    /// `JumpIfNotEqual(tag, member)` guards on each optional operand's tag, then
    /// its body, the result copy and a jump to the end; the last leaf is the
    /// fallthrough (no check -- the tag must hold one of the members). Raise
    /// leaves end in SignalError / the unhandled call, so they take no jump.
    /// </summary>
    private void EmitGuardedDispatchBody(
        List<GuardedOperand> operands,
        List<int[]> combos,
        List<(List<Instruction> Body, Val? Result, List<string>? ResultMembers, bool Raised)> leaves,
        Temporary? dst, Val? resTag, List<string>? resultMembers)
    {
        string done = MakeLabel();
        for (int k = 0; k < leaves.Count; ++k)
        {
            var leaf = leaves[k];
            void EmitLeaf()
            {
                currentInstructions.AddRange(leaf.Body);
                if (leaf.Result == null || dst == null || resultMembers == null
                    || leaf.ResultMembers == null) return;
                if (leaf.ResultMembers.Count > 1
                    && TagOfVal(leaf.Result) is { } leafTag)
                {
                    // The leaf produced a tagged union itself (an Optional
                    // element read, say): move each member at its own width and
                    // carry the leaf tag across into the result tag.
                    string ldone = MakeLabel();
                    for (int li = 0; li < leaf.ResultMembers.Count; ++li)
                    {
                        string lsk = MakeLabel();
                        bool lLast = li == leaf.ResultMembers.Count - 1;
                        if (!lLast)
                            Emit(new JumpIfNotEqual(leafTag, new Constant(li), lsk));
                        int rmi = resultMembers.IndexOf(leaf.ResultMembers[li]);
                        Emit(new Copy(MemberRead(leaf.Result, li, leaf.ResultMembers),
                                      MemberRead(dst, rmi, resultMembers)));
                        if (resTag != null)
                            Emit(new Copy(new Constant(rmi), resTag));
                        if (!lLast) { Emit(new Jump(ldone)); Emit(new Label(lsk)); }
                    }
                    Emit(new Label(ldone));
                    return;
                }
                if (leaf.ResultMembers.Count == 1)
                {
                    int rmi = resultMembers.IndexOf(leaf.ResultMembers[0]);
                    Emit(new Copy(leaf.Result, MemberRead(dst, rmi, resultMembers)));
                    if (resTag != null)
                        Emit(new Copy(new Constant(rmi), resTag));
                }
            }
            if (k < leaves.Count - 1)
            {
                string skip = MakeLabel();
                for (int s = 0; s < operands.Count; ++s)
                {
                    var op = operands[s];
                    if (op.Tag == null) continue;
                    Emit(new JumpIfNotEqual(op.Tag, new Constant(combos[k][s]), skip));
                }
                EmitLeaf();
                if (!leaf.Raised) Emit(new Jump(done));
                Emit(new Label(skip));
            }
            else
                EmitLeaf();
        }
        Emit(new Label(done));
    }

    /// The member names a leaf result takes in the dispatch's result union: a
    /// leaf that produced a tagged value contributes its own member list, a
    /// plain value its type name, with constants folding to int/float by value.
    private List<string> GuardedLeafMembers(Val result)
    {
        if (TagOfVal(result) != null && ValNameOf(result) is { } rn
            && optionalMembersByName.TryGetValue(rn, out var rm) && rm.Count > 0)
            return new List<string>(rm);
        return new List<string>
        {
            result switch
            {
                FloatConstant => "float",
                Constant => "int",
                _ => TypeNameFor(result),
            }
        };
    }

    /// <summary>
    /// The TypeError a guarded leaf raises, in the exact shape a literal
    /// `raise TypeError("...")` emits: the message interned to flash and stored
    /// in __exn_msg so the unhandled report and `except ... as e` print it, then
    /// SignalError to the local catch or the unhandled-exn report. The raise is
    /// compiler-generated, so the program-level flags that were scanned before
    /// lowering may be off -- they are turned on here, which only ever happens
    /// in a program that contains a guarded Optional read (a shape that did not
    /// compile before, so no previously-compilable image changes).
    /// </summary>
    private void EmitGuardedTypeErrorRaise(string message)
        => EmitGuardedBuiltinRaise("TypeError", message);

    /// The same compiler-generated raise for any builtin exception type.
    private void EmitGuardedBuiltinRaise(string exceptionType, string message)
    {
        Val code = ResolveBinding(exceptionType);
        if (programRecordsRaiseMessages || programReportsRaiseMessage
            || ResolveRuntimeWriteStrFn() != "uart_write_str")
        {
            programRecordsRaiseMessages = true;
            programReportsRaiseMessage = true;
            DeclareExceptionMessageVar();
            Emit(new Copy(new FlashStrAddr(InternStringAsFlash(message)),
                          new Variable(ExceptionMessageVar, DataTypeExtensions.PointerType())));
            NoteRaiseMessageStore();
            if (programHasDynamicRaiseMessage)
            {
                // A literal raise clears the site id so print(e) takes the
                // flash-string path, not a previous raise's deferred pieces.
                DeclareExceptionSiteVar();
                Emit(new Copy(new Constant(0),
                              new Variable(ExceptionSiteVar, DataType.UINT8)));
            }
        }
        EmitRaiseUnwind(code, unhandledInMain: true);
    }

    /// <summary>
    /// The CPython type name a member or operand reports inside a TypeError
    /// message: PyMCU's int-family member names are all 'int' to Python, a
    /// definite operand's name comes from its expression or evaluated value.
    /// </summary>
    private static string GuardedPyMemberName(string member) => member switch
    {
        "None" => "NoneType",
        "float" => "float",
        "bool" => "bool",
        "str" or "const[str]" => "str",
        "bytes" => "bytes",
        "bytearray" => "bytearray",
        _ => IsIntMember(member) ? "int" : member,
    };

    /// The CPython type name a definite (non-Optional) operand reports: a string
    /// literal or str constant is 'str', a float literal or FLOAT value 'float',
    /// a bool literal 'bool', an instance its class name; anything else 'int'.
    private string GuardedPyTypeOf(Expression? ast, Val? v)
    {
        if (ast is NoneLiteral) return "NoneType";
        if (ast is StringLiteral) return "str";
        if (ast is FloatLiteral || v is FloatConstant) return "float";
        if (ast is BooleanLiteral) return "bool";
        if (v != null && GetValClass(v) is { Length: > 0 } cls)
            return cls.Contains('_') ? cls[(cls.LastIndexOf('_') + 1)..] : cls;
        if (v != null && GetValType(v) == DataType.FLOAT) return "float";
        if (ast is VariableExpr ve && ResolveStrConstant(ve.Name) != null)
            return "str";
        return "int";
    }

    /// The single-entry member-name list a definite operand contributes to a
    /// guarded dispatch: its CPython type name, for the raise message.
    private List<string> DefiniteMemberNames(GuardedOperand g)
        => new() { GuardedPyTypeOf(g.Ast, g.Evaluated) };

    /// The member-name list a classified operand contributes: a live Optional's
    /// own list, a provable-None operand's single "None", a definite operand's
    /// CPython type name.
    private List<string> GuardedMemberNames(GuardedOperand g)
        => g.Tag != null ? g.Members!
           : g.AlwaysNone ? new List<string> { "None" }
           : DefiniteMemberNames(g);

    /// CPython's operator spelling for a TypeError message.
    private static string GuardedOpSymbol(AstBinOp op) => op switch
    {
        AstBinOp.Add => "+",
        AstBinOp.Sub => "-",
        AstBinOp.Mul => "*",
        AstBinOp.Div => "/",
        AstBinOp.FloorDiv => "//",
        AstBinOp.Mod => "%",
        AstBinOp.Pow => "**",
        AstBinOp.LShift => "<<",
        AstBinOp.RShift => ">>",
        AstBinOp.BitAnd => "&",
        AstBinOp.BitOr => "|",
        AstBinOp.BitXor => "^",
        AstBinOp.Less => "<",
        AstBinOp.LessEq => "<=",
        AstBinOp.Greater => ">",
        AstBinOp.GreaterEq => ">=",
        AstBinOp.Equal => "==",
        AstBinOp.NotEqual => "!=",
        _ => op.ToString(),
    };

    /// <summary>
    /// The message a None-member leaf of a binary op raises -- the sentence
    /// CPython prints for that operator and operand types:
    /// `unsupported operand type(s) for +: 'NoneType' and 'int'`, the
    /// `** or pow()` spelling for Pow, and the `'<=' not supported between
    /// instances of ...` shape for the ordering comparisons.
    /// </summary>
    private static string GuardedBinaryMessage(AstBinOp op, string lMember, string rMember)
    {
        string l = GuardedPyMemberName(lMember);
        string r = GuardedPyMemberName(rMember);
        if (op == AstBinOp.Pow)
            return $"unsupported operand type(s) for ** or pow(): '{l}' and '{r}'";
        if (op is AstBinOp.Less or AstBinOp.LessEq or AstBinOp.Greater or AstBinOp.GreaterEq)
            return $"'{GuardedOpSymbol(op)}' not supported between instances of '{l}' and '{r}'";
        return $"unsupported operand type(s) for {GuardedOpSymbol(op)}: '{l}' and '{r}'";
    }

    /// <summary>
    /// RFC 0009 decision 7's second half at a binary operator: when either side
    /// can be a live Optional and the operator is one CPython faults on None
    /// for, lower through the member dispatch instead of refusing -- or
    /// silently dropping the tag, which is what `read(3) + 1` did before. The
    /// ops NOT in this list (`is`, `is not`, `==`, `!=`, `and`, `or`, `in`,
    /// bitwise ops) keep whatever handling they already had -- None compares
    /// equal-unequal in CPython without a fault, and bitwise ops are still a
    /// compile-time refusal per the existing diagnostics.
    /// </summary>
    private Val? TryEmitGuardedBinary(BinaryExpr expr)
    {
        bool isArith = expr.Op is AstBinOp.Add or AstBinOp.Sub or AstBinOp.Mul
            or AstBinOp.Div or AstBinOp.FloorDiv or AstBinOp.Mod or AstBinOp.Pow;
        bool isCmp = expr.Op is AstBinOp.Less or AstBinOp.LessEq
            or AstBinOp.Greater or AstBinOp.GreaterEq;
        // `x == 0` / `x != 0` on a live Optional: None is never equal to a number, no fault.
        bool isEq = expr.Op is AstBinOp.Equal or AstBinOp.NotEqual;
        if (!isArith && !isCmp && !isEq) return null;
        if (!CouldBeGuardedOperand(expr.Left) && !CouldBeGuardedOperand(expr.Right))
            return null;
        if (isEq && (expr.Left is NoneLiteral || expr.Right is NoneLiteral)) return null;

        var lhs = ClassifyGuardedOperand(expr.Left);
        var rhs = ClassifyGuardedOperand(expr.Right);
        if (!lhs.IsOptional && !rhs.IsOptional)
        {
            // The probe said maybe and the values said no -- the only cost is a
            // non-pure operand already evaluated. Rewrap it so its value is
            // reused and let the normal lowering run once on the same op.
            if (lhs.Evaluated == null && rhs.Evaluated == null) return null;
            return VisitExpression(new BinaryExpr(
                lhs.Evaluated != null
                    ? new PreEvaluatedExpr(lhs.Evaluated, null) { Line = expr.Left.Line }
                    : expr.Left,
                expr.Op,
                rhs.Evaluated != null
                    ? new PreEvaluatedExpr(rhs.Evaluated, null) { Line = expr.Right.Line }
                    : expr.Right) { Line = expr.Line });
        }

        // Two live Optionals compared with each other keep their refusal: None == None is True.
        // A provably-None operand is the `is None` shape, decided elsewhere.
        if (isEq && (lhs.AlwaysNone || rhs.AlwaysNone))
        {
            if (lhs.Evaluated == null && rhs.Evaluated == null) return null;
            return VisitExpression(new BinaryExpr(
                lhs.Evaluated != null ? new PreEvaluatedExpr(lhs.Evaluated, null) { Line = expr.Left.Line } : expr.Left,
                expr.Op,
                rhs.Evaluated != null ? new PreEvaluatedExpr(rhs.Evaluated, null) { Line = expr.Right.Line } : expr.Right)
                { Line = expr.Line });
        }

        if (isEq) return EmitOptionalEquality(expr, lhs, rhs);

        var ops = new List<GuardedOperand> { lhs, rhs };
        var names = new List<List<string>>
        {
            GuardedMemberNames(lhs),
            GuardedMemberNames(rhs),
        };
        return EmitGuardedOptionalOp(ops, names,
            emitLeaf: (exprs, _) =>
            {
                var leafExpr = new BinaryExpr(exprs[0], expr.Op, exprs[1]) { Line = expr.Line };
                return VisitExpression(leafExpr);
            },
            raiseMessage: n => GuardedBinaryMessage(expr.Op, n[0]!, n[1]!));
    }

    /// <summary>
    /// `a == b` / `a != b` with a live Optional on either side. None equals only None, so the answer for
    /// a None operand comes from the tags alone and only a payload pair is compared, at the payloads' own
    /// width: the None test is a compare against the None member's index, which a member the list grows
    /// by later (an inferred name stored a wider number in a loop) cannot move. The result is one plain
    /// byte, 0 or 1, whatever width the payload compare produced.
    /// </summary>
    private Val EmitOptionalEquality(BinaryExpr expr, GuardedOperand lhs, GuardedOperand rhs)
    {
        bool ne = expr.Op == AstBinOp.NotEqual;
        var result = MakeTemp(DataType.UINT8);
        string done = MakeLabel();
        string bothPayload = MakeLabel();

        Expression Leaf(GuardedOperand op, List<string> marked)
        {
            if (op.Tag == null)
                return op.Evaluated != null
                    ? new PreEvaluatedExpr(op.Evaluated, null) { Line = op.Ast.Line } : op.Ast;
            int mi = Enumerable.Range(0, op.Members!.Count).First(i => i != NoneIndex(op.Members));
            if (op.Key != null) { narrowedOptionals[op.Key] = mi; marked.Add(op.Key); }
            return op.FromAst
                ? op.Ast
                : new PreEvaluatedExpr(MemberRead(op.Payload!, mi, op.Members), null) { Line = op.Ast.Line };
        }

        void Answer(int value) { Emit(new Copy(new Constant(value), result)); Emit(new Jump(done)); }

        if (lhs.IsOptional && rhs.IsOptional)
        {
            string leftPayload = MakeLabel();
            Emit(new JumpIfNotEqual(lhs.Tag!, new Constant(NoneIndex(lhs.Members!)), leftPayload));
            // Left is None: equal exactly when the right is None too.
            var rightNone = MakeTemp(DataType.UINT8);
            Emit(new Binary(ne ? BinaryOp.NotEqual : BinaryOp.Equal, rhs.Tag!, new Constant(NoneIndex(rhs.Members!)), rightNone));
            Emit(new Copy(rightNone, result));
            Emit(new Jump(done));
            Emit(new Label(leftPayload));
            Emit(new JumpIfNotEqual(rhs.Tag!, new Constant(NoneIndex(rhs.Members!)), bothPayload));
            Answer(ne ? 1 : 0);
        }
        else
        {
            var opt = lhs.IsOptional ? lhs : rhs;
            Emit(new JumpIfNotEqual(opt.Tag!, new Constant(NoneIndex(opt.Members!)), bothPayload));
            Answer(ne ? 1 : 0);
        }

        Emit(new Label(bothPayload));
        var marks = new List<string>();
        var leafExpr = new BinaryExpr(Leaf(lhs, marks), expr.Op, Leaf(rhs, marks)) { Line = expr.Line };
        Val compared = VisitExpression(leafExpr);
        foreach (var k in marks) narrowedOptionals.Remove(k);
        Emit(new Copy(compared, result));
        Emit(new Label(done));
        return result;
    }

    /// <summary>
    /// Unary `-` (and `~`) on a live Optional: the member dispatch over one
    /// operand, with `bad operand type for unary -: 'NoneType'` on the None
    /// leaf. `not` never reaches here -- it folds to a tag test before this
    /// probe runs.
    /// </summary>
    private Val? TryEmitGuardedUnary(UnaryExpr expr)
    {
        if (expr.Op is not (AstUnOp.Negate or AstUnOp.BitNot)) return null;
        if (!CouldBeGuardedOperand(expr.Operand)) return null;
        var g = ClassifyGuardedOperand(expr.Operand);
        if (!g.IsOptional)
        {
            if (g.Evaluated == null) return null;
            return VisitExpression(new UnaryExpr(expr.Op,
                new PreEvaluatedExpr(g.Evaluated, null) { Line = expr.Operand.Line })
                { Line = expr.Line });
        }
        string sym = expr.Op == AstUnOp.Negate ? "-" : "~";
        var ops = new List<GuardedOperand> { g };
        var names = new List<List<string>> { GuardedMemberNames(g) };
        return EmitGuardedOptionalOp(ops, names,
            emitLeaf: (exprs, _) =>
            {
                var leafExpr = new UnaryExpr(expr.Op, exprs[0]) { Line = expr.Line };
                return VisitExpression(leafExpr);
            },
            raiseMessage: n => $"bad operand type for unary {sym}: '{GuardedPyMemberName(n[0]!)}'");
    }

    /// <summary>
    /// `len(x)` on a live Optional: every scalar member raises
    /// `object of type '<member>' has no len()` -- a scalar union has no
    /// len-able member, so the dispatch is all raise leaves and produces no
    /// result value.
    /// </summary>
    private Val? TryEmitGuardedLen(CallExpr expr)
    {
        if (expr.Args.Count != 1 || !CouldBeGuardedOperand(expr.Args[0])) return null;
        var g = ClassifyGuardedOperand(expr.Args[0]);
        if (!g.IsOptional) return null;
        var ops = new List<GuardedOperand> { g };
        var names = new List<List<string>> { GuardedMemberNames(g) };
        return EmitGuardedOptionalOp(ops, names,
            emitLeaf: (exprs, combo) =>
            {
                EmitGuardedTypeErrorRaise(
                    $"object of type '{GuardedPyMemberName(names[0][combo[0]])}' has no len()");
                return null;
            },
            raiseMessage: n => $"object of type '{GuardedPyMemberName(n[0]!)}' has no len()");
    }

    /// <summary>
    /// A subscript with a live Optional on either side: `target[i]` dispatches
    /// over the target's members for a subscriptable member and raises
    /// `'<member>' object is not subscriptable` on int/float members, or
    /// dispatches over the index's members and raises the container's
    /// `indices must be integers or slices` sentence on the non-int members.
    /// </summary>
    private Val? TryEmitGuardedIndex(IndexExpr expr)
    {
        if (!CouldBeGuardedOperand(expr.Target) && !CouldBeGuardedOperand(expr.Index))
            return null;
        var tgt = ClassifyGuardedOperand(expr.Target);
        var idx = ClassifyGuardedOperand(expr.Index);
        if (!tgt.IsOptional && !idx.IsOptional)
        {
            if (tgt.Evaluated == null && idx.Evaluated == null) return null;
            return VisitExpression(new IndexExpr(
                tgt.Evaluated != null
                    ? new PreEvaluatedExpr(tgt.Evaluated, null) { Line = expr.Target.Line }
                    : expr.Target,
                idx.Evaluated != null
                    ? new PreEvaluatedExpr(idx.Evaluated, null) { Line = expr.Index.Line }
                    : expr.Index) { Line = expr.Line });
        }

        // The container word CPython puts in an index-type complaint: 'list'
        // for every array-like PyMCU stores, 'bytearray' for a mutable byte
        // buffer, and a str target uses its own 'not ...' sentence.
        bool strTarget = expr.Target is StringLiteral
            || (expr.Target is VariableExpr sv && ResolveStrConstant(sv.Name) != null)
            || (tgt.Evaluated != null && GetValType(tgt.Evaluated) == DataType.UNKNOWN
                && ResolveStrConstant(ValNameOf(tgt.Evaluated) ?? "") != null);
        bool byteTarget = expr.Target is VariableExpr bv && bytearrayParams.Contains(bv.Name);
        string containerWord = byteTarget ? "bytearray" : "list";

        var ops = new List<GuardedOperand> { tgt, idx };
        var names = new List<List<string>>
        {
            GuardedMemberNames(tgt),
            GuardedMemberNames(idx),
        };
        return EmitGuardedOptionalOp(ops, names,
            emitLeaf: (exprs, combo) =>
            {
                // A leaf fires only when the subscript itself is legal for the
                // member pair: an int-kind index into a subscriptable target.
                // Everything else is CPython's TypeError for that member.
                string tName = names[0][combo[0]];
                string iName = names[1][combo[1]];
                string iPy = GuardedPyMemberName(iName);
                bool indexIsInt = iName == "bool" || IsIntMember(iName);
                if (tName != "None" && indexIsInt)
                    return VisitExpression(new IndexExpr(exprs[0], exprs[1]) { Line = expr.Line });
                if (tName == "None")
                    EmitGuardedTypeErrorRaise("'NoneType' object is not subscriptable");
                else if (!indexIsInt)
                    EmitGuardedTypeErrorRaise(strTarget
                        ? $"string indices must be integers, not '{iPy}'"
                        : $"{containerWord} indices must be integers or slices, not {iPy}");
                else
                    EmitGuardedTypeErrorRaise(
                        $"'{GuardedPyMemberName(tName)}' object is not subscriptable");
                return null;
            },
            raiseMessage: n =>
            {
                if (n[0] == "None")
                    return "'NoneType' object is not subscriptable";
                if (n[1] == "None")
                    return strTarget
                        ? "string indices must be integers, not 'NoneType'"
                        : $"{containerWord} indices must be integers or slices, not NoneType";
                return "'NoneType' object is not subscriptable";
            });
    }

    /// <summary>
    /// An unnarrowed Optional passed where the callee's parameter is not
    /// Optional: the call runs under the member dispatch so the argument leaves
    /// at its member width on the real-member paths, and the None leaf raises a
    /// TypeError at the call boundary -- where CPython would fault inside the
    /// callee on a value its parameter can hold, PyMCU's typed ABI cannot hand
    /// None across, so the fault fires at the boundary instead. The type is
    /// what `except TypeError` tests; the message names the parameter.
    /// </summary>
    private Val? TryEmitGuardedCallArg(CallExpr expr, int argIndex, string paramName,
        string paramType, GuardedOperand g, Expression[] stagedArgs)
    {
        var ops = new List<GuardedOperand> { g };
        var names = new List<List<string>> { GuardedMemberNames(g) };
        return EmitGuardedOptionalOp(ops, names,
            emitLeaf: (exprs, _) =>
            {
                stagedArgs[argIndex] = exprs[0];
                return VisitExpression(new CallExpr(expr.Callee,
                    new List<Expression>(stagedArgs)) { Line = expr.Line });
            },
            raiseMessage: n => n[0] == "None"
                ? $"argument for parameter '{paramName}' must be {paramType}, not NoneType"
                : $"argument for parameter '{paramName}' must be {paramType}, not "
                  + $"{GuardedPyMemberName(n[0]!)}");
    }
}
