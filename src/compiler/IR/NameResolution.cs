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

namespace PyMCU.IR;

/// <summary>
/// Name resolution, in OBSERVER mode. Decides, once and before anything is lowered, which
/// binding each simple name refers to, and derives the storage key from that binding plus the
/// expansion it is being read in. It writes nothing the compiler reads: the existing ladder
/// keeps deciding, and this pass only says where the two answers differ.
///
/// Enabled with PYMCU_RESOLVE_OBSERVE=1. Off, every entry point here returns immediately and
/// the build is byte- and stderr-identical to one compiled without it.
///
/// WHY a separate pass at all. The compiler has 381 sites in 167 methods that turn a source
/// name into a storage key, under eleven different spellings, through seven implementations of
/// the same scope qualification that do not agree with each other. A name written under one
/// spelling and read under another produces two slots and the second is never written; two
/// names that collapse to one spelling share a slot. Both are silent wrong code, and both are
/// the same missing fact: nobody decided what the name IS.
///
/// The factorization that makes one function enough:
///
///     storage key = KeyOf(binding, expansion instance)
///
/// The binding answers "which declaration does this name refer to", which does not depend on
/// the expansion. The expansion instance answers "which copy of that declaration's frame",
/// which does not depend on the name. The inline prefix stops being a string 195 sites paste
/// onto a name and becomes an argument of one function.
///
/// WHAT IT CLAIMS, deliberately narrow for this step: parameters, function locals, and module
/// globals. A field, a class, a function, a builtin, a compile-time sequence element and an
/// alias are all answered <c>null</c> (Unclaimed) and never compared.
///
/// The pass must run AFTER the AST transforms that rewrite bindings -- AsyncTransform,
/// NamedtupleTransform, LoopElseDesugar and the module-level splice into main -- because they
/// add and move the very statements that bind names. It runs immediately before the lowering
/// loop, which is the first point where all of them have happened.
/// </summary>
public sealed class NameResolution
{
    /// <summary>
    /// True when the ladder-versus-pass comparison is printed. The pass itself is built on
    /// every compilation, because the sites it already decides read it.
    /// </summary>
    public static bool Enabled
        => Environment.GetEnvironmentVariable("PYMCU_RESOLVE_OBSERVE") is "1";

    public enum Kind
    {
        /// A declared parameter of the scope.
        Param,
        /// A name the scope's body binds.
        Local,
        /// A name bound at a module's top level (including the entry file's, which the
        /// compiler splices into `main`).
        ModuleGlobal,
    }

    public sealed record Binding(Kind Kind, string Scope, string Bare, string File, int Line)
    {
        public override string ToString() => $"{Kind}:{Scope}.{Bare}";
    }

    /// <summary>One scope: a function body, or a module's top level.</summary>
    private sealed class Scope
    {
        public string Name = "";           // what the IR generator calls currentFunction
        public string ModulePrefix = "";
        public bool IsModuleLevel;
        public readonly Dictionary<string, Binding> Bound = new();
        public readonly HashSet<string> DeclaredGlobal = new();
        // The entry file's explicit `def main()`: a scope of its own whose body also carries
        // the statements spliced in from the module's top level.
        public bool IsUserMain;
        public bool IsSetter;
        public FunctionDef? Def;
    }

    // What the generator knows about an explicit `def main()` of the entry file: its body,
    // which statements of that body were spliced in from module level, and whether the
    // statement being lowered right now is one the user wrote there.
    private Block? userMainBody;
    private IReadOnlySet<Statement> splicedMain = new HashSet<Statement>();
    private Func<bool> inUserMainStmt = () => false;

    // True when the generator bound a key to another name's storage: a parameter to the
    // argument's own (a plain variable, an instance, a buffer), or a local to what it was
    // assigned (`r = pos` reads `pos`). KeyOf has no alias notion, so the pass declines.
    private Func<string, bool> isForwardedParam = _ => false;
    public void SetForwardedParam(Func<string, bool> forwarded) => isForwardedParam = forwarded;

