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

using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

// A lookup table written as a plain list and read with an index only known at run time.
//
//     DIGITS = [0x3F, 0x06, 0x5B, ...]      # gfedcba, ten entries
//     def show(self, digit):
//         pattern = DIGITS[digit]
//
// This is how every 7-segment guide, every font and every gamma table is written, in
// CircuitPython and in MicroPython alike. An all-constant list lives as separate variables
// (`DIGITS__0`, `DIGITS__1`, ..), which is free and exactly right for a constant subscript
// and has nothing to index when the subscript is a run-time value: the program was refused
// and told to write `DIGITS: uint8[10] = [...]`, an annotation the idiom does not have.
//
// The values are constants and the table is never written, so the storage it wants is FLASH.
// It is materialised ON DEMAND, at the first run-time subscript that needs it, which is what
// keeps a table only ever indexed with a constant at zero cost: nothing is emitted for it and
// its element variables fold away as before.
public partial class IRGenerator
{
    // The constant elements of an all-constant list, filed under the same key as its size, so
    // a run-time subscript can build a flash table without going back to the AST.
    private readonly Dictionary<string, List<int>> ctArrayConstElements = new();

    // Builtins that read an iterable argument without ever storing into it --
    // `enumerate`, `reversed`, `len` and friends. The broad call-arg count treats
    // every argument as a potential store target, which is right for a user
    // function (an @inline callee's `param[i] = v` lands on the caller's array)
    // but vetoed the flash table a const sequence needs for its counter loop.
    private static readonly HashSet<string> ReadOnlyBuiltins = new(StringComparer.Ordinal)
    {
        "abs", "all", "any", "bin", "bool", "bytearray", "bytes", "callable", "chr",
        "dict", "divmod", "enumerate", "filter", "float", "format", "frozenset",
        "getattr", "hasattr", "hash", "hex", "id", "int", "isinstance", "issubclass",
        "iter", "len", "list", "map", "max", "memoryview", "min", "next", "oct",
        "ord", "pow", "print", "range", "repr", "reversed", "round", "set", "slice",
        "sorted", "str", "sum", "tuple", "type", "zip",
    };

    // Flash tables already materialised, keyed by the array they came from.
    private readonly Dictionary<string, string> materialisedConstTables = new();

    private int _constTableCounter;

    // The values of every MODULE-LEVEL all-constant list, by the name the source wrote,
    // collected before any function is lowered.
    //
    // The module's own statements run inside the synthesized main, so such a list is filed under
    // `main.<name>` while a plain function reading it looks under `<fn>.<name>` and then the bare
    // name. Both miss, and the subscript used to fall through to the register-bit path: a lookup
    // table read from an ordinary function reported "Bit index must be constant for reading",
    // about a program with no register in it. Collecting the values in the prescan answers it
    // whatever order the functions are lowered in.
    private readonly Dictionary<string, List<int>> moduleConstLists = new();
    private readonly HashSet<string> importedConstListKeys = new();

    // The list a bare name written in the frame being lowered names: the frame's module's own
    // (filed under its prefix, as its scalars and arrays are), a name imported from another
    // module, then the entry file's. Two modules binding `_t` are two lists.
    private string? ModuleConstListKey(string name)
    {
        string own = OwnModulePrefix();
        if (moduleConstLists.ContainsKey(own + name)) return own + name;
        if (TryImportedAlias(name, out var imported) && imported != null)
        {
            string viaImport = imported.Replace('.', '_') + "_" + AliasOriginal(name);
            if (moduleConstLists.ContainsKey(viaImport)) return viaImport;
        }
        return moduleConstLists.ContainsKey(name) ? name : null;
    }

    /// A list literal fixed while compiling: a name bound to one, or a module's top-level one
    /// reached by name or as `module.L`.
    private bool IsCompileTimeList(Expression e)
    {
        if (ResolveConstSequenceExpr(e) != null) return true;
        if (e is VariableExpr v) return !LocalScopeBinds(v.Name) && ModuleConstListKey(v.Name) != null;
        return e is MemberAccessExpr { Object: VariableExpr m } ma
            && moduleConstLists.ContainsKey(
                (TryImportedAlias(m.Name, out var real) && real != null ? real : m.Name).Replace('.', '_')
                + "_" + ma.Member);
    }

