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

        var stored = new Dictionary<(string Mod, string Name), List<DataType>>();
        void Note((string, string) k, DataType t) { if (!stored.TryGetValue(k, out var l)) stored[k] = l = new(); l.Add(t); }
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

            // What the scan can type of a stored value: declared types of the function's
            // parameters and annotated locals, this module's annotated globals and the annotated
            // returns of its functions, and number literals. Null is unknown.
            var modTypes = new Dictionary<string, string>();
            foreach (var st in ast.GlobalStatements)
                switch (st)
                {
                    case AnnAssign a: modTypes[a.Target] = a.Annotation; break;
                    case VarDecl d: modTypes[d.Name] = d.VarType; break;
                }
            var fnRet = ast.Functions.GroupBy(f => f.Name).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.First().ReturnType ?? "");
            var scope = new Dictionary<string, string>();
            var scopeLocals = new HashSet<string>();

            static DataType? Known(string? t)
            {
                if (string.IsNullOrEmpty(t)) return null;
                var d = DataTypeExtensions.StringToDataType(t);
                return d is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16
                    or DataType.UINT32 or DataType.INT32 or DataType.FLOAT ? d : null;
            }
            static DataType Bump(DataType t) => t switch
            {
                DataType.UINT8 => DataType.UINT16, DataType.INT8 => DataType.INT16,
                DataType.UINT16 => DataType.UINT32, DataType.INT16 => DataType.INT32, _ => t,
            };
            // VOID: the read of a stored list's own element (a swap), which adds nothing.
            DataType? TypeOf(Expression e)
            {
                switch (e)
                {
                    case IntegerLiteral or FloatLiteral or BooleanLiteral:
                        return e is FloatLiteral ? DataType.FLOAT : InferExprType(e);
                    case UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral il }:
                        return InferExprType(new IntegerLiteral(-il.Value));
                    case UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: FloatLiteral }:
                        return DataType.FLOAT;
                    case VariableExpr v:
                        if (scope.TryGetValue(v.Name, out var lt)) return Known(lt);
                        return scopeLocals.Contains(v.Name) ? null
                            : modTypes.TryGetValue(v.Name, out var mt) ? Known(mt) : null;
                    case CallExpr { Callee: VariableExpr f }:
                        return Known(f.Name) ?? (fnRet.TryGetValue(f.Name, out var rt) ? Known(rt) : null);
                    case IndexExpr { Target: VariableExpr iv } when candidates.ContainsKey((key, iv.Name)):
                        return DataType.VOID;
                    case TernaryExpr t:
                        return TypeOf(t.TrueVal) is { } ta && TypeOf(t.FalseVal) is { } tb
                            ? DataTypeExtensions.GetPromotedType(ta, tb) : null;
                    case BinaryExpr b:
                    {
                        try
                        {
                            return InferExprType(new IntegerLiteral(EvaluateConstantExpr(b)));
                        }
                        catch (Exception) { }
                        if (TypeOf(b.Left) is not { } l || TypeOf(b.Right) is not { } r) return null;
                        if (l == DataType.VOID || r == DataType.VOID) return l == DataType.VOID ? r : l;
                        var pt = DataTypeExtensions.GetPromotedType(l, r);
                        return b.Op is Frontend.BinaryOp.Add or Frontend.BinaryOp.Sub or Frontend.BinaryOp.Mul
                            or Frontend.BinaryOp.LShift ? Bump(pt) : pt;
                    }
                    default: return null;
                }
            }
            // An unannotated run-time integer has no width the scan can know. The language's own
            // untyped `int` is int16 (StringToDataType), wider than the uint8 an untyped slot starts
            // at before inference and the width seeds widen it.
            DataType Typed(Expression? v) => v == null ? DataType.INT16 : TypeOf(v) ?? DataType.INT16;

            // `M = L` binds a second name to the same list: a store through M is a store into L, which
            // the subscript scan cannot attribute without the binding. A binding alone stores nothing
            // (a bytes literal read through a name is no list to promote).
            var moduleAliases = new Dictionary<string, (string, string)>();
            var frameAliases = new Dictionary<string, (string, string)>();
            bool inFunction = false;
            void Alias(Expression target, Expression value, HashSet<string> shadow)
            {
                if (target is not VariableExpr t) return;
                (string, string)? k = null;
                if (value is VariableExpr v && !shadow.Contains(v.Name))
                    k = fromNames.TryGetValue(v.Name, out var from) ? from : (key, v.Name);
                else if (value is MemberAccessExpr { Object: VariableExpr m } ma
                         && !shadow.Contains(m.Name) && modAlias.TryGetValue(m.Name, out var mod))
                    k = (mod, ma.Member);
                if (k is { } kk) (inFunction ? frameAliases : moduleAliases)[t.Name] = kk;
            }

            void Store(Expression target, Expression? value, HashSet<string> shadow)
            {
                switch (target)
                {
                    case TupleExpr te:
                        for (int i = 0; i < te.Elements.Count; i++)
                            Store(te.Elements[i],
                                value is TupleExpr vt && vt.Elements.Count == te.Elements.Count ? vt.Elements[i] : null,
                                shadow);
                        break;
                    case IndexExpr { Target: VariableExpr av }
                        when (frameAliases.TryGetValue(av.Name, out var viaAlias)
                              || moduleAliases.TryGetValue(av.Name, out viaAlias)):
                        Note(viaAlias, Typed(value));
                        break;
                    case IndexExpr { Target: VariableExpr v } when !shadow.Contains(v.Name):
                        Note(fromNames.TryGetValue(v.Name, out var from) ? from : (key, v.Name), Typed(value));
                        break;
                    case IndexExpr { Target: MemberAccessExpr { Object: VariableExpr m } ma }
                        when !shadow.Contains(m.Name) && modAlias.TryGetValue(m.Name, out var mod):
                        Note((mod, ma.Member), Typed(value));
                        break;
                }
            }

            void Walk(IEnumerable<Statement> body, HashSet<string> shadow)
            {
                foreach (var st in TypeInference.WalkStatements(body))
                    switch (st)
                    {
                        case AssignStmt a: Store(a.Target, a.Value, shadow); Alias(a.Target, a.Value, shadow); break;
                        case AugAssignStmt a: Store(a.Target, a.Value, shadow); break;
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
                scope.Clear(); scopeLocals.Clear(); frameAliases.Clear(); bool wasInFunction = inFunction; inFunction = true;
                foreach (var p in fd.Params) if (p.Type.Length > 0) scope[p.Name] = p.Type;
                foreach (var st in TypeInference.WalkStatements(body))
                    switch (st)
                    {
                        case AnnAssign a: scope[a.Target] = a.Annotation; break;
                        case VarDecl d: scope[d.Name] = d.VarType; break;
                    }
                scopeLocals.UnionWith(local.Where(n => !scope.ContainsKey(n)));
                Walk(body, local);
                inFunction = wasInFunction;
            }

            scope.Clear(); scopeLocals.Clear(); inFunction = false;
            Walk(ast.GlobalStatements, new HashSet<string>());
            foreach (var fn in ast.Functions) WalkFunction(fn, new HashSet<string>());
            inFunction = false;
        }

        foreach (var (name, (ast, at, litType)) in candidates.Select(kv => (kv.Key, kv.Value)))
        {
            if (!stored.TryGetValue(name, out var types)) continue;
            // A float stored into an integer list would change the representation of every
            // element: the literal keeps its located refusal.
            string type = litType;
            if (type != "float" && types.Contains(DataType.FLOAT)) continue;
            if (type != "float")
            {
                var wide = DataTypeExtensions.StringToDataType(type);
                foreach (var t in types.Where(t => t != DataType.VOID))
                    wide = DataTypeExtensions.GetPromotedType(wide, t);
                type = TypeName(wide);
            }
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