    public void SetUserMain(Block body, IReadOnlySet<Statement> spliced, Func<bool> inUserStmt)
    {
        userMainBody = body;
        splicedMain = spliced;
        inUserMainStmt = inUserStmt;
    }

    // Keyed the way the IR generator spells currentFunction: modulePrefix + funcName.
    private readonly Dictionary<string, Scope> scopes = new();
    // Keyed modulePrefix + name, which is the spelling mutableGlobals uses.
    private readonly Dictionary<string, Binding> moduleGlobals = new();
    // Bare function name -> the scopes that spell it, so an inline prefix (which carries the
    // callee's BARE name) can be pointed at the callee's frame. A bare name several modules
    // define is ambiguous and the pass declines to answer rather than guess.
    private readonly Dictionary<string, List<Scope>> scopesByBareName = new();

    private readonly HashSet<string> reported = new();
    private readonly Dictionary<string, int> counters = new();

    public void Tally(string what) => Count(what);
    private void Count(string what) => counters[what] = counters.GetValueOrDefault(what) + 1;

    // ---- building -------------------------------------------------------------------------

    /// <summary>
    /// Registers a module's top-level bindings as that module's globals. The entry file and
    /// every imported module go through here before Build, because a module's top level is
    /// not always a function: only a module that needs one gets a __module_init, and the
    /// globals of the rest would otherwise be invisible to the pass.
    /// </summary>
    public void AddModuleLevel(string prefix, ProgramNode module,
                               IReadOnlySet<string>? nestedGlobals = null,
                               IEnumerable<string>? flattenedSlots = null)
    {
        nestedGlobalsByPrefix[prefix] = nestedGlobals;
        // The attribute initializers a class body schedules bind the flattened field slot
        // (`Box_value`) at the module's top level; they are not statements of the tree.
        foreach (var slot in flattenedSlots ?? Enumerable.Empty<string>())
            moduleGlobals.TryAdd(prefix + slot, new Binding(Kind.ModuleGlobal, prefix, slot, "", 0));
        var top = module.GlobalStatements.ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (var st in TypeInference.WalkStatements(module.GlobalStatements))
            foreach (var (name, line) in BoundNames(st))
            {
                if (string.IsNullOrEmpty(name) || name == "_") continue;
                if (IsNestedBinding(st, top.Contains(st)) && !IsNestedGlobal(prefix, name)) continue;
                moduleGlobals.TryAdd(prefix + name,
                    new Binding(Kind.ModuleGlobal, prefix, name, "", line));
            }
    }

    // The generator's rule (ProgramFacts.NestedModuleBindings): a name a module binds only
    // inside a block of its top level, or by a for/with/try/match at the top level, is a
    // module global only when a function reads it or declares it global. Otherwise it is a
    // local of the module-level scope (main, or the module's init function).
    private readonly Dictionary<string, IReadOnlySet<string>?> nestedGlobalsByPrefix = new();

    private static bool IsNestedBinding(Statement st, bool isTopLevel)
        => !isTopLevel || st is ForStmt or WithStmt or TryStmt or MatchStmt;

    // The module a frame's prefix belongs to: a method's prefix carries its class (`mb_Dev_`),
    // and a `global x` there names the MODULE's x, not a slot of the class.
    private string OwnerPrefix(string prefix)
    {
        string best = nestedGlobalsByPrefix.ContainsKey("") ? "" : prefix;
        foreach (var k in nestedGlobalsByPrefix.Keys)
            if (k.Length > best.Length && prefix.StartsWith(k, StringComparison.Ordinal)) best = k;
        return best;
    }

    private bool IsNestedGlobal(string prefix, string name)
        => !nestedGlobalsByPrefix.TryGetValue(prefix, out var set) || set == null
           || set.Contains(name);

    public void Build(IEnumerable<FunctionEntry> functions)
    {
        foreach (var entry in functions)
        {
            var scope = MakeScope(entry);
            if (scopes.ContainsKey(scope.Name)) continue;   // an overload set shares one name
            scopes[scope.Name] = scope;
            scopesByBareName.TryAdd(entry.Func.Name, new List<Scope>());
            scopesByBareName[entry.Func.Name].Add(scope);
        }
    }

