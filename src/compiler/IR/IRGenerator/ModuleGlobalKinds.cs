using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    /// <summary>
    /// A module global holds ONE kind of value here: a number slot, or an Optional the program
    /// declared. `x = 0` at module level with `global x; x = None` in a function (or the other way
    /// round), and a tuple or list assigned to a global that holds numbers elsewhere, were lowered
    /// by dropping the assignment, so the program kept the other value and every test of it
    /// answered for a state the program never reaches. The scan finds the mix up front and refuses
    /// it where the odd assignment is written; a flag beside the value is the form that compiles.
    /// At the module's top level a direct literal store is classified; any other store there (one
    /// under an `if`, a loop or a `try`, or one of a value the compiler cannot fold) is classified
    /// like a function's store, but only for a name some def reads or assigns: the module's own
    /// flow carries the None state of a name no other frame sees. A store inside a function that
    /// declares the name `global` is classified further: a call to a function of this file reads
    /// its return shape (no value, a value or None, a number), and any other value is "some
    /// value". So `x = None` at module level with `global x; x = y + 1` in a function is
    /// refused too: the `is None` test folded for the module-level None and answered for it
    /// after the function had run.
    /// </summary>
    private void RefuseMixedKindModuleGlobals(ProgramNode mainAst, IReadOnlyDictionary<string, ProgramNode> modules)
    {
        foreach (var (module, ast) in modules.Select(kv => (kv.Key, kv.Value)).Prepend((null!, mainAst)))
        {
            var annotated = new Dictionary<string, string>();
            foreach (var st in ast.GlobalStatements)
                switch (st)
                {
                    case AnnAssign a: annotated[a.Target] = a.UnionMembers != null ? "Optional[" + a.Annotation + "]" : a.Annotation; break;
                    case VarDecl d: annotated[d.Name] = d.UnionMembers != null ? "Optional[" + d.VarType + "]" : d.VarType; break;
                }
            var topDefs = ast.Functions.GroupBy(f => f.Name)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
            // name -> (kind, statement) for every assignment to a global of this file. Kinds: N None,
            // D number, S tuple or list, O a call that may hand back None, V any other value.
            var sites = new Dictionary<string, List<(char Kind, Statement At, bool InFunction, bool Deep)>>();
            // Names a def of this file can reach as the module's: declared `global` there, or read
            // there without being bound as that def's own local.
            var seenByDef = new HashSet<string>();
            foreach (var fn in AllDefs(ast))
            {
                var nodes = AstNodes(fn, descendIntoFunctions: true).ToList();
                var bound = fn.Params.Select(p => p.Name).ToHashSet();
                var declaredGlobal = nodes.OfType<GlobalStmt>().SelectMany(g => g.Names).ToHashSet();
                foreach (var n in nodes)
                    switch (n)
                    {
                        case AssignStmt { Target: VariableExpr t }: bound.Add(t.Name); break;
                        case AugAssignStmt { Target: VariableExpr t }: bound.Add(t.Name); break;
                        case VarDecl d: bound.Add(d.Name); break;
                        case AnnAssign a: bound.Add(a.Target); break;
                        case ForStmt f: bound.Add(f.VarName); break;
                    }
                bound.ExceptWith(declaredGlobal);
                seenByDef.UnionWith(declaredGlobal);
                foreach (var v in nodes.OfType<VariableExpr>())
                    if (!bound.Contains(v.Name)) seenByDef.Add(v.Name);
            }
            void Site(string name, Expression? value, Statement at, bool inFunction, bool deep = false, bool classify = false)
            {
                char k = value switch
                {
                    NoneLiteral => 'N',
                    IntegerLiteral or FloatLiteral or BooleanLiteral => 'D',
                    UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral or FloatLiteral } => 'D',
                    TupleExpr or ListExpr => 'S',
                    _ => '?',
                };
                if (k == '?' && (inFunction || deep || classify) && value != null)
                    k = value switch
                    {
                        CallExpr { Callee: VariableExpr { Name: var fnName } } when topDefs.TryGetValue(fnName, out var callee)
                            => ReturnShape(callee) switch { 'N' => 'N', 'O' => 'O', 'D' => 'D', _ => 'V' },
                        BinaryExpr { Op: Frontend.BinaryOp.Sub or Frontend.BinaryOp.Div or Frontend.BinaryOp.FloorDiv
                            or Frontend.BinaryOp.Mod } => 'D',
                        BinaryExpr { Op: Frontend.BinaryOp.Add, Left: IntegerLiteral } => 'D',
                        BinaryExpr { Op: Frontend.BinaryOp.Add, Right: IntegerLiteral } => 'D',
                        _ => 'V',
                    };
                if (k == '?') return;
                if (!sites.TryGetValue(name, out var l)) sites[name] = l = new();
                l.Add((k, at, inFunction, deep));
            }
            var direct = new HashSet<Statement>(ast.GlobalStatements, ReferenceEqualityComparer.Instance);
            var straightLine = new List<AssignStmt>();
            foreach (var st in TypeInference.WalkStatements(ast.GlobalStatements))
            {
                if (st is not AssignStmt { Target: VariableExpr v } a) continue;
                bool literal = a.Value is NoneLiteral or IntegerLiteral or FloatLiteral or BooleanLiteral or TupleExpr or ListExpr
                    or UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral or FloatLiteral };
                if (direct.Contains(st) && literal) Site(v.Name, a.Value, a, false);
                else if (!seenByDef.Contains(v.Name)) continue;
                else if (direct.Contains(st)) straightLine.Add(a);
                else Site(v.Name, a.Value, a, false, deep: true);
            }
            foreach (var fn in AllDefs(ast))
            {
                var declared = TypeInference.WalkStatements(fn.Body.Statements).OfType<GlobalStmt>()
                    .SelectMany(g => g.Names).ToHashSet();
                if (declared.Count == 0) continue;
                foreach (var st in TypeInference.WalkStatements(fn.Body.Statements))
                    if (st is AssignStmt { Target: VariableExpr v } a && declared.Contains(v.Name))
                        Site(v.Name, a.Value, a, true);
            }
            // A straight-line store at the top level is ordered with the module's other code, so it
            // is left alone unless a def's store or a condition makes the order unknowable.
            foreach (var a in straightLine)
            {
                var n = ((VariableExpr)a.Target).Name;
                if (sites.TryGetValue(n, out var escaping) && escaping.Any(s => s.InFunction || s.Deep))
                    Site(n, a.Value, a, false, classify: true);
            }
            foreach (var (name, siteList) in sites)
            {
                var list = siteList;
                // An annotated name keeps its declaration: a number type holds numbers only, an
                // Optional holds None as well, anything else is not classified here.
                bool optional = false;
                if (annotated.TryGetValue(name, out var ann))
                {
                    if (ann.Contains("Optional") || ann.Contains("None")) optional = true;
                    else
                    {
                        var dt = DataTypeExtensions.StringToDataType(ann);
                        if (dt is not (DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16
                            or DataType.UINT32 or DataType.INT32 or DataType.FLOAT)) continue;
                        list = list.Append(('D', list[0].At, false, false)).ToList();
                    }
                }
                // A declared Optional module global that a function assigns: its tag is not shared
                // between the functions, so the function's store and the tests of `is None` never meet.
                if (optional && list.FirstOrDefault(s => s.InFunction) is { At: not null } inFn)
                    throw InModule(module, UserError(
                        $"'{name}' is declared Optional and assigned inside a function: a module global's None "
                        + "state is not shared between functions here, so this store would be dropped and `is None` "
                        + "tests would not see it. Keep a flag beside the value (`" + name + "_set = False`), or "
                        + "a sentinel value the program never stores, and test that instead.", inFn.At));
                // The same for a store at the module's top level that the compiler cannot fold: the
                // module's flow knows the tag, the function that reads the name does not.
                if (optional && list.FirstOrDefault(s => s.Deep) is { At: not null } deepSite)
                    throw InModule(module, UserError(
                        $"'{name}' is declared Optional and assigned here from a value the compiler cannot fold "
                        + "or under a condition, and a function reads it: the None state kept at module level is "
                        + "not shared with that function, so its `is None` test would answer for a store this "
                        + "one may have replaced. Keep a flag beside the value (`" + name + "_set = False`), or "
                        + "a sentinel value the program never stores, and test that instead.", deepSite.At));
                bool number = list.Any(s => s.Kind == 'D');
                // None here and a value of any kind elsewhere: the same mix, with no number to name.
                bool value = list.Any(s => s.Kind is 'V' or 'O');
                if (!number && !(value && !optional)) continue;
                foreach (var (kind, at, _, _) in list)
                {
                    if (kind == 'O' && number && !optional)
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and this call can hand back None, and a module "
                            + "global keeps one kind of value: the None would be dropped and every `is None` test "
                            + "would answer for a state the program does not reach. "
                            + $"Keep a flag beside the value (`{name}_set = False`) and test that, or use a sentinel value the program never stores.", at));
                    if (kind == 'N' && !optional && !number)
                        throw InModule(module, UserError(
                            $"'{name}' holds None here and another value elsewhere, and a module global keeps one "
                            + "kind of value: `is None` is decided for the None written here and no longer "
                            + "follows the later assignment. "
                            + $"Keep a flag beside the value (`{name}_set = False`) and test that, or use a sentinel value the program never stores.", at));
                    if (kind == 'N' && !optional)
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and None here, and a module global keeps one kind of "
                            + "value: this assignment would be dropped and every `is None` test would answer for a "
                            + "state the program does not reach. "
                            + $"Keep a flag beside the value (`{name}_set = False`) and test that, or use a sentinel value the program never stores.", at));
                    if (kind == 'S')
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and a tuple or list here, and a module global keeps "
                            + "one kind of value: this assignment would be dropped. Use a separate name for the "
                            + "sequence.", at));
                }
            }
        }
    }

    /// <summary>
    /// What a call to <paramref name="fn"/> hands back: 'N' nothing but None, 'O' a value or None,
    /// 'D' a number, 'V' some other value. Read from the annotation, else from its return statements.
    /// </summary>
    private static char ReturnShape(FunctionDef fn)
    {
        string rt = fn.ReturnType ?? "";
        if (rt is "None" or "void") return 'N';
        if (fn.ReturnMembers != null && fn.ReturnMembers.Contains("None")) return 'O';
        if (rt.Contains("Optional") || rt.Contains("None")) return 'O';
        if (rt.Length > 0)
            return DataTypeExtensions.StringToDataType(rt) is DataType.UINT8 or DataType.INT8 or DataType.UINT16
                or DataType.INT16 or DataType.UINT32 or DataType.INT32 or DataType.FLOAT ? 'D' : 'V';
        var nested = TypeInference.WalkStatements(fn.Body.Statements).OfType<FunctionDef>()
            .SelectMany(f => TypeInference.WalkStatements(f.Body.Statements)).ToHashSet();
        var returns = TypeInference.WalkStatements(fn.Body.Statements).OfType<ReturnStmt>()
            .Where(r => !nested.Contains(r)).ToList();
        int none = returns.Count(r => r.Value is null or NoneLiteral);
        if (none == returns.Count) return 'N';
        return none > 0 ? 'O' : 'V';
    }
}
