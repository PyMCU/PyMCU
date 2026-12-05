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
using PyMCU.Common.Abstractions;

namespace PyMCU.Frontend;

public class DependencyGraphBuilder(IModuleLoader moduleLoader) : IDependencyGraphBuilder
{
    private const int MaxQueueOperations = 5000;

    public DependencyGraph Build(ProgramNode root, string rootPath, CompilationContext context)
    {
        var graph = new DependencyGraph();
        var queue = new Queue<(ProgramNode Ast, string Path)>();
        var visitedModules = new HashSet<string>();
        var operations = 0;

        queue.Enqueue((root, rootPath));
        graph.AddNode(root);

        while (queue.Count > 0)
        {
            if (++operations > MaxQueueOperations)
                throw new CompilerError("ImportError",
                    "Dependency graph exceeded maximum size. Possible circular dependency.", 0, 0);

            var (currentAst, currentPath) = queue.Dequeue();

            // Collect imports from two sources:
            //   1. Top-level ImportStmt nodes already in Imports (unconditional).
            //   2. ImportStmt nodes inside compile-time if/match blocks in
            //      GlobalStatements (conditional — only the winning branch).
            // Both are needed so that chip-specific sub-modules referenced by
            // module-level `if __CHIP__.name == "..."` guards are loaded before
            // ConditionalCompilator runs and promotes the chosen imports.
            var allImports = currentAst.Imports
                .Concat(ConditionalImportExtractor.Extract(currentAst, context.DeviceConfig))
                .ToList();

            // A worklist rather than a foreach: rewriting `from <package> import <submodule>`
            // appends the submodule's own import, and it has to be loaded in this same pass.
            for (int impIndex = 0; impIndex < allImports.Count; ++impIndex)
            {
                var imp = allImports[impIndex];
                if (BuiltinModuleNames.IsBuiltin(imp.ModuleName)) continue;

                ProgramNode importedAst;
                string importedPath;
                try
                {
                    importedAst  = moduleLoader.LoadModule(imp.ModuleName, currentPath, context, imp.Symbols);
                    importedPath = moduleLoader.ResolveModulePath(imp.ModuleName, currentPath, context, imp.Symbols);
                }
                catch (CompilerError) when (imp.IsOptional)
                {
                    // An import written inside a `try` that catches ImportError (#351). The
                    // module not being there is the case the handler exists for, so the build
                    // continues instead of stopping -- and the try is recorded as having taken
                    // its HANDLER, so the fallback the program wrote is the branch compiled.
                    // An UNCONDITIONAL import of the same missing module still stops, below.
                    imp.OptionalLoadFailed = true;
                    // The handler's imports are now the branch that runs, so they are loaded
                    // in this same pass. Without this they reached the compiler only after the
                    // graph was built, where a module that is missing too has no import
                    // statement to be reported against: `adafruit_framebuf`, the CircuitPython
                    // half of adafruit_ssd1306's framebuf fallback, came out at line 0 of the
                    // entry file.
                    allImports.AddRange(imp.FallbackImports);
                    continue;
                }
                catch (CompilerError e) when (e.File == null)
                {
                    // The loader knows what failed; only the caller knows WHERE it was
                    // written. A failed import in a module used to be printed against the
                    // entry file's line 1, a line that does not mention the module named.
                    throw new CompilerError(e.TypeName, e.Message,
                        imp.Line > 0 ? imp.Line : 1, imp.Column) { File = currentPath };
                }

                // `from m import *`: replace the star with the names m exports, now that m's
                // AST is in hand. Everything downstream binds a symbol LIST, so a star left
                // in place imported nothing at all.
                bool wasStar = StarImportExpander.IsStar(imp);
                StarImportExpander.Expand(imp, importedAst, currentAst);
                // The star carries the module's own `import x as q` bindings too: the importer
                // gets the same `import` statements, so `q.X` resolves through its own imports.
                if (wasStar)
                    foreach (var (alias, target) in StarImportExpander.ModuleBindings(importedAst))
                    {
                        var carried = new ImportStmt(target, new List<string>(), 0)
                        {
                            ModuleAlias = alias == target ? "" : alias,
                            Line = imp.Line,
                            Column = imp.Column,
                            InFunctionScope = imp.InFunctionScope,
                        };
                        currentAst.Imports.Add(carried);
                        allImports.Add(carried);
                    }

                // `from <package> import <submodule>` -- the first line of every Adafruit
                // guide, and the layout those packages exist for. Only the names of the
                // package's own __init__.py could be imported from it, so `servo`, a module
                // of adafruit_motor, was refused as a name the package does not define
                // (#323). A name the package does not bind but DOES have a file for is that
                // file: the import is rewritten to `import <package>.<submodule> as <name>`,
                // which is what Python binds too.
                foreach (var extra in RewriteSubmoduleImports(imp, importedAst, currentAst, currentPath, context))
                    allImports.Add(extra);

                // An optional import whose module IS here (#351). Copied up into the module's
                // own import list so the names it binds are in scope at the call site, which
                // is where the try body's import was invisible: the module compiled and
                // `PulseIn(echo_pin)` was still an undefined function.
                //
                // Done HERE and not in ConditionalCompilator because this is the one place
                // that knows the load SUCCEEDED. Promoting it earlier meant promoting it
                // blind, and an optional import of a module that really is absent -- the case
                // the handler exists for -- was then loaded again by a later pass and failed.
                if (imp.IsOptional && !currentAst.Imports.Contains(imp))
                    currentAst.Imports.Add(imp);

                // A module that imports ITSELF is a no-op in Python: the name is already in
                // sys.modules, partially initialised, and the statement binds what is there.
                // A package writing its own absolute name -- `from pkg import sub` inside
                // pkg/__init__.py, the spelling a package uses to re-export its submodules --
                // produced a self-edge whose in-degree never fell to zero, and the whole build
                // stopped with "Cyclic dependency detected" on a layout CPython runs. The
                // submodule rewrite above still adds the real pkg.sub -> pkg edge.
                if (!ReferenceEquals(importedAst, currentAst))
                    graph.AddDependencyEdge(importedAst, currentAst);

                if (visitedModules.Add(imp.ModuleName))
                    queue.Enqueue((importedAst, importedPath));
            }
        }

        return graph;
    }