    /// <summary>
    /// The frames of @inline callees, which are never compiled as functions of their own:
    /// each is filed by its bare name only, which is how an inline prefix names its callee.
    /// </summary>
    public void BuildInline(IEnumerable<FunctionEntry> inlineFunctions)
    {
        foreach (var entry in inlineFunctions)
        {
            var scope = MakeScope(entry);
            scopesByBareName.TryAdd(entry.Func.Name, new List<Scope>());
            scopesByBareName[entry.Func.Name].Add(scope);
        }
    }

    /// <summary>
    /// Every function a module defines, however the generator reaches it: a method expanded in
    /// place, a nested def, a property setter. An inline prefix names its callee by bare name,
    /// and a callee left out of the table made the whole prefix undecidable (or, worse, let the
    /// frames that were filed answer for a function that was not among them).
    /// </summary>
    public void BuildAllDefs(string modulePrefix, IEnumerable<Statement> top)
    {
        var found = new List<FunctionEntry>();
        void Walk(string prefix, IEnumerable<Statement> stmts)
        {
            foreach (var st in TypeInference.WalkStatements(stmts))
            {
                if (st is FunctionDef fd)
                {
                    // `main` and the init function are scopes of their own, filed by Build.
                    if (fd.Name is not ("main" or "__module_init"))
                        found.Add(new FunctionEntry { Func = fd, Prefix = prefix });
                    Walk(prefix, fd.Body.Statements);
                }
                else if (st is ClassDef { Body: Block cb } cd)
                    Walk(prefix + cd.Name + "_", cb.Statements);
            }
        }
        Walk(modulePrefix, top);
        BuildInline(found);
    }

    private Scope MakeScope(FunctionEntry entry)
    {
        string prefix = entry.Prefix ?? "";
            var scope = new Scope
            {
                Name = prefix + entry.Func.Name,
                ModulePrefix = prefix,
                IsSetter = entry.Func.IsPropertySetter,
                // `main` of the entry file IS the module's top level: the splice puts the
                // module-level statements in its body, and every read of a name bound there
                // resolves the bare global. The same is true of a module's __module_init.
                IsModuleLevel = entry.Func.Name == "__module_init"
                    || (prefix.Length == 0 && entry.Func.Name == "main" && userMainBody == null),
                IsUserMain = prefix.Length == 0 && entry.Func.Name == "main" && userMainBody != null
                    && ReferenceEquals(entry.Func.Body, userMainBody),
            };

            foreach (var p in entry.Func.Params)
                Record(scope, p.Name, Kind.Param, entry, entry.Func.Line);

            // `global x` in a body makes every write to x the MODULE's binding, so the
            // whole body is scanned for those first: a global declared below an assignment
            // still governs that assignment.
            // The statements spliced into an explicit main are the module's top level, whose
            // bindings AddModuleLevel already filed; only the user's own body binds main's.
            var allStmts = entry.Func.Body.Statements;
            var body = TypeInference.WalkStatements(allStmts).ToList();
            foreach (var st in body)
                if (st is GlobalStmt g)
                    foreach (var n in g.Names) scope.DeclaredGlobal.Add(n);
            foreach (var top in allStmts)
            {
                bool spliced = scope.IsUserMain && splicedMain.Contains(top);
                foreach (var st in TypeInference.WalkStatements(top))
                    foreach (var (name, line) in BoundNames(st))
                    {
                        if (spliced)
                        {
                            // Module-level code spliced into an explicit main: a global
                            // AddModuleLevel already filed, else a local of main.
                            if (!moduleGlobals.ContainsKey(prefix + name))
                                Record(scope, name, Kind.Local, entry, line);
                            continue;
                        }
                        bool asGlobal = !scope.IsModuleLevel
                            || !IsNestedBinding(st, ReferenceEquals(st, top))
                            || IsNestedGlobal(prefix, name);
                        Record(scope, name, Kind.Local, entry, line, asGlobal);
                    }
            }

        scope.Def = entry.Func;
        return scope;
    }