    private List<int>? ModuleConstListValues(string name)
        => ModuleConstListKey(name) is { } key ? moduleConstLists[key] : null;

    private void ScanModuleConstLists(ProgramNode mainAst, IReadOnlyDictionary<string, ProgramNode> importedModules)
    {
        materialisedConstTables.Clear();
        ctArrayConstElements.Clear();
        moduleConstLists.Clear();
        importedConstListKeys.Clear();
        _constTableCounter = 0;

        foreach (var (prefix, prog) in importedModules
                     .Select(kv => (kv.Key.Replace('.', '_') + "_", kv.Value))
                     .Prepend(("", mainAst)))
        {
            foreach (var stmt in prog.GlobalStatements)
            {
                if (stmt is not AssignStmt { Target: VariableExpr mv } ga) continue;
                var elements = ga.Value switch
                {
                    ListExpr le => le.Elements,
                    TupleExpr tp => tp.Elements,
                    _ => null,
                };
                if (elements is { Count: > 0 } && ConstValuesOf(elements) is { } values)
                {
                    moduleConstLists[prefix + mv.Name] = values;
                    if (prefix.Length > 0) importedConstListKeys.Add(prefix + mv.Name);
                }
            }
        }
    }

    /// Every write the program makes to a name, counted over every module, before any function
    /// is lowered: (writes, stores into the name's storage, names an AnnAssign gives a value,
    /// names a `for` loop binds). Reads the syntax only.
    internal static (Dictionary<string, int> Writes, Dictionary<string, int> Stores,
                     HashSet<string> AnnAssigned, HashSet<string> ForVars)
        ScanNameWrites(ProgramNode mainAst, IEnumerable<ProgramNode> importedModules)
    {
        var nameWriteCounts = new Dictionary<string, int>();
        var nameStoreCounts = new Dictionary<string, int>();
        var annAssignValueNames = new HashSet<string>();
        var forLoopVarNames = new HashSet<string>();

        // Every function the program defines, so the call-arg count below can tell a
        // builtin (`enumerate(xs)` reads; it cannot store) from a user function whose
        // inline expansion could write the sequence it is handed.
        var programFunctions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prog in importedModules.Prepend(mainAst))
        foreach (var node in AstNodes(prog, descendIntoFunctions: true))
            if (node is FunctionDef fdef) programFunctions.Add(fdef.Name);

        void Note(string? name)
        {
            if (string.IsNullOrEmpty(name)) return;
            nameWriteCounts[name!] = nameWriteCounts.GetValueOrDefault(name!) + 1;
        }

        void NoteStore(string? name)
        {
            if (string.IsNullOrEmpty(name)) return;
            nameStoreCounts[name!] = nameStoreCounts.GetValueOrDefault(name!) + 1;
        }

        void NoteTarget(Expression? target)
        {
            switch (target)
            {
                case VariableExpr ve: Note(ve.Name); break;
                case IndexExpr { Target: VariableExpr iv }: Note(iv.Name); NoteStore(iv.Name); break;
                // A field is counted under its MEMBER name, which is what the field-held table
                // is checked against: `self._levels = levels` is the one binding that creates it
                // and `self._levels[i] = v` is the write that rules flash out.
                case MemberAccessExpr me: Note(me.Member); break;
                case IndexExpr { Target: MemberAccessExpr im }: Note(im.Member); NoteStore(im.Member); break;
                case TupleExpr te: foreach (var el in te.Elements) NoteTarget(el); break;
            }
        }

