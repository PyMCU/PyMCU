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
        // `L[0] = M[1]` stores a read of another candidate: L must hold whatever M ends up holding,
        // which is only known once every store has been seen. (To, From) pairs, resolved at the end.
        var reads = new List<((string, string) To, (string, string) From)>();
        var readCands = new HashSet<(string, string)>();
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
            // Every value the function binds an unannotated local to (null: a value the scan cannot
            // read, a tuple target or a loop over something that is not a range).
            var localValues = new Dictionary<string, List<Expression?>>();
            var inferring = new HashSet<string>();
            // Unannotated parameters: the language's untyped `int`, which is int16 (StringToDataType).
            var untypedParams = new HashSet<string>();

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
            // The module-level names bound to a tuple literal (the temp a module-level swap goes through).
            var moduleTupleValues = new Dictionary<string, List<Expression?>>();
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
                        return scopeLocals.Contains(v.Name) ? LocalType(v.Name)
                            : modTypes.TryGetValue(v.Name, out var mt) ? Known(mt) : null;
                    case CallExpr { Callee: VariableExpr f }:
                        return Known(f.Name) ?? (fnRet.TryGetValue(f.Name, out var rt) ? Known(rt) : null);
                    case IndexExpr { Target: VariableExpr iv } when candidates.ContainsKey((key, iv.Name))
                            && !scopeLocals.Contains(iv.Name) && !scope.ContainsKey(iv.Name):
                        readCands.Add((key, iv.Name));
                        return DataType.VOID;
                    case IndexExpr { Target: VariableExpr tv }
                            when (scopeLocals.Contains(tv.Name) && localValues.TryGetValue(tv.Name, out var tvals)
                                  || !scopeLocals.Contains(tv.Name) && !scope.ContainsKey(tv.Name)
                                     && moduleTupleValues.TryGetValue(tv.Name, out tvals))
                            && tvals.All(x => x is TupleExpr):
                    {
                        // An element of a local tuple (the temp a multiple assignment `L[0], L[1] = L[1], L[0]`
                        // is rewritten through) is as wide as the widest member of every tuple bound to it.
                        DataType acc = DataType.VOID;
                        foreach (var el in tvals.SelectMany(x => ((TupleExpr)x!).Elements))
                        {
                            if (TypeOf(el) is not { } et) return null;
                            if (et != DataType.VOID) acc = acc == DataType.VOID ? et : DataTypeExtensions.GetPromotedType(acc, et);
                        }
                        return acc;
                    }
                    case IndexExpr { Target: VariableExpr av }:
                    {
                        // An element of an annotated array or list is its declared element type.
                        string? ann = scope.TryGetValue(av.Name, out var sa) ? sa
                            : !scopeLocals.Contains(av.Name) && modTypes.TryGetValue(av.Name, out var ma) ? ma : null;
                        int lb = ann?.IndexOf('[') ?? -1;
                        if (ann == null || lb < 0 || !ann.EndsWith(']')) return null;
                        return Known(ann.StartsWith("list[", StringComparison.Ordinal) ? ann[5..^1] : ann[..lb]);
                    }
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
                        // The read of the list's own element in arithmetic (`L[1] + 1`) is as wide as the sum.
                        if (l == DataType.VOID || r == DataType.VOID) return null;
                        var pt = DataTypeExtensions.GetPromotedType(l, r);
                        return b.Op is Frontend.BinaryOp.Add or Frontend.BinaryOp.Sub or Frontend.BinaryOp.Mul
                            or Frontend.BinaryOp.LShift ? Bump(pt) : pt;
                    }
                    default: return null;
                }
            }
            // What an unannotated local holds: the widest type of the values it is bound to, null
            // (unknown) when any binding is not a literal, a name, a call or a range bound. Arithmetic,
            // an augmented write or a self-reference in a binding makes the width the compiled local
            // ends up with depend on inference this scan does not run.
            DataType? LocalType(string name)
            {
                bool untyped = untypedParams.Contains(name);
                if (!localValues.TryGetValue(name, out var vals)) return untyped ? DataType.INT16 : null;
                if (!inferring.Add(name)) return DataType.VOID;
                try
                {
                    DataType acc = untyped ? DataType.INT16 : DataType.VOID;
                    foreach (var x in vals)
                    {
                        bool simple = x is IntegerLiteral or FloatLiteral or BooleanLiteral
                            or UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral or FloatLiteral }
                            or CallExpr { Callee: VariableExpr } or IndexExpr { Target: VariableExpr }
                            || x is VariableExpr xv && xv.Name != name;
                        if (!simple || TypeOf(x!) is not { } t) return null;
                        if (t != DataType.VOID) acc = acc == DataType.VOID ? t : DataTypeExtensions.GetPromotedType(acc, t);
                    }
                    return acc;
                }
                finally { inferring.Remove(name); }
            }
            // A value whose width the scan cannot know (a field, a subscript, a call of an
            // unannotated function) gets the widest element, which cannot truncate it. A
            // narrower guess stored 70000 into an int16 element in silence; the annotated list
            // (`L: list[uint8] = [...]`) is how the program keeps the element small.
            DataType Typed(Expression? v) => v == null ? DataType.INT32 : TypeOf(v) ?? DataType.INT32;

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

            void NoteStore((string, string) k, Expression? value)
            {
                readCands.Clear();
                var t = Typed(value);
                foreach (var r in readCands) if (r != k) reads.Add((k, r));
                Note(k, t);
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
                        NoteStore(viaAlias, value);
                        break;
                    case IndexExpr { Target: VariableExpr v } when !shadow.Contains(v.Name):
                        NoteStore(fromNames.TryGetValue(v.Name, out var from) ? from : (key, v.Name), value);
                        break;
                    case IndexExpr { Target: MemberAccessExpr { Object: VariableExpr m } ma }
                        when !shadow.Contains(m.Name) && modAlias.TryGetValue(m.Name, out var mod):
                        NoteStore((mod, ma.Member), value);
                        break;
                }
            }

            void Walk(IEnumerable<Statement> body, HashSet<string> shadow)
            {
                foreach (var st in TypeInference.WalkStatements(body))
                    switch (st)
                    {
                        case AssignStmt a:
                            if (!inFunction && a.Target is VariableExpr mt0 && a.Value is TupleExpr)
                            {
                                if (!moduleTupleValues.TryGetValue(mt0.Name, out var mtl)) moduleTupleValues[mt0.Name] = mtl = new();
                                mtl.Add(a.Value);
                            }
                            Store(a.Target, a.Value, shadow); Alias(a.Target, a.Value, shadow); break;
                        case AugAssignStmt a: Store(a.Target, a.Value, shadow); break;
                        // `L.reverse()` rewrites the elements in place: a store into every one of them.
                        case ExprStmt { Expr: CallExpr { Callee: MemberAccessExpr { Member: "reverse", Object: VariableExpr rv }, Args.Count: 0 } }:
                            Store(new IndexExpr(rv, new IntegerLiteral(0)), new IndexExpr(rv, new IntegerLiteral(0)), shadow);
                            break;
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
                var savedScope = new Dictionary<string, string>(scope);
                var savedLocals = new HashSet<string>(scopeLocals);
                var savedUntyped = new HashSet<string>(untypedParams);
                var savedValues = localValues.ToDictionary(kv => kv.Key, kv => kv.Value);
                localValues.Clear();
                void Value(string n, Expression? e)
                {
                    if (!localValues.TryGetValue(n, out var l)) localValues[n] = l = new();
                    l.Add(e);
                }
                void ValueOf(Expression? target, Expression? e)
                {
                    if (target is VariableExpr tv) Value(tv.Name, e);
                    else if (target is TupleExpr tt) foreach (var el in tt.Elements) ValueOf(el, null);
                }
                void Bound(Expression? e)
                {
                    if (e is VariableExpr v) local.Add(v.Name);
                    else if (e is TupleExpr t) foreach (var el in t.Elements) Bound(el);
                }
                foreach (var st in TypeInference.WalkStatements(body))
                    switch (st)
                    {
                        case AssignStmt a: Bound(a.Target); ValueOf(a.Target, a.Value); break;
                        case AugAssignStmt a: Bound(a.Target); ValueOf(a.Target, null); break;
                        case AnnAssign a: local.Add(a.Target); break;
                        case VarDecl d: local.Add(d.Name); break;
                        case ForStmt f:
                            local.Add(f.VarName); local.Add(f.Var2Name);
                            if (f.Iterable == null)
                            {
                                Value(f.VarName, f.RangeStart ?? new IntegerLiteral(0));
                                Value(f.VarName, f.RangeStop);
                            }
                            else Value(f.VarName, null);
                            if (f.Var2Name.Length > 0) Value(f.Var2Name, null);
                            break;
                        case TupleUnpackStmt u:
                            local.UnionWith(u.Targets);
                            for (int ti = 0; ti < u.Targets.Count; ti++)
                                Value(u.Targets[ti], u.Value is TupleExpr ut && u.StarredIndex < 0
                                    && ut.Elements.Count == u.Targets.Count ? ut.Elements[ti] : null);
                            break;
                        case WithStmt w: local.Add(w.AsName); Value(w.AsName, null); break;
                        case FunctionDef nested: local.Add(nested.Name); break;
                    }
                foreach (var g in TypeInference.WalkStatements(body).OfType<GlobalStmt>())
                    local.ExceptWith(g.Names);
                scope.Clear(); scopeLocals.Clear(); frameAliases.Clear(); bool wasInFunction = inFunction; inFunction = true;
                untypedParams.Clear();
                foreach (var p in fd.Params)
                    if (p.Type.Length > 0) scope[p.Name] = p.Type; else untypedParams.Add(p.Name);
                foreach (var st in TypeInference.WalkStatements(body))
                    switch (st)
                    {
                        case AnnAssign a: scope[a.Target] = a.Annotation; break;
                        case VarDecl d: scope[d.Name] = d.VarType; break;
                    }
                scopeLocals.UnionWith(local.Where(n => !scope.ContainsKey(n)));
                Walk(body, local);
                inFunction = wasInFunction;
                scope.Clear(); foreach (var kv in savedScope) scope[kv.Key] = kv.Value;
                scopeLocals.Clear(); scopeLocals.UnionWith(savedLocals);
                untypedParams.Clear(); untypedParams.UnionWith(savedUntyped);
                localValues.Clear(); foreach (var kv in savedValues) localValues[kv.Key] = kv.Value;
            }

            scope.Clear(); scopeLocals.Clear(); inFunction = false;
            Walk(ast.GlobalStatements, new HashSet<string>());
            foreach (var fn in ast.Functions) WalkFunction(fn, new HashSet<string>());
            inFunction = false;
        }

        // The element type each stored candidate ends up with: the literal's, widened by every value
        // stored into it, then by what the candidates it copies from hold, to a fixpoint (a read of
        // a list nothing stores into holds its literal's type). A float source into an integer list
        // keeps the refusal: the literal is left alone.
        var elem = new Dictionary<(string, string), DataType>();
        var refused = new HashSet<(string, string)>();
        DataType Seed(string litType, IEnumerable<DataType> stores)
        {
            var wide = litType == "float" ? DataType.FLOAT : DataTypeExtensions.StringToDataType(litType);
            foreach (var t in stores.Where(t => t != DataType.VOID && t != DataType.FLOAT))
                wide = wide == DataType.FLOAT ? wide : DataTypeExtensions.GetPromotedType(wide, t);
            return wide;
        }
        foreach (var (name, (_, _, litType)) in candidates.Select(kv => (kv.Key, kv.Value)))
        {
            if (!stored.TryGetValue(name, out var types)) continue;
            if (litType != "float" && types.Contains(DataType.FLOAT)) { refused.Add(name); continue; }
            elem[name] = Seed(litType, types);
        }
        for (bool grew = true; grew; )
        {
            grew = false;
            foreach (var (to, from) in reads)
            {
                if (!elem.TryGetValue(to, out var cur) || refused.Contains(to)) continue;
                var src = elem.TryGetValue(from, out var e) ? e : DataTypeExtensions.StringToDataType(candidates[from].Type);
                if (src == DataType.FLOAT && cur != DataType.FLOAT) { refused.Add(to); grew = true; continue; }
                if (cur == DataType.FLOAT) continue;
                var next = DataTypeExtensions.GetPromotedType(cur, src);
                if (next != cur) { elem[to] = next; grew = true; }
            }
        }
        foreach (var (name, (ast, at, litType)) in candidates.Select(kv => (kv.Key, kv.Value)))
        {
            if (!elem.TryGetValue(name, out var wide) || refused.Contains(name)) continue;
            string type = litType == "float" ? "float" : TypeName(wide);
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