    private void Record(Scope scope, string name, Kind kind, FunctionEntry entry, int line,
                        bool asGlobal = true)
    {
        if (string.IsNullOrEmpty(name) || name == "_") return;
        if (scope.DeclaredGlobal.Contains(name))
        {
            // `global x` plus a binding makes x the MODULE's even when no module-level
            // statement binds it (the generator registers it the same way).
            if (kind != Kind.Param)
                moduleGlobals.TryAdd(OwnerPrefix(scope.ModulePrefix) + name,
                    new Binding(Kind.ModuleGlobal, OwnerPrefix(scope.ModulePrefix), name, entry.SourceFile, line));
            return;
        }

        if (scope.IsModuleLevel && !asGlobal)
        {
            scope.Bound.TryAdd(name, new Binding(kind, scope.Name, name, entry.SourceFile, line));
            return;
        }
        if (scope.IsModuleLevel)
        {
            string key = scope.ModulePrefix + name;
            moduleGlobals.TryAdd(key,
                new Binding(Kind.ModuleGlobal, scope.ModulePrefix, name, entry.SourceFile, line));
            return;
        }

        scope.Bound.TryAdd(name,
            new Binding(kind, scope.Name, name, entry.SourceFile, line));
    }

    /// The expressions a statement itself holds, not those of the statements nested in it.
    internal static IEnumerable<Expression> OwnExpressions(Statement st)
    {
        var list = new List<Expression?>();
        switch (st)
        {
            case ExprStmt e: list.Add(e.Expr); break;
            case AssignStmt a: list.Add(a.Value); list.Add(a.Target); break;
            case AugAssignStmt ag: list.Add(ag.Target); list.Add(ag.Value); break;
            case AnnAssign an: list.Add(an.Value); break;
            case VarDecl vd: list.Add(vd.Init); break;
            case TupleUnpackStmt tu: list.Add(tu.Value); break;
            case ReturnStmt r: list.Add(r.Value); break;
            case AssertStmt asr: list.Add(asr.Condition); break;
            case RaiseStmt rs: list.Add(rs.MessageExpr); break;
            case IfStmt i: list.Add(i.Condition); list.AddRange(i.ElifBranches.Select(b => (Expression?)b.Condition)); break;
            case WhileStmt w: list.Add(w.Condition); break;
            case ForStmt f: list.AddRange(new[] { f.RangeStart, f.RangeStop, f.RangeStep, f.Iterable }); break;
            case WithStmt ws: list.Add(ws.ContextExpr); break;
            case MatchStmt m: list.Add(m.Target); list.AddRange(m.Branches.Select(b => b.Guard)); break;
        }
        return list.Where(e => e != null).Select(e => e!);
    }

    /// The names a statement's own expressions bind with `:=`. A walrus binds in the scope the
    /// statement is in, a comprehension's included.
    internal static IEnumerable<string> WalrusTargets(Statement st)
        => OwnExpressions(st).SelectMany(e => IRGenerator.IRGenerator.AstNodes(e, descendIntoFunctions: false))
            .OfType<WalrusExpr>().Select(w => w.VarName);

