using PyMCU.Common.Models;
using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    /// <summary>
    /// `L = [7, 8]` at a module's top level is a compile-time sequence: every reader folds the
    /// elements to constants, which cannot hold a store. When the program stores into such a
    /// literal (`L[0] = 3`, `L[i] += 1`, from any function, from an importing file by
    /// `from m import L` or `m.L`), the binding is rewritten to the declaration the user would
    /// have written, `L: uint8[2] = [7, 8]`, with the element type the literal infers to, so the
    /// store lands in real storage. A literal nothing stores into is left alone. Runs on the
    /// tree the parser left, before any scan reads the module-level bindings.
    /// </summary>
    private void PromoteStoredModuleLists(ProgramNode mainAst, IReadOnlyDictionary<string, ProgramNode> modules)
    {
        var files = modules.Select(kv => (Key: kv.Key, Ast: kv.Value)).Append((Key: "", Ast: mainAst)).ToList();

        // Candidates: a name bound once at the module's top level, to a non-empty literal of
        // integer literals (the elements give the type; anything else keeps its refusal).
        var candidates = new Dictionary<(string Mod, string Name), (ProgramNode Ast, int At, string Type)>();
        foreach (var (key, ast) in files)
        {
            var binds = new Dictionary<string, int>();
            void Bind(string n) => binds[n] = binds.GetValueOrDefault(n) + 1;
            foreach (var st in ast.GlobalStatements)
                switch (st)
                {
                    case AssignStmt { Target: VariableExpr v }: Bind(v.Name); break;
                    case AnnAssign a: Bind(a.Target); break;
                    case VarDecl d: Bind(d.Name); break;
                }
            for (int i = 0; i < ast.GlobalStatements.Count; i++)
                if (ast.GlobalStatements[i] is AssignStmt { Target: VariableExpr v, Value: ListExpr { Elements.Count: > 0 } le }
                    && binds[v.Name] == 1 && !ast.Functions.Any(f => f.Name == v.Name)
                    && NumericLiteralListType(le.Elements) is { } t)
                    candidates[(key, v.Name)] = (ast, i, t);
        }
        if (candidates.Count == 0) return;

        var stored = new HashSet<(string Mod, string Name)>();
        foreach (var (key, ast) in files)
        {
            // `from m import L [as K]` binds K to m's L; `import m [as q]` binds q to m.
            var fromNames = new Dictionary<string, (string, string)>();
            var modAlias = new Dictionary<string, string>();
            foreach (var imp in ast.Imports)
            {
                if (imp.Symbols.Count > 0)
                    foreach (var s in imp.Symbols.Where(s => s != "*"))
                        fromNames[imp.Aliases.GetValueOrDefault(s, s)] = (imp.ModuleName, s);
                else if (imp.ModuleAlias.Length > 0 || !imp.ModuleName.Contains('.'))
                    modAlias[imp.ModuleAlias.Length > 0 ? imp.ModuleAlias : imp.ModuleName] = imp.ModuleName;
            }

            void Store(Expression target, HashSet<string> shadow)
            {
                switch (target)
                {
                    case TupleExpr te:
                        foreach (var el in te.Elements) Store(el, shadow);
                        break;
                    case IndexExpr { Target: VariableExpr v } when !shadow.Contains(v.Name):
                        stored.Add(fromNames.TryGetValue(v.Name, out var from) ? from : (key, v.Name));
                        break;
                    case IndexExpr { Target: MemberAccessExpr { Object: VariableExpr m } ma }
                        when !shadow.Contains(m.Name) && modAlias.TryGetValue(m.Name, out var mod):
                        stored.Add((mod, ma.Member));
                        break;
                }
            }

            void Walk(IEnumerable<Statement> body, HashSet<string> shadow)
            {
                foreach (var st in TypeInference.WalkStatements(body))
                    switch (st)
                    {
                        case AssignStmt a: Store(a.Target, shadow); break;
                        case AugAssignStmt a: Store(a.Target, shadow); break;
                        case FunctionDef fd: WalkFunction(fd, shadow); break;
                        case ClassDef cd: Walk(new[] { cd.Body }, shadow); break;
                    }
            }

            // A name the function binds (parameter, assignment, loop or unpack target, `with as`,
            // nested def) and does not declare `global` is its own: a store through it is not ours.
            void WalkFunction(FunctionDef fd, HashSet<string> outer)
            {
                var body = fd.Body.Statements;
                var local = new HashSet<string>(outer);
                local.UnionWith(fd.Params.Select(p => p.Name));
                void Bound(Expression? e)
                {
                    if (e is VariableExpr v) local.Add(v.Name);
                    else if (e is TupleExpr t) foreach (var el in t.Elements) Bound(el);
                }
                foreach (var st in TypeInference.WalkStatements(body))
                    switch (st)
                    {
                        case AssignStmt a: Bound(a.Target); break;
                        case AugAssignStmt a: Bound(a.Target); break;
                        case AnnAssign a: local.Add(a.Target); break;
                        case VarDecl d: local.Add(d.Name); break;
                        case ForStmt f: local.Add(f.VarName); local.Add(f.Var2Name); break;
                        case TupleUnpackStmt u: local.UnionWith(u.Targets); break;
                        case WithStmt w: local.Add(w.AsName); break;
                        case FunctionDef nested: local.Add(nested.Name); break;
                    }
                foreach (var g in TypeInference.WalkStatements(body).OfType<GlobalStmt>())
                    local.ExceptWith(g.Names);
                Walk(body, local);
            }

            Walk(ast.GlobalStatements, new HashSet<string>());
            foreach (var fn in ast.Functions) WalkFunction(fn, new HashSet<string>());
        }

        foreach (var (name, (ast, at, type)) in candidates.Select(kv => (kv.Key, kv.Value)))
        {
            if (!stored.Contains(name)) continue;
            var asg = (AssignStmt)ast.GlobalStatements[at];
            int n = ((ListExpr)asg.Value).Elements.Count;
            ast.GlobalStatements[at] = new AnnAssign(name.Name, $"{type}[{n}]", asg.Value)
                { Line = asg.Line, Column = asg.Column };
        }
    }

    /// The element type name the literal infers to when every element is a number literal (a
    /// leading minus included): the widest integer type, `float` when any element is one; null
    /// for any other element.
    private string? NumericLiteralListType(List<Expression> elements)
    {
        DataType? widest = null;
        bool anyFloat = false;
        foreach (var e in elements)
        {
            Expression lit = e is UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral il }
                ? new IntegerLiteral(-il.Value)
                : e is UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: FloatLiteral } ? new FloatLiteral(0) : e;
            if (lit is not (IntegerLiteral or FloatLiteral)) return null;
            if (lit is FloatLiteral) { anyFloat = true; continue; }
            var t = InferExprType(lit);
            widest = widest is null ? t : DataTypeExtensions.GetPromotedType(widest.Value, t);
        }
        return anyFloat ? "float" : widest is null ? null : TypeName(widest.Value);
    }
}
