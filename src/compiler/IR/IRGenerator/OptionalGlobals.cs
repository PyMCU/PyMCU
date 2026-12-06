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

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    /// <summary>
    /// Turns what the prepass found (a module global that is None on one path and a number on
    /// another, and that a def reads or assigns) into storage: the payload slot at the width its
    /// numbers need, and a one-byte tag beside it, <c>key$tag</c>, that every function shares. The
    /// tag is initialised by the module-level code like any other global's value, so a register
    /// home that power-up leaves undefined is written before anything reads it.
    /// </summary>
    private void RegisterOptionalModuleGlobals(ProgramNode mainAst, Dictionary<ProgramNode, string> prefixes)
    {
        foreach (var (ast, name, declared, width, start) in pendingOptionalGlobals)
        {
            string prefix = ReferenceEquals(ast, mainAst) ? "" : prefixes.TryGetValue(ast, out var p) ? p : "";
            string key = prefix + name;
            // An inferred payload starts at what its literals need and widens the way any unannotated
            // slot does: a store that does not fit asks for a wider one and the next run declares it.
            // Without the width machinery (unit tests) it takes the widest the evidence allows.
            DataType slot = declared == null && WidthSeeds != null ? InferredSlot(key, start) : width;
            if (mutableGlobals.TryGetValue(key, out var scanned) && scanned.SizeOf() > slot.SizeOf()) slot = scanned;
            var members = declared ?? new List<string> { TypeName(slot), "None" };
            optionalModuleGlobals[key] = new OptionalGlobal(prefix, name, members, declared != null, slot);
            mutableGlobals[key] = slot;
            mutableGlobals[key + "$tag"] = DataType.UINT8;
            variableTypes[key] = slot;
            // Never a fact of one function: the value another frame stored is not this one's.
            reassignedGlobals.Add(key);
            functionWrittenGlobals.Add(key);
            noneValuedNames.Remove(key);
            widenableGlobals.Remove(key);
            Logger.Verbose("IRGen", "optional module global: " + key);
        }
    }

    /// <summary>
    /// Makes every optional module global a live optional inside the function about to be lowered:
    /// the tag slot, the member list and the permission to write the tag, with no compile-time
    /// None fact (a store in another frame may have replaced it).
    /// </summary>
    private void SeedOptionalModuleGlobals(FunctionDef fn)
    {
        HashSet<string>? locals = null;
        foreach (var (key, og) in optionalModuleGlobals)
        {
            // A def that binds the name as its own local does not see the module's. The module's
            // own top level (main, a module's init) binds module globals, not locals.
            if (og.Prefix == currentModulePrefix && !AtModuleLevelScope)
            {
                locals ??= LocalsOf(fn);
                if (locals.Contains(og.Name)) continue;
            }
            optionalTagSlots[key] = new Variable(key + "$tag", DataType.UINT8);
            optionalMembersByName[key] = og.Members;
            unionNameDeclared.Add(key);
            optionalCapable.Add(key);
            narrowedOptionals.Remove(key);
            noneValuedNames.Remove(key);
        }
    }

    /// <summary>The names a def binds as its own locals: parameters and bindings that are not `global`.</summary>
    private static HashSet<string> LocalsOf(FunctionDef fn)
    {
        var nodes = AstNodes(fn, descendIntoFunctions: false).ToList();
        var bound = fn.Params.Select(p => p.Name).ToHashSet();
        foreach (var n in nodes)
            switch (n)
            {
                case AssignStmt { Target: VariableExpr t }: bound.Add(t.Name); break;
                case AugAssignStmt { Target: VariableExpr t }: bound.Add(t.Name); break;
                case VarDecl d: bound.Add(d.Name); break;
                case AnnAssign a: bound.Add(a.Target); break;
                case ForStmt f: bound.Add(f.VarName); break;
            }
        bound.ExceptWith(nodes.OfType<GlobalStmt>().SelectMany(g => g.Names));
        return bound;
    }

    /// <summary>
    /// A shared optional module global holds an integer or a bool (or None): a float, a str, a
    /// sequence or an instance has no tag slot beside it, and the store would drop the tag.
    /// </summary>
    private void RefuseNonNumberStoreToSharedGlobal(Variable target, Expression? valueExpr, Val value)
    {
        string? kind = valueExpr switch
        {
            StringLiteral => "str",
            TupleExpr or ListExpr => "tuple or list",
            FloatLiteral => "float",
            _ => null,
        };
        if (kind == null && value is not NoneVal && (value is FloatConstant || GetValType(value) == DataType.FLOAT)) kind = "float";
        if (kind == null && valueExpr != null && valueExpr is not NoneLiteral && InstanceClassOfValueExpr(valueExpr) != null)
            kind = "instance";
        if (kind == null) return;
        string name = optionalModuleGlobals.TryGetValue(target.Name, out var og) ? og.Name : target.Name;
        throw UserError(
            $"'{name}' can be None and is shared between functions, so it holds an integer or a bool here: "
            + $"this store is a {kind}, which has no tag slot beside it. Use a separate name for the {kind}, "
            + $"or keep a flag beside it (`{name}_set = False`) and test that.", valueExpr);
    }

    /// <summary>
    /// Records a compile-time None fact for a name, except for an optional module global: another
    /// frame may rewrite it, so no fact about it holds. Every site that adds one goes through here.
    /// </summary>
    private void NoteNoneValued(string key)
    {
        if (!IsTaggedGlobalKey(key)) noneValuedNames.Add(key);
    }

    /// <summary>
    /// The invariant the tag machinery relies on: no compile-time None fact is ever held for an
    /// optional module global. Every add site is guarded; this catches a new one that is not.
    /// </summary>
    private void CheckNoNoneFactForTaggedGlobals()
    {
        foreach (var key in optionalModuleGlobals.Keys)
            if (noneValuedNames.Contains(key))
                throw new InvalidOperationException(
                    $"internal error: '{key}' is an optional module global but the compiler holds a "
                    + "compile-time None fact for it, which would fold a test another function can change");
    }

    // The names of the lists this function writes element-wise: `L[i] = v`, `L[i] += v`, a swap through
    // a tuple target, `L[a:b] = ...` and `L.reverse()`. Read where a literal list is bound.
    private readonly HashSet<string> currentFunctionWrittenLists = new();

    private void CollectWrittenLists(FunctionDef fn)
    {
        currentFunctionWrittenLists.Clear();
        void Target(Expression? t)
        {
            if (t is IndexExpr { Target: VariableExpr v }) currentFunctionWrittenLists.Add(v.Name);
            else if (t is TupleExpr te) foreach (var e in te.Elements) Target(e);
        }
        foreach (var st in TypeInference.WalkStatements(fn.Body.Statements))
            switch (st)
            {
                case AssignStmt a: Target(a.Target); break;
                case AugAssignStmt a: Target(a.Target); break;
                case ExprStmt { Expr: CallExpr { Callee: MemberAccessExpr { Member: "reverse", Object: VariableExpr rv }, Args.Count: 0 } }:
                    currentFunctionWrittenLists.Add(rv.Name);
                    break;
            }
    }
}
