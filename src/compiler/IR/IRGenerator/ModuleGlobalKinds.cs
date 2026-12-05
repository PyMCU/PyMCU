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
    /// it where the odd assignment is written; `x: Optional[uint8] = 0` is the form that compiles.
    /// Only literal values are classified, so a call result or a name is never taken for a kind.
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
            // name -> (kind, statement) for every assignment of a literal to a global of this file
            var sites = new Dictionary<string, List<(char Kind, Statement At)>>();
            void Site(string name, Expression? value, Statement at)
            {
                char k = value switch
                {
                    NoneLiteral => 'N',
                    IntegerLiteral or FloatLiteral or BooleanLiteral => 'D',
                    UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral or FloatLiteral } => 'D',
                    TupleExpr or ListExpr => 'S',
                    _ => '?',
                };
                if (k == '?') return;
                if (!sites.TryGetValue(name, out var l)) sites[name] = l = new();
                l.Add((k, at));
            }
            foreach (var st in ast.GlobalStatements)
                if (st is AssignStmt { Target: VariableExpr v } a) Site(v.Name, a.Value, a);
            foreach (var fn in AllDefs(ast))
            {
                var declared = TypeInference.WalkStatements(fn.Body.Statements).OfType<GlobalStmt>()
                    .SelectMany(g => g.Names).ToHashSet();
                if (declared.Count == 0) continue;
                foreach (var st in TypeInference.WalkStatements(fn.Body.Statements))
                    if (st is AssignStmt { Target: VariableExpr v } a && declared.Contains(v.Name))
                        Site(v.Name, a.Value, a);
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
                        list = list.Append(('D', list[0].At)).ToList();
                    }
                }
                bool number = list.Any(s => s.Kind == 'D');
                if (!number) continue;
                foreach (var (kind, at) in list)
                {
                    if (kind == 'N' && !optional)
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and None here, and a module global keeps one kind of "
                            + "value: this assignment would be dropped and every `is None` test would answer for a "
                            + $"state the program does not reach. Declare it `{name}: Optional[uint8] = ...` (or the "
                            + "width you need) where it is defined, or keep None out of it.", at));
                    if (kind == 'S')
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and a tuple or list here, and a module global keeps "
                            + "one kind of value: this assignment would be dropped. Use a separate name for the "
                            + "sequence.", at));
                }
            }
        }
    }
}
