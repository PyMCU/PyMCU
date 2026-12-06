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

using PyMCU.Common;
using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    public int EvaluateConstantExpr(Expression expr)
    {
        if (expr is IntegerLiteral num) return num.Value;

        // `True` and `False` are 1 and 0 (#372). A bool IS an integer on this target -- the
        // roadmap says `bool` aliases `uint8` -- and every other reader of a boolean literal
        // here already says so. This one did not, so it threw "Not a constant expression", and
        // a module-level `FLAG = True` fell out of the ALL-CAPS constant path into the mutable
        // one. `if FLAG:` was then a run-time branch and BOTH sides were lowered, which is how
        // adafruit_hcsr04 compiled `self._echo.clear()` against the DigitalInOut it does not
        // use. The same program with `FLAG = 1` folded, which is what said the limit was the
        // reader and not the model.
        if (expr is BooleanLiteral boolLit) return boolLit.Value ? 1 : 0;

        if (expr is StringLiteral str)
        {
            if (!stringLiteralIds.ContainsKey(str.Value))
            {
                stringLiteralIds[str.Value] = nextStringId;
                stringIdToStr[nextStringId] = str.Value;
                nextStringId++;
            }

            return stringLiteralIds[str.Value];
        }

        if (expr is CallExpr call)
        {
            if (call.Callee is VariableExpr varExpr)
            {
                if (((varExpr.Name == "ptr" && intrinsicNames.Contains("ptr")) || varExpr.Name == "PIORegister") &&
                    call.Args.Count == 1)
                {
                    return EvaluateConstantExpr(call.Args[0]);
                }

                if (varExpr.Name == "const" && intrinsicNames.Contains("const") && call.Args.Count == 1)
                {
                    return EvaluateConstantExpr(call.Args[0]);
                }

                // `bytearray(self._n * len(self.devs))` -- the size an Adafruit driver computes
                // from a field and the length of a compile-time sequence field. len() has a
                // lowering in expression position already; the constant evaluator needs the
                // same answer without emitting IR, so a fixed-size buffer is what the field
                // gets instead of a runtime-sized arena allocation.
                if (varExpr.Name == "len" && call.Args.Count == 1)
                {
                    if (TryConstSeqLength(call.Args[0], out int seqLen)) return seqLen;
                    throw UserError(
                        "len() in a compile-time expression needs a compile-time sequence -- '" +
                        (DescribeOperand(call.Args[0]) ?? "the operand") + "' is not one (not a "
                        + "constant list/tuple, a fixed-size array, a compile-time string, or a "
                        + "compile-time sequence field)", call.Args[0]);
                }
            }
        }

        if (expr is VariableExpr varE)
        {
            // Compile-time constants from loop unrolling / inline expansion (e.g. `i`
            // in `for i in range(n)` or an enumerate index). This lets address
            // expressions like `ptr(BASE + 4 * i)` fold to a constant MemoryAddress
            // inside an unrolled loop, instead of degrading to a runtime pointer.
            if (constantVariables.TryGetValue(currentInlinePrefix + varE.Name, out int cvip)) return cvip;
            if (!string.IsNullOrEmpty(currentFunction) &&
                constantVariables.TryGetValue(currentFunction + "." + varE.Name, out int cvf)) return cvf;
            if (constantVariables.TryGetValue(varE.Name, out int cvb)) return cvb;

            // A function-local that was last assigned a constant. Consulted ONLY where the
            // caller asked for it: this evaluator answers array sizes, addresses and `assert`
            // too, and folding a local into those would turn `x: uint8 = 1` followed by
            // `assert x == 2` into a compile error -- a decision of its own, not this one.
            // The range unroller asks, because deciding a trip count at compile time is exactly
            // what it is for (#326).
            if (foldLocalConstants)
            {
                if (localConstantValues.TryGetValue(currentInlinePrefix + varE.Name, out int lcip)) return lcip;
                if (!string.IsNullOrEmpty(currentFunction) &&
                    localConstantValues.TryGetValue(currentFunction + "." + varE.Name, out int lcf)) return lcf;
                if (localConstantValues.TryGetValue(varE.Name, out int lcb)
                    && !ForeignFlowRead(varE.Name)) return lcb;
            }

            string lookup = currentModulePrefix + varE.Name;
            if (globals.TryGetValue(lookup, out var globalSym))
            {
                if (!globalSym.IsMemoryAddress) return globalSym.Value;
            }

            // The entry file's own constants are filed under the bare name, and inside one of its
            // classes the prefix above is the class's (`Bus_`), so the lookup missed them: a
            // `bytearray(NB)` in a method failed once a loop dropped the fact that held the value.
            // Code of an imported module never reads the entry file's names, and a name the frame
            // binds is its own.
            if (!OwningModulePrefixes().Any() && !LocalScopeBinds(varE.Name)
                && globals.TryGetValue(varE.Name, out var entrySym) && !entrySym.IsMemoryAddress)
                return entrySym.Value;

            foreach (var modName in modules.Keys)
            {
                string modKey = modName + "_" + varE.Name;
                if (globals.TryGetValue(modKey, out var modSym))
                {
                    if (!modSym.IsMemoryAddress) return modSym.Value;
                }
            }
        }

        // Fold constant arithmetic so register definitions can use a readable
        // `BASE + offset` form, e.g. `UART0_DR: ptr[uint32] = ptr(UART0_BASE + 0x00)`.
        // Without this, only literal-address registers (the AVR `ptr(0x23)` style)
        // resolved to a MemoryAddress; expression-based addresses (RP2040 / CH32V
        // peripheral maps) fell through to the catch in ScanGlobals and were
        // mis-registered as mutable SRAM globals.
        if (expr is BinaryExpr bin)
        {
            int l = EvaluateConstantExpr(bin.Left);
            int r = EvaluateConstantExpr(bin.Right);
            switch (bin.Op)
            {
                case PyMCU.Frontend.BinaryOp.Add:    return l + r;
                case PyMCU.Frontend.BinaryOp.Sub:    return l - r;
                case PyMCU.Frontend.BinaryOp.Mul:    return l * r;
                case PyMCU.Frontend.BinaryOp.Div:    return l / r;
                case PyMCU.Frontend.BinaryOp.FloorDiv: return l / r;
                case PyMCU.Frontend.BinaryOp.Mod:    return l % r;
                case PyMCU.Frontend.BinaryOp.BitAnd: return l & r;
                case PyMCU.Frontend.BinaryOp.BitOr:  return l | r;
                case PyMCU.Frontend.BinaryOp.BitXor: return l ^ r;
                case PyMCU.Frontend.BinaryOp.LShift: return l << r;
                case PyMCU.Frontend.BinaryOp.RShift: return l >> r;
                case PyMCU.Frontend.BinaryOp.Equal: return l == r ? 1 : 0;
                case PyMCU.Frontend.BinaryOp.NotEqual: return l != r ? 1 : 0;
                case PyMCU.Frontend.BinaryOp.Less: return l < r ? 1 : 0;
                case PyMCU.Frontend.BinaryOp.LessEq: return l <= r ? 1 : 0;
                case PyMCU.Frontend.BinaryOp.Greater: return l > r ? 1 : 0;
                case PyMCU.Frontend.BinaryOp.GreaterEq: return l >= r ? 1 : 0;
            }
        }

        // `0x10 if self.page_addressing else 0x00` in a for-in tuple (adafruit_ssd1306
        // init_display). The condition and both arms are the same constant expressions
        // this evaluator already answers, so the chosen arm is a number.
        if (expr is TernaryExpr tern)
            return EvaluateConstantExpr(tern.Condition) != 0
                ? EvaluateConstantExpr(tern.TrueVal)
                : EvaluateConstantExpr(tern.FalseVal);

        if (expr is UnaryExpr un)
        {
            int v = EvaluateConstantExpr(un.Operand);
            switch (un.Op)
            {
                case PyMCU.Frontend.UnaryOp.Negate: return -v;
                case PyMCU.Frontend.UnaryOp.BitNot: return ~v;
            }
        }

        // `byteorder_tuple[0] + 1` where the name is bound to a compile-time sequence
        // (adafruit_pixelbuf's `self._byteorder_tuple = (byteorder_tuple[0] + 1, ...)`):
        // the subscript is the literal's element, folded like the literal itself.
        if (expr is IndexExpr cix && cix.Index is IntegerLiteral cii
            && ResolveConstSequenceExpr(cix.Target) is { } cixElems)
        {
            int ci = cii.Value < 0 ? cixElems.Count + cii.Value : cii.Value;
            if (ci >= 0 && ci < cixElems.Count)
                return EvaluateConstantExpr(cixElems[ci]);
        }

        // `bytearray(self._number_of_shift_registers)` after
        // `self._number_of_shift_registers = n` with a compile-time n (adafruit_74hc595).
        // The field store already recorded the constant under the flattened name; this
        // lookup must not VisitExpression, which would emit IR for a size the program
        // treats as a compile-time fact.
        if (expr is MemberAccessExpr mem && mem.Object is VariableExpr mve)
        {
            string owner = ResolveNameKey(mve.Name);
            if (AliasedInstanceName(owner) is { } aliasedInst)
                owner = aliasedInst;
            string flat = owner + "_" + mem.Member;
            if (constantVariables.TryGetValue(flat, out int fcv)) return fcv;
            if (!string.IsNullOrEmpty(currentInlinePrefix)
                && constantVariables.TryGetValue(currentInlinePrefix + mve.Name + "_" + mem.Member, out int fcip))
                return fcip;
            if (!string.IsNullOrEmpty(currentFunction)
                && constantVariables.TryGetValue(currentFunction + "." + mve.Name + "_" + mem.Member, out int fcf))
                return fcf;
        }

        throw UserError("Not a constant expression", expr);
    }

    /// <summary>
    /// Records, for the function about to be lowered, the narrowest type that holds every
    /// integer literal assigned to each unannotated local. A name is recorded ONLY when the
    /// compiler can see all of its assignments and all of them are plain integer literals:
    /// one augmented assignment, one call, one loop variable or one unpack target and the name
    /// is dropped, because then the width depends on something this scan does not evaluate.
    /// </summary>
    private void CollectLiteralOnlyLocalWidths(FunctionDef funcNode)
    {
        literalOnlyLocalWidths = CollectLiteralOnlyWidths(
            new List<Statement> { funcNode.Body }, funcNode.Params.Select(p => p.Name));
    }

    /// <summary>
    /// Shared by the local and module-level scans: walks <paramref name="body"/> and returns the
    /// narrowest type that holds every integer literal assigned to each name, for the names whose
    /// assignments are ALL plain literals. Names in <paramref name="preDropped"/> never qualify.
    /// </summary>
    private static Dictionary<string, DataType> CollectLiteralOnlyWidths(
        IEnumerable<Statement> body, IEnumerable<string> preDropped)
    {
        var result = new Dictionary<string, DataType>();
        var bounds = new Dictionary<string, (long Min, long Max)>();
        var dropped = new HashSet<string>();

        foreach (var p in preDropped) dropped.Add(p);

        void Bind(string name, Expression? value)
        {
            // `-5` parses as a negation over a literal, and it is as much a literal as `5`.
            if (value is UnaryExpr { Op: PyMCU.Frontend.UnaryOp.Negate, Operand: IntegerLiteral neg })
                value = new IntegerLiteral(-neg.Value);

            if (value is IntegerLiteral lit && !dropped.Contains(name))
            {
                // The number, not the pattern: `M = 0xFFFFFFFF` is a uint32, not an int8 -1.
                long lv = lit.Unsigned ? (uint)lit.Value : lit.Value;
                if (bounds.TryGetValue(name, out var b))
                    bounds[name] = (Math.Min(b.Min, lv), Math.Max(b.Max, lv));
                else
                    bounds[name] = (lv, lv);
                return;
            }

            dropped.Add(name);
        }

        void Walk(Statement st)
        {
            switch (st)
            {
                case AssignStmt a when a.Target is VariableExpr av: Bind(av.Name, a.Value); return;
                case AnnAssign an: dropped.Add(an.Target); return;
                // An unannotated module-level `b = 5` parses as a VarDecl with an empty type,
                // which is a literal binding like any other; only a written annotation means
                // the user has already chosen the width.
                case VarDecl vd when string.IsNullOrEmpty(vd.VarType): Bind(vd.Name, vd.Init); return;
                case VarDecl vd: dropped.Add(vd.Name); return;
                case AugAssignStmt aug when aug.Target is VariableExpr augv: dropped.Add(augv.Name); return;
                case TupleUnpackStmt tu: foreach (var t in tu.Targets) dropped.Add(t); return;
                case ForStmt f:
                    dropped.Add(f.VarName);
                    if (!string.IsNullOrEmpty(f.Var2Name)) dropped.Add(f.Var2Name);
                    return;
                case WithStmt wi:
                    if (!string.IsNullOrEmpty(wi.AsName)) dropped.Add(wi.AsName);
                    return;
                case MatchStmt m:
                    foreach (var br in m.Branches)
                        if (!string.IsNullOrEmpty(br.CaptureName)) dropped.Add(br.CaptureName);
                    return;
                case FunctionDef nested:
                    // The shared walk does not descend into a nested def; its bindings
                    // disqualify the same outer names they always did.
                    foreach (var s2 in TypeInference.WalkStatements(nested.Body)) Walk(s2);
                    return;
                default: return;
            }
        }

        foreach (var st in TypeInference.WalkStatements(body)) Walk(st);

        foreach (var kv in bounds)
        {
            if (dropped.Contains(kv.Key)) continue;
            result[kv.Key] = NarrowestTypeFor(kv.Value.Min, kv.Value.Max);
        }

        return result;
    }

    /// <summary>
    /// Every name a function assigns to, whatever the shape of the assignment. The module-level
    /// scan uses it to DISQUALIFY: a global written from inside a function is not literal-only,
    /// and telling a `global x` write apart from a same-named local is not worth the risk here --
    /// a name dropped by coincidence keeps the width it had.
    /// </summary>
    private static void CollectAssignedNames(Statement? st, HashSet<string> into, bool intoNestedDefs = true)
    {
        foreach (var s2 in TypeInference.WalkStatements(st))
        {
            switch (s2)
            {
                case AssignStmt a when a.Target is VariableExpr av: into.Add(av.Name); break;
                case AnnAssign an: into.Add(an.Target); break;
                case VarDecl vd: into.Add(vd.Name); break;
                case AugAssignStmt aug when aug.Target is VariableExpr augv: into.Add(augv.Name); break;
                case TupleUnpackStmt tu: foreach (var t in tu.Targets) into.Add(t); break;
                case ForStmt f:
                    into.Add(f.VarName);
                    if (!string.IsNullOrEmpty(f.Var2Name)) into.Add(f.Var2Name);
                    break;
                case WithStmt wi:
                    if (!string.IsNullOrEmpty(wi.AsName)) into.Add(wi.AsName);
                    break;
                case MatchStmt m:
                    foreach (var br in m.Branches)
                        if (!string.IsNullOrEmpty(br.CaptureName)) into.Add(br.CaptureName);
                    break;
                case FunctionDef nested:
                    // The shared walk does not descend into a nested def; its bindings
                    // disqualify the same outer names they always did.
                    if (intoNestedDefs) CollectAssignedNames(nested.Body, into);
                    break;
            }
        }
    }

    /// <summary>
    /// The first use of <paramref name="name"/> in <paramref name="body"/>, in source order, when
    /// that use is a READ (a binding that comes first answers null, and so does a name never used).
    /// A statement's own expressions are looked at before the binding it makes (`x = x + 1`
    /// reads first), an augmented assignment reads its target, and nested blocks follow in the
    /// order they are written. Every expression and statement node kind is walked; a kind the walk does not know counts
    /// as a read, so the refusal errs toward refusing. A comprehension's own targets and a lambda's
    /// parameters shadow the name, and a mention in a nested def, a lambda body or a class body
    /// counts (a closure reads this function's local when it is called).
    /// <paramref name="inBindingLoop"/> says the read is inside a loop that binds the name further
    /// down, where Python may run it with the name already bound. A walrus counts as a binding
    /// and as a read of its own value.
    /// shortcut: no flow analysis, upgrade only if a refusal is wanted for a read this misses.
    /// </summary>
    private static VariableExpr? FirstUseOfNameIfRead(Statement? body, string name)
        => FirstUseOfNameIfRead(body, name, out _, out _);

    private static VariableExpr? FirstUseOfNameIfRead(Statement? body, string name, out bool inBindingLoop)
        => FirstUseOfNameIfRead(body, name, out inBindingLoop, out _);

    /// <summary>
    /// The one rule for a loop: a read can never run with the name bound only when no pass of the loop
    /// can bind it first. Inside a loop whose body binds the name, a read that is GUARDED (under an
    /// if/elif/else arm, the right operand of and/or, a ternary arm, a try or a match arm) can be reached
    /// on a later pass, after the binding further down the same body, so it is not refused
    /// (<paramref name="guardedLoopRead"/> says one was passed over, and the caller gives the name its
    /// slot before the loop). A read reached unconditionally, a guarded read of a name the loops do not
    /// bind (the binding is after them, or above), and any read outside a loop keep the refusal.
    /// </summary>
    private static VariableExpr? FirstUseOfNameIfRead(Statement? body, string name, out bool inBindingLoop,
                                                      out bool guardedLoopRead)
    {
        bool done = false;
        // How many conditional constructs enclose the walk's position.
        int guard = 0;
        bool skipped = false;
        // True once any binding of the name (in any arm) has been walked past.
        bool anyBinding = false;
        // Set while the scan is inside a loop whose body binds the name.
        bool loopBinds = false;
        bool foundInLoop = false;
        VariableExpr? found = null;

        // A mention the walk cannot place (a node kind it does not know) counts as a read at
        // the node's own position: refusing a program is the safe answer, compiling a read of
        // an unbound local is not.
        void Found(VariableExpr v, bool force = false)
        {
            // Passed over; it needs a slot made ahead of it only when no binding precedes it in the text.
            if (!force && loopBinds && guard > 0) { skipped |= !anyBinding; return; }
            found = v; foundInLoop = loopBinds; done = true;
        }
        void Mention(ASTNode at) => Found(new VariableExpr(name) { Line = at.Line, Column = at.Column }, force: true);

        void Expr(Expression? e)
        {
            if (done || e == null) return;
            switch (e)
            {
                case VariableExpr v: if (v.Name == name) Found(v); break;
                // `(n := n + 1)` reads n, then binds it. In a comprehension the target binds in
                // the enclosing scope all the same.
                case WalrusExpr w: Expr(w.Value); if (!done && w.VarName == name) { done = true; anyBinding = true; } break;
                case BinaryExpr b:
                    Expr(b.Left);
                    // The right operand of and/or runs only when the left did not decide.
                    if (b.Op is Frontend.BinaryOp.And or Frontend.BinaryOp.Or) guard++;
                    Expr(b.Right);
                    if (b.Op is Frontend.BinaryOp.And or Frontend.BinaryOp.Or) guard--;
                    break;
                case UnaryExpr u: Expr(u.Operand); break;
                case TernaryExpr t: Expr(t.Condition); guard++; Expr(t.TrueVal); Expr(t.FalseVal); guard--; break;
                case CallExpr c: Expr(c.Callee); foreach (var a in c.Args) Expr(a); break;
                case KeywordArgExpr k: Expr(k.Value); break;
                case StarArgExpr sa: Expr(sa.Value); break;
                case DoubleStarArgExpr da: Expr(da.Value); break;
                case IndexExpr ix: Expr(ix.Target); Expr(ix.Index); break;
                case SliceExpr sl: Expr(sl.Start); Expr(sl.Stop); Expr(sl.Step); break;
                case MemberAccessExpr m: Expr(m.Object); break;
                case TupleExpr tp: foreach (var x in tp.Elements) Expr(x); break;
                case ListExpr l: foreach (var x in l.Elements) Expr(x); break;
                case SetExpr se: foreach (var x in se.Elements) Expr(x); break;
                case DictExpr d: foreach (var (key, val) in d.Entries) { Expr(key); Expr(val); } break;
                case FStringExpr fs: foreach (var part in fs.Parts) if (part.IsExpr) Expr(part.Expr); break;
                case YieldExpr y: Expr(y.Value); break;
                case AwaitExpr aw: Expr(aw.Operand); break;
                case ListCompExpr lc: Comprehension(lc.VarName, lc.Var2Name, lc.Iterable, lc.Iterable2, lc.Filter, lc.Element); break;
                case GeneratorExpr ge: Comprehension(ge.VarName, ge.Var2Name, ge.Iterable, ge.Iterable2, ge.Filter, ge.Element); break;
                case LambdaExpr lam:
                    // Defaults run now. The body runs when the lambda is called, and a mention
                    // there is a closure over this function's local: counted, unless a parameter
                    // of the lambda is the name.
                    foreach (var prm in lam.Params) Expr(prm.DefaultValue);
                    if (!done && !lam.Params.Any(prm => prm.Name == name)) Expr(lam.Body);
                    break;
                case IntegerLiteral or FloatLiteral or BooleanLiteral or NoneLiteral or StringLiteral: break;
                default: Mention(e); break;
            }
        }
        // The first iterable runs in the enclosing scope; the targets shadow the name for the
        // rest, which is why a comprehension over `g` does not read an outer `g`.
        void Comprehension(string var1, string var2, Expression iterable, Expression? iterable2,
                           Expression? filter, Expression element)
        {
            Expr(iterable);
            if (done || var1 == name || var2 == name) return;
            Expr(iterable2); Expr(filter); Expr(element);
        }
        // What a `case` pattern reads: the base of a dotted value (`case g.X`) and the class of
        // a class pattern. A bare name in a pattern captures, which is a binding.
        void Pattern(Expression? p)
        {
            switch (p)
            {
                case MemberAccessExpr m: Expr(m.Object); break;
                case CallExpr c:
                    Pattern(c.Callee);
                    if (c.Callee is VariableExpr cv && cv.Name == name) Found(cv);
                    foreach (var a in c.Args) Pattern(a is KeywordArgExpr k ? k.Value : a);
                    break;
                case BinaryExpr b: Pattern(b.Left); Pattern(b.Right); break;
                case TupleExpr t: foreach (var x in t.Elements) Pattern(x); break;
                case ListExpr l: foreach (var x in l.Elements) Pattern(x); break;
            }
        }
        // A loop whose body binds the name can reach a read above that binding on a later
        // pass, with the name already bound: Python runs it. The compiler binds a local where
        // its first assignment is lowered, in source order, so the read above it would still
        // reach the module global; the read is reported, and flagged as in such a loop.
        bool Binds(Statement? s)
        {
            if (s == null) return false;
            var set = new HashSet<string>();
            CollectAssignedNames(s, set, intoNestedDefs: false);
            if (set.Contains(name)) return true;
            if (TypeInference.WalkStatements(s).OfType<TryStmt>()
                    .Any(t => Enumerable.Range(0, t.Handlers.Count).Any(h => t.BoundName(h) == name)))
                return true;
            return TypeInference.WalkExpressions(new List<Statement> { s })
                .SelectMany(TypeInference.WalkExpressionTree).OfType<WalrusExpr>()
                .Any(w => w.VarName == name);
        }
        void Bind(string? n) { if (!done && n == name) { done = true; anyBinding = true; } }
        // True once the path being walked has returned, raised, broken or continued: nothing
        // after it on that path runs.
        bool terminated = false;
        // The arms of an if/try/match are alternatives: each is walked from the state before
        // it, and a binding in one is no binding in another. After them the name is bound only
        // when every way through (all of them, for a construct that must take one) bound it
        // or left the path.
        void Alternatives(bool exhaustive, IEnumerable<Action> arms)
        {
            if (found != null) return;
            bool allEnded = exhaustive;
            foreach (var arm in arms)
            {
                done = false; terminated = false;
                guard++;
                try { arm(); } finally { guard--; }
                if (found != null) return;
                allEnded &= done || terminated;
            }
            done = allEnded; terminated = false;
        }
        void Stmts(IEnumerable<Statement>? list)
        {
            if (list == null) return;
            foreach (var st in list) { if (done || terminated) return; Stmt(st); }
        }
        void Stmt(Statement? st)
        {
            if (done || st == null) return;
            switch (st)
            {
                case Block b: Stmts(b.Statements); break;
                case ExprStmt es: Expr(es.Expr); break;
                case ReturnStmt r: Expr(r.Value); terminated = true; break;
                case AssertStmt a: Expr(a.Condition); break;
                case RaiseStmt rs:
                    Expr(rs.MessageExpr);
                    if (!done && (rs.MessageName == name || rs.ErrorType == name)) Mention(rs);
                    terminated = true;
                    break;
                case FunctionDef fd:
                    // The defaults run now; the body runs when called and reads this function's
                    // locals as a closure, so a mention in it counts unless the nested def has
                    // the name for its own.
                    foreach (var prm in fd.Params) Expr(prm.DefaultValue);
                    if (!done && !fd.Params.Any(prm => prm.Name == name)
                        && FirstUseOfNameIfRead(fd.Body, name) is { } inner)
                        Found(inner);
                    break;
                case ClassDef cd:
                    // The class body runs now, in a scope of its own.
                    if (FirstUseOfNameIfRead(cd.Body, name) is { } inClass) Found(inClass);
                    break;
                case BreakStmt or ContinueStmt: terminated = true; break;
                case GlobalStmt or NonlocalStmt or PassStmt or ImportStmt: break;
                case AssignStmt a:
                    Expr(a.Value);
                    if (a.Target is VariableExpr tv) Bind(tv.Name); else Expr(a.Target);
                    break;
                case AugAssignStmt ag:
                    Expr(ag.Target);
                    Expr(ag.Value);
                    break;
                case AnnAssign aa: Expr(aa.Value); Bind(aa.Target); break;
                case VarDecl vd: Expr(vd.Init); Bind(vd.Name); break;
                case TupleUnpackStmt tu:
                    Expr(tu.Value);
                    // A dotted target (`g.x, y = ...`) stores into what `g` names: a read of it.
                    foreach (var t in tu.Targets)
                    {
                        if (t.Contains('.')) { if (!done && t.Split('.')[0] == name) Mention(tu); }
                        else Bind(t);
                    }
                    break;
                case IfStmt i:
                {
                    Expr(i.Condition);
                    if (done) break;
                    // An elif's condition runs only when the arms above it did not.
                    var arms = new List<Action> { () => Stmt(i.ThenBranch) };
                    foreach (var (c, eb) in i.ElifBranches) arms.Add(() => { Expr(c); Stmt(eb); });
                    if (i.ElseBranch != null) arms.Add(() => Stmt(i.ElseBranch));
                    Alternatives(i.ElseBranch != null, arms);
                    break;
                }
                case WhileStmt w:
                    Expr(w.Condition);
                    { bool outer = loopBinds; loopBinds |= !done && Binds(w.Body); Stmt(w.Body); loopBinds = outer; terminated = false; }
                    break;
                case ForStmt f:
                    Expr(f.RangeStart); Expr(f.RangeStop); Expr(f.RangeStep); Expr(f.Iterable);
                    Bind(f.VarName); Bind(f.Var2Name);
                    { bool outer = loopBinds; loopBinds |= !done && Binds(f.Body); Stmt(f.Body); loopBinds = outer; terminated = false; }
                    break;
                case WithStmt wi: Expr(wi.ContextExpr); Bind(wi.AsName); Stmt(wi.Body); break;
                case TryStmt t:
                {
                    // The body (with its else) and each handler are alternatives: a handler runs
                    // when the body stopped anywhere in it.
                    var arms = new List<Action> { () => { Stmts(t.Body); Stmts(t.ElseBody); } };
                    for (int h = 0; h < t.Handlers.Count; h++)
                    {
                        int hh = h;
                        arms.Add(() =>
                        {
                            if (t.Handlers[hh].ExnType == name) Mention(t);
                            Bind(t.BoundName(hh));
                            Stmts(t.Handlers[hh].Handler);
                        });
                    }
                    Alternatives(true, arms);
                    Stmts(t.Finally);
                    break;
                }
                case MatchStmt m:
                {
                    Expr(m.Target);
                    var arms = new List<Action>();
                    foreach (var br in m.Branches)
                        arms.Add(() =>
                        {
                            Pattern(br.Pattern);
                            Bind(br.CaptureName);
                            Expr(br.Guard);
                            Stmt(br.Body);
                        });
                    // No case matching is a way through unless a case takes anything.
                    bool takesAll = m.Branches.Any(br => br.Guard == null
                        && (br.Pattern == null || br.Pattern is VariableExpr { Name: "_" } || br.CaptureName.Length > 0));
                    Alternatives(takesAll, arms);
                    break;
                }
                default: Mention(st); break;
            }
        }

        Stmt(body);
        inBindingLoop = foundInLoop;
        guardedLoopRead = skipped;
        return found;
    }

    /// <summary>
    /// Every name that is bound to MORE THAN ONE distinct string literal in <paramref name="body"/>,
    /// with the literals in the order they are written.
    ///
    /// A str in PyMCU is a compile-time value: one binding means one text, and folding it is
    /// always right. Two bindings are the shape where a run-time branch can decide which one a
    /// later read sees, and the fold silently answered with the first. Only these names get a
    /// real store of the interned id at each binding site, so nothing changes for the single
    /// binding that every pin name and banner in the HAL is.
    /// </summary>
    private static Dictionary<string, List<string>> CollectMultiStrNames(IEnumerable<Statement> body)
    {
        var result = new Dictionary<string, List<string>>();
        foreach (var kv in CollectStrBindings(body))
            if (kv.Value.Count > 1) result[kv.Key] = kv.Value;
        return result;
    }

    /// <summary>
    /// Every name bound to a string literal in <paramref name="body"/>, with the distinct texts
    /// it is bound to, in source order.
    /// </summary>
    private static Dictionary<string, List<string>> CollectStrBindings(IEnumerable<Statement> body)
    {
        var seen = new Dictionary<string, List<string>>();

        void Bind(string name, Expression? value)
        {
            // `label = "mono" if k == 0 else "none"` binds the name to TWO texts in one
            // statement, which is the same shape as two binding statements under an if/else
            // and wants the same answer. Only the literal form was counted, so the name kept
            // a single compile-time value, every read folded the first arm's id and a bare
            // number reached the writer (#378).
            if (value is TernaryExpr tern)
            {
                Bind(name, tern.TrueVal);
                Bind(name, tern.FalseVal);
                return;
            }
            if (value is not StringLiteral sl) return;
            if (!seen.TryGetValue(name, out var vals)) seen[name] = vals = new List<string>();
            if (!vals.Contains(sl.Value)) vals.Add(sl.Value);
        }

        foreach (var st in TypeInference.WalkStatements(body))
        {
            switch (st)
            {
                case AssignStmt a when a.Target is VariableExpr av: Bind(av.Name, a.Value); break;
                case AnnAssign an: Bind(an.Target, an.Value); break;
                case VarDecl vd: Bind(vd.Name, vd.Init); break;
            }
        }
        return seen;
    }

    /// <summary>
    /// The width each UNANNOTATED module-level global needs because of what functions assign to
    /// it, keyed by bare name. Only widening evidence: a name absent from the result keeps
    /// whatever the module-level scan decided.
    ///
    /// A module global's storage width is fixed before any function is lowered, and the scan
    /// that fixes it sees only module-level statements. So `total = 0` was uint8 and
    /// `total = total + r` with `r: uint16` inside a function wrote sixteen bits into eight,
    /// silently -- a moving average that wrapped and reported small plausible numbers (#205).
    /// Widening at the STORE cannot fix it: by then the read of `total` on the right-hand side
    /// has already been lowered at the narrow width, and a constant expression has already
    /// folded truncated. The width has to be known here, before anything is lowered.
    ///
    /// Only assignments under a `global` declaration count. A bare assignment to a
    /// module-global name inside a function is already refused as the local/global trap, and in
    /// `main` -- exempt from that refusal because it is the module's own top level -- a bare
    /// assignment is an init and is treated the same way.
    /// </summary>
    private static Dictionary<string, DataType> CollectGlobalWidthsFromFunctions(
        IEnumerable<FunctionDef> functions)
    {
        var widths = new Dictionary<string, DataType>();

        void Note(string name, DataType t)
        {
            if (t == DataType.UNKNOWN) return;
            if (!widths.TryGetValue(name, out var have) || t.SizeOf() > have.SizeOf())
                widths[name] = t;
        }

        foreach (var fn in functions)
        {
            // Names this function may write through to module scope, and the annotated width of
            // its own locals, which is the evidence the right-hand side is typed from.
            var declaredGlobal = new HashSet<string>();
            var localTypes = new Dictionary<string, DataType>();
            bool isMain = fn.Name == "main";

            void Scan(Statement st)
            {
                switch (st)
                {
                    case GlobalStmt g: foreach (var n in g.Names) declaredGlobal.Add(n); return;
                    case AnnAssign an:
                        localTypes[an.Target] = DataTypeExtensions.StringToDataType(an.Annotation);
                        return;
                    case VarDecl vd when !string.IsNullOrEmpty(vd.VarType):
                        localTypes[vd.Name] = DataTypeExtensions.StringToDataType(vd.VarType);
                        return;
                    case AssignStmt a when a.Target is VariableExpr av
                                           && (declaredGlobal.Contains(av.Name) || isMain):
                        Note(av.Name, WidthOf(a.Value, localTypes, av.Name));
                        return;
                    case AugAssignStmt ag when ag.Target is VariableExpr agv
                                               && (declaredGlobal.Contains(agv.Name) || isMain):
                        Note(agv.Name, WidthOf(ag.Value, localTypes, agv.Name));
                        return;
                    case ForStmt f:
                        // The loop variable of a constant range is evidence too: `s = s + i`
                        // over range(300) needs sixteen bits for i and thirty-two for s. Only
                        // literal bounds are read here; anything else leaves i untyped, which
                        // contributes no widening, as before.
                        if (f.Iterable == null && RangeLiteralBounds(f) is { } rb)
                            localTypes[f.VarName] = NarrowestTypeFor(rb.Lo, rb.Hi);
                        // The same evidence for `for x in [3, 1, 4, 1]:` -- a literal list/tuple
                        // of compile-time integers unrolls exactly like a constant range, and an
                        // accumulator reading its loop variable (`s = s * 10 + x`) needs x's width
                        // the same way. Without this, x stayed UNKNOWN here (#364): WidthOf's
                        // BinaryExpr case answers UNKNOWN the moment EITHER operand is, so the
                        // whole `s * 10 + x` expression -- and so `s` itself -- recorded no
                        // widening at all, leaving s at the one-byte slot its `s = 0` initializer
                        // chose while the unrolled loop folded past it in silence.
                        else if (f.Iterable is ListExpr or TupleExpr
                                 && ListLiteralIntBounds(f.Iterable) is { } lb)
                            localTypes[f.VarName] = NarrowestTypeFor(lb.Lo, lb.Hi);
                        return;
                }
            }

            foreach (var st in TypeInference.WalkStatements(fn.Body)) Scan(st);
        }

        return widths;
    }

    /// <summary>
    /// The width an expression is worth at scan time, or UNKNOWN when it cannot be told without
    /// lowering. Deliberately incomplete: an unknown contributes no widening, which leaves the
    /// name exactly as the module-level scan typed it.
    /// </summary>
    private static DataType WidthOf(Expression? e, Dictionary<string, DataType> localTypes,
                                    string selfName)
    {
        switch (e)
        {
            case IntegerLiteral lit:
                return NarrowestTypeFor(lit.Value, lit.Value);
            case UnaryExpr { Op: PyMCU.Frontend.UnaryOp.Negate, Operand: IntegerLiteral n }:
                return NarrowestTypeFor(-n.Value, -n.Value);
            case VariableExpr v when v.Name == selfName:
                // The accumulator reading itself. It contributes no evidence of its own width --
                // that is the question being answered -- so it counts as the floor and lets the
                // other operand decide. `total = total + r` is as wide as r.
                return DataType.UINT8;
            case VariableExpr v:
                return localTypes.TryGetValue(v.Name, out var t) ? t : DataType.UNKNOWN;
            case BinaryExpr b:
            {
                // The sum is as wide as its widest operand. An operand this cannot type makes
                // the whole expression untypable rather than narrow: guessing from the half it
                // can see is how the accumulator got to be eight bits in the first place.
                var l = WidthOf(b.Left, localTypes, selfName);
                var r = WidthOf(b.Right, localTypes, selfName);
                if (l == DataType.UNKNOWN || r == DataType.UNKNOWN) return DataType.UNKNOWN;
                var wider = l.SizeOf() >= r.SizeOf() ? l : r;
                // Add, subtract, multiply and shift promote to the next wider type, the rule
                // VisitBinary applies to a local: a module-level `n = n + 1` stayed a byte
                // while the same two lines inside a def counted to 300.
                if (b.Op is PyMCU.Frontend.BinaryOp.Add or PyMCU.Frontend.BinaryOp.Sub
                    or PyMCU.Frontend.BinaryOp.Mul or PyMCU.Frontend.BinaryOp.LShift)
                    wider = wider switch
                    {
                        DataType.UINT8 => DataType.UINT16,
                        DataType.INT8 => DataType.INT16,
                        DataType.UINT16 => DataType.UINT32,
                        DataType.INT16 => DataType.INT32,
                        _ => wider,
                    };
                return wider;
            }
            default:
                return DataType.UNKNOWN;
        }
    }

    // The values a `for` over range() with literal bounds visits, or null when a bound is
    // not a plain literal. start..stop-1 for a positive step and the mirror for a negative
    // one; the overshoot does not matter here, only what the body can read.
    private static (long Lo, long Hi)? RangeLiteralBounds(ForStmt f)
    {
        long? Lit(Expression? e, long whenAbsent)
        {
            if (e == null) return whenAbsent;
            if (e is IntegerLiteral il) return il.Value;
            if (e is UnaryExpr { Op: PyMCU.Frontend.UnaryOp.Negate, Operand: IntegerLiteral n }) return -n.Value;
            return null;
        }
        if (Lit(f.RangeStart, 0) is not { } start || Lit(f.RangeStop, 0) is not { } stop
            || Lit(f.RangeStep, 1) is not { } step || step == 0) return null;
        long trips = IRGenerator.RangeTripCount(start, stop, step);
        if (trips <= 0) return (start, start);
        long last = start + (trips - 1) * step;
        return (Math.Min(start, last), Math.Max(start, last));
    }

    // The values a `for` over a literal list/tuple visits, read the same way a literal's
    // elements are read everywhere else in this scan (an integer, a boolean, or a negated
    // integer) -- or null when any element is not one of those, which leaves the loop
    // variable untyped exactly as an unsupported range() bound already does.
    private static (long Lo, long Hi)? ListLiteralIntBounds(Expression iterable)
    {
        static long? Lit(Expression e) => e switch
        {
            IntegerLiteral il => il.Value,
            BooleanLiteral bl => bl.Value ? 1 : 0,
            UnaryExpr { Op: PyMCU.Frontend.UnaryOp.Negate, Operand: IntegerLiteral n } => -n.Value,
            _ => null,
        };
        var elems = iterable switch
        {
            ListExpr le => le.Elements,
            TupleExpr te => te.Elements,
            _ => null,
        };
        if (elems == null || elems.Count == 0) return null;
        long lo = long.MaxValue, hi = long.MinValue;
        foreach (var e in elems)
        {
            if (Lit(e) is not { } v) return null;
            if (v < lo) lo = v;
            if (v > hi) hi = v;
        }
        return (lo, hi);
    }

    /// <summary>The narrowest integer type that holds the whole closed range [min, max].</summary>
    internal static DataType NarrowestTypeFor(long min, long max)
    {
        if (min >= 0)
        {
            if (max <= byte.MaxValue) return DataType.UINT8;
            if (max <= ushort.MaxValue) return DataType.UINT16;
            return DataType.UINT32;
        }

        if (min >= sbyte.MinValue && max <= sbyte.MaxValue) return DataType.INT8;
        if (min >= short.MinValue && max <= short.MaxValue) return DataType.INT16;
        return DataType.INT32;
    }

    private Function VisitFunction(FunctionDef funcNode)
    {
        if (funcNode.IsAsync)
            throw UserError(
                $"async def '{funcNode.Name}': the coroutine-to-state-machine lowering is not " +
                "implemented yet (the syntax parses; the transform is the next step). For now, " +
                "write the future as a small class with a poll() method and drive it from a " +
                "cooperative loop -- the zero-cost pattern async lowers to (see the RTOS example).", funcNode);

        // A multi-value return is lowered only through the @inline expansion path, where the
        // caller's unpack targets become the result slots. A real subroutine has one return
        // register, so the annotation cannot be honoured -- reject it at the definition rather
        // than at whichever `return (a, b)` happens to be reached first.
        if (TupleType.IsTupleType(funcNode.ReturnType))
        {
            currentStmtLine = funcNode.Line;
            throw UserError(
                $"'{funcNode.Name}' is declared to return {TupleType.Describe(funcNode.ReturnType)}: " +
                "returning multiple values is only supported from an @inline function " +
                "(the caller's unpack targets receive them); mark the function @inline or " +
                "return a single value", funcNode);
        }

        var irFunc = new Function();
        string fullName = currentModulePrefix + funcNode.Name;
        irFunc.Name = fullName;
        irFunc.OriginalName = funcNode.Name;
        currentFunction = fullName;

        irFunc.IsInline = funcNode.IsInline;
        irFunc.IsInterrupt = funcNode.IsInterrupt;
        irFunc.IsNaked = funcNode.IsNaked;
        irFunc.IsExportC = funcNode.IsExportC;
        irFunc.InterruptVector = funcNode.InterruptVector;
        irFunc.ReturnType = DataTypeExtensions.StringToDataType(funcNode.ReturnType);
        // RFC 0001 Model B: a factory declared `-> C` (single-field ZCA) actually returns
        // the packed field scalar, so the IR return type is the field type, not the class.
        if (zcaFactoryClasses.TryGetValue(funcNode.ReturnType, out var handleFieldType))
            irFunc.ReturnType = DataTypeExtensions.StringToDataType(handleFieldType);

        // RFC 0009: the resolve pass decided before lowering whether this function's
        // Optional return is real (a run-time None can reach a `return`) -- only then
        // does the .mir carry the member list and every Return a tag. The payload is
        // the widest member, which is what the IR return type then says.
        if (functionReturnMembers.TryGetValue(fullName, out var retMembers))
        {
            irFunc.ReturnMembers = retMembers;
            irFunc.ReturnType = UnionPayloadType(retMembers);
        }

        currentFunctionGlobals.Clear();
        currentInstructions.Clear();
        indexCheckCache.Clear(); // a bounds check proven in the previous function says nothing here
        loopStack.Clear();
        lastLine = -1;

        // Tag state is per-function: a name in one function never shares a slot with
        // the same spelling in another (the qualified keys differ anyway, but clearing
        // also keeps a re-lowered body from inheriting a previous one's narrowing).
        optionalTagSlots.Clear();
        optionalMembersByName.Clear();
        narrowedOptionals.Clear();
        optionalCapable.Clear();
        CollectOptionalCapable(funcNode.Body.Statements, optionalCapable);
        CollectWrittenLists(funcNode);
        if (optionalModuleGlobals.Count > 0) SeedOptionalModuleGlobals(funcNode);

        // Width of the unannotated locals whose every assignment is an integer literal, so
        // `n = 200` costs what `n: uint8 = 200` costs. Collected BEFORE the body is visited:
        // the first store used to fix the type at int32 with no idea what the rest of the
        // function did, and pulled in the 32-bit decimal writer -- 756 bytes on atmega328p,
        // 37% of an attiny2313's flash, for a choice the user did not know they were making.
        CollectLiteralOnlyLocalWidths(funcNode);

        // Locals bound to more than one string literal: their id has to live in a variable,
        // because a run-time branch decides which binding a later read sees (issue #145).
        foreach (var kv in CollectMultiStrNames(new List<Statement> { funcNode.Body }))
            multiStrCandidates[fullName + "." + kv.Key] = kv.Value;

        // RFC 0001 Model B (sret): a factory `-> C` for a MULTI-field (slot) ZCA gets a hidden
        // leading `__self` pointer param. The caller allocates the slot and passes its address;
        // the body stores fields through it and returns it (see VisitReturn). R24:R25 = __self.
        if (slotClasses.Contains(funcNode.ReturnType))
        {
            string selfParam = currentFunction + ".__self";
            irFunc.Params.Add(selfParam);
            bytearrayParams.Add(selfParam);
            variableTypes[selfParam] = DataType.UINT16;
            irFunc.ReturnType = DataType.UINT16; // returns the slot pointer
        }

        for (int paramIndex = 0; paramIndex < funcNode.Params.Count; ++paramIndex)
        {
            var param = funcNode.Params[paramIndex];
            string qualifiedParam = currentFunction + "." + param.Name;
            irFunc.Params.Add(qualifiedParam);
            DataType paramDt = DataTypeExtensions.StringToDataType(param.Type);
            if (param.Type == "bytearray")
                bytearrayParams.Add(qualifiedParam);
            // A const[str] parameter of a non-@inline function is received by reference as
            // a 16-bit flash byte-pointer (callers pass a FlashStrAddr); s[i] in the body
            // lowers to FlashLoadPtr. (@inline functions still bind the literal at compile
            // time via strConstantVariables, so this only applies to real subroutines.)
            if (param.Type is "const[str]" or "str" && !funcNode.IsInline)
            {
                paramDt = FlashPtrType;   // 16-bit on AVR/PIC, 32-bit on ARM/RISC-V
                flashStrPtrVars.Add(qualifiedParam);
            }

            // Set by the scan (Scan.cs) for an unannotated parameter the body subscripts: it is a
            // pass an array by its base address (ArrayBase), so the pointer was arriving all
            // along and only the callee's reading of `buf[i]` was wrong: with nothing saying
            // otherwise, a subscript fell through to the REGISTER BIT path. A run-time index
            // then failed as "Bit index must be constant for reading", which names no buffer
            // and no parameter and describes an operation the program does not contain; a
            // constant index was worse, compiling silently into a bit test of the address.
            //
            // Reading it as a byte pointer is what the `bytearray` annotation does, so the
            // annotated and unannotated spellings now agree. Inferring nothing (an annotated
            // parameter, an @inline function whose body is expanded at the call site with the
            // argument bound directly, a parameter never subscripted) leaves every other path
            // exactly as it was.
            if (param.Type.Length == 0 && bytearrayParams.Contains(qualifiedParam))
                paramDt = DataTypeExtensions.PointerWidth >= 4 ? DataType.UINT32 : DataType.UINT16;

            variableTypes[qualifiedParam] = paramDt;

            // RFC 0009 excludes buffers from the scalar tagged-union payload (decision 4 --
            // an instance/buffer is not a value a register can carry). Checked BEFORE the
            // scalar functionParamTags/functionParamProven branches below because the
            // resolve pass that fills those two tables (OptionalUnion.cs, ResolveOptionalParams)
            // gates its OWN buffer exclusion (ValidateUnionMembers) on `realFns.Contains(key)`
            // -- true for a plain function at that point, but NOT yet true for a class
            // method (a method is reached through `instanceMethodDefs` instead, which skips
            // the gate), so a method's buffer-Optional parameter could slip into
            // `functionParamTags` with a scalar (wrong-width) representation before this
            // branch had a chance to claim it. Checking `bufferOptionalParams` first, always,
            // makes that ordering accident harmless regardless of which table the resolve
            // pass also populated.
            if (bufferOptionalParams.Contains(qualifiedParam))
            {
                // The separate mechanism RFC 0009 section 11.2 names as the open question's
                // likely answer -- "tag byte + the existing name-binding machinery" --
                // applied to a REAL subroutine's parameter instead of only a local
                // (Assign.cs's rebind path). The pointer travels exactly like a plain
                // bytearray parameter's storage already does; the sibling tag rides the wire
                // right after it, the same position a scalar Optional parameter's tag would.
                string tagParam = qualifiedParam + "$tag";
                (irFunc.TagParams ??= new List<int>()).Add(irFunc.Params.Count);
                irFunc.Params.Add(tagParam);
                variableTypes[tagParam] = DataType.UINT8;
                variableTypes[qualifiedParam] = DataType.UINT16;
                bytearrayParams.Add(qualifiedParam);
                optionalTagSlots[qualifiedParam] = new Variable(tagParam, DataType.UINT8);
                optionalMembersByName[qualifiedParam] = param.UnionMembers!;
                bufferOptionalParamTags[currentFunction + "." + param.Name] = tagParam;
            }
            // RFC 0009 section 10: a union-annotated parameter the call sites can hand
            // more than one member carries a run-time tag byte, staged by the caller
            // as the argument right after the payload. The callee binds it to a
            // sibling `p$tag` slot, which is what `param is None` reads in the body.
            // A parameter every caller provably fills with one member is not tagged
            // (functionParamTags has no entry) and keeps the exact code it had before.
            else if (param.UnionMembers != null
                && functionParamTags.TryGetValue(fullName, out var paramTags)
                && paramIndex < paramTags.Count && paramTags[paramIndex] is { } tagMembers)
            {
                variableTypes[qualifiedParam] = UnionPayloadType(tagMembers);
                string tagParam = qualifiedParam + "$tag";
                (irFunc.TagParams ??= new List<int>()).Add(irFunc.Params.Count);
                irFunc.Params.Add(tagParam);
                variableTypes[tagParam] = DataType.UINT8;
                MarkOptional(qualifiedParam, new Variable(tagParam, DataType.UINT8), tagMembers);
                unionNameDeclared.Add(qualifiedParam);
            }
            else if (param.UnionMembers is { } provMembers
                     && functionParamProven.TryGetValue(fullName, out var provSet)
                     && provSet.TryGetValue(param.Name, out var provIdx)
                     && provIdx == NoneIndex(provMembers))
            {
                // Every caller provably passes None: the parameter reads as None in
                // the body without a tag byte -- the same as if the signature had
                // never mentioned the union.
                noneValuedNames.Add(qualifiedParam);
            }

            // A parameter annotated with a class is that instance, even when this method is
            // compiled as a shared subroutine (adafruit_character_lcd's Character_LCD.__init__
            // takes six DigitalInOut pins and writes `for pin in (reset_dio, ...)`). Without
            // this the for-in only saw instanceClasses filled at an @inline call site, and an
            // outlined constructor refused the tuple as "not compile-time constants".
            if (ClassKeyFromAnnotation(param.Type) is { } paramCls)
                instanceClasses[qualifiedParam] = paramCls;

            // A TYPING-ONLY annotation (#367). The name was accepted, because a parameter the
            // body never reads costs nothing; reading it is refused at the line that does,
            // where the sentence can name the value rather than the signature.
            if (IsTypingOnlyName(param.Type ?? ""))
                typingOnlyValues[qualifiedParam] = param.Type!;
            else
                typingOnlyValues.Remove(qualifiedParam);
        }

        // Library mode: a buffer parameter carries its own length.
        //
        // A kernel receives a bare pointer. Everything it does with that pointer is derived
        // from a count, and if the count arrives as a separate argument it is whatever the
        // caller said it was. Measured on the plasma example, where the count was pixels and
        // the buffer was three bytes per pixel: a call with a count the buffer could not
        // support passed every check and wrote past the end, in silence.
        //
        // So the length travels WITH the buffer, appended after the declared parameters so
        // their positions do not move, and `len(buf)` in the body reads it. A kernel that
        // wants a sub-range takes a memoryview slice from its caller; the buffer protocol
        // already carries the length of one.
        if (LibraryMode && !funcNode.IsInline && !funcNode.IsInterrupt)
        {
            foreach (var param in funcNode.Params)
            {
                if (param.Type != "bytearray" && param.Type != "bytes") continue;
                string bufName = currentFunction + "." + param.Name;
                string lenName = currentFunction + ".__len_" + param.Name;
                irFunc.Params.Add(lenName);
                variableTypes[lenName] = DataTypeExtensions.PointerWidth >= 4
                    ? DataType.UINT32 : DataType.UINT16;
                bufferLengthParams[bufName] = lenName;
            }
        }

        // A plain (non-library-mode) buffer parameter whose BODY measures it at run time --
        // `len(param)` or `for x in param:`, marked by the scan (ParamNeedsRuntimeLen). Same
        // wire shape as Library mode's kernel ABI (a hidden length appended after the declared
        // parameters, `len(buf)` already reads bufferLengthParams), but per-parameter and only
        // where the body actually needs it: a function that never measures its buffer pays
        // nothing extra, and one that does gets exactly one hidden uint16/32 argument, not
        // every buffer parameter in the program.
        if (!funcNode.IsInline && !funcNode.IsInterrupt)
        {
            foreach (var param in funcNode.Params)
            {
                if (param.Type != "bytearray" && param.Type != "bytes") continue;
                string bufName = currentFunction + "." + param.Name;
                if (bufferLengthParams.ContainsKey(bufName)) continue; // Library mode already gave it one.
                if (!runtimeLenParams.Contains(bufName)) continue;
                string lenName = currentFunction + ".__len_" + param.Name;
                irFunc.Params.Add(lenName);
                variableTypes[lenName] = DataTypeExtensions.PointerWidth >= 4
                    ? DataType.UINT32 : DataType.UINT16;
                bufferLengthParams[bufName] = lenName;
            }
        }

        // No clearing of arraysWithVariableIndex here: the set records which arrays own
        // contiguous SRAM storage, and that is a property of the storage, not of the function
        // being compiled. The scan below still adds this function's own variable-indexed
        // locals; marks from earlier functions keep answering for arrays they created.
        ScanForVariableIndexedArrays(funcNode.Body.Statements, fullName + ".");
        ScanPromotableEmptyLists(funcNode.Body.Statements, fullName + ".");

        bool savedSeqTerminated = _seqTerminated;
        _seqTerminated = false;
        bool savedSuppressIndexChecks = suppressIndexChecks;
        suppressIndexChecks = facts.IsrReachableFunctions.Contains(funcNode);
        var savedIndexFailTails = sharedIndexFailTails;
        sharedIndexFailTails = new();
        VisitBlock(funcNode.Body);
        suppressIndexChecks = savedSuppressIndexChecks;
        _seqTerminated = savedSeqTerminated;

        // A function that promises a value must produce one on every path. Falling off the end
        // emitted `ret` with nothing in the return register, and the caller printed whatever
        // it happened to hold -- on a clean build, with the missing `return` in plain sight.
        // Python answers None here, which PyMCU has no room for in a typed return.
        // Both the source and what was emitted have to agree that the end is reachable. The
        // HAL is full of if/elif dispatch over compile-time constants where the source falls
        // through on paper and the folded body cannot: judging on the source alone rejected
        // 464 programs that are perfectly well formed.
        bool emittedFallsThrough = currentInstructions.Count == 0
                                   || currentInstructions[^1] is not Return;
        // RFC 0009: reaching the end IS the `return None` an Optional[X] declares, so
        // the refusal only stands on a function whose return has no None member.
        if (funcNode.ReturnType is not (null or "" or "void" or "None")
            && !functionReturnMembers.ContainsKey(fullName)
            && !funcNode.IsExtern && !funcNode.IsNaked
            && emittedFallsThrough
            && !FunctionHasYield(funcNode)
            && !FunctionUsesInlineAsm(funcNode)
            && !AlwaysReturns(funcNode.Body))
            throw UserError(
                $"'{funcNode.Name}' is declared to return {funcNode.ReturnType}, but it can reach "
                + "the end of its body without a return. Python would answer None there, which a "
                + $"{funcNode.ReturnType} has no room for -- add a return on the remaining path.", funcNode);

        if (currentInstructions.Count == 0 || !(currentInstructions.Last() is Return))
        {
            Emit(new Return(new NoneVal(), TagForReturn(null, new NoneVal())));
        }
        FlushSharedIndexFailures();
        sharedIndexFailTails = savedIndexFailTails;

        // Collect unique GC_REF named locals; inject GcRoot at prologue and GcUnroot before each Return.
        // Only track named Variables (not Temporaries): gc_alloc returns a Temporary that is immediately
        // Copy'd to a named Variable, and that Variable is what needs shadow-stack tracking.
        // Temporaries may live only in registers (_tmpRegLayout) and have no SRAM slot for GetGcRefSramAddr.
        // Module globals are excluded: their slots are permanent roots seeded once at startup
        // (the backend pushes every GC_REF global right after gc_init). Rooting one inside a
        // function scoped its liveness to that call -- __module_init unrooted each global it
        // initialised on the way out, so the first collection freed or moved the object while
        // the global still pointed at it, and a `global g` bound inside a function would leak
        // one shadow-stack entry per call.
        var gcRefs = new List<Val>();
        var gcRefNames = new HashSet<string>();
        foreach (var instr in currentInstructions)
        {
            if (instr is Copy cp && cp.Dst is Variable vd && vd.Type == DataType.GC_REF
                && !mutableGlobals.ContainsKey(vd.Name))
            {
                if (gcRefNames.Add(vd.Name)) gcRefs.Add(vd);
            }
        }

        if (gcRefs.Count > 0)
        {
            var annotated = new List<Instruction>();
            // Prologue: push each GC_REF local onto the shadow stack, then null the
            // slot. The slot's first real store may be much later in the body, and
            // the mark phase reads every rooted slot -- an uninitialised slot can
            // hold a garbage value that lands inside [heap_start, heap_top) and is
            // marked as a live object, desynchronising compaction.
            foreach (var gcRef in gcRefs)
            {
                annotated.Add(new GcRoot(gcRef));
                annotated.Add(new Copy(new Constant(0), gcRef));
            }
            // Body: insert GcUnroot before every Return.
            foreach (var instr in currentInstructions)
            {
                if (instr is Return)
                    foreach (var gcRef in gcRefs)
                        annotated.Add(new GcUnroot(gcRef));
                annotated.Add(instr);
            }
            currentInstructions = annotated;
        }

        if (optionalModuleGlobals.Count > 0) CheckNoNoneFactForTaggedGlobals();
        irFunc.Body = new List<Instruction>(currentInstructions);
        return irFunc;
    }

    private void VisitBlock(Block block)
    {
        var stmts = block.Statements;
        for (int i = 0; i < stmts.Count; i++)
        {
            // Dead after an unconditional exit: lowering it would surface errors from
            // statements that can never run.
            if (_seqTerminated) break;
            var stmt = stmts[i];
            // `r = g[y]` binds a row view -- legal only while every later use of
            // `r` in this block is an element access, len(r) or `for x in r`;
            // TryBindRowAlias proves it before the binding exists.
            if (stmt is AssignStmt { Target: VariableExpr av, Value: IndexExpr aix }
                && aix.Index is not SliceExpr and not TupleExpr
                && ResolveGridKey(aix.Target) is { } aliasGridKey
                && TryBindRowAlias(av, aix.Index, aliasGridKey, stmts, i))
                continue;
            if (ReferenceEquals(block, mainBody)) userMainStmt = !splicedMainStmts.Contains(stmt);
            VisitStatement(stmt);
            if (AlwaysLeaves(stmt)) _seqTerminated = true;
        }
        if (ReferenceEquals(block, mainBody)) userMainStmt = false;
    }

    private void VisitStatement(Statement stmt)
    {
        if (stmt.Line > 0 && inlineDepth == 0)
        {
            currentStmtLine = stmt.Line;
        }

        // Tracked alongside, never instead. `currentStmtLine` stays on the call the reader
        // wrote, which is what an author-written `raise CompileError` in a HAL dispatcher
        // wants: those are ABOUT the caller's argument, and the pin name to fix is in the
        // caller's file. Only a compiler-generated diagnostic, which is about the callee's own
        // code, prefers this one. See UserError and #164.
        if (stmt.Line > 0 && inlineDepth > 0 && inlineTracksCalleeLine)
        {
            inlineCalleeStmtLine = stmt.Line;
        }

        if (stmt.Line > 0 && stmt.Line != lastLine)
        {
            // By PATH, not by a module name rebuilt from currentModulePrefix. That prefix is
            // mangled (`drivers.led` -> `drivers_led_`) and mangling is not reversible, so the
            // rebuilt key never matched a dotted name; worse, inside a class the prefix is the
            // CLASS prefix (`led_Blinker_`), which missed for undotted modules too. Every miss
            // fell back to the entry file's lines without a word, and the listing came out well
            // formed with the wrong file's text against real line numbers.
            //
            // currentSourcePath comes from FunctionEntry.SourcePath, which is derived from the
            // module name where it is still known. It is empty for the entry file's own
            // functions, which is exactly when the entry file's lines are the right answer.
            //
            // Inside a module (a non-empty prefix) the entry file's lines are never the right
            // answer, so a path that resolves to nothing emits no DebugLine at all. Falling
            // back there is what produced the fiction in the first place: silence is the
            // honest outcome, and the entry file keeps its own lines because its prefix is
            // empty and it never takes this branch.
            List<string>? linesPtr = sourceLines;
            if (!string.IsNullOrEmpty(currentModulePrefix))
            {
                linesPtr = !string.IsNullOrEmpty(currentSourcePath)
                           && sourceLinesByPath.TryGetValue(currentSourcePath, out var lines)
                    ? lines
                    : null;
            }

            if (linesPtr != null && stmt.Line <= linesPtr.Count)
            {
                Emit(new DebugLine(stmt.Line, linesPtr[stmt.Line - 1], currentSourceFile, !string.IsNullOrEmpty(currentInlinePrefix)));
                lastLine = stmt.Line;
            }
        }

        if (stmt is ImportStmt imp)
        {
            if (inlineDepth > 0)
            {
                foreach (var sym in imp.Symbols)
                {
                    string key = imp.Aliases.ContainsKey(sym) ? imp.Aliases[sym] : sym;
                    string resolvedMod = ResolveReExport(importedModuleAsts, imp.ModuleName, sym);
                    importedAliases[key] = resolvedMod;
                    // The inlined body belongs to the module that wrote the import, so its
                    // own table has to carry it too or the module-scoped lookup (#320) would
                    // keep answering with that module's top-level binding of the same name.
                    RegisterModuleAlias(OwningModulePrefix(), key, resolvedMod,
                                        imp.Aliases.ContainsKey(sym) ? sym : null,
                                        moduleLevel: false);
                    if (imp.Aliases.ContainsKey(sym))
                        aliasToOriginal[key] = sym;
                }

                if (imp.Symbols.Count == 0)
                {
                    string modKey = string.IsNullOrEmpty(imp.ModuleAlias) ? imp.ModuleName : imp.ModuleAlias;
                    modules[modKey] = new ModuleScope();
                }
            }

            return;
        }

        if (stmt is Block block)
        {
            VisitBlock(block);
            return;
        }

        if (stmt is ReturnStmt ret)
        {
            VisitReturn(ret);
            _seqTerminated = true;
            return;
        }

        if (stmt is IfStmt ifStmt)
        {
            VisitIf(ifStmt);
            return;
        }

        if (stmt is MatchStmt matchStmt)
        {
            VisitMatch(matchStmt);
            return;
        }

        if (stmt is WhileStmt whileStmt)
        {
            // docs/rfcs/0004-arena-allocator.md: nonzero for the entire lowering of a loop's
            // body, compile-time-unrolled or not -- the once rule an arena allocation must
            // satisfy. Wrapped at this single central dispatch point (rather than inside
            // VisitWhile/VisitFor, which have several/many body-visitation call sites each)
            // so every path through either is covered by one increment/decrement.
            loopDepth++;
            // A `return` inside the body ends the body's own sequence, but the loop can
            // run zero times, so the position after it stays reachable.
            try { VisitWhile(whileStmt); } finally { loopDepth--; _seqTerminated = false; }
            return;
        }

        if (stmt is ForStmt forStmt)
        {
            loopDepth++;
            try { VisitFor(forStmt); } finally { loopDepth--; _seqTerminated = false; }
            return;
        }

        if (stmt is BreakStmt breakStmt)
        {
            VisitBreak(breakStmt);
            return;
        }

        if (stmt is ContinueStmt continueStmt)
        {
            VisitContinue(continueStmt);
            return;
        }

        if (stmt is WithStmt withStmt)
        {
            VisitWith(withStmt);
            return;
        }

        if (stmt is AssertStmt assertStmt)
        {
            VisitAssert(assertStmt);
            return;
        }

        if (stmt is AssignStmt assign)
        {
            VisitAssign(assign);
            // A list bound here is fresh each time this statement runs: remember the run-time branch
            // (an `if` arm, a loop body) it was bound in, so an extend() in the same one is the
            // declaration's own and only an extend from outside it is refused.
            if (assign.Target is VariableExpr listTgt && assign.Value is ListExpr
                && ResolveBufferKey(listTgt) is { } listKey)
                bufferDeclBranchTokens[listKey] = new List<int>(_runtimeBranchTokens);
            return;
        }

        if (stmt is AugAssignStmt augAssign)
        {
            VisitAugAssign(augAssign);
            return;
        }

        if (stmt is VarDecl decl)
        {
            VisitVarDecl(decl);
            return;
        }

        if (stmt is AnnAssign annAssign)
        {
            VisitAnnAssign(annAssign);
            return;
        }

        if (stmt is ExprStmt exprStmt)
        {
            // Marked so the construction lowered underneath can tell that ITS OWN result is
            // discarded: `gen()` written as a statement is the classic Python trap and gets a
            // different message from `take(gen())` (#243).
            //
            // The test is on THIS statement's own expression, not on "somewhere inside a
            // discarded statement". A coarser flag marked the nested construction in
            // `take(gen())` as discarded too -- the argument is not discarded, the CALL is --
            // and handed the trap message to a value-position error.
            bool prevDiscarded = loweringDiscardedExprStmt;
            loweringDiscardedExprStmt =
                exprStmt.Expr is CallExpr { Callee: VariableExpr gv }
                && generatorClasses.Contains(ResolveCallee(gv.Name));

            // A call written as a whole statement throws its result away. The call lowering
            // reads this once and clears it, so the calls nested in the arguments -- whose
            // results this one DOES read -- do not inherit it (#302).
            bool prevDiscardedResult = callResultIsDiscarded;
            callResultIsDiscarded = exprStmt.Expr is CallExpr;
            var prevDiscardedCall = discardedStatementCall;
            discardedStatementCall = exprStmt.Expr as CallExpr;
            try { VisitExprStmt(exprStmt); }
            finally
            {
                loweringDiscardedExprStmt = prevDiscarded;
                callResultIsDiscarded = prevDiscardedResult;
                discardedStatementCall = prevDiscardedCall;
            }
            return;
        }

        if (stmt is TupleUnpackStmt tupleUnpack)
        {
            VisitTupleUnpack(tupleUnpack);
            return;
        }

        if (stmt is NonlocalStmt nonloc)
        {
            VisitNonlocal(nonloc);
            return;
        }

        if (stmt is FunctionDef funcDef)
        {
            if (!funcDef.IsInline) throw UserError($"Nested function '{funcDef.Name}' must be @inline", funcDef);
            inlineFunctions[funcDef.Name] = funcDef;
            functionReturnTypes[funcDef.Name] = funcDef.ReturnType;
            var @params = new List<string>();
            var paramTypes = new List<DataType>();
            foreach (var p in funcDef.Params)
            {
                @params.Add(p.Name);
                paramTypes.Add(DataTypeExtensions.StringToDataType(p.Type));
            }

            functionParams[funcDef.Name] = @params;
            functionParamTypes[funcDef.Name] = paramTypes;
            return;
        }

        if (stmt is GlobalStmt global)
        {
            VisitGlobal(global);
        }
        else if (stmt is ClassDef cls)
        {
            VisitClassDef(cls);
        }
        else if (stmt is PassStmt)
        {
            return;
        }
        else if (stmt is RaiseStmt raiseStmt)
        {
            VisitRaise(raiseStmt);
            _seqTerminated = true;
        }
        else if (stmt is TryStmt tryStmt)
        {
            VisitTry(tryStmt);
        }
        else
        {
            throw UserError($"IR Generation: Unknown Statement type: {stmt.GetType().Name}", stmt);
        }
    }

    /// <summary>
    /// Whether the inline callee was WRITTEN with a return type that has a width.
    ///
    /// The result slot alone does not say so: it is allocated for any callee whose return type
    /// is not literally "void" or "None", and an unannotated `def` has neither.
    /// </summary>
    private bool DeclaresARealResult(string calleeKey)
    {
        if (string.IsNullOrEmpty(calleeKey)) return false;
        if (!inlineFunctions.TryGetValue(calleeKey, out var fn) || fn == null) return false;
        string rt = fn.ReturnType ?? "";
        if (rt.Length == 0 || rt == "void" || rt == "None") return false;
        // A WIDTH, not a class. A factory declared `-> ADC` returns its instance out of band
        // through instanceClasses and hands back a NoneVal here, so testing the Val alone
        // refused every `return ADC(Pin(ch))` -- a function returning nothing and a function
        // returning an object are indistinguishable at this point, and only the declared type
        // tells them apart.
        return DataTypeExtensions.StringToDataType(rt) != DataType.UNKNOWN;
    }

    /// The name a reader would recognise from an inline callee key (`Cls_method` / `f`).
    private static string CalleeShortName(string key)
    {
        if (string.IsNullOrEmpty(key)) return "this function";
        int dunder = key.IndexOf("___", StringComparison.Ordinal);
        if (dunder > 0) return key[(dunder + 1)..];
        int us = key.LastIndexOf('_');
        return us > 0 && us + 1 < key.Length ? key[(us + 1)..] : key;
    }

    /// <summary>
    /// The return type <paramref name="functionKey"/> was written with, when it declares a
    /// result with a width -- <see cref="DeclaresARealResult"/> with the text attached, so
    /// the diagnostic can quote the annotation. The real-subroutine owner is looked up in
    /// functionReturnTypes; an @inline callee falls through to the same table the result
    /// slot was allocated from, because overload keys live only there. Empty, "void" and
    /// "None" declare nothing, and a class or tuple name has no width StringToDataType can
    /// size (an instance travels out of band), which is the same exclusion the inline
    /// check makes.
    /// </summary>
    private string? DeclaredResultType(string functionKey)
    {
        if (string.IsNullOrEmpty(functionKey)) return null;
        if (!functionReturnTypes.TryGetValue(functionKey, out var rt) || rt == null)
            rt = inlineFunctions.TryGetValue(functionKey, out var fn) ? fn?.ReturnType : null;
        if (string.IsNullOrEmpty(rt) || rt == "void" || rt == "None") return null;
        return DataTypeExtensions.StringToDataType(rt) != DataType.UNKNOWN ? rt : null;
    }

    /// The sentence both return paths use for `return None` on a reached path of a function
    /// whose declared result has a width, so a real subroutine and an @inline expansion
    /// refuse the same shape in the same words (RFC 0009 decision 5).
    private static string ReturnNoneOnReachedPathText(string name, string declaredRt) =>
        $"this return gives None at run time, and '{name}' is declared to return "
        + $"{declaredRt}. If the None is real, write `-> Optional[{declaredRt}]`; if this "
        + "path should not be reached, guard it.";

    private void VisitReturn(ReturnStmt stmt)
    {
        if (inlineStack.Count > 0 && _runtimeBranchDepth > inlineStack[^1].EntryBranchDepth)
            inlineStack[^1].SawConditionalExit = true;
        // `return None` -- and the bare `return`, which is the same statement to Python --
        // on a path the program can REACH, from a function whose declared result has a
        // width. None is a compile-time property here, not a value: nothing exists to put
        // in the return register or the inline result slot, so until this check the caller
        // read whatever the register or slot happened to hold (RFC 0009 decision 5). It
        // runs ahead of every lowering below because a `return` inside a `try`/`finally`
        // takes the early path and would escape it.
        //
        // Only a reached return arrives here: an arm behind a guard the compiler can fold
        // is pruned before it is visited, which is the whole point of folding the guard,
        // and is why the sentence names the return rather than the annotation. And only
        // the WRITTEN spelling is judged -- a constructor call yields a NoneVal whose
        // instance travels out of band, so testing the Val refused `return ADC(Pin(ch))`.
        if (stmt.Value == null || stmt.Value is NoneLiteral)
        {
            string noneOwner = inlineStack.Count > 0 ? inlineStack[^1].CalleeName : currentFunction;
            // RFC 0009: a function whose return carries the None member keeps the
            // statement -- a real subroutine emits the tag byte, an @inline callee
            // declared `-> Optional[X]` delivers it through the expansion's tag temp.
            bool ownerIsOptional = functionReturnMembers.ContainsKey(noneOwner)
                || (inlineFunctions.TryGetValue(noneOwner, out var noneFn) && noneFn?.ReturnMembers != null);
            if (!ownerIsOptional && DeclaredResultType(noneOwner) is { } noneRt)
                throw UserError(
                    ReturnNoneOnReachedPathText(CalleeShortName(noneOwner), noneRt),
                    (ASTNode?)stmt.Value ?? stmt);
        }

        // Returning a (multi-char) string from a function declared to return an integer is
        // a type confusion — the string folds to its flash id and would be returned as that
        // numeric id. (A single-char string is its code point, which is a valid integer.)
        //
        // The return belongs to whatever function is being lowered right now, which during an
        // expansion is the INLINE one, not the caller. Reading currentFunction meant an
        // `@inline ... -> str` returning "PB5" inside a `-> uint8` function was reported as
        // "cannot return a string from a function declared to return uint8": a mismatch that
        // exists in neither function, on a line the user cannot act on. When the owner's
        // declared type is unknown, say nothing -- a wrong answer is worse than none.
        string returnOwner = inlineStack.Count > 0 ? inlineStack[^1].CalleeName : currentFunction;
        if (stmt.Value is StringLiteral retStr && retStr.Value.Length != 1
            && functionReturnTypes.TryGetValue(returnOwner, out var retRt) && retRt != null
            && retRt is "uint8" or "int8" or "uint16" or "int16" or "uint32" or "int32")
            throw UserError(
                $"cannot return a string from a function declared to return {retRt}", stmt.Value);

        // Returning a bytes/list object. The literal form crashed with an AST class name; the
        // form through a name compiled and returned the array as a SCALAR, after which the
        // caller's `y[0]` lowered to a bit test on it. Neither is a value the caller can use.
        // From an INLINE expansion it can still be honoured without moving a byte: every
        // local array is a fixed static slot, so the value that travels back is the buffer's
        // NAME, bound on the context for the caller's receiving variable to alias. The
        // generic aliasing in `x = f()` then makes `x[i]` and `len(x)` answer the callee's
        // storage (adafruit_bmp280's `_read_register`). Pending finally blocks -- which is
        // how a `with` body's __exit__ reaches here -- still run before the exit jump.
        // `return self._rom` where the field was handed a buffer is the same value one name
        // further in: without this the field read lowered as a scalar, and every caller that
        // took the result as a buffer -- `len(a.rom)`, `bus.write(a.rom)` through a @property
        // (adafruit_onewire's OneWireAddress) -- refused it as not a fixed-size array.
        if (stmt.Value is MemberAccessExpr retMem && inlineStack.Count > 0
            && inlineStack.Last().ResultVars.Count == 0
            && ResolveMemberArrayName(retMem) is { } retMemArr)
        {
            var retCtx = inlineStack.Last();
            retCtx.ReturnedBuffer = retMemArr;
            retCtx.ResultAssigned = true;
            if (_runtimeBranchDepth <= retCtx.EntryBranchDepth)
                retCtx.ResultReturnedUnconditionally = true;
            EmitPendingFinally(retCtx.FinallyDepth);
            Emit(new Jump(retCtx.ExitLabel));
            return;
        }

        // A buffer sized at run time lives in the arena and is held as its offset there; the
        // expansion has no name to hand back for it, and the offset alone read as a number at
        // the call site -- a buffer of zeros, `len()` of it refused.
        if (stmt.Value is VariableExpr retArena && inlineStack.Count > 0
            && TryResolveArenaBuffer(retArena.Name, out _))
            throw UserError(
                $"'{retArena.Name}' is a buffer sized at run time, and one of those cannot be "
                + "returned: it lives in the arena with no name the caller can take over. Size it "
                + "from something the compiler can see at the call site (a constant, or len() of "
                + "a fixed-size buffer), or take the buffer as a parameter and fill it in place.",
                stmt.Value);

        if (stmt.Value != null && IsSequenceObject(stmt.Value))
        {
            if (stmt.Value is VariableExpr retArr && inlineStack.Count > 0
                && inlineStack.Last().ResultVars.Count == 0
                && ResolveArrayVar(retArr.Name) is { } retArrInfo)
            {
                var retCtx = inlineStack.Last();
                retCtx.ReturnedBuffer = retArrInfo.Name;
                retCtx.ReturnedBufferIsLocal = IsCalleeLocalBuffer(retArrInfo.Name);
                retCtx.ResultAssigned = true;
                if (_runtimeBranchDepth <= retCtx.EntryBranchDepth)
                    retCtx.ResultReturnedUnconditionally = true;
                EmitPendingFinally(retCtx.FinallyDepth);
                Emit(new Jump(retCtx.ExitLabel));
                return;
            }
            throw UserError(
                "a bytes or list object cannot be returned. " + SequenceIsStorage
                + " Give the caller the buffer instead: take it as a parameter and fill it in "
                + "place, which is what the stdlib's read helpers do, or return one element "
                + "(`return data[0]`).",
                stmt.Value);
        }

        // The single-value twin of the tuple refusal below: `return x` where a merge
        // left x bound to an instance on only some paths hands the caller a slot copy
        // of a byte the object path never wrote. A DEFINITE instance keeps its own
        // path (the returned-instance machinery or its own refusal), untouched here.
        if (stmt.Value != null && InstanceClassOfValueExpr(stmt.Value) is null
            && MaybeInstanceClassOfExpr(stmt.Value) is { } singleMaybeCls)
            throw UserError(
                $"the return value of '{(currentFunction ?? "main")}' cannot be an "
                + $"instance of '{ShortClassNameOf(singleMaybeCls)}': "
                + InstanceIsFlattened
                + ". Return the fields you need, or hand the instance to the caller "
                + "through a parameter.", stmt.Value);

        // A `return` escaping a try-with-finally must run the pending finally block(s) first
        // (Python semantics). Evaluate the value, materialize it so the finally can't change it,
        // run the finallies, then return. Handles the common non-inline, non-constructor return;
        // the specialized inline/factory return shapes below are a rare combination with finally.
        bool ctorReturn = stmt.Value is CallExpr ccr && ccr.Callee is VariableExpr ccrv
                          && ResolveCallee(ccrv.Name) is { Length: > 0 } ccrRes
                          && (classNames.Contains(ccrRes)
                              || inlineFunctions.ContainsKey(ccrRes + "___init__")
                              || overloadedFunctions.Contains(ccrRes + "___init__")
                              || classFieldLayout.ContainsKey(ccrRes));
        if (finallyStack.Count > 0 && inlineStack.Count == 0 && !ctorReturn)
        {
            Val rfv = stmt.Value != null ? EvalOptionalCarry(stmt.Value) : new NoneVal();
            // The tag is part of the value at the point of the `return`; a finally that
            // rebinds the source must not change what this path reported.
            Val? rft = TagForReturn(stmt.Value, rfv);
            if (rfv is not (Constant or NoneVal or FloatConstant))
            {
                Temporary rt = MakeTemp(GetValType(rfv));
                Emit(new Copy(rfv, rt));
                rfv = rt;
            }
            if (rft is not null and not Constant)
            {
                Temporary rtt = MakeTemp(DataType.UINT8);
                Emit(new Copy(rft, rtt));
                rft = rtt;
            }
            EmitPendingFinally();
            Emit(new Return(rfv, rft));
            return;
        }

        // `return struct.unpack_from(fmt, buf, off)` -- i2c_struct's Struct.__get__. The
        // call's value is a compile-time sequence of field reads, the tuple the caller
        // unpacks; delivering it is the same ResultVars write a `return (a, b)` does.
        // The arity lives in the format text, which neither a signature nor the
        // TupleExpr arity scan can see (`self.format` binds inside __init__), so a
        // caller that asked for the tuple by sentinel allocated zero slots: mint them
        // here, at the return, under the names that request would have used.
        if (stmt.Value != null && inlineStack.Count > 0
            && TryStructUnpackSeq(stmt.Value, out var unpackRetElems, out var unpackRetTypes))
        {
            var seqCtx = inlineStack.Last();
            if (seqCtx.ResultVars.Count == 0)
            {
                for (int k = 0; k < unpackRetElems.Count; ++k)
                    seqCtx.ResultVars.Add(seqCtx.TupleSlotPrefix + k);
            }
            else if (seqCtx.ResultVars.Count != unpackRetElems.Count)
            {
                throw UserError(
                    $"Tuple return size mismatch: the format describes {unpackRetElems.Count} " +
                    $"field(s), but {seqCtx.ResultVars.Count} unpack target(s) were given",
                    stmt.Value);
            }

            for (int k = 0; k < unpackRetElems.Count; ++k)
            {
                Val seqElem = VisitExpression(unpackRetElems[k]);
                // A slot the request widened from a declared `-> tuple[...]` keeps that
                // width; a minted or unannotated one takes the element's own, so an `H`
                // read does not truncate to uint8.
                DataType seqDt = variableTypes.TryGetValue(seqCtx.ResultVars[k], out var declaredSeqDt)
                    ? declaredSeqDt
                    : unpackRetTypes?[k] ?? GetValType(seqElem);
                variableTypes[seqCtx.ResultVars[k]] = seqDt;
                Emit(new Copy(seqElem, new Variable(seqCtx.ResultVars[k], seqDt)));
                if (seqElem is Constant sc) constantVariables[seqCtx.ResultVars[k]] = sc.Value;
                else if (seqElem is Variable seqV
                         && localConstantValues.TryGetValue(seqV.Name, out int seqVc)
                         && !ForeignFlowRead(seqV.Name))
                    constantVariables[seqCtx.ResultVars[k]] = seqVc;
                else constantVariables.Remove(seqCtx.ResultVars[k]);
                if (seqElem is FloatConstant sfc) floatConstantVariables[seqCtx.ResultVars[k]] = sfc.Value;
                else floatConstantVariables.Remove(seqCtx.ResultVars[k]);
                strConstantVariables.Remove(seqCtx.ResultVars[k]);
                constSequenceBindings.Remove(seqCtx.ResultVars[k]);
            }

            EmitPendingFinally(seqCtx.FinallyDepth);
            Emit(new Jump(seqCtx.ExitLabel));
            return;
        }

        // `return (r, g, b) if cond else (r, g, b, 0)` -- neopixel's wheel(): a
        // tuple return whose arity the condition picks. The condition must decide
        // at compile time -- the caller's result slots are allocated before the
        // body runs, so a run-time choice could not be delivered -- and the taken
        // arm is then an ordinary return of whatever shape it has.
        if (stmt.Value is TernaryExpr retTern && inlineStack.Count > 0
            && (retTern.TrueVal is TupleExpr || retTern.FalseVal is TupleExpr))
        {
            Val ternCond = VisitExpression(LowerInstanceTruthiness(retTern.Condition));
            if (ternCond is not Constant ternC)
                throw UserError(
                    "a conditional expression returning a tuple must decide at " +
                    "compile time -- each arm can deliver a different number of " +
                    "values, and the caller's result slots are fixed before the " +
                    "function runs", retTern.Condition);
            VisitReturn(new ReturnStmt(ternC.Value != 0 ? retTern.TrueVal : retTern.FalseVal)
                { Line = stmt.Line, Column = stmt.Column });
            return;
        }

        if (stmt.Value != null && inlineStack.Count > 0
            && (inlineStack.Last().ResultVars.Count > 0 || stmt.Value is TupleExpr))
        {
            if (stmt.Value is TupleExpr tup)
            {
                var ctx = inlineStack.Last();
                var declared = functionReturnTypes.TryGetValue(ctx.CalleeName, out var ctxRt)
                    ? TupleType.ElementTypes(ctxRt) : new List<string>();

                if (declared.Count > 0 && tup.Elements.Count != declared.Count)
                    throw UserError(
                        $"'{ctx.CalleeName}' is declared to return {declared.Count} values " +
                        $"{TupleType.Describe(ctxRt!)}, but this return has {tup.Elements.Count}", stmt.Value);

                if (ctx.ResultVars.Count == 0)
                {
                    // The caller asked for the tuple by sentinel (`t = f()`,
                    // `pixels[i] = wheel(...)`) but the arity lived inside a
                    // conditional arm the scan cannot count -- mint the slots
                    // here, under the names that request would have used.
                    for (int k = 0; k < tup.Elements.Count; ++k)
                        ctx.ResultVars.Add(ctx.TupleSlotPrefix + k);
                }
                else if (tup.Elements.Count != ctx.ResultVars.Count)
                {
                    throw UserError($"Tuple return size mismatch: expected {ctx.ResultVars.Count} elements", stmt.Value);
                }

                for (int k = 0; k < tup.Elements.Count; ++k)
                {
                    // `return bpp, order, has_w, ds` where `order` was rebound to a tuple
                    // of constants (pixelbuf's parse_byteorder): the element is a
                    // compile-time sequence, not a scalar. It crosses to the caller's
                    // unpack target through the result slot's NAME in
                    // constSequenceBindings -- there is no scalar value to copy, and
                    // reading the name as one would emit a load of storage that never
                    // existed. Only literal elements cross: a name in the list would be
                    // resolved against the CALLER's scope, where it means nothing.
                    List<Expression>? retSeqElems = null;
                    if (tup.Elements[k] is VariableExpr retSeqVe)
                        retSeqElems = ResolveConstSequenceExpr(retSeqVe);
                    else if (tup.Elements[k] is TupleExpr retLitTup)
                        retSeqElems = retLitTup.Elements;
                    else if (tup.Elements[k] is ListExpr retLitList)
                        retSeqElems = retLitList.Elements;
                    if (retSeqElems is { Count: > 0 }
                        && retSeqElems.All(e => e is IntegerLiteral or StringLiteral or FloatLiteral))
                    {
                        constSequenceBindings[ctx.ResultVars[k]] = retSeqElems;
                        constantVariables.Remove(ctx.ResultVars[k]);
                        floatConstantVariables.Remove(ctx.ResultVars[k]);
                        strConstantVariables.Remove(ctx.ResultVars[k]);
                        continue;
                    }

                    // `return buf, val`: a fixed array/bytearray element, the tuple counterpart
                    // of the single-value `return <local array>` path above (ReturnedBuffer).
                    // The element has no scalar of its own -- every byte lives under
                    // arraySizes[name], not at a slot `VisitExpression` could read -- so record
                    // the storage key on the context instead of falling to the generic
                    // VisitExpression+Copy below, which used to read nothing (the array name
                    // resolves to no scalar storage) and left the result slot, and therefore the
                    // caller's unpack target, exactly as it started: `rom, diff = f(...)` kept
                    // whatever bytes `rom` already had instead of the callee's buffer.
                    string? retBufKey = tup.Elements[k] switch
                    {
                        VariableExpr tupRetArr when ResolveArrayVar(tupRetArr.Name) is { } tupArrInfo
                            => tupArrInfo.Name,
                        MemberAccessExpr tupRetMem when ResolveMemberArrayName(tupRetMem) is { } tupMemArr
                            => tupMemArr,
                        _ => null,
                    };
                    if (retBufKey != null)
                    {
                        if (ctx.ReturnedBufferSlots is { } prevBufs
                            && prevBufs.TryGetValue(k, out var prevBuf) && prevBuf != retBufKey)
                            throw UserError(
                                $"'{ctx.CalleeName}' returns a different buffer in element {k} "
                                + "depending on which path ran -- the caller's unpack target "
                                + "binds one storage key, so each return must hand back the "
                                + "same one. Return the buffer through a parameter instead.",
                                tup.Elements[k]);
                        if (ctx.ReturnedScalarSlots?.Contains(k) == true)
                            throw UserError(
                                $"'{ctx.CalleeName}' returns a buffer in element {k} here but "
                                + "a value on another path -- the caller's unpack target "
                                + "cannot be a buffer on one path and a scalar on the other. "
                                + "Return the buffer through a parameter instead.",
                                tup.Elements[k]);
                        (ctx.ReturnedBufferSlots ??= new())[k] = retBufKey;
                        if (IsCalleeLocalBuffer(retBufKey))
                            (ctx.ReturnedLocalBufferSlots ??= new()).Add(k);
                        // The iret_ slots are shared scratch: a const sequence or folded
                        // scalar an earlier call filed under this slot's name must not
                        // survive into an unpack that reads the slot as a buffer.
                        constantVariables.Remove(ctx.ResultVars[k]);
                        floatConstantVariables.Remove(ctx.ResultVars[k]);
                        strConstantVariables.Remove(ctx.ResultVars[k]);
                        constSequenceBindings.Remove(ctx.ResultVars[k]);
                        // A slot some other return answers None for needs its presence byte
                        // written on THIS path too: a buffer return leaves it 0, or the byte
                        // keeps what an earlier call left and the caller's `if rom:` reads that.
                        if (tupleReturnBufferOptionalSlots.TryGetValue(ctx.CalleeName, out var bufOptSlots)
                            && bufOptSlots.Contains(k))
                        {
                            string bufTagSlot = ctx.ResultVars[k] + "$tag";
                            variableTypes[bufTagSlot] = DataType.UINT8;
                            Emit(new Copy(BufferPresenceTagVal(tup.Elements[k]),
                                new Variable(bufTagSlot, DataType.UINT8)));
                            optionalTagSlots[ctx.ResultVars[k]] = new Variable(bufTagSlot, DataType.UINT8);
                            optionalMembersByName[ctx.ResultVars[k]] = new List<string> { declared[k], "None" };
                        }
                        continue;
                    }
                    if (IsSequenceObject(tup.Elements[k]))
                        throw UserError(
                            "a bytes or list object cannot be returned as a tuple element. "
                            + SequenceIsStorage
                            + " Give the caller the buffer through a parameter instead, or "
                            + "return just the elements you need.",
                            tup.Elements[k]);
                    // A buffer slot some return answers None for (tupleReturnBufferOptionalSlots)
                    // takes a literal None on any path: the presence byte says which it was.
                    bool noneInBufferOptionalSlot = tup.Elements[k] is NoneLiteral
                        && tupleReturnBufferOptionalSlots.TryGetValue(ctx.CalleeName, out var noneSlots)
                        && noneSlots.Contains(k);
                    if (ctx.ReturnedBufferSlots?.ContainsKey(k) == true && !noneInBufferOptionalSlot)
                        throw UserError(
                            $"'{ctx.CalleeName}' returns a value in element {k} here but a "
                            + "buffer on another path -- the caller's unpack target cannot "
                            + "be a buffer on one path and a scalar on the other.",
                            tup.Elements[k]);
                    // `return inst, v`: an instance, like a buffer, has no scalar slot to
                    // copy -- the bare handle names storage nothing writes, and the
                    // caller's `t[0]` would read that slot's stale byte as the object.
                    if (InstanceClassOfValueExpr(tup.Elements[k]) is { } retInstCls)
                        throw UserError(
                            $"element {k} of '{ctx.CalleeName}'s tuple return cannot be an "
                            + $"instance of '{ShortClassNameOf(retInstCls)}': "
                            + InstanceIsFlattened
                            + ". Return the fields you need "
                            + "(`return inst.<field>, val`), or hand the instance to the "
                            + "caller through a parameter.", tup.Elements[k]);
                    // The same refusal when the element is an instance on only SOME of
                    // the paths that reach this return: `if flag: x = 7` / `else:
                    // x = Pair()` merges with x still carrying the class in
                    // maybeInstanceClasses, and the slot copy below would hand the
                    // caller the scalar path's byte as if it were the object.
                    if (MaybeInstanceClassOfExpr(tup.Elements[k]) is { } retMaybeCls)
                        throw UserError(
                            $"element {k} of '{ctx.CalleeName}'s tuple return cannot be an "
                            + $"instance of '{ShortClassNameOf(retMaybeCls)}': "
                            + InstanceIsFlattened
                            + ". Return the fields you need "
                            + "(`return inst.<field>, val`), or hand the instance to the "
                            + "caller through a parameter.", tup.Elements[k]);

                    Val elemVal = VisitExpression(tup.Elements[k]);
                    // The question is not how the element is WRITTEN but what the value
                    // that landed in it IS: ProducedInstanceClassOf answers for a bound
                    // name, a ctor root, a zca handle temp, a ternary/`and`/`or` temp an
                    // arm classed, and any call result temp whose dispatched callee
                    // declared a class return -- `d[0].make()`, `getattr(mod, "f").make()`,
                    // `mod.f(*(a, b))`, `relay()`, `(m() if c else m())`, `c and m()` all
                    // arrive here carrying the class on the value itself.
                    string? retDispatchedCls = ProducedInstanceClassOf(elemVal)
                        // One last net for a shape that produced no nameable val: the
                        // element is the call node itself and its post-dispatch stamp
                        // names a class.
                        ?? (tup.Elements[k] is CallExpr retCallElem
                            && ReferenceEquals(lastCallReturnTypeExpr, retCallElem)
                            && lastCallReturnTypeText is { } retCallRt
                            && ReturnTypeNamesInstanceClass(retCallRt) ? retCallRt : null);
                    if (retDispatchedCls != null)
                        throw UserError(
                            $"element {k} of '{ctx.CalleeName}'s tuple return cannot be an "
                            + $"instance of '{ShortClassNameOf(retDispatchedCls)}': "
                            + InstanceIsFlattened
                            + ". Return the fields you need "
                            + "(`return inst.<field>, val`), or hand the instance to the "
                            + "caller through a parameter.", tup.Elements[k]);

                    if (!noneInBufferOptionalSlot) (ctx.ReturnedScalarSlots ??= new()).Add(k);
                    // A buffer element's slot carries the POINTER half of the pair:
                    // `Variable(array)` on fixed storage copies byte 0, not the base
                    // address -- the pair moves whole (ptr into the slot, len fact
                    // onto the slot's name) so `t = f(); t[0][i]` reads the buffer.
                    Val? retBufLen = BufferLenOfVal(elemVal);
                    if (retBufLen != null) elemVal = BufferPtrOfVal(elemVal) ?? elemVal;
                    // The result slots carry the annotated element widths when the callee
                    // declared them (see EmitInlineFunctionCall); the element's own width
                    // otherwise, so a uint16 member does not truncate to uint8.
                    DataType dt = retBufLen != null
                        ? DataType.UINT16
                        : variableTypes.TryGetValue(ctx.ResultVars[k], out var slotDt)
                            ? slotDt : GetValType(elemVal);
                    variableTypes[ctx.ResultVars[k]] = dt;
                    Emit(new Copy(elemVal, new Variable(ctx.ResultVars[k], dt)));
                    if (retBufLen != null) ShareBufferLen(ctx.ResultVars[k], retBufLen);
                    // Several `return` arms inside this one expansion write the same
                    // result slot: a constant entry an earlier arm filed keeps that
                    // value unless it is cleared here, and a later `x = t__k` read
                    // would fold to the OTHER arm's value.
                    // The element may fold through a local the mint-local store bound in
                    // this expansion (`bpp = len(byteorder)` in pixelbuf's parse_byteorder):
                    // its value sits in localConstantValues, not in a Constant Val.
                    if (elemVal is Constant c) constantVariables[ctx.ResultVars[k]] = c.Value;
                    // Gated on the slot's declared width so a narrower element type cannot
                    // claim a value the emitted Copy truncated.
                    else if (elemVal is Variable ev
                             && localConstantValues.TryGetValue(ev.Name, out int evc)
                             && !ForeignFlowRead(ev.Name)
                             && FitsInScalar(evc, dt switch
                             {
                                 DataType.INT8 => "int8",
                                 DataType.UINT16 => "uint16",
                                 DataType.INT16 => "int16",
                                 DataType.UINT32 => "uint32",
                                 DataType.INT32 => "int32",
                                 _ => "uint8",
                             }))
                        constantVariables[ctx.ResultVars[k]] = evc;
                    else constantVariables.Remove(ctx.ResultVars[k]);
                    if (elemVal is FloatConstant fc) floatConstantVariables[ctx.ResultVars[k]] = fc.Value;
                    else floatConstantVariables.Remove(ctx.ResultVars[k]);
                    // Which value each reachable return left in this slot: the constant entry
                    // above describes only the LAST return walked, and a caller that folds it
                    // reads that arm's value on every path (`return 7, d - 1` followed by
                    // `return 7, 0` answered 0 to every caller).
                    if (!ctx.ResultReturnedUnconditionally)
                    {
                        int? slotConst = constantVariables.TryGetValue(ctx.ResultVars[k], out int sc) ? sc : null;
                        ctx.TupleSlotConsts ??= new();
                        if (!ctx.TupleSlotConsts.TryGetValue(k, out var firstConst))
                            ctx.TupleSlotConsts[k] = slotConst;
                        else if (firstConst == null || slotConst == null || firstConst != slotConst)
                            (ctx.TupleSlotVaries ??= new()).Add(k);
                    }
                    // A str element's text rides with its slot, the way its constant id does:
                    // the caller's unpacked name files it (Assign.cs), or it prints the id.
                    if (CompileTimeTextOf(elemVal) is { } elemText)
                        strConstantVariables[ctx.ResultVars[k]] = elemText;
                    else strConstantVariables.Remove(ctx.ResultVars[k]);
                    constSequenceBindings.Remove(ctx.ResultVars[k]);
                    // The iret_ names are shared scratch across expansions too: a mask
                    // or class an earlier element bind left must not describe this slot.
                    producedInstanceClasses.Remove(ctx.ResultVars[k]);
                    maybeInstanceClasses.Remove(ctx.ResultVars[k]);
                    scalarMaskedNames.Remove(ctx.ResultVars[k]);

                    // RFC 0009 section 11, open question 2's tuple-return counterpart
                    // (ResolveTupleReturnBufferOptionalSlots, OptionalUnion.cs): this
                    // position is a bytearray/bytes slot SOME return in this function
                    // answers None for. A sibling presence byte rides beside the result
                    // slot -- 1 when THIS return spells None outright, the source's own
                    // live tag when it already carries one (forwarded unchanged, the same
                    // rule a buffer-Optional parameter's call site already uses), else 0.
                    // Every return of this same tuple-returning function writes the same
                    // slot name, so whichever one actually fires at run time leaves the
                    // right byte for the caller's tuple-unpack to pick up.
                    if (tupleReturnBufferOptionalSlots.TryGetValue(ctx.CalleeName, out var boSlots)
                        && boSlots.Contains(k))
                    {
                        string tagSlot = ctx.ResultVars[k] + "$tag";
                        variableTypes[tagSlot] = DataType.UINT8;
                        Emit(new Copy(BufferPresenceTagVal(tup.Elements[k]),
                            new Variable(tagSlot, DataType.UINT8)));
                        optionalTagSlots[ctx.ResultVars[k]] = new Variable(tagSlot, DataType.UINT8);
                        optionalMembersByName[ctx.ResultVars[k]] = new List<string> { declared[k], "None" };
                    }
                }

                if (_runtimeBranchDepth <= ctx.EntryBranchDepth)
                    ctx.ResultReturnedUnconditionally = true;
                EmitPendingFinally(ctx.FinallyDepth);
                Emit(new Jump(ctx.ExitLabel));
                return;
            }

            // Declared multi-value but returning a single expression: the caller has N unpack
            // targets and only one value would reach them.
            if (functionReturnTypes.TryGetValue(inlineStack.Last().CalleeName, out var singleRt)
                && TupleType.IsTupleType(singleRt))
                throw UserError(
                    $"'{inlineStack.Last().CalleeName}' is declared to return " +
                    $"{TupleType.Describe(singleRt!)}, but this return has a single value", stmt.Value);
        }

        // A multi-value (tuple) return is only lowered through the @inline expansion path
        // above (the caller's unpack targets become the ResultVars). From a regular
        // subroutine there are no per-call result slots, so it cannot be supported; report it
        // clearly instead of letting the TupleExpr reach VisitExpression as an unknown node.
        if (stmt.Value is TupleExpr)
            throw UserError(
                "returning multiple values is only supported from an @inline function " +
                "(the caller's unpack targets receive them); mark the function @inline or " +
                "return a single value", stmt.Value);

        // RFC 0001 Model B: a non-@inline factory `def make() -> C: return C(args)` where
        // C is a single-field ZCA. The instance has no runtime struct, so return the packed
        // field as a scalar (the "handle"). The field value is the ctor arg that initializes
        // it. The use site tracks `x = make()` as a handle instance (see Assign.cs).
        if (inlineStack.Count == 0 && stmt.Value is CallExpr facCall
            && facCall.Callee is VariableExpr facCallee
            && functionReturnTypes.TryGetValue(currentFunction, out var curRt) && curRt != null)
        {
            string facCls = ResolveCallee(facCallee.Name);
            if (curRt == facCls && zcaFactoryClasses.ContainsKey(facCls)
                && classFieldLayout.TryGetValue(facCls, out var facLayout) && facLayout.Count == 1)
            {
                int argIdx = 0;
                string srcParam = facLayout[0].SourceParam;
                if (!string.IsNullOrEmpty(srcParam)
                    && functionParams.TryGetValue(facCls + "___init__", out var initParams))
                {
                    int pIdx = initParams.IndexOf(srcParam);
                    if (pIdx >= 1) argIdx = pIdx - 1; // drop implicit self
                }

                Val handleVal = argIdx < facCall.Args.Count
                    ? VisitExpression(facCall.Args[argIdx])
                    : new Constant(0);
                Emit(new Return(handleVal, TagForReturn(stmt.Value, handleVal)));
                return;
            }

            // Multi-field (slot) ZCA factory: store each field into the caller-allocated slot
            // via the hidden __self pointer, then return that pointer (sret).
            if (curRt == facCls && slotClasses.Contains(facCls)
                && classFieldLayout.TryGetValue(facCls, out var slotLayout))
            {
                string selfPtr = currentFunction + ".__self";
                functionParams.TryGetValue(facCls + "___init__", out var slotInit);
                int off = 0;
                foreach (var (field, type, srcParam) in slotLayout)
                {
                    int argIdx = 0;
                    if (slotInit != null && !string.IsNullOrEmpty(srcParam))
                    {
                        int pIdx = slotInit.IndexOf(srcParam);
                        if (pIdx >= 1) argIdx = pIdx - 1;
                    }

                    Expression? facArg = argIdx < facCall.Args.Count ? facCall.Args[argIdx] : null;
                    Val v = facArg != null ? VisitExpression(facArg) : new Constant(0);
                    var sPayTy = SlotFieldPayloadType(facCls, field, type);
                    if (IsUnionField(facCls, field, out _))
                        EmitSlotUnionFieldStore(selfPtr, true, off, sPayTy,
                            off + sPayTy.SizeOf(), facCls, field, facArg, v, 0);
                    else
                        EmitSlotFieldStore(selfPtr, true, off, sPayTy, v, 0);
                    off += sPayTy.SizeOf() + (IsUnionField(facCls, field, out _) ? 1 : 0);
                }

                var selfVar = new Variable(selfPtr, DataType.UINT16);
                Emit(new Return(selfVar, TagForReturn(stmt.Value, selfVar)));
                return;
            }
        }

        Val val = new NoneVal();
        if (stmt.Value != null)
        {
            // `return Cls(...)` inside an inlined call IS the call's result, so the
            // target the caller's assignment supplied belongs to it even when an
            // earlier return already consumed it -- every return path has to write
            // the same canonical field names, or `r.code` only ever sees the
            // first path's stores (decode_bits' `return IRMessage(...)` after its
            // `return NECRepeatIRMessage(...)`).
            string savedCtorTarget = pendingConstructorTarget;
            if (ctorReturn && inlineStack.Count > 0
                && inlineStack[^1].CtorTarget is { Length: > 0 } retCtorTarget)
                pendingConstructorTarget = retCtorTarget;
            val = EvalOptionalCarry(stmt.Value);
            pendingConstructorTarget = savedCtorTarget;
        }

        // `return self._p` of a field this scope has marked None, or of a local bound to
        // None, reads the storage the mark sits on -- a slot nothing ever wrote -- and the
        // expansion's result became that slot, so `obj.prop is None` folded to False where
        // `obj._p is None` folded to True. The mark is the answer the direct read gives;
        // the return hands it on. Only the scoped spellings count: the bare-name fallback
        // would let any scope's `x = None` claim this one's `x`.
        bool returnsNone = stmt.Value is null or NoneLiteral;
        if (inlineStack.Count > 0 && val is not NoneVal
            && stmt.Value is MemberAccessExpr or VariableExpr
            && LiveOptionalTag(stmt.Value) == null
            && IsNoneValued(stmt.Value, bareNameFallback: false))
        {
            val = new NoneVal();
            returnsNone = true;
        }

        // `return self._getitem(i)`: a nested expansion handed back the slots of a list
        // literal, and copying that NAME into a scalar result slot kept one byte of nothing.
        // It travels on as the buffer it is, the way `return <local array>` does above.
        if (inlineStack.Count > 0 && val is Variable retLitSeq
            && literalSequenceArrays.Contains(retLitSeq.Name) && arraySizes.ContainsKey(retLitSeq.Name)
            && inlineStack.Last().ResultVars.Count == 0)
        {
            var bufCtx = inlineStack.Last();
            bufCtx.ReturnedBuffer = retLitSeq.Name;
            bufCtx.ResultAssigned = true;
            if (_runtimeBranchDepth <= bufCtx.EntryBranchDepth)
                bufCtx.ResultReturnedUnconditionally = true;
            EmitPendingFinally(bufCtx.FinallyDepth);
            Emit(new Jump(bufCtx.ExitLabel));
            return;
        }

        if (inlineStack.Count > 0)
        {
            var ctx = inlineStack.Last();
            // A return no run-time condition inside this expansion guards ends the body:
            // every return after it is dead code. This used to be marked only inside the
            // ResultTemp block below, so a `return None` -- NoneVal never allocates a
            // result slot -- never ended the live region, and a dead `return <expr>`
            // that followed still claimed the result and its tracking.
            bool afterUnconditionalReturn = ctx.ResultReturnedUnconditionally;
            bool endsBody = _runtimeBranchDepth <= ctx.EntryBranchDepth;
            bool hadResult = ctx.ResultAssigned;
            if (!afterUnconditionalReturn) ctx.ReturnedInstances.Add(ReturnedInstanceName(val));
            // An unannotated def is "void" to the parser and return-type inference skips class
            // methods, so a method's `return self.value` had no result temporary to land in and
            // the caller read None. The first value return decides the width.
            if (ctx.ResultTemp == null && ctx.ResultVars.Count == 0 && val is not NoneVal)
            {
                // Except the first return does not see the whole picture: a getter that
                // answers `table[i]` (uint8) on one path and `return -1` on another
                // truncated the -1 into the byte its first return picked, and the caller
                // printed 255 (adafruit_tcs34725's cycles getter). Every integer-literal
                // return in the body joins the width, the same evidence join the field
                // layout applies to its writes.
                DataType rt = GetValType(val);
                if (!string.IsNullOrEmpty(ctx.CalleeName)
                    && inlineFunctions.TryGetValue(ctx.CalleeName, out var retScan))
                    rt = JoinInlineResultLiteralEvidence(retScan, rt);
                ctx.ResultTemp = MakeGlobalTemp(rt);
            }
            // RFC 0009: an `-> Optional[X]` callee's result is payload + member-index tag.
            // The tag temp is minted on the first return visited so a `return None` that
            // lowers BEFORE the first value return still gets its write in.
            if (ctx.ResultTagTemp == null
                && inlineFunctions.TryGetValue(ctx.CalleeName, out var optFn)
                && optFn?.ReturnMembers != null)
                ctx.ResultTagTemp = MakeGlobalTemp(DataType.UINT8);
            // A `return None` that does not decide the result alone -- a run-time branch
            // picks between it and a value return -- makes the result a union even when
            // nothing declared one: an @inline body, or a getter whose inferred members
            // were never recorded. With no tag, the slot held a value on one path and
            // residue on the other, and `is None` folded to False either way. Mint the tag
            // here; the paths that return a value, including any already lowered, report
            // the value member through the default stored at the expansion's entry.
            //
            // The RETURN has to say None, not the value: a constructor's `return S(x)` also
            // lowers to a NoneVal -- the instance travels outside the value channel -- and
            // taking that for a None return made every such factory an Optional, so the
            // caller's `t = f(v)` was refused as "may be None" (cplayer, time.localtime).
            if (ctx.ResultTagTemp == null && returnsNone && val is NoneVal { LiveCallResult: false }
                && !afterUnconditionalReturn && !(endsBody && !hadResult)
                && ctx.EntryInstructions != null)
            {
                ctx.ResultTagTemp = MakeGlobalTemp(DataType.UINT8);
                ctx.EntryInstructions.Insert(ctx.EntryIndex, new Copy(new Constant(0), ctx.ResultTagTemp));
            }
            if (ctx.ResultTagTemp != null)
            {
                Val tagV = InlineReturnTagVal(ctx, stmt.Value, val);
                Emit(new Copy(tagV, ctx.ResultTagTemp));
                if (tagV is not Constant { Value: 0 }) ctx.SawOptionalNone = true;
            }
            if (ctx.ResultTemp != null)
            {
                if (val is MemoryAddress m)
                {
                    bool returnsPtr = false;
                    if (functionReturnTypes.TryGetValue(ctx.CalleeName, out var rt))
                    {
                        if (rt != null) returnsPtr = rt.StartsWith("ptr") || (rt.Contains("ptr") && rt.Contains("["));
                    }

                    if (returnsPtr)
                    {
                        if (!ctx.ResultAssigned)
                        {
                            constantAddressVariables[ctx.ResultTemp.Name] = m.Address;
                            // Carry the pointed-to width across the inline return too.
                            // Without it a `ptr[T]` returned from an @inline selector
                            // loses T, and a later `.value` access is sized by whatever
                            // the temporary happened to be typed as -- a 16-bit store
                            // to a 32-bit peripheral register on a 32-bit target.
                            variableTypes[ctx.ResultTemp.Name] = m.Type;
                            ctx.ResultAssigned = true;
                        }

                        EmitPendingFinally(ctx.FinallyDepth);
                        Emit(new Jump(ctx.ExitLabel));
                        return;
                    }
                }

                // Guard: when a live return path already set the result via a Variable or
                // Temporary (runtime value), a subsequent dead-code `return constant` must NOT
                // overwrite the alias — that would fold the runtime result to the sentinel
                // constant (e.g. 255 for a uint8 default-arg guard) on every later use.
                //
                // Rule: Constant returns win only when they are FIRST (first-return-wins for
                // constants). Variable/Temporary returns always update regardless of order —
                // this preserves the `return -1; ... return result` pattern where a runtime
                // return must clear a stale constant set by an earlier const return.
                bool wasAlreadyAssigned = ctx.ResultAssigned;
                // An instance anchor has no byte to copy (`return self` inside an
                // inlined __enter__/__exit__): the alias below binds the result.
                if (!(val is Variable anchorV && NamesInstanceAnchor(anchorV.Name)))
                {
                    // The temp was minted before this body lowered, from the return type the
                    // signature carried THEN -- for an unannotated def, whatever width an
                    // earlier run's seeds had reached. A value that outgrew it since is the
                    // same shape as an unannotated slot stored wide: note the store so the
                    // next run declares the callee's return (and mints this temp) at the
                    // width the body actually produces, instead of letting the Copy below
                    // truncate it where no slot check can see.
                    FunctionDef? retDef = null;
                    if (ctx.CalleeName is { } retCallee)
                    {
                        if (slotDefs.TryGetValue(retCallee, out var sd)) retDef = sd;
                        else if (instanceMethodDefs.TryGetValue(retCallee, out var imd)) retDef = imd;
                        else if (methodAstByName.TryGetValue(retCallee, out var mad)) retDef = mad;
                        else if (inlineFunctions.TryGetValue(retCallee, out var ifn)) retDef = ifn;
                    }
                    if (retDef != null && unannotatedReturns.Contains(retDef)
                        && defSeedKeys.TryGetValue(retDef, out var retSeedKey))
                        NoteStore(retSeedKey + "->", ctx.ResultTemp.Type, val, readsItself: false);

                    // A ResultTemp minted from an annotation StringToDataType can't map
                    // (`-> NamedTuple`, `-> tuple`) is one byte wide; returning a GC_REF
                    // through it truncates the pointer. The emitted Temporary keeps its
                    // baked width -- variableTypes only feeds IRGenerator lookups -- so the
                    // store must name a widened view of the same slot (the allocator sizes
                    // the slot from the widest mention).
                    Val resultDst = GetValType(val) == DataType.GC_REF && ctx.ResultTemp.Type != DataType.GC_REF
                        ? ctx.ResultTemp with { Type = DataType.GC_REF }
                        : ctx.ResultTemp;
                    Emit(new Copy(val, resultDst));
                    if (resultDst is Temporary { Type: DataType.GC_REF })
                        variableTypes[ctx.ResultTemp.Name] = DataType.GC_REF;
                }
                ctx.ResultAssigned = true;

                // `return pulses` where pulses is a list[T] local (declared type `array.array`
                // or `list[T]`, both UNKNOWN to StringToDataType, per PyMCU#433): the result
                // slot was allocated before this ran, from the TEXT of the declared return type,
                // and neither spelling has a case there, so it kept UNKNOWN's default width
                // instead of the GC pointer it actually carries. The caller's `x = f()` (see
                // WidenInlineLocalToValue) resolves x's own list-ness from THIS registration.
                // `return g()` is the same shape one hop removed: the value is the call's
                // result temp, and its element type is the text/record the call left.
                if (ListReturnElemType(stmt.Value, val) is { } retListElem)
                {
                    ctx.ResultListElem = retListElem;
                    listVarElemTypes[ctx.ResultTemp.Name] = retListElem;
                    variableTypes[ctx.ResultTemp.Name] = DataType.GC_REF;
                    if (ListReturnInnerElemType(stmt.Value, val) is { } retInnerElem)
                    {
                        ctx.ResultListInnerElem = retInnerElem;
                        listInnerElemTypes[ctx.ResultTemp.Name] = retInnerElem;
                    }
                    // RFC 0015 / RFC 0001: the class-tag counterpart, right alongside --
                    // `return devices` where devices holds single-field class instances.
                    if (ListReturnElemClass(stmt.Value, val) is { } retListCls)
                    {
                        ctx.ResultListElemClass = retListCls;
                        listVarElemClass[ctx.ResultTemp.Name] = retListCls;
                    }
                    // RFC 0015: and the element stride -- the elements physically
                    // store pointer+length when the element type carries a buffer.
                    if (ListReturnElemIsPair(stmt.Value, val))
                    {
                        ctx.ResultListElemPair = true;
                        listElemRuntimeBufPair.Add(ctx.ResultTemp.Name);
                    }
                    // The result temp carries the source's mutability class too, so a
                    // caller that prints it (or binds it to a name) sees a tuple where
                    // the value is one -- same freshness guard as the assign path.
                    NoteSequenceMutability(ctx.ResultTemp.Name, ctx.ResultTemp.Name,
                        isTuple: (val is Variable rv && IsTupleBound(rv.Name))
                                 || (val is Temporary rt && IsTupleBound(rt.Name))
                                 || val is Temporary
                                    && lastCallReturnTypeText is { } rlrt
                                    && (rlrt.Contains("tuple") || rlrt.Contains("Tuple")));
                }

                if (val is Constant c && !afterUnconditionalReturn)
                {
                    if (!wasAlreadyAssigned)
                    {
                        // First return wins for constants — subsequent const dead-code paths skipped.
                        ctx.ResultConst = c.Value;
                        constantVariables[ctx.ResultTemp.Name] = c.Value;
                        // If the constant is a string ID, also register it as a string constant
                        // so downstream code can resolve it via ResolveStrConstant.
                        if (stringIdToStr.TryGetValue(c.Value, out string? sv))
                            strConstantVariables[ctx.ResultTemp.Name] = sv;
                    }
                    else if (ctx.ResultConst is int prevConst && prevConst != c.Value)
                    {
                        // A second REACHABLE return yields a different constant, so the callee
                        // picks its result at run time and the result is not a compile-time
                        // constant at all. Only arms the compiler actually walks get here, and
                        // only while no earlier return has already ended control flow.
                        //
                        // Leaving the first constant in place made every consumer that folds a
                        // constant RHS (a ZCA field store, an @inline argument) drop the store
                        // and read the first `return` on every path (PWM.set_freq always chose
                        // prescaler 1).
                        ctx.ResultConst = null;
                        constantVariables.Remove(ctx.ResultTemp.Name);
                        strConstantVariables.Remove(ctx.ResultTemp.Name);
                    }
                }
                else if (val is Variable v && !afterUnconditionalReturn)
                {
                    // A non-constant return path clears any constant tracked from a prior
                    // return path (e.g. `return -1` followed by `return result`).  Without
                    // this, the stale constant propagates through the alias chain and causes
                    // the comparison to be constant-folded at IR-generation time.
                    constantVariables.Remove(ctx.ResultTemp.Name);
                    variableAliases[ctx.ResultTemp.Name] = v.Name;
                    // `return self.n` on a single-field collapse: the val is the field's
                    // byte, which shares the carrier's storage -- the alias would hand the
                    // result the class, so the scalar mask rides the temp's name instead.
                    // ResultTemp serves every return of the body: an arm returning the
                    // object itself after one returned the field clears the mask back.
                    PropagateScalarMask(ctx.ResultTemp.Name, val);
                    // Carry string-constant metadata through the alias
                    if (strConstantVariables.TryGetValue(v.Name, out string? vsv))
                        strConstantVariables[ctx.ResultTemp.Name] = vsv;
                }
                else if (val is Temporary t && !afterUnconditionalReturn)
                {
                    constantVariables.Remove(ctx.ResultTemp.Name);
                    variableAliases[ctx.ResultTemp.Name] = t.Name;
                    PropagateScalarMask(ctx.ResultTemp.Name, val);
                    // Carry string-constant metadata through the alias
                    if (strConstantVariables.TryGetValue(t.Name, out string? tsv))
                        strConstantVariables[ctx.ResultTemp.Name] = tsv;
                }
            }

            // The deciding return produced None (`return None` or a bare `return`, with no
            // value return on a reachable path before it): the expansion's result is a
            // compile-time None, not the typed ResultTemp -- which a `Copy(NoneVal)` leaves
            // holding whatever an earlier temporary stored there. A value return already
            // visited under a run-time branch keeps the slot: that union has no tag. A
            // `return f()` on a void-declared call is not None either -- it is the live
            // return-register channel, and the flag carries it to the caller.
            if (endsBody && !afterUnconditionalReturn && !hadResult)
            {
                ctx.ResultIsNone = val is NoneVal { LiveCallResult: false };
                ctx.ResultIsLiveCall = val is NoneVal { LiveCallResult: true };
            }
            if (endsBody)
                ctx.ResultReturnedUnconditionally = true;

            EmitPendingFinally(ctx.FinallyDepth);
            Emit(new Jump(ctx.ExitLabel));
        }
        else
        {
            // `return xs` of a list[T] local in an OUTLINED function: no inline
            // expansion carries the registration to a caller temp, so record the
            // element type under this function's own name -- the caller's `x = f()`
            // binding picks it up the same way it reads the declared `-> list[T]`
            // text. `return g()` chains it one hop through the call's own record.
            if (ListReturnElemType(stmt.Value, val) is { } outListElem)
            {
                // A caller compiled before this body read the elements at the declared (or
                // inferred) `-> list[T]` width. A list of another width would be read
                // through the wrong stride, so the two must agree.
                if (functionReturnTypes.TryGetValue(currentFunction, out var declRet)
                    && declRet.StartsWith("list[") && declRet.EndsWith("]")
                    && outListElem != DataType.UNKNOWN
                    && DataTypeExtensions.StringToDataType(declRet[5..^1]) is var declElem
                    && (declElem == DataType.UNKNOWN
                        // `-> list[Cls]`: the element is a class, not a width --
                        // compare classes (a single-field class stores its one
                        // field, whose DataType is the width the check above
                        // would wrongly refuse).
                        ? !(QualifiedClassKey(declRet[5..^1]) is { } declCls
                            && ListReturnElemClass(stmt.Value, val) == declCls)
                        : declElem != outListElem))
                    throw UserError(
                        $"this returns a list of {outListElem.ToString().ToLowerInvariant()}, but the " +
                        $"function returns {declRet}; declare the list the same way, like " +
                        $"`v: {declRet} = ...`", stmt);
                funcListReturnElems[currentFunction] = outListElem;
                if (ListReturnElemClass(stmt.Value, val) is { } outListCls)
                    funcListReturnClass[currentFunction] = outListCls;
                // RFC 0015: the element pair stride crosses the outlined-call
                // boundary under the function's own name, the way the element
                // class does -- the call site binds it onto the result's key.
                if (ListReturnElemIsPair(stmt.Value, val))
                    funcListReturnElemPair.Add(currentFunction);
            }
            // An unannotated return whose inference found no type ("void") still hands the
            // value back in the return register, where the caller reads a byte.
            if (functionReturnTypes.TryGetValue(currentFunction, out var outRt))
            {
                var outRtDt = DataTypeExtensions.StringToDataType(outRt);
                if (outRtDt is DataType.VOID or DataType.UNKNOWN)
                    NoteUntypedReturn(currentFunction, val);
                else
                    NoteReturnStore(currentFunction, outRtDt, val);
            }
            Emit(new Return(val, TagForReturn(stmt.Value, val)));
        }
    }

    /// <summary>
    /// The smallest integer type covering both the established result type and the literal
    /// a return statement hands it: sign-aware, so `return -1` into a uint8-typed slot
    /// answers int16 rather than truncating to 255. The established type wins whenever the
    /// literal already fits it.
    /// </summary>
    private static DataType JoinLiteralResultType(DataType t, long v)
    {
        var (tMin, tMax) = RangeOfType(t);
        if (v >= tMin && v <= tMax) return t;
        long lo = Math.Min(tMin, v), hi = Math.Max(tMax, v);
        if (lo < 0)
        {
            if (lo >= sbyte.MinValue && hi <= sbyte.MaxValue) return DataType.INT8;
            if (lo >= short.MinValue && hi <= short.MaxValue) return DataType.INT16;
            return DataType.INT32;
        }
        if (hi <= byte.MaxValue) return t;
        if (hi <= ushort.MaxValue) return DataType.UINT16;
        return DataType.UINT32;
    }

    /// <summary>
    /// <see cref="JoinLiteralResultType"/> over every integer-literal return in a function
    /// body: the value the slot must hold, joined one literal at a time. Negative literals
    /// arrive as a UnaryExpr around a positive IntegerLiteral -- the parser's shape for
    /// `-1` -- so both spellings count.
    /// </summary>
    // The instance a returned value names, followed through its aliases (`return x` where x
    // is a parameter bound to the caller's `a`), or null when it names none. A factory
    // handle is excluded: it IS its field's value, and copying it is correct.
    private string? ReturnedInstanceName(Val val)
    {
        string? name = val switch { Variable v => v.Name, Temporary t => t.Name, _ => null };
        if (name == null) return null;
        string term = FollowAliases(name);
        return instanceClasses.ContainsKey(term) && !factoryHandleInstances.Contains(term)
            ? term : null;
    }

    private static DataType JoinInlineResultLiteralEvidence(FunctionDef func, DataType t)
    {
        foreach (var rs in TypeInference.WalkStatements(func.Body.Statements))
        {
            if (rs is not ReturnStmt { Value: { } rv }) continue;
            long? litV = rv switch
            {
                IntegerLiteral il => il.Value,
                UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral nl } => -(long)nl.Value,
                _ => null,
            };
            if (litV is { } lv) t = JoinLiteralResultType(t, lv);
        }
        return t;
    }

    /// <summary>
    /// True when control cannot reach the end of <paramref name="st"/>: every path leaves
    /// through a return or a raise. Deliberately conservative -- an unrecognized shape counts
    /// as falling through, so the check never invents a diagnostic for a program it does not
    /// understand.
    /// </summary>
    private static bool AlwaysReturns(Statement? st)
    {
        switch (st)
        {
            case null: return false;
            case ReturnStmt: return true;
            case RaiseStmt: return true;
            case Block b: return b.Statements.Any(AlwaysReturns);
            case IfStmt i:
                if (i.ElseBranch == null) return false;
                if (!AlwaysReturns(i.ThenBranch)) return false;
                foreach (var (_, br) in i.ElifBranches)
                    if (!AlwaysReturns(br)) return false;
                return AlwaysReturns(i.ElseBranch);
            case WhileStmt w:
                // `while True:` with no way out is an endless loop: the end of the body is
                // never reached, so neither is the end of the function.
                return w.Condition is BooleanLiteral { Value: true }
                       or IntegerLiteral { Value: not 0 }
                       && !LoopBodyHasBreakOrContinue(w.Body, breakOnly: true);
            case TryStmt t:
                if (t.Finally != null && t.Finally.Any(AlwaysReturns)) return true;
                if (!t.Body.Any(AlwaysReturns)) return false;
                foreach (var (_, h) in t.Handlers)
                    if (!h.Any(AlwaysReturns)) return false;
                return true;
            case WithStmt wi: return AlwaysReturns(wi.Body);
            case MatchStmt m:
                // Only a match with a catch-all (`case _:`) covers every value; without one
                // there is a path that matches nothing and falls out the bottom. An unguarded
                // capture is a catch-all too (`case _ as x:`).
                bool hasCatchAll = m.Branches.Any(
                    br => br.Guard == null && (br.Pattern == null || !string.IsNullOrEmpty(br.CaptureName)));
                return hasCatchAll && m.Branches.All(br => AlwaysReturns(br.Body));
            default: return false;
        }
    }

    /// <summary>True when the function body contains a yield, making it a generator.</summary>
    private static bool FunctionHasYield(FunctionDef func)
    {
        bool found = false;
        void E(Expression? e)
        {
            if (found || e == null) return;
            switch (e)
            {
                case YieldExpr: found = true; return;
                case CallExpr c: E(c.Callee); foreach (var a in c.Args) E(a); return;
                case BinaryExpr b: E(b.Left); E(b.Right); return;
                case UnaryExpr u: E(u.Operand); return;
                case MemberAccessExpr m: E(m.Object); return;
                case IndexExpr ix: E(ix.Target); E(ix.Index); return;
                case TernaryExpr t: E(t.Condition); E(t.TrueVal); E(t.FalseVal); return;
            }
        }
        void S(Statement st)
        {
            if (found) return;
            switch (st)
            {
                case ExprStmt es: E(es.Expr); return;
                case AssignStmt a: E(a.Value); return;
                case AugAssignStmt aug: E(aug.Value); return;
                case AnnAssign an: E(an.Value); return;
                case VarDecl vd: E(vd.Init); return;
                case ReturnStmt r: E(r.Value); return;
            }
        }
        foreach (var st in TypeInference.WalkStatements(func.Body))
        {
            if (found) break;
            S(st);
        }
        return found;
    }


    /// <summary>
    /// True when the body contains an `asm(...)`. Such a function returns through the assembly
    /// it wrote -- the HAL's pulse-in helpers are nothing but `asm` lines ending in RET -- so
    /// there is no Python return for the fall-through check to find, and none is missing.
    /// </summary>
    private static bool FunctionUsesInlineAsm(FunctionDef func)
    {
        foreach (var st in TypeInference.WalkStatements(func.Body))
            if (st is ExprStmt { Expr: CallExpr { Callee: VariableExpr { Name: "asm" } } })
                return true;
        return false;
    }

    /// <summary>
    /// Whether an array storage key names a cell born inside the CURRENT expansion:
    /// the expansion-prefixed cell `<inlinePrefix>...` the callee's locals file under.
    /// Such storage dies with the frame, so the caller must take the bytes home
    /// rather than alias the cell. Anything else -- module storage `main.*`, an
    /// instance field's flattened array, a parameter's forwarded storage -- outlives
    /// the call and aliases true. That includes `<fn>.<name>` storage of the
    /// ENCLOSING function: `currentFunction` still names the caller's function while
    /// the callee expands inside it, so matching on it stole the caller's own
    /// locals -- a forwarded parameter resolving to `outer.a` read as callee-local
    /// and was copied, which broke `b is a` on the returned name.
    /// </summary>
    private bool IsCalleeLocalBuffer(string key) =>
        !string.IsNullOrEmpty(currentInlinePrefix) && key.StartsWith(currentInlinePrefix);

}