    /// <summary>
    /// Turns each `from P import S` whose S is a SUBMODULE of P rather than a name P binds
    /// into `import P.S as S`, and returns the imports that adds. A name P does bind, a name
    /// with no file behind it, and a star are all left alone -- the first is an ordinary
    /// import and the other two are ImportedNameCheck's to report.
    /// </summary>
    private IEnumerable<ImportStmt> RewriteSubmoduleImports(
        ImportStmt imp, ProgramNode importedAst, ProgramNode currentAst,
        string currentPath, CompilationContext context)
    {
        if (imp.Symbols.Count == 0) yield break;
        if (imp.WasStarImport) yield break;

        // Null means the module's bindings cannot be known (a star it never expanded, or a
        // module-level CompileError). Asking nothing is the same answer the name check gives.
        // A package that writes its own absolute name -- `from pkg import sub` inside
        // pkg/__init__.py -- reads its own bindings here, and this very statement is one of
        // them. The name then looked bound and the submodule beside it was never loaded, so
        // `pkg.sub.f()` came out as an unknown member of pkg. A binding cannot be its own
        // reason, so this statement is left out of the question it is asking.
        var bound = ImportedNameCheck.BoundNames(
            importedAst, ReferenceEquals(importedAst, currentAst) ? imp : null);
        if (bound == null) yield break;

        foreach (var sym in imp.Symbols.ToList())
        {
            if (sym == StarImportExpander.Star || bound.Contains(sym)) continue;

            string sub = imp.ModuleName + "." + sym;
            try
            {
                moduleLoader.ResolveModulePath(sub, currentPath, context);
            }
            catch
            {
                continue;   // no file behind the name: not a submodule
            }

            string local = imp.Aliases.TryGetValue(sym, out var alias) ? alias : sym;
            imp.Symbols.Remove(sym);
            imp.Aliases.Remove(sym);

            var rewritten = new ImportStmt(sub, new List<string>(), imp.RelativeLevel)
            {
                ModuleAlias = local,
                Line = imp.Line,
                Column = imp.Column,
                InFunctionScope = imp.InFunctionScope,
            };
            currentAst.Imports.Add(rewritten);
            yield return rewritten;
        }
    }
}