    /// <summary>Every simple name a statement binds, with the line it binds it on.</summary>
    internal static IEnumerable<(string Name, int Line)> BoundNames(Statement st)
    {
        foreach (var w in WalrusTargets(st)) yield return (w, st.Line);
        switch (st)
        {
            case VarDecl vd:
                yield return (vd.Name, vd.Line);
                break;
            case AnnAssign an:
                yield return (an.Target, an.Line);
                break;
            case AssignStmt a when a.Target is VariableExpr av:
                yield return (av.Name, a.Line);
                break;
            case AugAssignStmt aug when aug.Target is VariableExpr augv:
                yield return (augv.Name, aug.Line);
                break;
            case TupleUnpackStmt tu:
                foreach (var t in tu.Targets) yield return (t, tu.Line);
                break;
            case ForStmt f:
                yield return (f.VarName, f.Line);
                if (!string.IsNullOrEmpty(f.Var2Name)) yield return (f.Var2Name, f.Line);
                break;
            case WithStmt w when !string.IsNullOrEmpty(w.AsName):
                yield return (w.AsName, w.Line);
                break;
            case TryStmt t2:
                for (int i = 0; i < t2.Handlers.Count; i++)
                    if (t2.BoundName(i) is { Length: > 0 } bound)
                        yield return (bound, t2.Line);
                break;
            case MatchStmt m:
                foreach (var branch in m.Branches)
                {
                    if (!string.IsNullOrEmpty(branch.CaptureName))
                        yield return (branch.CaptureName, m.Line);
                    // A class pattern's sub-patterns bind too: `case P(x=px)` binds px, and
                    // `case P(a, b)` binds a and b through __match_args__.
                    if (branch.Pattern is CallExpr pat)
                        foreach (var arg in pat.Args)
                        {
                            if (arg is KeywordArgExpr kw && kw.Value is VariableExpr kv)
                                yield return (kv.Name, m.Line);
                            else if (arg is VariableExpr pv)
                                yield return (pv.Name, m.Line);
                        }
                }
                break;
        }
    }

    // ---- resolving ------------------------------------------------------------------------

    /// <summary>The eleven spellings of 1.5 of the front-end report, named.</summary>
    public static string SpellingOf(string key, string modulePrefix, string function,
                                    string inlinePrefix)
    {
        // Order matters, and the reason is worth stating: the heuristic spellings (a sequence
        // element ends in a digit, a flattened field carries an underscore) match plenty of
        // ordinary names. The spellings a SCOPE produces are exact, so they are tested first
        // and the heuristics only ever see what is left.
        if (key.Length == 0) return "empty";
        if (inlinePrefix.Length > 0 && key.StartsWith(inlinePrefix, StringComparison.Ordinal))
            return "inline-prefix";
        if (key.StartsWith("__lam", StringComparison.Ordinal)) return "lambda-prefix";
        if (key.Contains('|')) return "class-member";
        if (function.Length > 0
            && key.StartsWith(function + ".", StringComparison.Ordinal)) return "function-qualified";
        if (modulePrefix.Length > 0
            && key.StartsWith(modulePrefix, StringComparison.Ordinal)) return "module-qualified";
        if (key.StartsWith("tmp_", StringComparison.Ordinal)) return "temporary";
        if (key.Contains("__") && char.IsDigit(key[^1])) return "sequence-element";
        if (key.Contains('.')) return "other-dotted";
        if (key.Contains('_')) return "flattened-field";
        return "bare";
    }

    /// <summary>
    /// The key <paramref name="bare"/> resolves to, or null when this pass does not claim the
    /// name (a field, a class, a function, a builtin, a compile-time binding).
    /// </summary>
    public string? Resolve(string modulePrefix, string function, string inlinePrefix, string bare)
        => ResolveCore(modulePrefix, function, inlinePrefix, bare);

