using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    /// The module-level names bound once to one of the same file's functions (`cb = h2`), keyed by
    /// the file's prefix plus the name, valued by the function's emitted name. A call through
    /// the name from any function of that file is a direct call of the function.
    private readonly Dictionary<string, string> moduleFnAliases = new();

    /// The function the module-level name binds in the module being lowered. The module prefix of a
    /// method carries a class segment, so each leading segment is tried.
    private string? ModuleFnAlias(string name)
    {
        if (moduleFnAliases.Count == 0) return null;
        for (string pfx = currentModulePrefix; ; )
        {
            if (moduleFnAliases.TryGetValue(pfx + name, out var fn)) return fn;
            int cut = pfx.Length > 1 ? pfx.LastIndexOf('_', pfx.Length - 2) : -1;
            if (cut < 0) break;
            pfx = pfx[..(cut + 1)];
        }
        // Not inside an imported module: the entry file's own binding (a class segment may precede).
        return importedModuleAsts.Keys.Any(k => currentModulePrefix.StartsWith(k.Replace('.', '_') + "_", StringComparison.Ordinal))
            ? null : moduleFnAliases.GetValueOrDefault(name);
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
        var files = modules.Select(kv => (Key: kv.Key, Ast: kv.Value)).Append((Key: "", Ast: mainAst));
        foreach (var (key, ast) in files)
        {
            string prefix = key.Length == 0 ? "" : key.Replace('.', '_') + "_";
            var binds = new Dictionary<string, int>();
            void Bind(string n) => binds[n] = binds.GetValueOrDefault(n) + 1;
            foreach (var st in ast.GlobalStatements)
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
            foreach (var st in ast.GlobalStatements)
                if (st is AssignStmt { Target: VariableExpr tv, Value: VariableExpr sv }
                    && binds.GetValueOrDefault(tv.Name) == 1 && fnNames.Contains(sv.Name)
                    && !ast.Functions.Any(f => f.Name == tv.Name)
                    && !ast.GlobalStatements.OfType<ClassDef>().Any(c => c.Name == tv.Name))
                    aliases[tv.Name] = sv.Name;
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
