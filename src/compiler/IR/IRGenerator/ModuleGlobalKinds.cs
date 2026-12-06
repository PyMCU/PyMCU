using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    /// <summary>
    /// A module global that is None on one path and a number on another, and that more than one
    /// frame touches, is an optional module global: it keeps a tag byte beside its payload that
    /// every function shares (OptionalGlobals.cs). `x = 0` at module level with `global x; x = None`
    /// in a function, the other way round, a declared `x: Optional[uint8]` that a function assigns,
    /// and a store under a condition that a def tests, were lowered by dropping the assignment, so
    /// the program kept the other value and every test of it answered for a state the program
    /// never reaches. The scan finds them up front and registers them; it refuses where written
    /// what has no tag slot (a float, str, tuple, list or instance next to a None) and the module-
    /// only `x = None` ... `x = 5` that is not declared Optional.
    /// At the module's top level a direct literal store is classified; any other store there (one
    /// under an `if`, a loop or a `try`) is classified like a function's store, but only for a name
    /// some def reads or assigns: the module's own flow carries the None state of a name no other
    /// frame sees, and a straight-line store is ordered with the rest of the module's code. A
    /// store inside a function that declares the name `global`, or `m.x = ...` from another module,
    /// is classified further: a call to a function of this file reads its return shape (no value,
    /// a value or None, a number), and any other value is "some value" the store site checks.
    /// </summary>
    private void RefuseMixedKindModuleGlobals(ProgramNode mainAst, IReadOnlyDictionary<string, ProgramNode> modules)
    {
        pendingOptionalGlobals.Clear();
        optionalModuleGlobals.Clear();
        var files = modules.Select(kv => (Key: (string?)kv.Key, Ast: kv.Value)).Prepend((Key: (string?)null, Ast: mainAst)).ToList();
        // `m.name` written or read from another file (`import m` or `import m as q`): another frame
        // of the program touches that global, though no def of its own module does.
        var crossStores = new List<(string Module, string Name, AssignStmt At)>();
        var crossRefs = new HashSet<(string Module, string Name)>();
        foreach (var (_, fast) in files)
        {
            var alias = new Dictionary<string, string>();
            foreach (var imp in fast.Imports)
                if (imp.Symbols.Count == 0)
                    alias[string.IsNullOrEmpty(imp.ModuleAlias) ? imp.ModuleName : imp.ModuleAlias] = imp.ModuleName;
            if (alias.Count == 0) continue;
            foreach (var n in AstNodes(fast, descendIntoFunctions: true))
            {
                if (n is MemberAccessExpr { Object: VariableExpr v } ma && alias.TryGetValue(v.Name, out var target))
                    crossRefs.Add((target, ma.Member));
                if (n is AssignStmt { Target: MemberAccessExpr { Object: VariableExpr sv } tma } sa
                    && alias.TryGetValue(sv.Name, out var stored))
                    crossStores.Add((stored, tma.Member, sa));
            }
        }
        foreach (var (module, ast) in files)
        {
            var annotated = new Dictionary<string, string>();
            var annotatedMembers = new Dictionary<string, List<string>>();
            var annotatedInit = new Dictionary<string, Expression?>();
            foreach (var st in ast.GlobalStatements)
                switch (st)
                {
                    case AnnAssign a:
                        annotated[a.Target] = a.UnionMembers != null ? "Optional[" + a.Annotation + "]" : a.Annotation;
                        if (a.UnionMembers != null) annotatedMembers[a.Target] = a.UnionMembers;
                        annotatedInit[a.Target] = a.Value;
                        break;
                    case VarDecl d:
                        annotated[d.Name] = d.UnionMembers != null ? "Optional[" + d.VarType + "]" : d.VarType;
                        if (d.UnionMembers != null) annotatedMembers[d.Name] = d.UnionMembers;
                        annotatedInit[d.Name] = d.Init;
                        break;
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
            // What the payload slot of a name that may be None has to hold, from every number it is
            // stored: the range of the literals, the declared type of a call, or "unknown" (a value
            // computed at run time, which takes the widest slot).
            var evidence = new Dictionary<string, WidthEvidence>();
            void NoteWidthEvidence(string name, Expression? value)
            {
                if (!evidence.TryGetValue(name, out var e)) evidence[name] = e = new WidthEvidence();
                switch (value)
                {
                    case IntegerLiteral il: e.Lo = Math.Min(e.Lo, il.Value); e.Hi = Math.Max(e.Hi, il.Value); break;
                    case BooleanLiteral: e.Hi = Math.Max(e.Hi, 1); break;
                    case FloatLiteral: e.Float = true; break;
                    case UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral nl }: e.Lo = Math.Min(e.Lo, -nl.Value); break;
                    case UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: FloatLiteral }: e.Float = true; break;
                    case CallExpr { Callee: VariableExpr { Name: var fnName } }
                        when topDefs.TryGetValue(fnName, out var callee) && ReturnShape(callee) == 'D'
                            && DataTypeExtensions.StringToDataType(callee.ReturnType ?? "") is
                                (DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16 or DataType.UINT32 or DataType.INT32) and var rt:
                        e.Calls.Add(rt); break;
                    case CallExpr { Callee: VariableExpr { Name: var fn2 } }
                        when topDefs.TryGetValue(fn2, out var callee2) && callee2.ReturnType == "float": e.Float = true; break;
                    default: e.Unknown = true; break;
                }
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
                if (k is 'D' or 'V' or 'O') NoteWidthEvidence(name, value);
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
            if (module != null)
            {
                foreach (var (m, n) in crossRefs) if (m == module) seenByDef.Add(n);
                foreach (var (m, n, at) in crossStores)
                    // A float, str, tuple or list stored from here keeps the store's own refusal, which names
                    // the `m.x` it is written as and the file it is written in.
                    if (m == module && at.Value is not (StringLiteral or TupleExpr or ListExpr or DictExpr or SetExpr
                            or FloatLiteral or UnaryExpr { Operand: FloatLiteral }))
                        Site(n, at.Value, at, false, deep: true, classify: true);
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
                // A name that is None on one path and a number on another, and that a def reads,
                // keeps a tag byte beside its payload that every function sees: stored from a def, or
                // under a condition the module's own flow cannot order.
                bool crossFrame = seenByDef.Contains(name);
                annotatedInit.TryGetValue(name, out var declInit);
                bool declaredValue = optional && declInit is not (null or NoneLiteral);
                bool hasNone = optional || list.Any(s => s.Kind == 'N');
                bool hasValue = declaredValue || list.Any(s => s.Kind is 'D' or 'V' or 'O');
                bool sequence = list.Any(s => s.Kind == 'S');
                if (crossFrame && hasNone && hasValue && !sequence && list.Any(s => s.InFunction || s.Deep))
                {
                    annotatedMembers.TryGetValue(name, out var declMembers);
                    bool numeric = declMembers == null || declMembers.Where(m => m != "None")
                        .All(m => m == "bool" || DataTypeExtensions.StringToDataType(m)
                            is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16
                            or DataType.UINT32 or DataType.INT32);
                    var ev = evidence.TryGetValue(name, out var evv) ? evv : new WidthEvidence();
                    if (!numeric || ev.Float)
                    {
                        // Only a store the module's own flow cannot see is a problem: the others keep
                        // the machinery a local optional uses.
                        var offending = list.FirstOrDefault(s => s.At is AssignStmt
                            { Value: FloatLiteral or UnaryExpr { Operand: FloatLiteral } });
                        if ((offending.At != null ? offending : list.FirstOrDefault(s => s.InFunction || s.Deep)) is { At: not null } far)
                            throw InModule(module, UserError(
                                $"'{name}' can be None and is assigned here from another function (or from a value "
                                + "the compiler cannot fold), and only an integer or bool module global can be None "
                                + "and be shared between functions: a float, str, tuple, list, bytearray or instance "
                                + "has no tag slot beside it. Use a separate name for the value, or keep a flag "
                                + $"beside it (`{name}_set = False`) and test that.", far.At));
                    }
                    else
                    {
                        RefuseOtherBindingsOfSharedGlobal(module, ast, name);
                        var payload = declMembers != null ? UnionPayloadType(declMembers) : PayloadWidth(ev);
                        pendingOptionalGlobals.Add((ast, name, declMembers, payload, PayloadWidth(ev, ignoreUnknown: true)));
                        continue;
                    }
                }
                bool number = list.Any(s => s.Kind == 'D');
                // None here and a value of any kind elsewhere: the same mix, with no number to name.
                bool value = list.Any(s => s.Kind is 'V' or 'O');
                if (!number && !(value && !optional)) continue;
                // A sequence is named first: it is the store with no representation here, whatever else the name holds.
                foreach (var (kind, at, _, _) in list.OrderBy(s => s.Kind == 'S' ? 0 : 1))
                {
                    if (kind == 'O' && number && !optional)
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and this call can hand back None, and a module "
                            + "global that can be None has to say so: the None would be dropped and every `is None` "
                            + "test would answer for a state the program does not reach. "
                            + $"Declare it `{name}: Optional[{DeclaredNumberName(evidence, name)}] = ...` where it is first assigned.", at));
                    if (kind == 'N' && !optional && !number)
                        throw InModule(module, UserError(
                            $"'{name}' holds None here and another value elsewhere, and a module global that can "
                            + "be None has to say so: `is None` is decided for the None written here and no longer "
                            + "follows the later assignment. "
                            + $"Declare it `{name}: Optional[{DeclaredNumberName(evidence, name)}] = None`, or use a separate name for the other value.", at));
                    if (kind == 'N' && !optional)
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and None here, and a module global that can be "
                            + "None has to say so: this assignment would be dropped and every `is None` test would "
                            + "answer for a state the program does not reach. "
                            + $"Declare it `{name}: Optional[{DeclaredNumberName(evidence, name)}] = ...` where it is first assigned.", at));
                    if (kind == 'S')
                        throw InModule(module, UserError(
                            $"'{name}' holds a number elsewhere and a tuple or list here, and a module global keeps "
                            + "one kind of value: this assignment would be dropped. Use a separate name for the "
                            + "sequence.", at));
                }
            }
        }
        RefuseFromImportOfSharedGlobals(files);
    }

    /// <summary>
    /// `from m import x` binds a COPY of x at import time, in CPython and here: the name would not
    /// follow a later store to m.x, so an optional module global cannot be imported that way.
    /// </summary>
    private void RefuseFromImportOfSharedGlobals(List<(string? Key, ProgramNode Ast)> files)
    {
        foreach (var (ast, name, _, _, _) in pendingOptionalGlobals)
        {
            string? owner = files.First(f => ReferenceEquals(f.Ast, ast)).Key;
            if (owner == null) continue;
            foreach (var (fkey, fast) in files)
                foreach (var imp in fast.Imports)
                    if (imp.ModuleName == owner && imp.Symbols.Contains(name))
                        throw InModule(fkey, UserError(
                            $"'{name}' can be None and is reassigned in '{owner}'; CPython binds a copy at import, "
                            + $"so `from {owner} import {name}` would not follow it. Use `import {owner}` and "
                            + $"read `{owner}.{name}`.", imp));
        }
    }

    private static string DeclaredNumberName(Dictionary<string, WidthEvidence> evidence, string name) =>
        TypeName(evidence.TryGetValue(name, out var e) ? PayloadWidth(e) : DataType.INT32);

    /// <summary>
    /// A shared optional module global is stored by plain `x = ...` assignments. Any other form that
    /// binds the name inside a def that declares it `global` (a loop variable, an unpacking target,
    /// `with ... as`, a walrus) writes the payload without its tag, so it is refused where written.
    /// </summary>
    private void RefuseOtherBindingsOfSharedGlobal(string module, ProgramNode ast, string name)
    {
        foreach (var fn in AllDefs(ast))
        {
            var nodes = AstNodes(fn, descendIntoFunctions: false).ToList();
            if (!nodes.OfType<GlobalStmt>().Any(g => g.Names.Contains(name))) continue;
            foreach (var n in nodes)
            {
                bool binds = n switch
                {
                    ForStmt f => f.VarName == name || f.Var2Name == name,
                    TupleUnpackStmt t => t.Targets.Contains(name),
                    WithStmt w => w.AsName == name,
                    WalrusExpr w => w.VarName == name,
                    _ => false,
                };
                if (binds)
                    throw InModule(module, UserError(
                        $"'{name}' is a module global that can be None and is shared between functions; "
                        + $"assign it with `{name} = ...` so its None state is kept. A loop variable, an "
                        + "unpacking target, `with ... as` or `:=` would write the value and leave the tag stale.", n));
            }
        }
    }

    /// The narrowest slot that holds every number a name that may be None is stored: its literals
    /// by range, its calls by declared type, and the widest slot when any store is computed.
    private sealed class WidthEvidence
    {
        public long Lo, Hi;
        public bool Unknown, Float;
        public List<DataType> Calls = new();
    }

    private static DataType PayloadWidth(WidthEvidence e, bool ignoreUnknown = false)
    {
        if (e.Unknown && !ignoreUnknown) return DataType.INT32;
        DataType w = e.Lo >= 0
            ? (e.Hi <= 255 ? DataType.UINT8 : e.Hi <= 65535 ? DataType.UINT16 : DataType.UINT32)
            : (e.Lo >= -128 && e.Hi <= 127 ? DataType.INT8 : e.Lo >= -32768 && e.Hi <= 32767 ? DataType.INT16 : DataType.INT32);
        foreach (var c in e.Calls)
        {
            if (c.SizeOf() > w.SizeOf()) w = c;
            else if (c.SizeOf() == w.SizeOf() && c != w)
                w = w.SizeOf() >= 4 ? DataType.INT32 : (w.SizeOf() == 2 ? DataType.INT32 : DataType.INT16);
        }
        return w;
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
