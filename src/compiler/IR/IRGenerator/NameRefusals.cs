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
using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

// Compile-time refusals of programs whose Python meaning the name tables cannot hold.
// Each is raised where the offending name is written, before anything is lowered.
public partial class IRGenerator
{
    /// A located error raised for a node of an imported module carries that module's file: AST
    /// nodes hold a line and a column and no file, and a pre-lowering pass has none current.
    private CompilerError InModule(string? module, CompilerError e) =>
        module != null && e.File == null && PathOfModule(module) is { Length: > 0 } path
            ? new CompilerError(e.TypeName, e.Message, e.Line, e.Column, e.Length) { File = path }
            : e;

    // ----- a name read before the function that binds it has bound it ---------------------

    /// True when <paramref name="st"/> itself (not a statement it holds) gives
    /// <paramref name="name"/> a new binding.
    private static bool BindsName(Statement st, string name) => st switch
    {
        AssignStmt { Target: VariableExpr t } => t.Name == name,
        AnnAssign aa => aa.Target == name,
        VarDecl vd => vd.Name == name,
        TupleUnpackStmt tu => tu.Targets.Contains(name),
        ForStmt f => f.VarName == name || f.Var2Name == name,
        WithStmt w => w.AsName == name,
        _ => false,
    };

    private static string UnboundLocalMessage(string name, string function, bool inLoop, string? module = null)
    {
        string where = $"{function}(){(module == null ? "" : $" of module '{module}'")}";
        return inLoop
            ? $"'{name}' is assigned later in {where}, inside the loop that reads it. In Python it is a local of "
              + $"{function}: the read raises UnboundLocalError on the first pass and sees the earlier value only "
              + $"on later ones. PyMCU makes the local where the first assignment is written, so it cannot compile "
              + $"a read above it (a PyMCU limitation). Assign '{name}' before the loop, or if the module-level "
              + $"variable is the one meant, declare `global {name}` at the top of {function}."
            : $"'{name}' is assigned later in {where}, so in Python it is a local of {function} and is "
              + "read here before it has a value (UnboundLocalError). If the module-level variable is the "
              + $"one meant, declare `global {name}` at the top of {function}.";
    }

    /// <summary>
    /// The first read, in source order, of a name that <paramref name="fn"/> binds without
    /// `global` and that is also one of the module's globals, when that read comes before every
    /// binding. Python makes the name a local of the whole body and raises where it is read
    /// unbound; here the read would reach the module global, or an empty slot, and go on.
    /// </summary>
    private static (VariableExpr Read, bool InLoop)? FirstReadBeforeLocalBinding(
        FunctionDef fn, IReadOnlySet<string> moduleGlobals, IReadOnlySet<string>? capturesBind = null)
    {
        var bound = new HashSet<string>();
        CollectAssignedNames(fn.Body, bound, intoNestedDefs: false);
        // `case NAME:` names a module constant here (the parser calls it a capture), so it binds
        // nothing unless the caller knows the name is a variable.
        foreach (var m in TypeInference.WalkStatements(fn.Body).OfType<MatchStmt>())
            foreach (var br in m.Branches)
                if (!string.IsNullOrEmpty(br.CaptureName) && capturesBind?.Contains(br.CaptureName) != true
                    && !BindsOutsideMatch(fn, br.CaptureName))
                    bound.Remove(br.CaptureName);
        foreach (var tr in TypeInference.WalkStatements(fn.Body).OfType<TryStmt>())
            for (int h = 0; h < tr.Handlers.Count; h++)
                if (tr.BoundName(h) is { Length: > 0 } exc) bound.Add(exc);
        foreach (var w in TypeInference.WalkExpressions(new List<Statement> { fn.Body })
                     .SelectMany(TypeInference.WalkExpressionTree).OfType<WalrusExpr>())
            bound.Add(w.VarName);
        var declared = new HashSet<string>();
        CollectGlobalDeclarations(fn.Body, declared);
        return bound
            .Where(n => !declared.Contains(n) && moduleGlobals.Contains(n) && fn.Params.All(p => p.Name != n))
            .Select(n => (Read: FirstUseOfNameIfRead(fn.Body, n, out bool loop), InLoop: loop))
            .Where(r => r.Read != null).OrderBy(r => r.Read!.Line)
            .Select(r => ((VariableExpr Read, bool InLoop)?)(r.Read!, r.InLoop)).FirstOrDefault();
    }

    private static bool BindsOutsideMatch(FunctionDef fn, string name) =>
        TypeInference.WalkStatements(fn.Body).Any(st => st is not MatchStmt && BindsName(st, name));

    /// <summary>
    /// The same rule for every function that is not the entry file's `def main()` (which is
    /// checked where its body is spliced): an ordinary function, a method, a function of an
    /// imported module.
    /// </summary>
    private void RefuseReadBeforeLocalBinding(ProgramNode mainAst,
                                              IReadOnlyDictionary<string, ProgramNode> importedModules)
    {
        foreach (var (module, ast) in importedModules.Select(kv => (kv.Key, kv.Value))
                                          .Prepend((null!, mainAst)))
        {
            if (!facts.ModuleGlobalNames.TryGetValue(ast, out var names)) continue;
            foreach (var fn in ast.Functions.Concat(TypeInference.ClassMethods(ast)))
            {
                if (module == null && fn.Name == "main") continue;
                if (FirstReadBeforeLocalBinding(fn, names) is not { } found) continue;
                var (read, inLoop) = found;
                currentStmtLine = read.Line;
                throw InModule(module, UserError(UnboundLocalMessage(read.Name, fn.Name, inLoop, module), read));
            }
        }
    }
}