    private string? ResolveCore(string modulePrefix, string function, string inlinePrefix, string bare)
    {
        // 1. The frame of the expansion being lowered. An @inline body is visited once per
        //    call site over the SAME AST nodes, so the binding is the callee's and the key
        //    is that binding plus this expansion instance.
        //    Under a prefix the CALLER's frame is never consulted: an expansion reads its own
        //    callee's frame, then globals. A callee this pass has no scope for (an @inline
        //    function has none yet, an ambiguous or unparsed prefix) could bind any name, so
        //    the pass declines rather than answer from the caller.
        if (inlinePrefix.Length > 0)
        {
            if (CalleeScopesOf(inlinePrefix, modulePrefix) is not { } callees) return null;
            int binding = callees.Count(c => c.Bound.ContainsKey(bare));
            int declaring = callees.Count(c => c.DeclaredGlobal.Contains(bare));
            if ((binding != 0 && binding != callees.Count)
                || (declaring != 0 && declaring != callees.Count))
            { Count("prefix-callee-disagree"); return null; }
            if (binding != 0)
                return isForwardedParam(inlinePrefix + bare) ? null : inlinePrefix + bare;
            // `global x` in the callee is the module's binding, whatever the expansion.
            if (declaring != 0) return OwnerPrefix(modulePrefix) + bare;
        }
        else if (function.Length > 0)
        {
            // A function with no scope here (an embedded runtime helper, a synthesized
            // function) has no frame this pass knows; answering from the entry module would
            // be a guess.
            if (!scopes.TryGetValue(function, out var own)) return null;
            // 2. The enclosing function's own frame.
            if (own.IsModuleLevel)
            {
                // "main" IS the module's top level, so a name bound there is the global.
                if (moduleGlobals.ContainsKey(own.ModulePrefix + bare))
                    return own.ModulePrefix + bare;
                // Bound only in a block nobody outside reads: a local of the module level.
                if (own.Bound.ContainsKey(bare)) return function + "." + bare;
            }
            else if (own.Bound.TryGetValue(bare, out var ob))
            {
                if (isForwardedParam(function + "." + bare)) return null;
                // A spliced module-level statement of an explicit main keeps the global; the
                // user's own statements bind main's local.
                if (own.IsUserMain && !inUserMainStmt() && moduleGlobals.ContainsKey(own.ModulePrefix + bare))
                    return own.ModulePrefix + bare;
                return function + "." + bare;
            }
            else if (own.DeclaredGlobal.Contains(bare))
            {
                return OwnerPrefix(own.ModulePrefix) + bare;
            }
        }

        // 3. A global of the module being lowered, then of the entry file. A method's prefix
        //    carries its class (`ma_Dev_`): its free names are the MODULE's (`ma_`), and the
        //    entry file's global of the same name is another binding. The class-qualified
        //    spelling is how a class BODY sees its own attributes, never a method.
        bool inBody = inlinePrefix.Length > 0
            || (function.Length > 0 && scopes.TryGetValue(function, out var fnScope) && !fnScope.IsModuleLevel);
        string owner = OwnerPrefix(modulePrefix);
        if ((!inBody || owner.Length == 0) && moduleGlobals.ContainsKey(modulePrefix + bare)) return modulePrefix + bare;
        if (moduleGlobals.ContainsKey(owner + bare)) return owner + bare;
        // The entry file's global is no module's: another module reaches it only through an
        // import, which the generator's ladder resolves to the exporter's own key.
        if (owner.Length == 0 && moduleGlobals.ContainsKey(bare)) return bare;

        return null;
    }

    /// <summary>
    /// The callee frame an inline prefix names. The dominant spelling is
    /// <c>inline&lt;N&gt;.&lt;callee&gt;.</c>; the three others the compiler also produces
    /// (the super-call form with underscores, the lambda form, the property-setter form) are
    /// counted and declined rather than guessed at.
    /// </summary>
    /// <summary>
    /// The frames an inline prefix names. The generator builds the prefix (Call.cs, Expr.cs,
    /// Assign.cs) with one of three grammars:
    ///   inline{depth}.{scope.}{callee}.           the dominant form: depth of the expansion
    ///                                              stack, the caller's function (omitted for
    ///                                              main and the module level), the callee's
    ///                                              FunctionDef.Name; dunder expansions too
    ///   inline{depth}.{scope.}{setter}__setter.   a property setter; the callee is {setter}
    ///   inline{depth}_{scope_}{callee}_           a super() call, joined by underscores,
    ///                                              which cannot be split from a name that
    ///                                              contains one: counted and declined
    /// The prefix repeats for every expansion at one depth and scope, so it names the callee
    /// and a copy of its frame, not a unique call site; the key is (binding, that prefix).
    /// The callee is found by its bare name among the filed frames, preferring the ones of the
    /// module being lowered. Several frames of one name (an overload set, same-named methods)
    /// answer when they agree on whether the name is bound, and decline when they do not.
    /// </summary>
    private List<Scope>? CalleeScopesOf(string inlinePrefix, string modulePrefix)
    {
        if (!inlinePrefix.StartsWith("inline", StringComparison.Ordinal)
            || !inlinePrefix.TrimEnd('.').Contains('.'))
        { Count(inlinePrefix.EndsWith('.') ? "prefix-unparsed" : "prefix-super-form"); return null; }
        string p = inlinePrefix.TrimEnd('.');
        string bare = p[(p.LastIndexOf('.') + 1)..];
        if (bare.EndsWith("__setter", StringComparison.Ordinal)) bare = bare[..^"__setter".Length];
        if (!scopesByBareName.TryGetValue(bare, out var all))
        {
            Count("prefix-callee-unknown");
            return null;
        }
        bool setter = p.EndsWith("__setter", StringComparison.Ordinal);
        var distinct = all.Where(sc => sc.IsSetter == setter)
                          .GroupBy(sc => (object?)sc.Def ?? sc, ReferenceEqualityComparer.Instance)
                          .Select(g => g.First()).ToList();
        if (distinct.Count == 0) { Count("prefix-callee-unknown"); return null; }
        var here = distinct.Where(sc => sc.ModulePrefix == modulePrefix).ToList();
        return here.Count > 0 ? here : distinct;
    }

