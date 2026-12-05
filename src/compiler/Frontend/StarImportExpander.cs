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

namespace PyMCU.Frontend;

/// <summary>
/// Turns `from m import *` into the explicit symbol list the rest of the compiler binds.
///
/// The star used to survive as the single literal symbol "*", which matched nothing, so the
/// import brought in no names at all and the failure surfaced one use site at a time as
/// "name ... is not defined", pointing away from the import that caused it.
///
/// The exported set is what the module DEFINES at top level -- functions, classes and
/// module-level variables -- or exactly `__all__` when the module declares one. Names the
/// module itself imported are re-exported only through `__all__`: binding them implicitly
/// would let a star import silently rebind a type intrinsic (`uint8`) that the importing
/// file had already bound to pymcu.types.
/// </summary>
public static class StarImportExpander
{
    public const string Star = "*";

    public static bool IsStar(ImportStmt imp) => imp.Symbols.Count == 1 && imp.Symbols[0] == Star;

    /// <summary>
    /// Replaces the star in <paramref name="imp"/> with the names <paramref name="module"/>
    /// exports. Idempotent: a node whose star has already been expanded is left alone.
    /// </summary>
    public static void Expand(ImportStmt imp, ProgramNode module, ProgramNode? importer = null)
    {
        if (!IsStar(imp)) return;

        imp.Symbols.Clear();
        // A name `__all__` lists that the module binds with `import x as q` is a module, not a
        // symbol to look up inside it: it comes through ModuleBindings instead.
        var moduleNames = ModuleBindings(module).Select(b => b.Alias).ToHashSet(StringComparer.Ordinal);
        imp.Symbols.AddRange(ExportedNames(module, includeImports: true, importer, imp.Line)
            .Where(n => !moduleNames.Contains(n)));
        imp.WasStarImport = true;
    }

    /// <summary>
    /// The plain `import x` / `import x as q` bindings of <paramref name="module"/> a star import
    /// of it carries, as CPython does: the name it binds (`q`, or `x`) and the module it stands
    /// for. A name with a leading underscore is private unless `__all__` lists it, and a module
    /// that declares `__all__` offers exactly that list. A dotted `import a.b` binds the package
    /// `a`, which is left out.
    /// </summary>
    public static List<(string Alias, string Module)> ModuleBindings(ProgramNode module)
    {
        var declared = DeclaredAll(module);
        var found = new List<(string Alias, string Module)>();
        foreach (var imp in module.Imports)
        {
            if (imp.Symbols.Count != 0 || imp.InFunctionScope || imp.IsOptional || imp.ModuleName == "pymcu.types"
                || imp.ModuleName == "pymcu.chips")
                continue;
            string alias = string.IsNullOrEmpty(imp.ModuleAlias) ? imp.ModuleName : imp.ModuleAlias;
            if (alias.Contains('.') || found.Any(f => f.Alias == alias)) continue;
            if (declared != null ? !declared.Contains(alias) : alias[0] == '_') continue;
            found.Add((alias, imp.ModuleName));
        }
        return found;
    }

    /// <summary>
    /// Adds what <paramref name="module"/> offers now to an already-expanded star. The first
    /// expansion ran on the module as loaded, before its compile-time branches were taken, so a
    /// name it imports inside one (`if __CHIP__.name == ...: from x import f`) was not offered yet.
    /// </summary>
    public static void Refresh(ImportStmt imp, ProgramNode module, ProgramNode? importer = null)
    {
        if (!imp.WasStarImport) return;
        foreach (var n in ExportedNames(module, includeImports: true, importer, imp.Line))
            if (!imp.Symbols.Contains(n)) imp.Symbols.Add(n);
    }

    /// <summary>
    /// The names `from module import *` binds, in source order and without duplicates.
    /// </summary>
    public static List<string> ExportedNames(ProgramNode module, bool includeImports = false, ProgramNode? importer = null, int afterLine = 0)
    {
        var declared = DeclaredAll(module);
        if (declared != null) return declared;

        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string? name)
        {
            // A leading underscore means private, which is what star import honours in Python
            // and what every module here relies on for its internal helpers.
            if (string.IsNullOrEmpty(name) || name[0] == '_') return;
            if (seen.Add(name)) names.Add(name);
        }

        foreach (var fn in module.Functions)
            Add(fn.Name);

        foreach (var stmt in module.GlobalStatements)
        {
            switch (stmt)
            {
                case ClassDef cls: Add(cls.Name); break;
                case FunctionDef fn: Add(fn.Name); break;
                case VarDecl decl: Add(decl.Name); break;
                case AnnAssign ann: Add(ann.Target); break;
                case AssignStmt { Target: VariableExpr v }: Add(v.Name); break;
            }
        }

        // A name the module imports is part of what it offers, as in Python, when the module is a
        // dispatcher whose surface IS what it imports (the PIC UART facades pick the chip's
        // entry points in a compile-time `if`). Only a `from` import of another module counts;
        // pymcu.types is left out, because its names are already bound to the same thing in
        // every file and re-binding them from here could only shadow the importer's own.
        foreach (var imp in includeImports ? module.Imports : new List<ImportStmt>())
        {
            if (imp.Symbols.Count == 0 || imp.ModuleName == "pymcu.types" || imp.ModuleName == "pymcu.chips")
                continue;
            foreach (var sym in imp.Symbols)
                if (sym != Star)
                {
                    string bound = imp.Aliases.TryGetValue(sym, out var alias) ? alias : sym;
                    // A name the module only re-exports is the importer's to redefine: in Python its
                    // own later `def` wins, and offering it here would collide with that definition.
                    if (importer == null || !DefinesAtTopLevel(importer, bound, afterLine)) Add(bound);
                }
        }

        return names;
    }

    // Only a binding written AFTER the star import line wins over it, as in Python; one written
    // before is rebound by the star, and the name stays offered so the importer's rebind-order
    // rule decides what happens to it.
    private static bool DefinesAtTopLevel(ProgramNode ast, string name, int afterLine) =>
        ast.Functions.Any(f => f.Name == name && f.Line > afterLine) || ast.GlobalStatements.Any(st => st.Line > afterLine && st switch
        {
            ClassDef c => c.Name == name,
            FunctionDef f => f.Name == name,
            AssignStmt { Target: VariableExpr v } => v.Name == name,
            AnnAssign a => a.Target == name,
            VarDecl d => d.Name == name,
            _ => false,
        });

    // `__all__ = ["a", "b"]` at module level. Honoured exactly, including underscore names
    // and names the module imported: an explicit export list is the module saying what its
    // surface is, which is the one case where re-exporting an imported name is deliberate.
    private static List<string>? DeclaredAll(ProgramNode module)
    {
        foreach (var stmt in module.GlobalStatements)
        {
            Expression? value = stmt switch
            {
                AssignStmt { Target: VariableExpr { Name: "__all__" } } a => a.Value,
                AnnAssign { Target: "__all__" } ann => ann.Value,
                VarDecl { Name: "__all__" } d => d.Init,
                _ => null,
            };

            if (value is not ListExpr list) continue;

            var names = new List<string>();
            foreach (var element in list.Elements)
                if (element is StringLiteral s && s.Value.Length > 0)
                    names.Add(s.Value);
            return names;
        }

        return null;
    }
}
