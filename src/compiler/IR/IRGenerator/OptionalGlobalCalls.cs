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
    // Function simple name -> the optional module globals a call to it may store None into, or store
    // something whose None-ness is unknown (directly, through `global x` or `m.x = ...`, or through any
    // function it calls). A callee that only ever stores numbers is not here: it cannot end the proof
    // that the global is not None. Over-approximated by simple name.
    private readonly Dictionary<string, HashSet<string>> taggedGlobalWriters = new();

    private void ComputeTaggedGlobalWriters(ProgramNode mainAst, Dictionary<ProgramNode, string> prefixes)
    {
        taggedGlobalWriters.Clear();
        var files = importedModuleAsts.Values.Prepend(mainAst).Distinct().ToList();
        var defs = new List<(FunctionDef Fn, string Prefix, List<ASTNode> Nodes)>();
        foreach (var ast in files)
        {
            string prefix = ReferenceEquals(ast, mainAst) ? "" : prefixes.TryGetValue(ast, out var p) ? p : "";
            foreach (var fn in AllDefs(ast))
                defs.Add((fn, prefix, AstNodes(fn, descendIntoFunctions: false).ToList()));
        }
        void Add(string fn, string key)
        {
            if (!taggedGlobalWriters.TryGetValue(fn, out var set)) taggedGlobalWriters[fn] = set = new();
            set.Add(key);
        }
        foreach (var (fn, prefix, nodes) in defs)
        {
            var declared = nodes.OfType<GlobalStmt>().SelectMany(g => g.Names).ToHashSet();
            foreach (var n in nodes)
            {
                Expression? target = n switch { AssignStmt a => a.Target, AugAssignStmt a => a.Target, _ => null };
                // `x += 1` stores a number; any other kind of store is judged by its value.
                bool numeric = n is AugAssignStmt || (n is AssignStmt asg && StoresANumber(fn, asg.Value, defs));
                if (target is VariableExpr v && declared.Contains(v.Name) && optionalModuleGlobals.ContainsKey(prefix + v.Name))
                {
                    if (!numeric) Add(fn.Name, prefix + v.Name);
                }
                // `m.x = ...` from another module: the member name is all this pass can see.
                else if (target is MemberAccessExpr m && !numeric)
                    foreach (var (key, og) in optionalModuleGlobals)
                        if (og.Name == m.Member) Add(fn.Name, key);
            }
        }
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var (fn, _, nodes) in defs)
                foreach (var call in nodes.OfType<CallExpr>())
                {
                    string? callee = call.Callee switch { VariableExpr v => v.Name, MemberAccessExpr m => m.Member, _ => null };
                    if (callee == null || !taggedGlobalWriters.TryGetValue(callee, out var keys)) continue;
                    if (!taggedGlobalWriters.TryGetValue(fn.Name, out var mine)) taggedGlobalWriters[fn.Name] = mine = new();
                    foreach (var k in keys) changed |= mine.Add(k);
                }
        }
    }

    /// <summary>
    /// Whether the value a def stores is certainly a number: a literal, arithmetic, a register's
    /// `.value`, a parameter annotated with a number type, or a call to a def whose return is a number.
    /// Anything else (None, an Optional parameter, a name or call of unknown kind) may be None.
    /// </summary>
    private static bool StoresANumber(FunctionDef fn, Expression? v,
        List<(FunctionDef Fn, string Prefix, List<ASTNode> Nodes)> defs)
    {
        static bool IsNumberType(string t) => DataTypeExtensions.StringToDataType(t)
            is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16 or DataType.UINT32 or DataType.INT32;
        switch (v)
        {
            case IntegerLiteral or BooleanLiteral: return true;
            case UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral }: return true;
            case BinaryExpr b:
                return b.Op is not (Frontend.BinaryOp.And or Frontend.BinaryOp.Or);
            case MemberAccessExpr { Member: "value" }: return true;
            case VariableExpr n:
                return fn.Params.FirstOrDefault(p => p.Name == n.Name) is { UnionMembers: null } prm && IsNumberType(prm.Type);
            case CallExpr { Callee: VariableExpr c }:
            {
                var callees = defs.Where(d => d.Fn.Name == c.Name).Select(d => d.Fn).ToList();
                return callees.Count > 0 && callees.All(f => ReturnShape(f) == 'D');
            }
            default: return false;
        }
    }

    /// <summary>
    /// A narrowing proves an optional module global is not None until something may store it: a call
    /// to a function that does (or may, through what it calls) ends the proof for the globals it
    /// writes, and a call through a pointer ends every one.
    /// </summary>
    private void EndNarrowingAcrossCall(Instruction inst)
    {
        if (narrowedOptionals.Count == 0) return;
        if (inst is IndirectCall)
        {
            foreach (var key in optionalModuleGlobals.Keys) narrowedOptionals.Remove(key);
            return;
        }
        if (inst is not Call call) return;
        foreach (var (writer, keys) in taggedGlobalWriters)
            if (call.FunctionName == writer || call.FunctionName.EndsWith("_" + writer, StringComparison.Ordinal))
                foreach (var key in keys) narrowedOptionals.Remove(key);
    }
}