    // ---- observing ------------------------------------------------------------------------

    /// <summary>
    /// The key for a site the pass decides, or null when it declines and the site keeps its
    /// own spelling. Answers and declines are counted per site kind, apart when under an
    /// inline prefix, the same way the observer counts them.
    /// </summary>
    public string? Decide(string site, string modulePrefix, string function, string inlinePrefix,
                          string bare)
    {
        string? key = Resolve(modulePrefix, function, inlinePrefix, bare);
        if (key != null) { Count("decided." + site); return key; }
        Count("declined." + site);
        if (inlinePrefix.Length > 0) Count("declined-inline." + site);
        return null;
    }

    /// <summary>
    /// Compare one decision of the ladder against this pass's. Records nothing when the pass
    /// does not claim the name, and reports each distinct (site, name, both answers) once.
    /// </summary>
    public void Observe(string site, string modulePrefix, string function, string inlinePrefix,
                        string bare, string ladderKey, string file, int line)
    {
        Count("observed");
        string? mine = Resolve(modulePrefix, function, inlinePrefix, bare);
        // Declines are counted per call site kind, and apart when under an inline prefix, so a
        // decline cannot hide a disagreement: the target is zero disagreements AND fewer declines.
        if (mine == null)
        {
            Count("unclaimed");
            Count("declined." + site);
            if (inlinePrefix.Length > 0) Count("declined-inline." + site);
            return;
        }
        Count("answered." + site);
        if (mine == ladderKey) { Count("agreed"); return; }

        Count("discrepancy");
        string ladderSpelling = SpellingOf(ladderKey, modulePrefix, function, inlinePrefix);
        string mineSpelling = SpellingOf(mine, modulePrefix, function, inlinePrefix);
        string signature = $"{site}|{bare}|{ladderKey}|{mine}";
        if (!reported.Add(signature)) return;

        Logger.Tool("resolve-observe",
            $"[{site}] {file}:{line}: '{bare}' ladder={ladderKey} ({ladderSpelling}) "
            + $"resolution={mine} ({mineSpelling}) "
            + $"scope=fn:{(function.Length == 0 ? "-" : function)} "
            + $"mod:{(modulePrefix.Length == 0 ? "-" : modulePrefix)} "
            + $"inline:{(inlinePrefix.Length == 0 ? "-" : inlinePrefix)}");
    }

    /// <summary>The run's totals, printed once at the end of IR generation.</summary>
    public void ReportTotals()
    {
        var parts = counters.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}");
        Logger.Tool("resolve-observe",
            $"[totals] scopes={scopes.Count} globals={moduleGlobals.Count} "
            + $"distinct={reported.Count} " + string.Join(" ", parts));
    }
}
