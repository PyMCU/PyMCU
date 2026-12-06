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
            ? $"'{name}' is read in {where} on the first pass of a loop, before any assignment to it, and it is "
              + $"assigned later in {where}. In Python it is a local of {function}, so that read raises "
              + $"UnboundLocalError. Assign '{name}' before the loop, or if the module-level variable is the "
              + $"one meant, declare `global {name}` at the top of {function}."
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
        foreach (var w in AstNodes(fn.Body, descendIntoFunctions: false).OfType<WalrusExpr>())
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
    /// <summary>
    /// A name a loop reads under a condition above the assignment further down the same loop body
    /// (`if not first: use(prev)` before `prev = n`) is legal Python: the second pass reads what the
    /// first bound. The compiler makes a local where its first assignment is lowered, which is below
    /// that read, so such a name is given its slot first: `name = 0` at the top of the function. Python
    /// would raise where the guard lets the read run before any assignment; here that read sees 0.
    /// </summary>
    private static void HoistLoopCarriedLocals(ProgramNode mainAst, IReadOnlyDictionary<string, ProgramNode> modules)
    {
        foreach (var ast in modules.Values.Prepend(mainAst))
            foreach (var fn in ast.Functions.Concat(TypeInference.ClassMethods(ast)))
            {
                if (!TypeInference.WalkStatements(fn.Body).Any(st => st is WhileStmt or ForStmt)) continue;
                var bound = new HashSet<string>();
                CollectAssignedNames(fn.Body, bound, intoNestedDefs: false);
                var declared = new HashSet<string>();
                CollectGlobalDeclarations(fn.Body, declared);
                foreach (var name in bound.Where(n => !declared.Contains(n) && fn.Params.All(p => p.Name != n))
                             .OrderBy(n => n, StringComparer.Ordinal).ToList())
                    if (FirstUseOfNameIfRead(fn.Body, name, out _, out bool guarded) == null && guarded)
                        fn.Body.Statements.Insert(0, new AssignStmt(new VariableExpr(name), new IntegerLiteral(0))
                            { Line = fn.Line, Column = fn.Column });
            }
    }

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

    // ----- a class spelled like a module --------------------------------------------------

    /// <summary>
    /// Every identifier that <paramref name="stmts"/> can name: variables, attributes, call
    /// keywords, annotation and exception names. Names a definition introduces (a function or a
    /// class) go to <paramref name="defined"/> instead. False when a node of a kind not listed is
    /// met, because then the answer is incomplete.
    /// </summary>
    private static bool CollectMentionedNames(IEnumerable<Statement?> stmts, HashSet<string> into,
                                              HashSet<string> defined)
    {
        bool complete = true;
        void Tok(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            int start = -1;
            for (int i = 0; i <= text.Length; i++)
            {
                bool word = i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_');
                if (word && start < 0) start = i;
                else if (!word && start >= 0) { into.Add(text[start..i]); start = -1; }
            }
        }
        void Many(IEnumerable<Expression?>? es) { if (es != null) foreach (var e in es) E(e); }
        void E(Expression? e)
        {
            switch (e)
            {
                case null: case IntegerLiteral: case FloatLiteral: case BooleanLiteral:
                case NoneLiteral: case StringLiteral: break;
                case DictExpr d: foreach (var (k, v) in d.Entries) { E(k); E(v); } break;
                case SetExpr se: Many(se.Elements); break;
                case ListExpr le: Many(le.Elements); break;
                case TupleExpr te: Many(te.Elements); break;
                case FStringExpr fs: foreach (var p in fs.Parts) { E(p.Expr); Tok(p.Text); Tok(p.FormatSpec); } break;
                case VariableExpr v: into.Add(v.Name); break;
                case SliceExpr sl: E(sl.Start); E(sl.Stop); E(sl.Step); break;
                case IndexExpr ix: E(ix.Target); E(ix.Index); break;
                case ListCompExpr lc:
                    E(lc.Element); Tok(lc.VarName); E(lc.Iterable); Tok(lc.Var2Name); E(lc.Iterable2); E(lc.Filter);
                    break;
                case GeneratorExpr ge:
                    E(ge.Element); Tok(ge.VarName); E(ge.Iterable); Tok(ge.Var2Name); E(ge.Iterable2); E(ge.Filter);
                    break;
                case MemberAccessExpr m: E(m.Object); into.Add(m.Member); break;
                case CallExpr c: E(c.Callee); Many(c.Args); break;
                case StarArgExpr sa: E(sa.Value); break;
                case DoubleStarArgExpr da: E(da.Value); break;
                case KeywordArgExpr kw: into.Add(kw.Key); E(kw.Value); break;
                case BinaryExpr b: E(b.Left); E(b.Right); break;
                case UnaryExpr u: E(u.Operand); break;
                case YieldExpr y: E(y.Value); break;
                case AwaitExpr aw: E(aw.Operand); break;
                case WalrusExpr w: into.Add(w.VarName); E(w.Value); break;
                case TernaryExpr t: E(t.Condition); E(t.TrueVal); E(t.FalseVal); break;
                case LambdaExpr l:
                    foreach (var p in l.Params) { into.Add(p.Name); Tok(p.Type); E(p.DefaultValue); }
                    E(l.Body);
                    break;
                default: complete = false; break;
            }
        }
        void Block(IEnumerable<Statement?>? list) { if (list != null) foreach (var st in list) S(st); }
        void S(Statement? st)
        {
            switch (st)
            {
                case null: case BreakStmt: case ContinueStmt: case PassStmt: break;
                case Frontend.Block b: Block(b.Statements); break;
                case ClassDef cd:
                    defined.Add(cd.Name); foreach (var bs in cd.Bases) Tok(bs);
                    S(cd.Body);
                    break;
                case FunctionDef fd:
                    defined.Add(fd.Name);
                    foreach (var p in fd.Params) { into.Add(p.Name); Tok(p.Type); E(p.DefaultValue); }
                    Tok(fd.ReturnType);
                    if (fd.ReturnMembers != null) foreach (var rm in fd.ReturnMembers) Tok(rm);
                    S(fd.Body);
                    break;
                case VarDecl vd: into.Add(vd.Name); Tok(vd.VarType); E(vd.Init); break;
                case AnnAssign aa: into.Add(aa.Target); Tok(aa.Annotation); E(aa.Value); break;
                case AssignStmt a: E(a.Target); E(a.Value); Tok(a.AnnotatedType); break;
                case AugAssignStmt ag: E(ag.Target); E(ag.Value); break;
                case ReturnStmt r: E(r.Value); break;
                case IfStmt i:
                    E(i.Condition); S(i.ThenBranch);
                    foreach (var (c, eb) in i.ElifBranches) { E(c); S(eb); }
                    S(i.ElseBranch);
                    break;
                case MatchStmt m:
                    E(m.Target);
                    foreach (var br in m.Branches) { E(br.Pattern); E(br.Guard); Tok(br.CaptureName); S(br.Body); }
                    break;
                case WhileStmt w: E(w.Condition); S(w.Body); break;
                case ForStmt f:
                    Tok(f.VarName); Tok(f.Var2Name);
                    E(f.RangeStart); E(f.RangeStop); E(f.RangeStep); E(f.Iterable); S(f.Body);
                    break;
                case TupleUnpackStmt tu: foreach (var t in tu.Targets) Tok(t); E(tu.Value); break;
                case ExprStmt es: E(es.Expr); break;
                case GlobalStmt g: foreach (var n in g.Names) into.Add(n); break;
                case NonlocalStmt nl: foreach (var n in nl.Names) into.Add(n); break;
                case WithStmt wi: E(wi.ContextExpr); Tok(wi.AsName); S(wi.Body); break;
                case AssertStmt asr: E(asr.Condition); Tok(asr.Message); break;
                case RaiseStmt rs: Tok(rs.ErrorType); Tok(rs.Message); Tok(rs.MessageName); E(rs.MessageExpr); break;
                case TryStmt t:
                    Block(t.Body);
                    foreach (var (exn, handler) in t.Handlers) { Tok(exn); Block(handler); }
                    foreach (var hn in t.HandlerNames) Tok(hn);
                    Block(t.Finally); Block(t.ElseBody);
                    break;
                case ImportStmt im:
                    Tok(im.ModuleName); Tok(im.ModuleAlias);
                    foreach (var sym in im.Symbols) Tok(sym);
                    foreach (var al in im.Aliases) { Tok(al.Key); Tok(al.Value); }
                    break;
                default: complete = false; break;
            }
        }
        Block(stmts);
        return complete;
    }

    /// <summary>
    /// A class's frame prefix is its module's prefix plus its name (`a_b_`: class b of module
    /// a), the spelling of module `a_b` too, and every key is built from that string. The two
    /// only get in each other's way where one of them names something the other names as well:
    /// a method of the class that reads a global of its module which module `a_b` also has (it
    /// would read a_b's), a method called like a function of a_b, a global of a_b a method
    /// writes. They are refused only then, naming the shared spellings. A class and a module
    /// that share a prefix and no name are left alone.
    /// </summary>
    private void RefuseClassSpelledAsModule(ProgramNode mainAst,
                                            IReadOnlyDictionary<string, ProgramNode> importedModules)
    {
        // The same module can be loaded under two spellings (`busio`, `pymcu.busio`): one prefix each.
        var modulesByPrefix = new Dictionary<string, ProgramNode>();
        foreach (var kv in importedModules) modulesByPrefix.TryAdd(kv.Key.Replace('.', '_') + "_", kv.Value);
        void Walk(string prefix, string? ownerModule, ProgramNode owner, IEnumerable<Statement> stmts)
        {
            foreach (var st in stmts)
            {
                if (st is not ClassDef cd) continue;
                string classPrefix = prefix + cd.Name + "_";
                if (modulesByPrefix.TryGetValue(classPrefix, out var module)
                    && SharedSpellings(cd, owner, module) is { } shared)
                {
                    string modName = classPrefix[..^1];
                    throw InModule(ownerModule, UserError(
                        $"class '{cd.Name}' of {(ownerModule == null ? "the entry file" : $"module '{ownerModule}'")} "
                        + $"and the module '{modName}' both file their members under '{classPrefix}...', and the "
                        + $"class uses {shared}, so PyMCU cannot tell which of the two it means (a PyMCU "
                        + "limitation; Python keeps them apart). Rename the class or the module "
                        + $"'{modName}'", cd));
                }
                if (cd.Body is Block b) Walk(classPrefix, ownerModule, owner, b.Statements);
            }
        }
        Walk("", null, mainAst, mainAst.GlobalStatements);
        foreach (var (name, ast) in importedModules)
            Walk(name.Replace('.', '_') + "_", name, ast, ast.GlobalStatements);
    }

    /// The spellings a class and a module of the same prefix both name, quoted; null when
    /// there are none.
    private string? SharedSpellings(ClassDef cls, ProgramNode owner, ProgramNode module)
    {
        // What the module can answer to: what it defines and binds, and what it reads.
        var moduleDefs = new HashSet<string>(module.Functions.Select(f => f.Name));
        var moduleReads = new HashSet<string>();
        var moduleDefined = new HashSet<string>();
        bool moduleComplete = CollectMentionedNames(
            module.GlobalStatements.Concat(module.Functions), moduleReads, moduleDefined);
        moduleDefs.UnionWith(moduleDefined);
        moduleDefs.UnionWith(module.Functions.Select(f => f.Name));
        if (facts.ModuleGlobalNames.TryGetValue(module, out var bound)) moduleDefs.UnionWith(bound);
        foreach (var imp in module.Imports)
        {
            moduleDefs.UnionWith(imp.Symbols);
            moduleDefs.UnionWith(imp.Aliases.Values);
            if (imp.ModuleAlias.Length > 0) moduleDefs.Add(imp.ModuleAlias);
        }
        foreach (var f in module.Functions) moduleDefs.Add(f.Name);

        // What the class defines (methods, nested classes, class attributes) and what its
        // methods name outside their own locals.
        var classDefs = new HashSet<string>();
        var classRefs = new HashSet<string>();
        bool classComplete = true;
        if (cls.Body is Block body)
            foreach (var member in body.Statements)
            {
                if (member is FunctionDef fn)
                {
                    classDefs.Add(fn.Name);
                    var mentioned = new HashSet<string>();
                    classComplete &= CollectMentionedNames(new Statement[] { fn.Body }, mentioned, new HashSet<string>());
                    var locals = fn.Params.Select(p => p.Name).ToHashSet();
                    CollectAssignedNames(fn.Body, locals, intoNestedDefs: false);
                    var declared = new HashSet<string>();
                    CollectGlobalDeclarations(fn.Body, declared);
                    classRefs.UnionWith(mentioned.Where(n => declared.Contains(n) || !locals.Contains(n)));
                }
                else
                {
                    var attrNames = new HashSet<string>();
                    var nested = new HashSet<string>();
                    classComplete &= CollectMentionedNames(new[] { member }, attrNames, nested);
                    classDefs.UnionWith(nested);
                    classDefs.UnionWith(attrNames);
                    classRefs.UnionWith(attrNames);
                }
            }

        // The module that owns the class: its globals are looked up under the class's prefix,
        // which is the spelled module's, so a method that reads one of them asks the wrong module.
        var ownerNames = new HashSet<string>(owner.Functions.Select(f => f.Name));
        if (facts.ModuleGlobalNames.TryGetValue(owner, out var ownerBound)) ownerNames.UnionWith(ownerBound);
        foreach (var st in owner.GlobalStatements)
            if (st is ClassDef oc) ownerNames.Add(oc.Name);
        foreach (var imp in owner.Imports)
        {
            ownerNames.UnionWith(imp.Symbols);
            ownerNames.UnionWith(imp.Aliases.Values);
            if (imp.ModuleAlias.Length > 0) ownerNames.Add(imp.ModuleAlias);
        }

        var shared = classRefs.Where(n => moduleDefs.Contains(n) || ownerNames.Contains(n))
            .Concat(classDefs.Where(n => moduleDefs.Contains(n) || moduleReads.Contains(n)))
            .Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (shared.Count > 0) return string.Join(", ", shared.Select(n => $"'{n}'"))
            + " (a name of the module that holds the class, or one the spelled module also has)";
        if (classComplete && moduleComplete) return null;
        return "names the compiler could not rule out";
    }

    // ----- an array that is bound to another array ----------------------------------------

    private static bool IsBytearrayCall(Expression? e) =>
        e is CallExpr { Callee: VariableExpr { Name: "bytearray" } };

    /// The module-level names of <paramref name="ast"/> bound to a `bytearray(...)`.
    private static HashSet<string> ModuleArrayNames(ProgramNode ast)
    {
        var names = new HashSet<string>();
        foreach (var st in TypeInference.WalkStatements(ast.GlobalStatements))
            switch (st)
            {
                case AssignStmt { Target: VariableExpr t } a when IsBytearrayCall(a.Value): names.Add(t.Name); break;
                case AnnAssign aa when IsBytearrayCall(aa.Value): names.Add(aa.Target); break;
                case VarDecl vd when IsBytearrayCall(vd.Init): names.Add(vd.Name); break;
            }
        return names;
    }

    /// <summary>
    /// An array has one storage for the whole program, chosen when the module that binds it is
    /// scanned. Three spellings give an array name a new meaning and are refused where they are
    /// written, because the name would then read the old storage (or a local one) everywhere:
    ///   `from ma import _buf` and then `_buf = ...` in the importing module (Python: ma's array
    ///     for the reads before it, the module's own after it);
    ///   `global _buf` in a function that then binds `_buf` (Python: rebinds the module's name);
    ///   `ma._buf = ...` from another module (Python: rebinds ma's name, which ma's own
    ///     functions then read).
    /// Writing into the array (`_buf[i] = v`), a function-local array of the same spelling and
    /// `from ma import _buf as other` followed by an array of the old spelling are all fine.
    /// </summary>
    private void RefuseRebindingAnImportedArray(ProgramNode mainAst,
                                                IReadOnlyDictionary<string, ProgramNode> importedModules)
    {
        var arraysOf = importedModules.ToDictionary(kv => kv.Key, kv => ModuleArrayNames(kv.Value));
        foreach (var (module, prog) in importedModules.Select(kv => (kv.Key, kv.Value)).Prepend((null!, mainAst)))
        {
            string where = module == null ? "" : $" in module '{module}'";
            // Names this module holds an array under: its own and the ones it imports by name.
            var own = ModuleArrayNames(prog);
            var imported = new Dictionary<string, string>();
            foreach (var imp in prog.Imports)
            {
                if (imp.InFunctionScope || !arraysOf.TryGetValue(imp.ModuleName, out var theirs)) continue;
                foreach (var sym in imp.Symbols)
                    if (theirs.Contains(sym))
                        imported[imp.Aliases.TryGetValue(sym, out var al) ? al : sym] = imp.ModuleName;
            }

            foreach (var st in TypeInference.WalkStatements(prog.GlobalStatements))
                foreach (var (local, from) in imported)
                    if (BindsName(st, local))
                        throw InModule(module, UserError($"'{local}' is imported from '{from}', where it is an array, and bound "
                            + $"again here{where}. In Python the reads above this line see {from}'s array and "
                            + "the ones below see the new value; PyMCU files one array per name for the whole "
                            + "module, so it cannot tell them apart (a PyMCU limitation). Bind the new value "
                            + $"under another name, or write into the array by index (`{local}[0] = v`)", st));

            var arrayNames = own.Union(imported.Keys).ToHashSet();
            foreach (var fn in prog.Functions.Concat(TypeInference.ClassMethods(prog)))
            {
                var declared = new HashSet<string>();
                CollectGlobalDeclarations(fn.Body, declared);
                foreach (var st in TypeInference.WalkStatements(fn.Body))
                    foreach (var name in declared.Where(arrayNames.Contains))
                        if (BindsName(st, name))
                            throw InModule(module, UserError($"'{name}' is an array of {(module == null ? "this module" : $"module '{module}'")} and `global {name}` "
                                + $"makes {fn.Name}() bind it again. PyMCU arrays have fixed storage chosen when "
                                + "the program is compiled, so the new array would not be the one the rest of "
                                + "the module reads (a PyMCU limitation). Write into the array by index "
                                + $"(`{name}[i] = v`), or keep the new array under another name", st));
            }

            // `ma._buf = ...`, from anywhere in this module.
            var aliases = new Dictionary<string, string>();
            foreach (var i in prog.Imports.Where(i => i.Symbols.Count == 0 && arraysOf.ContainsKey(i.ModuleName)))
                aliases.TryAdd(i.ModuleAlias.Length > 0 ? i.ModuleAlias : i.ModuleName, i.ModuleName);
            if (aliases.Count == 0) continue;
            var all = TypeInference.WalkStatements(prog.GlobalStatements)
                .Concat(prog.Functions.Concat(TypeInference.ClassMethods(prog))
                    .SelectMany(f => TypeInference.WalkStatements(f.Body)));
            foreach (var st in all)
            {
                var target = st switch { AssignStmt a => a.Target, AugAssignStmt ag => ag.Target, _ => null };
                if (target is MemberAccessExpr { Object: VariableExpr { } o } m
                    && aliases.TryGetValue(o.Name, out var targetModule)
                    && arraysOf[targetModule].Contains(m.Member))
                    throw InModule(module, UserError($"'{o.Name}.{m.Member}' is an array of module '{targetModule}', and "
                        + $"assigning to it rebinds the name '{m.Member}' there. PyMCU arrays have fixed "
                        + "storage chosen when the program is compiled, so the functions of that module would "
                        + "keep reading the old one (a PyMCU limitation). Write into the array by index "
                        + $"(`{o.Name}.{m.Member}[i] = v`)", st));
            }
        }
    }
}