        foreach (var prog in importedModules.Prepend(mainAst))
        foreach (var node in AstNodes(prog, descendIntoFunctions: true))
        {
            switch (node)
            {
                // A plain assignment is a DEFINITION: it says what the name holds from here
                // on, and the bindings follow it (the cached layout is dropped when the values
                // are re-recorded). What corrupts a table laid in flash is a store INTO it,
                // which is the IndexExpr case below.
                //
                // Counting definitions cost two real programs: two classes that each define a
                // field called `chars` lost the layout for both, and a field taking what its
                // constructor was handed (`self._levels = levels`) lost it for itself.
                case AssignStmt { Target: IndexExpr } asgIdx: NoteTarget(asgIdx.Target); break;
                case AssignStmt: break;
                case AugAssignStmt aug: NoteTarget(aug.Target); break;
                case AnnAssign ann:
                    Note(ann.Target);
                    if (ann.Value != null) annAssignValueNames.Add(ann.Target);
                    break;
                case ForStmt fs: Note(fs.VarName); forLoopVarNames.Add(fs.VarName); break;
                case CallExpr call:
                    // A table handed to a function could be stored through there, and such a
                    // write lands on the element variables rather than on the table in flash.
                    // Declining costs nothing: the program keeps the behaviour it has today.
                    // The exception is a bare call to a builtin that only reads -- an
                    // `enumerate(buf)` or `reversed(tab)` never stores into the sequence,
                    // and counting it vetoed the counter loop the unroll policy asks for.
                    // A user function named like a builtin still counts.
                    if (call.Callee is VariableExpr calleeBare
                        && ReadOnlyBuiltins.Contains(calleeBare.Name)
                        && !programFunctions.Contains(calleeBare.Name))
                        break;
                    // `xs.extend(...)`: the receiver is the thing written, and no argument
                    // position carries it. Without the note the const-sequence fold keeps
                    // answering `xs[k]` with the literal's own elements after the name grew
                    // -- `xs = [9, 9]; xs.extend([1, 2]); xs[2]` folded against size 2.
                    if (call.Callee is MemberAccessExpr
                        {
                            Member: "append" or "extend" or "insert" or "remove"
                                or "pop" or "clear" or "sort" or "reverse",
                            Object: VariableExpr mutObj
                        })
                    {
                        Note(mutObj.Name);
                        NoteStore(mutObj.Name);
                    }
                    foreach (var arg in call.Args)
                    {
                        if (arg is VariableExpr av) Note(av.Name);
                        else if (arg is KeywordArgExpr { Value: VariableExpr kv }) Note(kv.Name);
                        else if (arg is StarArgExpr { Value: VariableExpr sv }) Note(sv.Name);
                        else if (arg is DoubleStarArgExpr { Value: VariableExpr dv }) Note(dv.Name);
                    }
                    break;
            }
        }
        return (nameWriteCounts, nameStoreCounts, annAssignValueNames, forLoopVarNames);
    }

    /// <summary>
    /// Whether any @inline expansion open right now stores through one of its own parameters
    /// (`p[i] = v`, `p[i] += v`). A literal handed down the chain can only be written through
    /// such a store; a same-named buffer written in some other function is another object.
    /// </summary>
    private bool ActiveExpansionsStoreThroughParams()
    {
        foreach (var ctx in inlineStack)
        {
            FunctionDef? fd = inlineFunctions.TryGetValue(ctx.CalleeName, out var f1) ? f1
                : methodAstByName.TryGetValue(ctx.CalleeName, out var f2) ? f2
                : instanceMethodDefs.TryGetValue(ctx.CalleeName, out var f3) ? f3
                : null;
            if (fd == null) return true;   // cannot see the body: assume it writes
            var ps = new HashSet<string>(fd.Params.Select(p => p.Name));
            foreach (var st in TypeInference.WalkStatements(fd.Body.Statements))
            {
                Expression? t = st switch
                {
                    AssignStmt a => a.Target,
                    AugAssignStmt au => au.Target,
                    _ => null,
                };
                if (t is IndexExpr { Target: VariableExpr tv } && ps.Contains(tv.Name)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The elements of a compile-time list of numbers, as constants, or null when any element
    /// is not one.
    /// </summary>
    private List<int>? ConstValuesOf(IEnumerable<Expression> elements)
    {
        var values = new List<int>();
        foreach (var e in elements)
        {
            if (!TryEvalElemConst(e, out int v)) return null;
            values.Add(v);
        }
        return values.Count > 0 ? values : null;
    }

    /// <summary>
    /// The same materialisation for a list that never became an array: one bound to a parameter,
    /// or one held in a `self` field. <paramref name="cacheKey"/> names the binding so repeated
    /// subscripts share one table; <paramref name="writtenName"/> is the source name whose
    /// writes decide whether the values can live in flash at all, and
    /// <paramref name="bindings"/> is kept for call sites that pass a name which is legitimately
    /// written, such as the key row of a table whose own name is.
    /// </summary>
    private string? TryMaterialiseConstTableFromValues(string cacheKey, string writtenName,
                                                       List<int> values, int bindings = 0,
                                                       bool storeOnly = false)
    {
        if (materialisedConstTables.TryGetValue(cacheKey, out var already)) return already;
        if (values.Count == 0) return null;
        // storeOnly counts only stores INTO the name's storage: a name handed to a call reads
        // as written under the broad count, which would veto every `helper(table)` program
        // whose helper only subscripts (PyMCU#258).
        var counts = storeOnly ? facts.NameStoreCounts : facts.NameWriteCounts;
        if (counts.GetValueOrDefault(writtenName) > bindings) return null;

        DataType elemDt = WidestElemType(values);
        int elemSize = elemDt.SizeOf();
        string name = "__cttab_" + (++_constTableCounter) + "_" + Sanitise(writtenName);

        var bytes = new List<int>(values.Count * elemSize);
        foreach (int v in values)
            for (int b = 0; b < elemSize; b++)
                bytes.Add((v >> (8 * b)) & 0xFF);

        pendingFlashData.Add(new FlashData(name, bytes));
        flashArrays.Add(name);
        arraySizes[name] = values.Count;
        bufferLogicalLen[name] = values.Count;
        arrayElemTypes[name] = elemDt;

        materialisedConstTables[cacheKey] = name;
        return name;
    }

    /// <summary>
    /// Turns the all-constant array filed under <paramref name="key"/> into a flash table and
    /// returns the table's name, or null when it cannot: the values were never recorded, or
    /// the program binds the name more than the once that created the table. Each array is
    /// materialised at most once, however many run-time subscripts reach it.
    /// </summary>
    private string? TryMaterialiseConstTable(string key)
    {
        if (materialisedConstTables.TryGetValue(key, out var already)) return already;
        if (!ctArrayConstElements.TryGetValue(key, out var values) || values.Count == 0) return null;

        int dot = key.LastIndexOf('.');
        string bare = dot >= 0 ? key[(dot + 1)..] : key;
        // An annotated declaration (`t: uint8[16] = [...]`) counts as one write -- it IS
        // the binding that created these values -- so the veto allows it on top of the
        // zero a plain `t = [...]` would show.
        if (facts.NameWriteCounts.GetValueOrDefault(bare)
                > (facts.AnnAssignValueNames.Contains(bare) ? 1 : 0)) return null;

        DataType elemDt = arrayElemTypes.TryGetValue(key, out var dt) && dt != DataType.UNKNOWN
            ? dt : WidestElemType(values);
        int elemSize = elemDt.SizeOf();
        string name = "__cttab_" + (++_constTableCounter) + "_" + Sanitise(bare);

        // FlashData is byte-oriented and the element is stored little-endian, which is what the
        // flash branch of the subscript lowering already knows how to read back, so a table of
        // 16-bit entries needs no new IR node and no backend change.
        var bytes = new List<int>(values.Count * elemSize);
        foreach (int v in values)
            for (int b = 0; b < elemSize; b++)
                bytes.Add((v >> (8 * b)) & 0xFF);

        pendingFlashData.Add(new FlashData(name, bytes));
        flashArrays.Add(name);
        arraySizes[name] = values.Count;
        bufferLogicalLen[name] = values.Count;
        arrayElemTypes[name] = elemDt;

        materialisedConstTables[key] = name;
        return name;
    }


    // ------------------------------------------------------------------ dict of rows
    //
    // `{0: [1,1,1,1,1,1,0], 1: [0,1,1,0,0,0,0], ...}` is the canonical digit table, and every
    // font and every gamma curve is written the same way. It is not a container: it is ten rows
    // of seven constants, a rectangle with a known shape, so it is a flat table in flash and the
    // key picks the row.
    //
    // A ROW VIEW is what a run-time lookup yields: the table, the row width, and the run-time
    // row index. It is not a value -- there is nothing to hold seven bytes in -- so it lives
    // under the name it was assigned to, and `row[k]`, `len(row)`, `for v in row` and
    // `zip(seq, row)` read through it.
    private readonly Dictionary<string, (string Table, int Width, Val Index)> rowViews = new();

    /// <summary>
    /// The rows of a dict whose values are all lists of the same length and all constants,
    /// with the constant integer key of each. Character codes count: a one-character string
    /// literal folds to its code, which is what makes `ch in table` work against a run-time
    /// byte. Null when the dict is not that rectangle.
    /// </summary>
    private List<(int Key, List<int> Row)>? DictKeyedRows(Frontend.DictExpr d)
    {
        if (d.Entries.Count == 0) return null;
        var rows = new List<(int Key, List<int> Row)>();
        var seen = new HashSet<int>();
        int width = -1;
        foreach (var (kE, vE) in d.Entries)
        {
            int key;
            switch (kE)
            {
                case IntegerLiteral kl: key = kl.Value; break;
                case BooleanLiteral kb: key = kb.Value ? 1 : 0; break;
                case UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral kn }:
                    key = -kn.Value; break;
                // A multi-character key is an interned id, which no run-time value can equal,
                // so a table keyed by one cannot be indexed at run time and is not this shape.
                case StringLiteral ks when ks.Value.Length == 1: key = ks.Value[0]; break;
                default: return null;
            }
            if (!seen.Add(key)) return null;

            var elements = vE switch
            {
                ListExpr le => le.Elements,
                TupleExpr te => te.Elements,
                _ => null,
            };
            if (elements == null) return null;
            if (ConstValuesOf(elements) is not { } values) return null;
            if (width < 0) width = values.Count;
            else if (values.Count != width) return null;                     // not a rectangle
            rows.Add((key, values));
        }
        return width > 0 ? rows : null;
    }

    /// <summary>Just the rows, in the order written.</summary>
    private List<List<int>>? DictRows(Frontend.DictExpr d)
        => DictKeyedRows(d)?.Select(r => r.Row).ToList();

    /// <summary>
    /// Lays the rows out end to end in flash and returns the table name, or null when the values
    /// cannot live there. Row k starts at k * width.
    /// </summary>
    private string? MaterialiseDictRows(string cacheKey, string writtenName, List<List<int>> rows,
                                        int bindings = 1)
    {
        var flat = new List<int>();
        foreach (var row in rows) flat.AddRange(row);
        return TryMaterialiseConstTableFromValues(cacheKey, writtenName, flat, bindings);
    }

    /// <summary>
    /// The ROW INDEX a key selects, for a rectangle whose keys are arbitrary constants.
    /// Contiguous ascending keys are a subtraction; anything else is a search over a key row
    /// laid in flash next to the rectangle, so a 96-glyph font costs the same code as a
    /// 7-glyph one. A key that matches nothing raises KeyError, which is what the author's own
    /// `if k not in table: raise` has usually excluded already.
    /// </summary>
    private Val EmitDictRowIndex(List<(int Key, List<int> Row)> rows, string cacheKey,
                                 string writtenName, Val keyVal)
    {
        int n = rows.Count;
        bool contiguous = true;
        for (int i = 1; i < n && contiguous; i++)
            if (rows[i].Key != rows[0].Key + i) contiguous = false;

        if (contiguous)
        {
            int baseKey = rows[0].Key;
            Temporary idx = MakeTemp(DataType.UINT16);
            if (baseKey == 0) Emit(new Copy(keyVal, idx));
            else Emit(new Binary(BinaryOp.Sub, keyVal, new Constant(baseKey), idx));
            EmitKeyErrorIfOutOfRange(idx, n);
            return idx;
        }

        // The keys, in the order written, as their own flash table. It is a separate table so
        // the rectangle stays exactly the bytes the rows have.
        string? keysTable = TryMaterialiseConstTableFromValues(
            "dictkeys:" + cacheKey, writtenName + "_keys",
            rows.Select(r => r.Key).ToList(), bindings: int.MaxValue);
        if (keysTable == null)
        {
            // No table to search: fall back to a compare chain, which is what the scalar dict
            // lookup does and costs one compare per key.
            Temporary chainIdx = MakeTemp(DataType.UINT16);
            string chainEnd = MakeLabel();
            Emit(new Copy(new Constant(n), chainIdx));
            for (int i = 0; i < n; i++)
            {
                string next = MakeLabel();
                Emit(new JumpIfNotEqual(keyVal, new Constant(rows[i].Key), next));
                Emit(new Copy(new Constant(i), chainIdx));
                Emit(new Jump(chainEnd));
                Emit(new Label(next));
            }
            Emit(new Label(chainEnd));
            EmitKeyErrorIfOutOfRange(chainIdx, n);
            return chainIdx;
        }

        Temporary found = MakeTemp(DataType.UINT16);
        Temporary i2 = MakeTemp(DataType.UINT16);
        string loop = MakeLabel(), done = MakeLabel(), next2 = MakeLabel();
        Emit(new Copy(new Constant(n), found));       // n means "not found"
        Emit(new Copy(new Constant(0), i2));
        Emit(new Label(loop));
        Emit(new JumpIfGreaterOrEqual(i2, new Constant(n), done));
        Temporary k = MakeTemp(DataType.UINT8);
        Emit(new ArrayLoadFlash(keysTable, i2, k));
        Emit(new JumpIfNotEqual(k, keyVal, next2));
        Emit(new Copy(i2, found));
        Emit(new Jump(done));
        Emit(new Label(next2));
        Emit(new AugAssign(BinaryOp.Add, i2, new Constant(1)));
        Emit(new Jump(loop));
        Emit(new Label(done));
        EmitKeyErrorIfOutOfRange(found, n);
        return found;
    }

    private void EmitKeyErrorIfOutOfRange(Val idx, int n)
    {
        string ok = MakeLabel();
        Emit(new JumpIfLessThan(idx, new Constant(n), ok));
        EmitRaiseUnwind(new Constant(4 /* KeyError */), unhandledInMain: true);
        Emit(new Label(ok));
    }

    /// <summary>
    /// The row view a name holds, following the same qualification order every other lookup
    /// here uses. Null when the name is not one.
    /// </summary>
    private (string Table, int Width, Val Index)? ResolveRowView(string name)
    {
        string?[] candidates =
        {
            !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix + name : null,
            !string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : null,
            name,
        };
        foreach (var c in candidates)
            if (c != null && rowViews.TryGetValue(c, out var rv)) return rv;
        return null;
    }

    /// <summary>
    /// The flash offset of element <paramref name="k"/> of a row: `index * width + k`, folded
    /// when the row index is itself a constant.
    /// </summary>
    private Val EmitRowOffset((string Table, int Width, Val Index) rv, int k)
    {
        if (rv.Index is Constant ic) return new Constant(ic.Value * rv.Width + k);
        Temporary scaled = MakeTemp(DataType.UINT16);
        Emit(new Binary(BinaryOp.Mul, rv.Index, new Constant(rv.Width), scaled));
        if (k == 0) return scaled;
        Temporary off = MakeTemp(DataType.UINT16);
        Emit(new Binary(BinaryOp.Add, scaled, new Constant(k), off));
        return off;
    }

    private static string Sanitise(string s)
        => new(s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}
