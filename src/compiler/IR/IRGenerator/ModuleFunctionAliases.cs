using PyMCU.Common;
using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    /// The module-level names bound once to one of the same file's functions (`cb = h2`), keyed by
    /// the file's prefix plus the name, valued by the function's emitted name. A call through
    /// the name from any function of that file is a direct call of the function.
    private readonly Dictionary<string, string> moduleFnAliases = new();

    /// The function a name stands for where it is used as a call target or as a value (an argument
    /// for a Callable parameter, a `compile_isr` handler, `funcref`): the function a frame bound it
    /// to (`f = a`), the one its module bound it to at its top level (`cb = h2`), the one an
    /// import brought, else the name's own function. A name that a frame binds some other way is
    /// not an alias of anything.
    private string ResolveFunctionName(string name)
    {
        string fnAliasKey = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : name);
        return loopFunctionAliases.TryGetValue(fnAliasKey, out var boundFn)
            ? boundFn
            : ModuleFnAlias(name) is { } moduleBoundFn
              && ShadowingFrameKey(name) == null && !LocalScopeBinds(name)
                ? moduleBoundFn
                : ImportedModuleFnAlias(name) is { } importedBoundFn
                  && ShadowingFrameKey(name) == null && !LocalScopeBinds(name)
                    ? importedBoundFn
                    : ResolveCallee(name);
    }

    /// The module-level names bound to a function that something rebinds while the program runs
    /// (`global cb; cb = h2` in a def, or `ma.cb = h2` from another module), keyed like
    /// <see cref="moduleFnAliases"/>, with every function the name can hold. Such a name is a
    /// function-pointer slot and a call through it is an indirect call; a name bound once stays a
    /// compile-time alias and a direct call.
    private readonly Dictionary<string, List<(FunctionDef Def, string Emitted, Statement At)>> moduleFnDispatch = new();

    /// The slot key of the module global <paramref name="name"/> when it is a function-pointer slot
    /// in the frame being lowered (a name a frame binds some other way is not one).
    private string? DispatchSlotOf(string name) =>
        moduleFnDispatch.Count > 0 && ModuleScopedKey(name, moduleFnDispatch.ContainsKey) is { } key
        && ShadowingFrameKey(name) == null && !LocalScopeBinds(name) ? key : null;

    /// The function the module-level name binds in the module being lowered. The module prefix of a
    /// method carries a class segment, so each leading segment is tried.
    private string? ModuleFnAlias(string name) =>
        moduleFnAliases.Count > 0 && ModuleScopedKey(name, moduleFnAliases.ContainsKey) is { } key
            ? moduleFnAliases[key] : null;

    /// The module-level names the file binds to a function in one arm of an `if` whose condition
    /// is not known at compile time, keyed like <see cref="moduleFnAliases"/>.
    private readonly HashSet<string> moduleFnAliasesByRuntimeCondition = new();

    /// The key (module prefix plus name) <paramref name="has"/> accepts for a module-level name of the
    /// module being lowered, or null. The prefix of a method carries a class segment, so each
    /// leading segment is tried.
    private string? ModuleScopedKey(string name, Func<string, bool> has)
    {
        for (string pfx = currentModulePrefix; ; )
        {
            if (has(pfx + name)) return pfx + name;
            int cut = pfx.Length > 1 ? pfx.LastIndexOf('_', pfx.Length - 2) : -1;
            if (cut < 0) break;
            pfx = pfx[..(cut + 1)];
        }
        // Not inside an imported module: the entry file's own binding (a class segment may precede).
        return importedModuleAsts.Keys.Any(k => currentModulePrefix.StartsWith(k.Replace('.', '_') + "_", StringComparison.Ordinal))
            ? null : has(name) ? name : null;
    }

    /// The function a name this file imported with `from m import name` stands for, when `name`
    /// is bound to one of m's functions at m's top level (`cb = h2`).
    private string? ImportedModuleFnAlias(string name) =>
        moduleFnAliases.Count > 0 && TryImportedAlias(name, out var mod) && mod != null
        && moduleFnAliases.TryGetValue(mod.Replace('.', '_') + "_" + AliasOriginal(name), out var fn) ? fn : null;

    /// The statements a module's top level runs, with an `if` whose condition is known at compile
    /// time replaced by the arm that is taken. An `if` that is not known is kept whole.
    private static IEnumerable<Statement> TopLevelStatements(IEnumerable<Statement> body, Func<Expression, bool?> fold)
    {
        foreach (var st in body)
        {
            if (st is not IfStmt iff) { yield return st; continue; }
            Statement? taken = null;
            bool known = true;
            foreach (var (cond, arm) in iff.ElifBranches.Prepend((iff.Condition, iff.ThenBranch)))
            {
                if (fold(cond) is not { } c) { known = false; break; }
                if (c) { taken = arm; break; }
            }
            if (!known) { yield return st; continue; }
            taken ??= iff.ElseBranch;
            if (taken == null) continue;
            IEnumerable<Statement> takenBody = taken is Block b ? b.Statements : new[] { taken };
            foreach (var inner in TopLevelStatements(takenBody, fold)) yield return inner;
        }
    }

    /// A condition built from integer and boolean literals and from module names assigned one
    /// such literal exactly once (never through `global`), with comparisons, `not`, `and`, `or`.
    private static bool? FoldModuleCondition(Expression e, IReadOnlyDictionary<string, int> consts)
    {
        int? V(Expression x) => x switch
        {
            IntegerLiteral i => i.Value,
            BooleanLiteral b => b.Value ? 1 : 0,
            VariableExpr v when consts.TryGetValue(v.Name, out var cv) => cv,
            _ => null,
        };
        switch (e)
        {
            case UnaryExpr { Op: Frontend.UnaryOp.Not } u:
                return FoldModuleCondition(u.Operand, consts) is { } n ? !n : null;
            case BinaryExpr { Op: Frontend.BinaryOp.And } a:
                return FoldModuleCondition(a.Left, consts) is { } l && FoldModuleCondition(a.Right, consts) is { } r ? l && r : null;
            case BinaryExpr { Op: Frontend.BinaryOp.Or } o:
                return FoldModuleCondition(o.Left, consts) is { } l2 && FoldModuleCondition(o.Right, consts) is { } r2 ? l2 || r2 : null;
            case BinaryExpr bin when V(bin.Left) is { } x && V(bin.Right) is { } y:
                return bin.Op switch
                {
                    Frontend.BinaryOp.Equal => x == y,
                    Frontend.BinaryOp.NotEqual => x != y,
                    Frontend.BinaryOp.Less => x < y,
                    Frontend.BinaryOp.Greater => x > y,
                    Frontend.BinaryOp.LessEq => x <= y,
                    Frontend.BinaryOp.GreaterEq => x >= y,
                    _ => null,
                };
            default: return V(e) is { } v ? v != 0 : null;
        }
    }

    /// <summary>
    /// `cb = h2` at a module's top level binds the NAME to a function at compile time (see the
    /// alias branch of VisitAssign). The binding was filed under the frame that lowered it, so a
    /// call from another function found no function and was refused as "not callable", and a
    /// `global cb` assignment in a function re-pointed nothing a call ever read, so the call went
    /// to the first binding in silence. Here the binding is found up front: calls resolve it
    /// everywhere, and a rebinding through `global` is refused by name, the way a rebinding at
    /// module level is. Runs on the tree the parser left, like PromoteStoredModuleLists.
    /// </summary>
    private void CollectModuleFunctionAliases(ProgramNode mainAst, IReadOnlyDictionary<string, ProgramNode> modules)
    {
        moduleFnAliases.Clear();
        moduleFnAliasesByRuntimeCondition.Clear();
        moduleFnDispatch.Clear();
        var files = modules.Select(kv => (Key: kv.Key, Ast: kv.Value)).Append((Key: "", Ast: mainAst));
        foreach (var (key, ast) in files)
        {
            string prefix = key.Length == 0 ? "" : key.Replace('.', '_') + "_";
            var binds = new Dictionary<string, int>();
            void Bind(string n) => binds[n] = binds.GetValueOrDefault(n) + 1;
            // A name assigned one literal at the top level and written nowhere else is a constant
            // a condition may read; `global` in any def takes it out.
            var written = new HashSet<string>(AllDefs(ast).SelectMany(fn =>
                TypeInference.WalkStatements(fn.Body.Statements).OfType<GlobalStmt>().SelectMany(g => g.Names)));
            var consts = new Dictionary<string, int>();
            var constCount = new Dictionary<string, int>();
            foreach (var st in TypeInference.WalkStatements(ast.GlobalStatements))
                if (st is AssignStmt { Target: VariableExpr cv } ca)
                {
                    constCount[cv.Name] = constCount.GetValueOrDefault(cv.Name) + 1;
                    if (ca.Value is IntegerLiteral or BooleanLiteral && !written.Contains(cv.Name))
                        consts[cv.Name] = ca.Value is IntegerLiteral il ? il.Value : ((BooleanLiteral)ca.Value).Value ? 1 : 0;
                }
            foreach (var n in consts.Keys.ToList()) if (constCount[n] != 1) consts.Remove(n);
            var topLevel = TopLevelStatements(ast.GlobalStatements, c => FoldModuleCondition(c, consts)).ToList();
            foreach (var st in topLevel)
                switch (st)
                {
                    case AssignStmt { Target: VariableExpr v }: Bind(v.Name); break;
                    case AugAssignStmt { Target: VariableExpr v }: Bind(v.Name); break;
                    case AnnAssign a: Bind(a.Target); break;
                    case VarDecl d: Bind(d.Name); break;
                    case TupleUnpackStmt u: foreach (var t in u.Targets) Bind(t); break;
                    case ForStmt f: Bind(f.VarName); break;
                    case ImportStmt: case ClassDef: break;
                    case IfStmt or WhileStmt or TryStmt or WithStmt:
                        foreach (var inner in TypeInference.WalkStatements(st))
                            if (inner is AssignStmt { Target: VariableExpr iv }) Bind(iv.Name);
                        break;
                }
            var fnNames = ast.Functions.GroupBy(f => f.Name).Where(g => g.Count() == 1).Select(g => g.Key).ToHashSet();
            var aliases = new Dictionary<string, string>();
            foreach (var st in topLevel.OfType<IfStmt>())
                foreach (var inner in TypeInference.WalkStatements(st))
                    if (inner is AssignStmt { Target: VariableExpr iv, Value: VariableExpr isv } && fnNames.Contains(isv.Name))
                        moduleFnAliasesByRuntimeCondition.Add(prefix + iv.Name);
            // `cb2 = cb` after `cb = h2` binds the same function: an alias of a name bound once to a
            // function is that function, resolved here so no call has to chase the chain.
            foreach (var st in topLevel)
                if (st is AssignStmt { Target: VariableExpr tv, Value: VariableExpr sv }
                    && binds.GetValueOrDefault(tv.Name) == 1
                    && (fnNames.Contains(sv.Name) || aliases.ContainsKey(sv.Name))
                    && !ast.Functions.Any(f => f.Name == tv.Name)
                    && !ast.GlobalStatements.OfType<ClassDef>().Any(c => c.Name == tv.Name))
                    aliases[tv.Name] = aliases.TryGetValue(sv.Name, out var viaAlias) ? viaAlias : sv.Name;
            // A name bound at the top level to something that is not a plain function (a lambda or a
            // method) and stored a function from a def: the store was dropped and the first binding kept.
            var nonPlain = topLevel.OfType<AssignStmt>()
                .Where(a => a.Target is VariableExpr tn && binds.GetValueOrDefault(tn.Name) == 1
                            && a.Value is LambdaExpr or MemberAccessExpr or NoneLiteral)
                .ToDictionary(a => ((VariableExpr)a.Target).Name,
                              a => a.Value is LambdaExpr ? "a lambda" : a.Value is NoneLiteral ? "None" : "a method or attribute");
            if (nonPlain.Count > 0)
                foreach (var fn in AllDefs(ast))
                {
                    var gl = TypeInference.WalkStatements(fn.Body.Statements).OfType<GlobalStmt>()
                        .SelectMany(g => g.Names).Where(nonPlain.ContainsKey).ToHashSet();
                    foreach (var st in TypeInference.WalkStatements(fn.Body.Statements))
                        if (st is AssignStmt { Target: VariableExpr gv, Value: VariableExpr gf }
                            && gl.Contains(gv.Name) && (fnNames.Contains(gf.Name) || aliases.ContainsKey(gf.Name)))
                            throw UserError(
                                $"'{gv.Name}' is bound to {nonPlain[gv.Name]} at the top level and is assigned the function "
                                + $"'{gf.Name}' here: a name rebound to a function at run time must start as a plain "
                                + "module-level function.", st);
                }
            if (aliases.Count == 0) continue;

            var dispatch = new Dictionary<string, List<(FunctionDef Def, string Emitted, Statement At)>>();
            FunctionDef? DefNamed(string fname) => ast.Functions.Count(f => f.Name == fname) == 1
                ? ast.Functions.First(f => f.Name == fname) : null;
            foreach (var fn in AllDefs(ast))
            {
                var globalsHere = TypeInference.WalkStatements(fn.Body.Statements).OfType<GlobalStmt>()
                    .SelectMany(g => g.Names).Where(aliases.ContainsKey).ToHashSet();
                if (globalsHere.Count == 0) continue;
                foreach (var st in TypeInference.WalkStatements(fn.Body.Statements))
                {
                    string? hit = st switch
                    {
                        AssignStmt { Target: VariableExpr v } when globalsHere.Contains(v.Name) => v.Name,
                        AugAssignStmt { Target: VariableExpr v } when globalsHere.Contains(v.Name) => v.Name,
                        AnnAssign a when globalsHere.Contains(a.Target) => a.Target,
                        TupleUnpackStmt u => u.Targets.FirstOrDefault(globalsHere.Contains),
                        ForStmt f when globalsHere.Contains(f.VarName) => f.VarName,
                        _ => null,
                    };
                    if (hit == null) continue;
                    // Only `name = <plain function>` makes the name a function-pointer slot; every other
                    // way of binding it from a def keeps the refusal.
                    if (st is AssignStmt { Value: VariableExpr stored }
                        && (aliases.TryGetValue(stored.Name, out var storedFn) ? storedFn : stored.Name) is { } storedName
                        && DefNamed(storedName) is { } storedDef)
                    {
                        RefuseUnstorableFunction(storedDef, hit, st);
                        if (!dispatch.TryGetValue(hit, out var sites))
                        {
                            dispatch[hit] = sites = new();
                            var first = DefNamed(aliases[hit])!;
                            RefuseUnstorableFunction(first, hit, st);
                            sites.Add((first, prefix + first.Name, st));
                        }
                        sites.Add((storedDef, prefix + storedDef.Name, st));
                        continue;
                    }
                    throw UserError(
                        $"'{hit}' is bound to the function '{aliases[hit]}' at compile time and is assigned here "
                        + "from a function with something other than the name of a plain module-level function "
                        + "(a method, a lambda, a value, or a different kind of binding). Only a plain "
                        + "module-level function can be stored in such a name.", st);
                }
            }
            foreach (var (n, sites) in dispatch)
            {
                RefuseIndirectCallsOnThisTarget(n, sites[1].At);
                aliases.Remove(n);
                moduleFnDispatch[prefix + n] = sites;
            }
            foreach (var (n, f) in aliases) moduleFnAliases[prefix + n] = prefix + f;
        }
        CollectCrossModuleFunctionStores(files.ToList());
        RefuseDivergentDispatchSignatures();
    }

    /// <summary>
    /// `import ma` / `import ma as q`, then `ma.cb = h2` (or `q.cb = h2`) where ma binds `cb` to a
    /// function: the name is a function-pointer slot, and `h2` is a plain function of the file that
    /// stores it. A `from ma import cb` would bind a copy at import that never follows the rebinding,
    /// so it is refused where written.
    /// </summary>
    private void CollectCrossModuleFunctionStores(List<(string Key, ProgramNode Ast)> files)
    {
        var emittedDef = new Dictionary<string, FunctionDef>();
        foreach (var (key, ast) in files)
        {
            string prefix = key.Length == 0 ? "" : key.Replace('.', '_') + "_";
            foreach (var g in ast.Functions.GroupBy(f => f.Name).Where(g => g.Count() == 1))
                emittedDef[prefix + g.Key] = g.First();
        }
        foreach (var (fkey, fast) in files)
        {
            string fprefix = fkey.Length == 0 ? "" : fkey.Replace('.', '_') + "_";
            var alias = new Dictionary<string, string>();
            foreach (var imp in fast.Imports)
                if (imp.Symbols.Count == 0)
                    alias[string.IsNullOrEmpty(imp.ModuleAlias) ? imp.ModuleName : imp.ModuleAlias] = imp.ModuleName;
            foreach (var n in AstNodes(fast, descendIntoFunctions: true))
            {
                if (n is not AssignStmt { Target: MemberAccessExpr { Object: VariableExpr q } tma } store
                    || !alias.TryGetValue(q.Name, out var target)) continue;
                string slot = target.Replace('.', '_') + "_" + tma.Member;
                if (!moduleFnAliases.ContainsKey(slot) && !moduleFnDispatch.ContainsKey(slot)) continue;
                string? storedEmitted = store.Value is VariableExpr sv
                    ? (moduleFnAliases.TryGetValue(fprefix + sv.Name, out var viaAlias) ? viaAlias : fprefix + sv.Name)
                    : null;
                if (storedEmitted == null || !emittedDef.TryGetValue(storedEmitted, out var storedDef))
                    throw InModule(fkey.Length == 0 ? null : fkey, UserError(
                        $"'{q.Name}.{tma.Member}' is bound to a function in '{target}' and is assigned here with "
                        + "something other than the name of a plain module-level function of this file (a method, "
                        + "a lambda, a value, a function of another module). Only a plain module-level function can "
                        + "be stored in such a name.", store));
                RefuseUnstorableFunction(storedDef, $"{q.Name}.{tma.Member}", store);
                if (!moduleFnDispatch.TryGetValue(slot, out var sites))
                {
                    string initial = moduleFnAliases[slot];
                    moduleFnAliases.Remove(slot);
                    RefuseUnstorableFunction(emittedDef[initial], $"{q.Name}.{tma.Member}", store);
                    moduleFnDispatch[slot] = sites = new() { (emittedDef[initial], initial, store) };
                    RefuseIndirectCallsOnThisTarget($"{q.Name}.{tma.Member}", store);
                }
                sites.Add((storedDef, storedEmitted, store));
            }
        }
        foreach (var (fkey, fast) in files)
            foreach (var imp in fast.Imports)
                foreach (var sym in imp.Symbols)
                    if (moduleFnDispatch.ContainsKey(imp.ModuleName.Replace('.', '_') + "_" + sym))
                        throw InModule(fkey.Length == 0 ? null : fkey, UserError(
                            $"'{sym}' is rebound at run time in '{imp.ModuleName}'; CPython binds a copy at import, so "
                            + $"`from {imp.ModuleName} import {sym}` would not follow it. Use `import {imp.ModuleName}` "
                            + $"and call `{imp.ModuleName}.{sym}()`.", imp));
    }

    /// Gives each function-pointer slot its storage: a module global of the target's native pointer width.
    private void RegisterFunctionDispatchSlots()
    {
        foreach (var key in moduleFnDispatch.Keys)
        {
            mutableGlobals[key] = DataType.FUNCREF;
            variableTypes[key] = DataType.FUNCREF;
            widenableGlobals.Remove(key);
            globals.Remove(key);
            reassignedGlobals.Add(key);
            functionWrittenGlobals.Add(key);
            Logger.Verbose("IRGen", "function-pointer slot: " + key);
        }
    }

    /// The slot a store to <paramref name="name"/> writes, when the name is a function-pointer slot of the
    /// module global kind: the module's own top level, or a def that declares it `global`.
    private string? DispatchStoreSlot(string name)
    {
        if (moduleFnDispatch.Count == 0 || ModuleScopedKey(name, moduleFnDispatch.ContainsKey) is not { } key) return null;
        bool atTop = AtModuleLevelScope && !IsUserMainLocal(name);
        return atTop || currentFunctionGlobals.Contains(name) ? key : null;
    }

    /// The slot `m.cb` names when `m` is a module (or an alias of one) whose `cb` is a function-pointer slot.
    private string? DispatchMemberSlot(MemberAccessExpr m)
    {
        if (moduleFnDispatch.Count == 0 || m.Object is not VariableExpr q || !IsModuleReference(q.Name, m.Member)) return null;
        string baseName = TryImportedAlias(q.Name, out var real) && real != null ? real.Replace('.', '_') : q.Name;
        string key = baseName + "_" + m.Member;
        return moduleFnDispatch.ContainsKey(key) ? key : null;
    }

    /// A comparison operand as a function address: the slot of a function-pointer name, or the address of
    /// a plain function. Null when the operand is neither. An @inline function has no address.
    private Val? FunctionAddressOperand(Expression e, bool sideIsSlot)
    {
        if (e is MemberAccessExpr m) return DispatchMemberSlot(m) is { } ms ? new Variable(ms, DataType.FUNCREF) : null;
        if (e is not VariableExpr v) return null;
        if (DispatchSlotOf(v.Name) is { } slot) return new Variable(slot, DataType.FUNCREF);
        if (!sideIsSlot || ShadowingFrameKey(v.Name) != null || LocalScopeBinds(v.Name)) return null;
        string fn = ResolveFunctionName(v.Name);
        if (inlineFunctions.ContainsKey(fn))
            throw UserError($"'{v.Name}' is an @inline function, which has no address to compare with a name rebound at run time.", v);
        return functionParams.ContainsKey(fn) ? new FunctionRef(fn) : null;
    }

    /// Whether the name stands for a function (a def, an alias of one, or a function-pointer slot) and not for a
    /// variable that happens to share its name. Such a name is always truthy.
    private bool IsFunctionValuedName(VariableExpr v)
    {
        if (moduleFnDispatch.Count > 0 && DispatchSlotOf(v.Name) != null) return true;
        // A name rebound to a function after another binding (`cb = None` ... `cb = f`) holds it as an alias.
        if (loopFunctionAliases.TryGetValue(ModuleQualifiedLocalKey(v.Name), out var boundFn)
            && (functionParams.ContainsKey(boundFn) || inlineFunctions.ContainsKey(boundFn))) return true;
        if (ShadowingFrameKey(v.Name) != null || LocalScopeBinds(v.Name)) return false;
        string fn = ResolveFunctionName(v.Name);
        return functionParams.ContainsKey(fn) || inlineFunctions.ContainsKey(fn);
    }

    private string ModuleQualifiedLocalKey(string name)
        => !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix + name
         : !string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : name;

    /// `op == inc`, `op != inc`, `op is inc`, `op is not inc` where `op` is a function-pointer slot: the
    /// two code addresses are compared at run time. Null when the comparison is not one.
    private Val? TryEmitFunctionAddressCompare(BinaryExpr expr)
    {
        if (expr.Op is not (Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual or Frontend.BinaryOp.Is or Frontend.BinaryOp.IsNot)
            || expr.Left is not (VariableExpr or MemberAccessExpr) || expr.Right is not (VariableExpr or MemberAccessExpr))
            return null;
        if (FunctionAddressOperand(expr.Left, true) is not { } left || FunctionAddressOperand(expr.Right, true) is not { } right)
            return null;
        // Two plain functions: the same function or not, known here (it was folded to True for `inc == dec`).
        if (left is FunctionRef lf && right is FunctionRef rf)
            return new Constant((lf.FunctionName == rf.FunctionName) == (expr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.Is) ? 1 : 0);
        Val Address(Val v)
        {
            if (v is not FunctionRef) return v;
            var t = MakeTemp(DataType.FUNCREF);
            Emit(new Copy(v, t));
            return t;
        }
        var dst = MakeTemp(DataType.UINT8);
        bool equal = expr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.Is;
        Emit(new Binary(equal ? BinaryOp.Equal : BinaryOp.NotEqual, Address(left), Address(right), dst));
        return dst;
    }

    /// Whether the comparison is one TryEmitFunctionAddressCompare decides (asked without emitting anything).
    private bool IsFunctionAddressCompare(BinaryExpr expr) =>
        expr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual or Frontend.BinaryOp.Is or Frontend.BinaryOp.IsNot
        && expr.Left is VariableExpr or MemberAccessExpr && expr.Right is VariableExpr or MemberAccessExpr
        && FunctionAddressOperand(expr.Left, true) != null && FunctionAddressOperand(expr.Right, true) != null;

    /// `cb(args)` through a function-pointer slot: the address is loaded from the slot at run time.
    private Val EmitDispatchCall(string slot, CallExpr expr)
    {
        var def = moduleFnDispatch[slot][0].Def;
        if (expr.Args.Count != def.Params.Count)
            throw UserError(
                $"'{slot}' holds functions that take {def.Params.Count} argument(s) ('{moduleFnDispatch[slot][0].Def.Name}' "
                + $"and the others stored in it), and this call passes {expr.Args.Count}.", expr);
        var args = expr.Args.Select(a => VisitExpression(a)).ToList();
        string emitted = moduleFnDispatch[slot][0].Emitted;
        DataType ret = functionReturnTypes.TryGetValue(emitted, out var rt)
            && DataTypeExtensions.StringToDataType(rt) is DataType.UINT8 or DataType.INT8 or DataType.UINT16
                or DataType.INT16 or DataType.UINT32 or DataType.INT32
            ? DataTypeExtensions.StringToDataType(rt) : DataType.UINT8;
        Temporary dst = MakeTemp(ret);
        Emit(new IndirectCall(new Variable(slot, DataType.FUNCREF), args, dst));
        return dst;
    }

    /// Whether the def has a `return <value>` of its own (a bare return and `return None` do not count).
    private static bool ReturnsAValue(FunctionDef fn)
    {
        var nested = TypeInference.WalkStatements(fn.Body.Statements).OfType<FunctionDef>()
            .SelectMany(f => TypeInference.WalkStatements(f.Body.Statements)).ToHashSet();
        return TypeInference.WalkStatements(fn.Body.Statements).OfType<ReturnStmt>()
            .Any(r => !nested.Contains(r) && r.Value is not (null or NoneLiteral));
    }

    /// <summary>Only a plain module-level function can be stored in a function-pointer slot.</summary>
    private void RefuseUnstorableFunction(FunctionDef def, string slotName, Statement at)
    {
        string? why = def.IsInline ? "is @inline, so it has no address (it is expanded where it is called)"
            : def.IsExtern ? "is an extern function"
            : def.IsAsync ? "is async"
            : def.IsInterrupt ? "is an interrupt handler"
            : def.IsClassMethod ? "is a method" : null;
        if (why != null)
            throw UserError($"'{def.Name}' cannot be stored in '{slotName}', which is rebound at run time: it {why}. "
                + "Only a plain module-level function can be.", at);
    }

    /// <summary>A call through a function-pointer slot is an indirect call, which only some targets lower.</summary>
    private void RefuseIndirectCallsOnThisTarget(string slotName, Statement at)
    {
        string arch = deviceConfig?.Arch ?? "";
        if (arch.Length > 0 && arch is not ("avr" or "riscv"))
            throw UserError(
                $"'{slotName}' is rebound at run time, so calling it is an indirect call, and indirect calls are "
                + $"not supported on this target (arch '{arch}'). Keep the choice in a variable and branch on it "
                + "(`if sel == 1: h1()`).", at);
    }

    /// <summary>The front end is about to emit an IndirectCall at <paramref name="at"/>: refuse where the target cannot lower it.</summary>
    private void RefuseIndirectCallOnThisTarget(string callee, ASTNode at)
    {
        string arch = deviceConfig?.Arch ?? "";
        if (arch.Length > 0 && arch is not ("avr" or "riscv"))
            throw UserError(
                $"calling '{callee}' is an indirect call (the function is chosen at run time), and indirect calls are "
                + $"not supported on this target (arch '{arch}'). Keep the choice in a variable and branch on it "
                + "(`if sel == 1: h1()`), or make the function taking the Callable @inline.", at);
    }

    /// <summary>
    /// An indirect call carries no widths, so every function one name can hold takes and returns the
    /// same types.
    /// </summary>
    private void RefuseDivergentDispatchSignatures()
    {
        static string Shape(FunctionDef f) =>
            $"{f.Name}({string.Join(", ", f.Params.Select(p => p.Type.Length == 0 ? "?" : p.Type))})"
            + (f.ReturnType is "" or "None" or "void" ? "" : " -> " + f.ReturnType);
        static string Sig(FunctionDef f) =>
            string.Join(",", f.Params.Select(p => p.Type)) + ">" + (f.ReturnType is "" or "None" or "void" ? "" : f.ReturnType);
        foreach (var (slot, sites) in moduleFnDispatch)
        {
            // The widths an unannotated parameter or return gets are inferred per function, and an
            // indirect call carries none: two functions could end up with different ones and the call
            // would pass or read the wrong bytes. Annotate what goes through the slot.
            foreach (var site in sites)
            {
                var unannotated = site.Def.Params.FirstOrDefault(p => p.Type.Length == 0);
                if (unannotated != null || (site.Def.ReturnType is "" or "void" && ReturnsAValue(site.Def)))
                    throw UserError(
                        $"'{site.Def.Name}' is stored in '{slot}', which is rebound at run time, but "
                        + (unannotated != null
                            ? $"its parameter '{unannotated.Name}' has no type"
                            : "its return value has no type")
                        + ": an indirect call carries no widths, so the types are not left to be inferred. "
                        + "Annotate the parameters and the return type of every function stored in it.", site.At);
            }
            var first = sites[0];
            foreach (var other in sites.Skip(1))
                if (Sig(other.Def) != Sig(first.Def))
                    throw UserError(
                        $"'{slot}' is rebound at run time and can hold '{Shape(first.Def)}' and '{Shape(other.Def)}', "
                        + "whose signatures differ: an indirect call carries no parameter or return widths, so every "
                        + "function stored in one name must take and return the same types.", other.At);
        }
    }

    /// Every def the file holds at any depth: top-level functions, methods of classes (nested
    /// classes included) and defs nested in another def. Each is checked on its own body.
    private static IEnumerable<FunctionDef> AllDefs(ProgramNode ast)
    {
        var seen = new HashSet<FunctionDef>(ReferenceEqualityComparer.Instance);
        var found = new List<FunctionDef>();
        void Visit(IEnumerable<Statement> body)
        {
            foreach (var st in TypeInference.WalkStatements(body))
                switch (st)
                {
                    case FunctionDef fd when seen.Add(fd): found.Add(fd); Visit(fd.Body.Statements); break;
                    case ClassDef cd: Visit(new[] { cd.Body }); break;
                }
        }
        foreach (var fn in ast.Functions)
            if (seen.Add(fn)) { found.Add(fn); Visit(fn.Body.Statements); }
        Visit(ast.GlobalStatements);
        return found;
    }

    /// Whether a module's source binds <paramref name="name"/> at its top level or through a
    /// `global` declaration: an assignment, a def, a class, an import or a loop/with target.
    private static bool ModuleBindsName(ProgramNode ast, string name)
    {
        bool Binds(IEnumerable<Statement> body) => TypeInference.WalkStatements(body).Any(st => st switch
        {
            AssignStmt { Target: VariableExpr v } => v.Name == name,
            AssignStmt { Target: TupleExpr t } => t.Elements.OfType<VariableExpr>().Any(v => v.Name == name),
            AugAssignStmt { Target: VariableExpr v } => v.Name == name,
            AnnAssign a => a.Target == name,
            VarDecl d => d.Name == name,
            TupleUnpackStmt u => u.Targets.Contains(name),
            ForStmt f => f.VarName == name || f.Var2Name == name,
            WithStmt w => w.AsName == name,
            FunctionDef fd => fd.Name == name,
            ClassDef cd => cd.Name == name,
            ImportStmt im => im.Symbols.Any(sy => (im.Aliases.TryGetValue(sy, out var al) ? al : sy) == name)
                || (im.Symbols.Count == 0 && (im.ModuleAlias.Length > 0 ? im.ModuleAlias : im.ModuleName) == name),
            _ => false,
        });
        if (Binds(ast.GlobalStatements) || ast.Functions.Any(f => f.Name == name)) return true;
        foreach (var fn in AllDefs(ast))
            if (TypeInference.WalkStatements(fn.Body.Statements).OfType<GlobalStmt>().Any(g => g.Names.Contains(name))
                && Binds(fn.Body.Statements)) return true;
        return false;
    }
}
