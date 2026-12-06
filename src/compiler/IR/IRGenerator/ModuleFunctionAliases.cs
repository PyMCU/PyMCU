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
            if (aliases.Count == 0) continue;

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
                    if (hit != null)
                        throw UserError(
                            $"'{hit}' is bound to the function '{aliases[hit]}' at compile time, so it cannot "
                            + "be assigned from a function: a call through the name is lowered to a direct "
                            + "call and never reads the assignment. Keep the choice in a variable and branch on it "
                            + "(`if sel == 1: h1()`), or pass the function as a Callable parameter.", st);
                }
            }
            foreach (var (n, f) in aliases) moduleFnAliases[prefix + n] = prefix + f;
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
