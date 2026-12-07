using System;
using System.Collections.Generic;
using System.Linq;
using PyMCU.Common;

namespace PyMCU.Frontend;

// Coroutine -> state-machine desugar (RFC: async/await).
//
// An `async def` is rewritten, at the AST level, into a zero-cost ZCA class with a
// `poll()` method -- the exact pattern users would otherwise hand-write. Each `await`
// is a suspension point: the body is split into numbered states, locals that must
// survive a suspension become instance fields, and `poll()` re-dispatches on
// `self._state` (a flat if-chain; every state transition suspends with PENDING, so
// each poll call advances at least one state -- v1 semantics, which the ZCA slot-method
// compiler handles; a re-dispatching `while True:` poll body currently compiles to an
// empty slot-method body, a separate bug).
//
// poll() returns 1 while the coroutine is still running (PENDING) and 0 when it has
// finished (DONE; a `return expr` stores the result in `self._value` first). Drive it
// from `asyncio.run()` / `asyncio.gather()` or a hand-written cooperative loop.
//
// v2 scope: `await asyncio.sleep(n)` / `sleep_ms(n)` anywhere in the body -- inside
// if/elif/else, `while <cond>`, and `for i in range(...)` (any nesting), with
// break/continue targeting those loops, and `return [expr]` at any point. Locals are
// lifted to fields ONLY when they must survive a state boundary. Awaiting arbitrary
// futures / other coroutines is future work (assigning a fresh ZCA instance to a
// field outside __init__ is not supported by the ZCA machinery yet) -- a clear error
// is raised so the limitation is explicit, never miscompiled.
public static class AsyncTransform
{
    public static void TransformProgram(ProgramNode prog, GenUse? shared = null,
        string modulePrefix = "")
    {
        RejectCoroutineMethods(prog);
        RejectInlineGenerators(prog);
        RejectAsyncGenerators(prog);
        RejectUnsupportedYieldPositions(prog);

        var asyncFns = prog.Functions.Where(f => f.IsAsync).ToList();
        // A plain function containing `yield` is a GENERATOR: same state-machine
        // lowering, with `yield v` as the suspension point (sets self._value, returns
        // PENDING). Generators need no asyncio (no time source involved).
        var genFns = prog.Functions
            .Where(f => !f.IsAsync && !f.IsInline && ContainsYield(f.Body)).ToList();
        // And a `yield` inside a class method is a generator METHOD (RFC 0011 phase 1):
        // the same machine namespaced under its class, with the receiver kept as its
        // first field. They count for the early return too, or a program whose only
        // generator is a method would leave it untransformed.
        bool hasGenMethods = prog.GlobalStatements.OfType<ClassDef>().Any(cls =>
            !cls.IsGenerator && cls.Body is Block cb && cb.Statements.OfType<FunctionDef>()
                .Any(m => !m.IsAsync && FirstYield(m.Body) != null));
        // A `yield from` in a function that is NOT a generator or a coroutine will never reach
        // the expansion, so it has to be named here. It happens more easily than it sounds:
        // `ContainsYield` only counts a `yield` that is a statement of its own, so
        // `x = yield from inner()`, `return (yield from inner())` and `1 + (yield from ...)`
        // leave their function unclassified and the node travelled untouched to the IR, which
        // answered with a message about @inline functions and class methods.
        foreach (var fn in prog.Functions)
        {
            if (asyncFns.Contains(fn) || genFns.Contains(fn)) continue;
            if (DelegateYieldPosition(fn.Body.Statements) is { } stray)
                throw new SyntaxError(stray.Message, stray.Line,
                                      stray.At?.Column ?? 0, stray.At?.Length ?? 1);
        }

        // A module with nothing of its own still needs the `for` desugar when a shared
        // catalog hands it machines to consume: `for v in d.read()` in main.py rewrites
        // to `Decoder_read(d)` only if the walk runs at all.
        if (asyncFns.Count == 0 && genFns.Count == 0 && !hasGenMethods
            && (shared == null || (shared.Machines.Count == 0 && shared.Methods.Count == 0)))
            return;

        string? alias = null;
        if (asyncFns.Count > 0)
        {
            // Using `async def` requires `import asyncio` (as in CPython, where the
            // keywords pair with the asyncio runtime). The local name bound to the module
            // is how `await asyncio.sleep(...)` and the generated ticks() are spelled.
            alias = FindAsyncioAlias(prog);
            if (alias == null)
                throw new SyntaxError(
                    "this module uses `async def` but never imports asyncio. Add `import asyncio` " +
                    "(or `import pymcu.asyncio as asyncio`) and await `asyncio.sleep(...)`.",
                    asyncFns[0].Line, asyncFns[0].Column, asyncFns[0].Length);
        }

        // `yield from` in a coroutine is not the same construct: it would have to drive the
        // delegate between awaits, and the expansion below only walks generators. Left alone
        // it reached the state splitter as an ordinary yield and published the CALL as the
        // yielded value, which builds and is wrong without a word.
        foreach (var fn in asyncFns)
            if (DelegateYieldPosition(fn.Body.Statements) != null)
                throw new SyntaxError(
                    $"`yield from` is not supported inside `async def {fn.Name}`. It is available "
                    + "in a plain generator (a `def` whose body yields); a coroutine has no "
                    + "delegation form yet.", fn.Line, fn.Column, fn.Length);

        // A compile-time task set. `asyncio.create_task(f(args))` cannot append to a list:
        // each coroutine lowers to its own ZCA type and there is no common runtime handle
        // to put in one. What an embedded program does have is a task set that is known at
        // compile time, so every create_task call site gets its own global instance and a
        // flag saying whether it is running, and `asyncio.run` becomes a round-robin over
        // exactly those globals. See CollectTaskSites.
        if (alias != null) RejectNestedGather(prog, alias);

        var tasks = new List<TaskSite>();
        if (alias != null) CollectTaskSites(prog, alias, asyncFns, tasks);

        foreach (var fn in asyncFns)
        {
            prog.Functions.Remove(fn);
            prog.GlobalStatements.Add(TransformFunction(fn, alias!));
        }

        // `yield from inner()` is expanded into inner's own body, with its locals renamed,
        // BEFORE the state split: one generator delegating to another would otherwise need
        // to hold the delegate's state machine as a field and drive it, and a nested ZCA
        // instance has no address to poll through. Expanding keeps a single flat state
        // machine -- the same thing @inline does everywhere else in this compiler.
        var genByName = new Dictionary<string, FunctionDef>();
        foreach (var g in genFns) genByName[g.Name] = g;
        int yfCounter = 0;
        if (genFns.Count > 0)
        {
            foreach (var g in genFns)
                ExpandYieldFrom(g.Body.Statements, genByName,
                    new HashSet<string> { g.Name }, ref yfCounter);

            // Anything the expansion did not consume is a form it cannot express. Saying so
            // here beats the message the splitter would give, which talks about @inline
            // functions and class methods and names neither `yield` nor `from`.
            foreach (var g in genFns)
                if (DelegateYieldPosition(g.Body.Statements) is { } where)
                    throw new SyntaxError(where.Message, where.Line,
                                          where.At?.Column ?? 0, where.At?.Length ?? 1);
        }
        var genNames = shared?.Machines ?? new HashSet<string>();
        // Generator METHODS become machine classes of their own (`C.read` -> `C_read`,
        // receiver kept as the first field). They run before the function transform so a
        // name collision is diagnosed against the functions that still exist, and their
        // machine names join genNames for the `for` desugar below.
        var genMethods = shared?.Methods ?? new Dictionary<string, string>();
        var genNeedsRecv = shared?.NeedsRecv ?? new HashSet<string>();
        TransformGeneratorMethods(prog, genByName, ref yfCounter, genMethods, genNeedsRecv,
            genNames, modulePrefix);
        foreach (var fn in genFns)
        {
            prog.Functions.Remove(fn);
            var genClass = TransformFunction(fn, asyncioAlias: null);
            genClass.IsGenerator = true;
            prog.GlobalStatements.Add(genClass);
            genNames.Add(fn.Name);
        }

        // `for x in gen(args):` iterates a generator: desugar to an explicit poll loop
        //     __gen = gen(args)
        //     while __gen.poll() == 1:
        //         x = __gen._value
        //         <body>
        if (genNames.Count > 0)
        {
            int counter = 0;

            // Module-level `G = gen()` first, so a function iterating G knows what it is. The
            // functions are walked after, each seeded with those names and with its own local
            // bindings on top; a local `G = something_else` shadows the global inside that
            // function, because the walk removes a name on any other assignment to it.
            var moduleBound = new Dictionary<string, string>();
            var moduleRecv = new Dictionary<string, string>();
            var classNames = shared?.ClassNames ?? new HashSet<string>();
            foreach (var cn in prog.GlobalStatements.OfType<ClassDef>().Select(c => c.Name))
                classNames.Add(cn);
            foreach (var gs in prog.GlobalStatements)
                if (gs is AssignStmt { Target: VariableExpr gt } ga
                    && ga.Value is CallExpr { Callee: VariableExpr callee })
                {
                    if (genNames.Contains(callee.Name)) moduleBound[gt.Name] = callee.Name;
                    else if (classNames.Contains(callee.Name)) moduleRecv[gt.Name] = callee.Name;
                }
            var use = new GenUse(genNames, genMethods, genNeedsRecv, classNames);

            foreach (var f in prog.Functions)
                RewriteGenFors(f.Body.Statements, use, ref counter,
                    new Dictionary<string, string>(moduleBound),
                    new Dictionary<string, string>(moduleRecv), selfClass: null);
            RewriteGenFors(prog.GlobalStatements, use, ref counter, moduleBound, moduleRecv,
                selfClass: null);
            // Method bodies are consumption sites too: `for x in self.read()` inside a
            // method of class C resolves `self` to C, and `for x in d.read()` uses the
            // same `d = C(...)` binding tracking as everywhere else. Machine classes are
            // skipped: a `for` over another generator inside a poll() state is the
            // pipeline shape, which stays refused by the splitter's own diagnostic.
            foreach (var cls in prog.GlobalStatements.OfType<ClassDef>())
            {
                if (cls.IsGenerator || cls.Body is not Block cb) continue;
                foreach (var m in cb.Statements.OfType<FunctionDef>())
                    RewriteGenFors(m.Body.Statements, use, ref counter,
                        new Dictionary<string, string>(moduleBound),
                        new Dictionary<string, string>(moduleRecv), cls.Name);
            }
        }

        if (tasks.Count > 0) EmitTaskSet(prog, alias!, tasks);
    }

    // `async def` as a METHOD is refused here, by name, rather than reaching the IR generator
    // and coming back as "`await` is only valid inside an `async def`" -- which is a message
    // about a rule the program already obeys.
    //
    // Lowering it would mean a state-machine class holding the instance the method was called
    // on. Two things block that today, both measured:
    //
    //  * The call site carries no type. This runs before any scanning (see the call in
    //    IRGenerator/Core.cs), so `obj.run()` cannot say which class `obj` is, and the machine
    //    to construct could only be guessed from the method's name being unique in the program.
    //  * A machine holding an outer instance READS its fields correctly, but a call to a
    //    MUTATING method on that instance does not always stick: in the shape this lowering
    //    would produce, a counter incremented through the held instance reported its first
    //    value three times. Simpler arrangements of the same call are correct, so the boundary
    //    is not yet known. Building on it would emit silently wrong programs.
    //
    // See PyMCU/PyMCU#110 for the measurements.
    /// <summary>
    /// A generator written as a METHOD lowers to the same state-machine class a module-level
    /// generator does, namespaced under its class (`C.read` -> class `C_read`), with the
    /// receiver kept as the machine's first field: `__init__` takes `_recv` as parameter
    /// zero and the body's `self` is renamed to it, so `self.x` inside the method reads
    /// `self._recv.x` -- the receiver's own slot, not a copy. That is exactly the path a
    /// module-level generator already uses for a parameter holding an instance, measured
    /// to write through correctly (including mutating calls on a nested instance field).
    ///
    /// `for x in obj.read()` then desugars to `__gen = C_read(obj)` plus the usual poll
    /// loop -- see RewriteGenFors, which resolves `obj`'s class from its `obj = C(...)`
    /// binding the same way bound generator names are tracked.
    /// </summary>
    private static void TransformGeneratorMethods(ProgramNode prog,
        Dictionary<string, FunctionDef> genByName, ref int yfCounter,
        Dictionary<string, string> genMethods, HashSet<string> needsRecv,
        HashSet<string> genNames, string modulePrefix)
    {
        // ToList: the transform appends machine classes to GlobalStatements as it walks it.
        foreach (var cls in prog.GlobalStatements.OfType<ClassDef>().ToList())
        {
            if (cls.IsGenerator) continue;
            if (cls.Body is not Block body) continue;
            for (int i = body.Statements.Count - 1; i >= 0; i--)
            {
                if (body.Statements[i] is not FunctionDef m) continue;
                if (m.IsAsync || FirstYield(m.Body) == null) continue;

                // Kinds of method a machine class cannot stand in for, refused by name.
                if (m.IsClassMethod)
                    throw new SyntaxError(
                        $"`yield` in @classmethod '{m.Name}' of class '{cls.Name}': @classmethod " +
                        "is expanded at each call site and a generator needs a state machine " +
                        "of its own, so the two cannot be combined. Use a plain method (the " +
                        "receiver becomes the machine's first field) or a module-level function.",
                        m.Line, m.Column, m.Length);
                if (m.IsPropertyGetter || m.IsPropertySetter)
                    throw new SyntaxError(
                        $"`yield` in @property '{m.PropertyName}' of class '{cls.Name}': a " +
                        "property is read as a field, and a generator has to be called to " +
                        "start its machine. Make it a named method instead.",
                        m.Line, m.Column, m.Length);
                if (m.IsInterrupt)
                    throw new SyntaxError(
                        $"`yield` in interrupt handler '{m.Name}' of class '{cls.Name}': an " +
                        "interrupt runs to completion on hardware -- it cannot suspend.",
                        m.Line, m.Column, m.Length);
                if (m.IsOutline)
                    throw new SyntaxError(
                        $"`yield` in @outline method '{m.Name}' of class '{cls.Name}': @outline " +
                        "shares one subroutine between instances, and a generator needs a state " +
                        "machine of its own. Remove `@outline`.",
                        m.Line, m.Column, m.Length);
                if (m.Name.Length >= 4 && m.Name.StartsWith("__") && m.Name.EndsWith("__"))
                    throw new SyntaxError(
                        $"`yield` in method '{m.Name}' of class '{cls.Name}': a dunder is called " +
                        "through the object protocol, and a generator lowers to a class the " +
                        "protocol does not drive. Give the body a named method instead.",
                        m.Line, m.Column, m.Length);
                if (m.IsInline)
                    throw new SyntaxError(
                        $"`@inline` method '{m.Name}' of class '{cls.Name}' contains `yield`. " +
                        "@inline expands into each call site, and a generator needs a state " +
                        "machine of its own to suspend in, so the two cannot be combined. " +
                        $"Remove `@inline` from '{m.Name}' to make it a generator method.",
                        m.Line, m.Column, m.Length);

                // `yield from` inside a method expands exactly as at module level: the
                // delegate's body is spliced in with its locals renamed, before the split.
                ExpandYieldFrom(m.Body.Statements, genByName,
                    new HashSet<string> { cls.Name + "." + m.Name }, ref yfCounter);
                if (DelegateYieldPosition(m.Body.Statements) is { } where)
                    throw new SyntaxError(where.Message, where.Line,
                                          where.At?.Column ?? 0, where.At?.Length ?? 1);

                string machine = cls.Name + "_" + m.Name;
                if (prog.Functions.Any(f => f.Name == machine) || genNames.Contains(machine))
                    throw new SyntaxError(
                        $"`yield` in method '{m.Name}' of class '{cls.Name}': the generator " +
                        $"lowering needs the name '{machine}' for the state-machine class, " +
                        "and a definition with that name already exists. Rename the method " +
                        "or the colliding definition.", m.Line, m.Column, m.Length);

                // The first parameter of a method is its receiver whatever it is called
                // (PyMCU has no visible @staticmethod marker -- the parser ignores it, so a
                // method with no leading receiver simply has no `self` to rename). Params[0]
                // is renamed to `_recv`, which Phase C then promotes to the `self._recv`
                // field like any other parameter. The receiver's class goes on the
                // annotation: unannotated, the layout records `_recv` with no type, the
                // field looks scalar, and every scan that follows instance-holding fields
                // -- nested writes, method calls through it -- walks past the machine's
                // only link back to the object.
                bool hasRecv = m.Params.Count > 0;
                var newParams = new List<Param>();
                Block newBody = m.Body;
                if (hasRecv)
                {
                    string recvName = m.Params[0].Name;
                    newParams.Add(new Param("_recv", cls.Name));
                    newParams.AddRange(m.Params.Skip(1));
                    newBody = new Block();
                    foreach (var st in m.Body.Statements)
                        newBody.Statements.Add(RenameReceiver.Rename(st, recvName));
                    needsRecv.Add(modulePrefix + machine);
                }
                else newParams.AddRange(m.Params);

                var mfn = new FunctionDef(machine, newParams, m.ReturnType, newBody)
                {
                    ReturnMembers = m.ReturnMembers,
                    Line = m.Line, Column = m.Column,
                };
                var genClass = TransformFunction(mfn, asyncioAlias: null);
                genClass.IsGenerator = true;
                prog.GlobalStatements.Add(genClass);
                body.Statements.RemoveAt(i);
                // The catalog carries the name the machine emits under -- prefixed for an
                // imported module, so a `Decoder_read(d)` call desugared in the ENTRY file
                // resolves `gen_Decoder_read` directly instead of asking the import tables
                // for a name no `import` statement ever spelled.
                genMethods[cls.Name + "." + m.Name] = modulePrefix + machine;
                genNames.Add(machine);
                if (modulePrefix.Length > 0) genNames.Add(modulePrefix + machine);
            }
        }
    }

    /// <summary>
    /// A `yield` inside an `@inline` function. `genFns` excludes @inline, so the body kept its
    /// `yield` and the caller's `for` reported the iterable-kind message, naming neither the
    /// decorator that caused it nor the `yield` that needed it.
    /// </summary>
    private static void RejectInlineGenerators(ProgramNode prog)
    {
        foreach (var fn in prog.Functions)
        {
            if (!fn.IsInline || fn.IsAsync || FirstYield(fn.Body) == null) continue;
            throw new SyntaxError(
                $"`@inline def {fn.Name}` contains `yield`. An @inline function is expanded into "
                + "each call site, and a generator needs a state machine of its own to suspend in, "
                + $"so the two cannot be combined. Remove `@inline` from '{fn.Name}' to make it a "
                + "generator, and consume it with `for v in " + fn.Name + "(...):`.",
                fn.Line, fn.Column, fn.Length);
        }
    }

    /// <summary>
    /// An `async def` whose body yields is an async generator in Python. The coroutine
    /// lowering took it anyway -- `genFns` excludes IsAsync, so `yield` in the body was
    /// suspended like an `await` and the program built and quietly did nothing a `yield`
    /// should do (driven with asyncio.run, CPython raised TypeError; the board printed
    /// END). It is refused here, at the yield, rather than left to compile wrongly.
    /// </summary>
    private static void RejectAsyncGenerators(ProgramNode prog)
    {
        foreach (var fn in prog.Functions)
        {
            if (!fn.IsAsync) continue;
            if (FirstYield(fn.Body) is not { } y) continue;
            throw new SyntaxError(
                $"`async def {fn.Name}` contains `yield`, which makes it an async generator. "
                + "PyMCU does not provide async generators: a coroutine suspends on the event "
                + "loop's clock and a generator's poll() channel carries values -- one state "
                + "machine cannot be both. Split it into a plain `def` that yields (consumed "
                + "with `for`), or keep the `async def` and hand results back another way.",
                y.Line, y.Column, y.Length);
        }
    }

    /// <summary>
    /// A `yield` where the state splitter cannot cut one out. The splitter walks Block,
    /// `if`/`elif`/`else`, `while` and `for` bodies; a `yield` inside `try`/`except`/`finally`,
    /// `with`, `match`, a nested `def`, or a class body was invisible to ContainsYield, so
    /// the function was never classified as a generator and the caller's `for` reported the
    /// generic iterable-kind message -- a diagnostic naming neither `yield` nor the
    /// container that holds it.
    /// </summary>
    private static void RejectUnsupportedYieldPositions(ProgramNode prog)
    {
        foreach (var fn in prog.Functions)
        {
            if (fn.IsAsync) continue;   // any yield there is the async-generator refusal above
            RejectUnsupportedYieldPositions(fn.Body, fn.Name);
        }
        // Methods as well: a `yield` inside `try`/`with`/`match` in a method gets the
        // container's refusal, not the generic method one -- the more specific message
        // is the better one, and it must fire before the method transform below.
        foreach (var cls in prog.GlobalStatements.OfType<ClassDef>())
        {
            if (cls.Body is not Block cb) continue;
            foreach (var m in cb.Statements.OfType<FunctionDef>())
            {
                if (m.IsAsync) continue;
                RejectUnsupportedYieldPositions(m.Body, m.Name);
            }
        }
    }

    private static void RejectUnsupportedYieldPositions(Statement s, string fnName)
    {
        string What(YieldExpr y) => y.IsDelegate ? "`yield from`" : "`yield`";
        switch (s)
        {
            case Block b:
                foreach (var st in b.Statements) RejectUnsupportedYieldPositions(st, fnName);
                return;
            case IfStmt i:
                RejectUnsupportedYieldPositions(i.ThenBranch, fnName);
                foreach (var (_, eb) in i.ElifBranches) RejectUnsupportedYieldPositions(eb, fnName);
                if (i.ElseBranch != null) RejectUnsupportedYieldPositions(i.ElseBranch, fnName);
                return;
            case WhileStmt w: RejectUnsupportedYieldPositions(w.Body, fnName); return;
            case ForStmt f: RejectUnsupportedYieldPositions(f.Body, fnName); return;
            case TryStmt t:
                if (FirstYield(t) is { } yt)
                    throw new SyntaxError(
                        $"{What(yt)} inside `try`/`except`/`finally` cannot suspend: poll() "
                        + "has no way to carry the exception region's state across a "
                        + "suspension. Move the `yield` outside the `try` -- yield a value "
                        + "the block computed, after it.", yt.Line, yt.Column, yt.Length);
                return;
            case WithStmt wi:
                if (FirstYield(wi) is { } yw)
                    throw new SyntaxError(
                        $"{What(yw)} inside `with` cannot suspend: the context's __exit__ "
                        + "would have to run across a poll() boundary. Move the `yield` "
                        + "outside the `with` block.", yw.Line, yw.Column, yw.Length);
                return;
            case MatchStmt m:
                if (FirstYield(m) is { } ym)
                    throw new SyntaxError(
                        $"{What(ym)} inside `match` is not supported yet. Move the `yield` "
                        + "outside the `match`.", ym.Line, ym.Column, ym.Length);
                return;
            case FunctionDef nested:
                if (FirstYield(nested.Body) is { } yn)
                    throw new SyntaxError(
                        $"{What(yn)} inside nested function '{nested.Name}': a generator has "
                        + "to be a module-level function, and a nested `def` cannot suspend "
                        + "inside '{fnName}' either. Move '{nested.Name}' out to module level "
                        + "and call it from here.", yn.Line, yn.Column, yn.Length);
                return;
            case ClassDef cls:
                if (FirstYield(cls.Body) is { } yc)
                    throw new SyntaxError(
                        $"{What(yc)} inside the body of class '{cls.Name}': a generator has "
                        + "to be a module-level function.", yc.Line, yc.Column, yc.Length);
                return;
        }
    }

    private static void RejectCoroutineMethods(ProgramNode prog)
    {
        foreach (var cls in prog.GlobalStatements.OfType<ClassDef>())
        {
            if (cls.Body is not Block body) continue;
            foreach (var m in body.Statements.OfType<FunctionDef>())
            {
                if (!m.IsAsync) continue;
                throw new SyntaxError(
                    $"`async def {m.Name}` is a method of class '{cls.Name}', and a coroutine has "
                    + "to be a module-level function today. Move it out of the class and pass what "
                    + "it needs as arguments: `async def "
                    + $"{m.Name}(" + string.Join(", ", m.Params.Where(pp => pp.Name != "self")
                        .Select(pp => pp.Name).Prepend(LowerFirst(cls.Name))) + ")`.",
                    m.Line, m.Column, m.Length);
            }
        }
    }

    private static string LowerFirst(string n) =>
        string.IsNullOrEmpty(n) ? n : char.ToLowerInvariant(n[0]) + n[1..];

    // `gather` drives its two coroutines to completion before it returns, so a gather passed
    // as an argument to another one is not a way to reach three tasks: the inner gather is
    // evaluated first, runs its pair to the end, and only then does the outer one start. That
    // is sequential, not concurrent, and it is what the docstring used to advise. Refused here
    // by name rather than reaching the inliner, which reported `gather` as recursive -- a
    // property the program does not have, since gather does not call itself.
    private static void RejectNestedGather(ProgramNode prog, string aio)
    {
        static bool IsGather(Expression e, string aio) =>
            e is CallExpr { Callee: MemberAccessExpr { Member: "gather" } m }
            && m.Object is VariableExpr v && v.Name == aio;

        bool HasGatherInside(Expression? e) => e switch
        {
            null => false,
            CallExpr c => IsGather(c, aio) || c.Args.Any(HasGatherInside) || HasGatherInside(c.Callee),
            BinaryExpr b => HasGatherInside(b.Left) || HasGatherInside(b.Right),
            UnaryExpr u => HasGatherInside(u.Operand),
            MemberAccessExpr ma => HasGatherInside(ma.Object),
            IndexExpr ix => HasGatherInside(ix.Target) || HasGatherInside(ix.Index),
            TernaryExpr t => HasGatherInside(t.Condition) || HasGatherInside(t.TrueVal)
                             || HasGatherInside(t.FalseVal),
            KeywordArgExpr kw => HasGatherInside(kw.Value),
            _ => false,
        };

        void Check(Expression? e, int line)
        {
            if (e is not CallExpr call) return;
            if (IsGather(call, aio) && call.Args.Any(HasGatherInside))
                // The OUTER gather, marked through its callee, which is a MemberAccessExpr and
                // so is stamped at `gather`. It is the subject of the sentence: what the message
                // explains is that THIS gather drives its pair to completion before returning.
                //
                // The inner one would need a second walker returning the node where
                // HasGatherInside returns a bool, and the two would have to be kept in step
                // forever, which is a debt worth taking for two sites and not for one.
                throw new SyntaxError(
                    $"`{aio}.gather(...)` inside another `{aio}.gather(...)` does not run three "
                    + "coroutines together: gather drives its pair to completion before it "
                    + $"returns, so the inner one finishes before the outer one starts. Use "
                    + $"`{aio}.create_task(...)` for each extra coroutine and one "
                    + $"`{aio}.run(main())` to drive them.",
                    line, call.Callee.Column, call.Callee.Length > 0 ? call.Callee.Length : 1);
            foreach (var a in call.Args) Check(a, line);
            Check(call.Callee, line);
        }

        void Walk(List<Statement> stmts)
        {
            foreach (var st in stmts)
            {
                switch (st)
                {
                    case ExprStmt es: Check(es.Expr, es.Line); break;
                    case AssignStmt a: Check(a.Value, a.Line); break;
                    case VarDecl vd: Check(vd.Init, vd.Line); break;
                    case AnnAssign an: Check(an.Value, an.Line); break;
                    case ReturnStmt r: Check(r.Value, r.Line); break;
                    case Block b: Walk(b.Statements); break;
                    case IfStmt iff:
                        WalkIn(iff.ThenBranch);
                        foreach (var (_, eb) in iff.ElifBranches) WalkIn(eb);
                        if (iff.ElseBranch != null) WalkIn(iff.ElseBranch);
                        break;
                    case WhileStmt w: WalkIn(w.Body); break;
                    case ForStmt f: WalkIn(f.Body); break;
                }
            }
        }
        void WalkIn(Statement s) { if (s is Block b) Walk(b.Statements); }

        foreach (var f in prog.Functions) Walk(f.Body.Statements);
        Walk(prog.GlobalStatements);
    }

    // One create_task call site: the global holding its coroutine, and the flag saying
    // whether that coroutine is still running.
    private sealed class TaskSite
    {
        public string Global = "";
        public string Flag = "";
        public string CoroName = "";
        public int ParamCount;
        public List<Expression> Args = new();
        public int Line;
    }

    // Rewrites every `asyncio.create_task(f(args))` into `__task = f(args); __task_on = 1`
    // and records the site. The construction stays at the call site, so the arguments can be
    // run-time values; a module-level seed is emitted later only to give the global a class.
    private static void CollectTaskSites(ProgramNode prog, string aio, List<FunctionDef> asyncFns,
        List<TaskSite> tasks)
    {
        var coroNames = new HashSet<string>(asyncFns.Select(f => f.Name));
        var arity = asyncFns.ToDictionary(f => f.Name, f => f.Params.Count);

        void Walk(List<Statement> stmts, bool inLoop, ref bool awaited)
        {
            for (int i = 0; i < stmts.Count; i++)
            {
                if (ContainsAwait(stmts[i])) awaited = true;
                if (TryTaskCall(stmts[i], aio) is { } call)
                {
                    if (call.Callee is not VariableExpr coro || !coroNames.Contains(coro.Name))
                        throw new SyntaxError(
                            $"`{aio}.create_task(...)` takes a coroutine of this module called by "
                            + "name, as in `create_task(blink())`.", stmts[i].Line, stmts[i].Column);
                    if (inLoop)
                        throw new SyntaxError(
                            $"`{aio}.create_task({coro.Name}(...))` inside a loop would start one "
                            + "task, not one per iteration: the task set is fixed at compile time, "
                            + "so each call site is one task. Write one create_task per task.",
                            stmts[i].Line, stmts[i].Column);
                    if (call.Args.Count != arity[coro.Name])
                        throw new SyntaxError(
                            $"`{aio}.create_task({coro.Name}(...))`: {coro.Name} takes "
                            + $"{arity[coro.Name]} argument(s), {call.Args.Count} given.",
                            stmts[i].Line, stmts[i].Column);

                    var t = new TaskSite
                    {
                        Global = "__pymcu_task" + tasks.Count,
                        Flag = "__pymcu_task" + tasks.Count + "_on",
                        CoroName = coro.Name,
                        ParamCount = call.Args.Count,
                        Line = stmts[i].Line,
                    };
                    tasks.Add(t);

                    // The call site itself compiles to nothing. The coroutine is built at
                    // module level and its flag starts raised, so the task is running from
                    // the moment the scheduler starts. Writing the flag here instead would
                    // be closer to CPython, but a coroutine that assigns a module global
                    // never wakes from its next await (#122), and the arguments would have
                    // to be evaluated where the instance is built anyway.
                    if (awaited)
                        throw new SyntaxError(
                            $"`{aio}.create_task({coro.Name}(...))` after an `await` is not "
                            + "supported: the task set is fixed at compile time and every task "
                            + "starts when `run()` does. Move the create_task calls above the "
                            + "first await.", stmts[i].Line, stmts[i].Column);
                    foreach (var a in call.Args)
                        if (ConstantInt(a) is null)
                            throw new SyntaxError(
                                $"`{aio}.create_task({coro.Name}(...))` takes compile-time "
                                + "constant arguments: the coroutine is built once at module "
                                + "level. Pass a literal, or read the value inside the "
                                + "coroutine instead.", stmts[i].Line, stmts[i].Column);
                    t.Args = call.Args;
                    stmts[i] = new Block();
                    continue;
                }

                switch (stmts[i])
                {
                    case Block b: Walk(b.Statements, inLoop, ref awaited); break;
                    case IfStmt iff:
                        WalkIn(iff.ThenBranch, inLoop, ref awaited);
                        foreach (var (_, eb) in iff.ElifBranches) WalkIn(eb, inLoop, ref awaited);
                        if (iff.ElseBranch != null) WalkIn(iff.ElseBranch, inLoop, ref awaited);
                        break;
                    // A loop body runs many times, so anything after it has to be treated as
                    // following an await if the loop contains one.
                    case WhileStmt w: WalkIn(w.Body, true, ref awaited); break;
                    case ForStmt f: WalkIn(f.Body, true, ref awaited); break;
                }
            }
        }
        void WalkIn(Statement s, bool inLoop, ref bool awaited)
        {
            if (s is Block b) Walk(b.Statements, inLoop, ref awaited);
        }

        foreach (var f in prog.Functions)
        {
            bool awaited = false;
            Walk(f.Body.Statements, false, ref awaited);
        }
        bool topAwaited = false;
        Walk(prog.GlobalStatements, false, ref topAwaited);
    }

    // `<aio>.create_task(<call>)` as a statement of its own -> the inner call, else null.
    private static CallExpr? TryTaskCall(Statement s, string aio) =>
        s is ExprStmt { Expr: CallExpr { Callee: MemberAccessExpr { Member: "create_task" } m } outer }
        && m.Object is VariableExpr mod && mod.Name == aio
        && outer.Args.Count == 1 && outer.Args[0] is CallExpr inner
            ? inner : null;

    // Declares the task globals and turns `asyncio.run(main())` into a round-robin over
    // them. The scheduler is generated rather than living in the stdlib because the stdlib
    // cannot know how many tasks a program has, which is the same reason gather's arity is
    // fixed at two.
    private static void EmitTaskSet(ProgramNode prog, string aio, List<TaskSite> tasks)
    {
        int runAt = prog.GlobalStatements.FindIndex(st => RunArgument(st, aio) != null);
        if (runAt < 0)
            // NO CARET, and it is a decision rather than a gap. What this diagnostic is about is
            // a statement that is NOT WRITTEN: the program needs a `run(main())` it does not
            // have. An absent statement has no node, and the only thing there is to point at is
            // the `create_task` that made the absence matter -- which is correct code. Marking
            // it would say "this call is wrong" about the one line the reader must keep, the
            // same mistake as marking the target list in `a, b = xs`.
            //
            // The LINE still names that call, which is the right "here is why we noticed".
            throw new SyntaxError(
                $"`{aio}.create_task(...)` needs a `{aio}.run(main())` to drive the tasks; "
                + "without it nothing polls them.", tasks[0].Line);

        // Build each task's coroutine here, once, with the arguments from its create_task
        // call site. The site itself only raises the flag.
        var seeds = new List<Statement>();
        foreach (var t in tasks)
        {
            seeds.Add(new AssignStmt(new VariableExpr(t.Global),
                new CallExpr(new VariableExpr(t.CoroName), t.Args)));
            seeds.Add(new AssignStmt(new VariableExpr(t.Flag), Int(1)) { AnnotatedType = "uint8" });
        }

        // __pymcu_main = <coro>
        // __pymcu_r = 1
        // while __pymcu_r == 1:
        //     __pymcu_r = __pymcu_main.poll()
        //     if __taskN_on == 1:
        //         if __taskN.poll() == 0: __taskN_on = 0
        // A finished task stops being polled; run() returns when the main coroutine is done,
        // abandoning whatever is still running, which is what asyncio.run does.
        var sched = new Block();
        sched.Statements.Add(new AssignStmt(new VariableExpr(SchedCoro), RunArgument(prog.GlobalStatements[runAt], aio)!));
        sched.Statements.Add(new AssignStmt(new VariableExpr(SchedResult), Int(1)) { AnnotatedType = "uint8" });

        var body = new Block();
        body.Statements.Add(new AssignStmt(new VariableExpr(SchedResult),
            new CallExpr(new MemberAccessExpr(new VariableExpr(SchedCoro), "poll"), new List<Expression>())));
        foreach (var t in tasks)
        {
            var done = new Block();
            done.Statements.Add(new AssignStmt(new VariableExpr(t.Flag), Int(0)));
            var step = new Block();
            step.Statements.Add(new IfStmt(
                new BinaryExpr(
                    new CallExpr(new MemberAccessExpr(new VariableExpr(t.Global), "poll"), new List<Expression>()),
                    BinaryOp.Equal, Int(0)),
                done));
            body.Statements.Add(new IfStmt(
                new BinaryExpr(new VariableExpr(t.Flag), BinaryOp.Equal, Int(1)), step));
        }
        sched.Statements.Add(new WhileStmt(
            new BinaryExpr(new VariableExpr(SchedResult), BinaryOp.Equal, Int(1)), body));

        prog.GlobalStatements[runAt] = sched;
        prog.GlobalStatements.InsertRange(runAt, seeds);
    }

    // The coroutine expression of an `<aio>.run(<expr>)` statement, or null.
    private static Expression? RunArgument(Statement s, string aio) =>
        s is ExprStmt { Expr: CallExpr { Callee: MemberAccessExpr { Member: "run" } m } call }
        && m.Object is VariableExpr mod && mod.Name == aio && call.Args.Count == 1
            ? call.Args[0] : null;

    private const string SchedCoro = "__pymcu_sched_main";
    private const string SchedResult = "__pymcu_sched_r";


    /// <summary>
    /// Everything the `for`-over-a-generator desugar knows about a module: which names are
    /// generator machines (`C_read` counts the same as `g`), which method calls produce one
    /// (`"C.read" -> "C_read"`), which machines take the receiver as their first argument,
    /// and which names are classes (so `obj = C(...)` can bind `obj` for `obj.read()`).
    /// </summary>
    /// The machine catalog one transform pass knows: the generator classes created so far
    /// (`C.read` -&gt; `C_read` among them), the method-to-machine map, the machines that take
    /// a receiver, and every class name seen. Shared across modules by GenerateCore -- each
    /// imported module transforms first and contributes its entries, so the entry module's
    /// `for v in obj.read()` can resolve `obj`'s class and its machine even when both live
    /// in a different file (adafruit_irremote's NonblockingGenericDecode.read).
    public sealed class GenUse
    {
        public readonly HashSet<string> Machines;
        public readonly Dictionary<string, string> Methods;
        public readonly HashSet<string> NeedsRecv;
        public readonly HashSet<string> ClassNames;

        public GenUse(HashSet<string> machines, Dictionary<string, string> methods,
                      HashSet<string> needsRecv, HashSet<string> classNames)
        {
            Machines = machines;
            Methods = methods;
            NeedsRecv = needsRecv;
            ClassNames = classNames;
        }
    }

    /// <param name="bound">
    /// Names already bound to a generator by an earlier `g = gen(...)`, mapped to the machine
    /// they hold, so `for v in g:` can be driven as well as `for v in gen():`. Carried rather
    /// than recomputed because the binding and the loop can be in different statement lists
    /// (a module-level `G = gen()` used inside a function), and a name rebound to anything
    /// else drops out of it again.
    /// </param>
    /// <param name="recv">
    /// Names bound to a class instance by `obj = C(...)`, so `for v in obj.read()` can resolve
    /// which class `obj` is. Same statement-order tracking as <paramref name="bound"/>: any
    /// other assignment to the name unbinds it.
    /// </param>
    /// <param name="selfClass">The enclosing class when walking a method body, else null.</param>
    private static void RewriteGenFors(List<Statement> stmts, GenUse use, ref int counter,
        Dictionary<string, string> bound, Dictionary<string, string> recv, string? selfClass)
    {
        // Local to this list, seeded with what an outer list already knew. A generator bound
        // here must not leak into a sibling function that happens to reuse the name.
        bound = new Dictionary<string, string>(bound);
        recv = new Dictionary<string, string>(recv);
        for (int i = 0; i < stmts.Count; i++)
        {
            var s = stmts[i];

            // `g = gen(...)` binds; `g = anything else` unbinds. Tracked in statement order so
            // a name reused for something else after the loop is not still treated as a machine.
            // A generator METHOD call binds the same way once it is rewritten to the machine
            // construction, and `obj = C(...)` binds the receiver `obj` for `obj.read()`.
            if (s is AssignStmt { Target: VariableExpr bt } bas)
            {
                if (bas.Value is CallExpr { Callee: VariableExpr bfn } && use.Machines.Contains(bfn.Name))
                {
                    bound[bt.Name] = bfn.Name;
                    recv.Remove(bt.Name);
                }
                else if (bas.Value is CallExpr { Callee: MemberAccessExpr } mcall
                         && MethodMachineCall(mcall, use, recv, selfClass) is (true, { } mname))
                {
                    stmts[i] = new AssignStmt(bas.Target,
                        MachineCall(mname, mcall, use, recv, selfClass))
                        { Line = bas.Line, AnnotatedType = bas.AnnotatedType };
                    bound[bt.Name] = mname;
                    recv.Remove(bt.Name);
                }
                else if (bas.Value is CallExpr { Callee: VariableExpr ctor }
                         && use.ClassNames.Contains(ctor.Name))
                {
                    recv[bt.Name] = ctor.Name;
                    bound.Remove(bt.Name);
                }
                else
                {
                    bound.Remove(bt.Name);
                    recv.Remove(bt.Name);
                }
            }
            // Two ways in. `for v in gen()` constructs the machine as part of the loop;
            // `for v in g`, where g was bound earlier, drives the machine that already exists.
            // The loop body is identical, so only the construction differs (#51 for-in cluster).
            // A generator METHOD call is the third way: `for v in obj.read()` resolves `obj`'s
            // class and constructs `C_read(obj)`.
            bool iterIsCall = s is ForStmt { Iterable: CallExpr { Callee: VariableExpr cf } } cfs
                              && use.Machines.Contains(cf.Name);
            bool iterIsBoundName = s is ForStmt { Iterable: VariableExpr bv } && bound.ContainsKey(bv.Name);
            // `for v in obj.read()`: resolve the receiver's class and build `C_read(obj)`.
            // A member call that is NOT a generator method is left for the ordinary path --
            // the refusal fires only when a generator method of that name exists somewhere.
            // `call` is the machine construction when the iterable resolves to one: the
            // callee's own call for `for v in gen()` (iterIsCall), or the rewritten
            // `C_read(obj)` for `for v in obj.read()`. Starting it at the raw iterable
            // rewrote EVERY `for x in f(...)` in a program that has a generator anywhere
            // -- `enumerate(xs)` became `__gen0 = enumerate(xs)` plus a poll loop, and the
            // assigned call died on "enumerate() is a Python builtin PyMCU does not
            // provide", naming a builtin it does provide.
            CallExpr? call = s is ForStmt { Iterable: CallExpr iter } && iterIsCall ? iter : null;
            if (s is ForStmt { Iterable: CallExpr { Callee: MemberAccessExpr ma } mc })
            {
                var (resolved, mname) = MethodMachineCall(mc, use, recv, selfClass);
                if (mname != null) call = MachineCall(mname, mc, use, recv, selfClass);
                // The refusal is only for a receiver this walk cannot name: `for v in
                // obj.read()` where `obj` resolves to a class whose `read` is an ordinary
                // method belongs to the iterable check, whatever other classes call their
                // generators.
                else if (!resolved && use.Methods.Keys.Any(k => k.EndsWith("." + ma.Member)))
                    throw new SyntaxError(
                        $"`for` over generator method '{ma.Member}': cannot tell which " +
                        $"class '{ExprText(ma.Object)}' is here. A generator method " +
                        "needs a receiver bound as `name = ClassName(...)` (or `self`) " +
                        "so the machine class is known at compile time.",
                        ma.Line, ma.Column, ma.Length);
                else call = null;
            }
            if (s is ForStmt f && (iterIsCall || iterIsBoundName || call != null))
            {
                // The machine's name: a fresh temp when the loop constructs it, and the user's
                // own variable when it does not. Reusing the user's name is what makes the
                // second form work at all -- the state has to be the SAME instance the earlier
                // assignment built, or the loop would poll a fresh machine and never advance
                // past the first value.
                string g = iterIsBoundName ? ((VariableExpr)f.Iterable).Name : "__gen" + counter;
                string r = "__gr" + counter;
                counter++;

                // while True:
                //     __gr = __gen.poll()
                //     if __gr == 0: break          (done)
                //     if __gr != 2: continue       (internal transition, no value)
                //     x = __gen._value
                //     <body>
                // The user's own break/continue inside <body> target this while, which
                // matches Python semantics (break abandons the generator; continue
                // advances to the next yielded value).
                var loop = new Block();
                loop.Statements.Add(new AssignStmt(new VariableExpr(r),
                    new CallExpr(new MemberAccessExpr(new VariableExpr(g), "poll"),
                                 new List<Expression>())));
                var brk = new Block(); brk.Statements.Add(new BreakStmt());
                loop.Statements.Add(new IfStmt(
                    new BinaryExpr(new VariableExpr(r), BinaryOp.Equal, new IntegerLiteral(0)), brk));
                var cont = new Block(); cont.Statements.Add(new ContinueStmt());
                loop.Statements.Add(new IfStmt(
                    new BinaryExpr(new VariableExpr(r), BinaryOp.NotEqual, new IntegerLiteral(2)), cont));
                loop.Statements.Add(new AssignStmt(new VariableExpr(f.VarName),
                    new MemberAccessExpr(new VariableExpr(g), "_value")));
                if (f.Body is Block fb) loop.Statements.AddRange(fb.Statements);
                else loop.Statements.Add(f.Body);
                RewriteGenFors(loop.Statements, use, ref counter, bound, recv, selfClass);

                var whileLoop = new WhileStmt(new BooleanLiteral(true), loop) { Line = f.Line };
                if (!iterIsBoundName)
                {
                    // The construction splices in as its own statement rather than hiding
                    // inside a Block with the loop: a `for` at module level leaves
                    // `__gen0 = C_read(...)` at module level, where the instance scans
                    // look for constructions -- nested in the Block it was an instance
                    // nobody ever marked.
                    stmts[i] = new AssignStmt(new VariableExpr(g), call!) { Line = f.Line };
                    stmts.Insert(i + 1, whileLoop);
                    i++; // the desugared body was already rewritten; do not re-walk it
                }
                else stmts[i] = whileLoop;
                continue;
            }
            // Recurse into nested statements.
            switch (s)
            {
                case Block b: RewriteGenFors(b.Statements, use, ref counter, bound, recv, selfClass); break;
                case IfStmt iff:
                    RewriteGenForsIn(iff.ThenBranch, use, ref counter, bound, recv, selfClass);
                    foreach (var (_, eb) in iff.ElifBranches) RewriteGenForsIn(eb, use, ref counter, bound, recv, selfClass);
                    if (iff.ElseBranch != null) RewriteGenForsIn(iff.ElseBranch, use, ref counter, bound, recv, selfClass);
                    break;
                case WhileStmt w: RewriteGenForsIn(w.Body, use, ref counter, bound, recv, selfClass); break;
                case ForStmt f2: RewriteGenForsIn(f2.Body, use, ref counter, bound, recv, selfClass); break;
                // try/except/else/finally. Missing until now, so `for v in gen():` inside a
                // `try` was never desugared and fell through to the generic for-in guard --
                // a refusal naming neither generators nor the try, for a loop that compiles
                // one line further out. A TryStmt keeps four statement LISTS rather than
                // Blocks, which is why it needs its own arm and not RewriteGenForsIn.
                case TryStmt t:
                    RewriteGenFors(t.Body, use, ref counter, bound, recv, selfClass);
                    foreach (var (_, handler) in t.Handlers)
                        RewriteGenFors(handler, use, ref counter, bound, recv, selfClass);
                    if (t.ElseBody != null) RewriteGenFors(t.ElseBody, use, ref counter, bound, recv, selfClass);
                    if (t.Finally != null) RewriteGenFors(t.Finally, use, ref counter, bound, recv, selfClass);
                    break;
            }
        }
    }

    // (resolved, machine) for an `obj.m(...)` call: `resolved` says the receiver's class could
    // be named at all (bound variable, `self`, or a class name), and `machine` is set when its
    // `m` is one of the generator methods lowered above.
    private static (bool Resolved, string? Machine) MethodMachineCall(CallExpr call, GenUse use,
        Dictionary<string, string> recv, string? selfClass)
    {
        if (call.Callee is not MemberAccessExpr { Object: VariableExpr v } ma) return (false, null);
        string? cls = v.Name == "self" && selfClass != null ? selfClass
            : recv.TryGetValue(v.Name, out var rc) ? rc
            : use.ClassNames.Contains(v.Name) ? v.Name
            : null;
        if (cls == null) return (false, null);
        return (true, use.Methods.TryGetValue(cls + "." + ma.Member, out var m) ? m : null);
    }

    // `C_m(<receiver?>, <args>)`: the receiver is prepended only for a bound-variable or `self`
    // receiver -- a class-name call `S.m(a)` already carries the receiver positionally (the
    // first argument fills `_recv`, matching Python's `S.m(s)`), and a no-receiver machine
    // takes the arguments as they are.
    private static CallExpr MachineCall(string machine, CallExpr call, GenUse use,
        Dictionary<string, string> recv, string? selfClass)
    {
        var ma = (MemberAccessExpr)call.Callee;
        var args = new List<Expression>();
        if (ma.Object is VariableExpr v
            && (v.Name == "self" && selfClass != null || recv.ContainsKey(v.Name))
            && use.NeedsRecv.Contains(machine))
            args.Add(ma.Object);
        args.AddRange(call.Args);
        return new CallExpr(new VariableExpr(machine), args) { Line = call.Line, Column = call.Column };
    }

    private static string ExprText(Expression e) => e switch
    {
        VariableExpr v => v.Name,
        MemberAccessExpr m => ExprText(m.Object) + "." + m.Member,
        CallExpr c => ExprText(c.Callee) + "(...)",
        _ => "the receiver expression",
    };

    private static void RewriteGenForsIn(Statement s, GenUse use, ref int counter,
        Dictionary<string, string> bound, Dictionary<string, string> recv, string? selfClass)
    {
        if (s is Block b) RewriteGenFors(b.Statements, use, ref counter, bound, recv, selfClass);
    }

    /// <summary>
    /// Renames a method's receiver parameter (usually `self`) to `_recv` through its body, so
    /// the machine transform can keep the receiver as an ordinary parameter -- Phase C then
    /// promotes it to the `self._recv` field and `self.x` reads `self._recv.x`. Nested
    /// `def`/`class` scopes are not entered: their `self` belongs to the nested function,
    /// not to this receiver.
    /// </summary>
    private static class RenameReceiver
    {
        public static Statement Rename(Statement s, string from)
        {
            switch (s)
            {
                case ExprStmt es: return new ExprStmt(E(es.Expr, from)) { Line = es.Line };
                case AssignStmt a:
                    return new AssignStmt(E(a.Target, from), E(a.Value, from))
                        { Line = a.Line, AnnotatedType = a.AnnotatedType };
                case VarDecl vd:
                    return new VarDecl(vd.Name, vd.VarType, vd.Init == null ? null : E(vd.Init, from))
                        { Line = vd.Line, UnionMembers = vd.UnionMembers };
                case AnnAssign an:
                    return new AnnAssign(an.Target, an.Annotation,
                        an.Value == null ? null : E(an.Value, from))
                        { Line = an.Line, UnionMembers = an.UnionMembers };
                case AugAssignStmt ag:
                    return new AugAssignStmt(E(ag.Target, from), ag.Op, E(ag.Value, from))
                        { Line = ag.Line };
                case TupleUnpackStmt tu:
                    return new TupleUnpackStmt(tu.Targets, E(tu.Value, from), tu.StarredIndex)
                        { Line = tu.Line };
                case ReturnStmt r:
                    return r.Value == null ? r : new ReturnStmt(E(r.Value, from)) { Line = r.Line };
                case AssertStmt ast:
                    return new AssertStmt(E(ast.Condition, from), ast.Message) { Line = ast.Line };
                case RaiseStmt rs:
                    return new RaiseStmt(rs.ErrorType, rs.Message, rs.MessageName,
                        rs.MessageExpr == null ? null : E(rs.MessageExpr, from))
                        { Line = rs.Line, HasArgument = rs.HasArgument };
                case Block b:
                {
                    var nb = new Block();
                    foreach (var st in b.Statements) nb.Statements.Add(Rename(st, from));
                    return nb;
                }
                case IfStmt i:
                    return new IfStmt(E(i.Condition, from), Rename(i.ThenBranch, from),
                        i.ElifBranches.Select(e => (E(e.Condition, from), Rename(e.Body, from))).ToList(),
                        i.ElseBranch == null ? null : Rename(i.ElseBranch, from)) { Line = i.Line };
                case WhileStmt w:
                    return new WhileStmt(E(w.Condition, from), Rename(w.Body, from)) { Line = w.Line };
                case ForStmt f:
                    return f.Iterable != null
                        ? new ForStmt(f.VarName, E(f.Iterable, from), Rename(f.Body, from))
                            { Var2Name = f.Var2Name, Line = f.Line }
                        : new ForStmt(f.VarName,
                            f.RangeStart == null ? null : E(f.RangeStart, from),
                            f.RangeStop == null ? null : E(f.RangeStop, from),
                            f.RangeStep == null ? null : E(f.RangeStep, from),
                            Rename(f.Body, from)) { Var2Name = f.Var2Name, Line = f.Line };
                case TryStmt t:
                {
                    var nt = new TryStmt(
                        t.Body.Select(x => Rename(x, from)).ToList(),
                        t.Handlers.Select(h => (h.ExnType,
                            h.Handler.Select(x => Rename(x, from)).ToList())).ToList(),
                        t.Finally?.Select(x => Rename(x, from)).ToList(),
                        t.ElseBody?.Select(x => Rename(x, from)).ToList())
                        { Line = t.Line };
                    foreach (var n in t.HandlerNames) nt.HandlerNames.Add(n);
                    return nt;
                }
                case WithStmt wi:
                    return new WithStmt(E(wi.ContextExpr, from), wi.AsName,
                        Rename(wi.Body, from)) { Line = wi.Line };
                case MatchStmt m:
                {
                    foreach (var br in m.Branches)
                    {
                        if (br.Guard != null) br.Guard = E(br.Guard, from);
                        if (br.Pattern != null) br.Pattern = E(br.Pattern, from);
                        if (br.Body != null) br.Body = Rename(br.Body, from);
                    }
                    return new MatchStmt(E(m.Target, from), m.Branches) { Line = m.Line };
                }
                // A nested def/class/lambda opens a scope of its own: its `self` is the nested
                // function's parameter (or a closure over this receiver), not this receiver.
                default: return s;
            }
        }

        private static Expression E(Expression e, string from)
        {
            switch (e)
            {
                case VariableExpr v: return v.Name == from ? new VariableExpr("_recv") : v;
                case BinaryExpr b:
                    return new BinaryExpr(E(b.Left, from), b.Op, E(b.Right, from));
                case UnaryExpr u: return new UnaryExpr(u.Op, E(u.Operand, from));
                case CallExpr c:
                    return new CallExpr(E(c.Callee, from), c.Args.Select(x => E(x, from)).ToList());
                case MemberAccessExpr m:
                    return new MemberAccessExpr(E(m.Object, from), m.Member);
                case IndexExpr ix: return new IndexExpr(E(ix.Target, from), E(ix.Index, from));
                case SliceExpr sx:
                    return new SliceExpr(sx.Start == null ? null : E(sx.Start, from),
                        sx.Stop == null ? null : E(sx.Stop, from),
                        sx.Step == null ? null : E(sx.Step, from));
                case TernaryExpr t:
                    return new TernaryExpr(E(t.TrueVal, from), E(t.Condition, from),
                        E(t.FalseVal, from));
                case KeywordArgExpr kw: return new KeywordArgExpr(kw.Key, E(kw.Value, from));
                case StarArgExpr sa: return new StarArgExpr(E(sa.Value, from));
                case DoubleStarArgExpr ds: return new DoubleStarArgExpr(E(ds.Value, from));
                case TupleExpr tu:
                    return new TupleExpr(tu.Elements.Select(x => E(x, from)).ToList());
                case ListExpr le:
                    return new ListExpr(le.Elements.Select(x => E(x, from)).ToList()) { IsBytes = le.IsBytes };
                case SetExpr se:
                    return new SetExpr(se.Elements.Select(x => E(x, from)).ToList());
                case DictExpr de:
                    return new DictExpr(de.Entries.Select(kv =>
                        (E(kv.Key, from), E(kv.Value, from))).ToList());
                case FStringExpr fs:
                {
                    var parts = fs.Parts.Select(p => new FStringPart
                    {
                        IsExpr = p.IsExpr, Text = p.Text,
                        Expr = p.Expr == null ? null : E(p.Expr, from),
                        FormatSpec = p.FormatSpec,
                    }).ToList();
                    return new FStringExpr(parts);
                }
                case ListCompExpr lc:
                    return new ListCompExpr(E(lc.Element, from), lc.VarName,
                        E(lc.Iterable, from), lc.Var2Name,
                        lc.Iterable2 == null ? null : E(lc.Iterable2, from),
                        lc.Filter == null ? null : E(lc.Filter, from));
                case GeneratorExpr ge:
                    return new GeneratorExpr(E(ge.Element, from), ge.VarName,
                        E(ge.Iterable, from), ge.Var2Name,
                        ge.Iterable2 == null ? null : E(ge.Iterable2, from),
                        ge.Filter == null ? null : E(ge.Filter, from));
                case WalrusExpr wz: return new WalrusExpr(wz.VarName, E(wz.Value, from));
                case AwaitExpr aw: return new AwaitExpr(E(aw.Operand, from));
                case YieldExpr y:
                    return new YieldExpr(y.Value == null ? null : E(y.Value, from), y.IsDelegate);
                case LambdaExpr lm:
                    // A lambda whose own parameter list covers `self` shadows it; anything
                    // else captures the receiver like a nested def does not get to.
                    return lm.Params.Any(p => p.Name == from)
                        ? lm
                        : new LambdaExpr(lm.Params, E(lm.Body, from));
                default: return e;
            }
        }
    }

    // ── `yield from` expansion ──────────────────────────────────────────────────
    // `yield from inner(a)` becomes inner's body spliced in place: the parameters are
    // bound to the call's arguments as declared locals, and every name inner owns (its
    // params and its own locals) is renamed with a per-site prefix so it cannot collide
    // with the delegating generator's. The result is ordinary generator source, so every
    // shape the state splitter already handles (yield in a while, in an if, break /
    // continue) keeps working with no change to the splitter.
    private static void ExpandYieldFrom(List<Statement> stmts,
        Dictionary<string, FunctionDef> genByName, HashSet<string> active, ref int counter)
    {
        for (int i = 0; i < stmts.Count; i++)
        {
            if (stmts[i] is ExprStmt { Expr: YieldExpr { IsDelegate: true } yf })
            {
                stmts[i] = ExpandOne(yf, genByName, active, ref counter);
                continue;
            }
            switch (stmts[i])
            {
                case Block b: ExpandYieldFrom(b.Statements, genByName, active, ref counter); break;
                case IfStmt iff:
                    ExpandIn(iff.ThenBranch, genByName, active, ref counter);
                    foreach (var (_, eb) in iff.ElifBranches) ExpandIn(eb, genByName, active, ref counter);
                    if (iff.ElseBranch != null) ExpandIn(iff.ElseBranch, genByName, active, ref counter);
                    break;
                case WhileStmt w: ExpandIn(w.Body, genByName, active, ref counter); break;
                case ForStmt f: ExpandIn(f.Body, genByName, active, ref counter); break;
            }
        }
    }

    private static void ExpandIn(Statement s, Dictionary<string, FunctionDef> genByName,
        HashSet<string> active, ref int counter)
    {
        if (s is Block b) ExpandYieldFrom(b.Statements, genByName, active, ref counter);
    }

    private static Statement ExpandOne(YieldExpr yf, Dictionary<string, FunctionDef> genByName,
        HashSet<string> active, ref int counter)
    {
        // The delegate has to be named at the call: there is no generator object to pass
        // around at run time, so `yield from x` where x is a variable cannot be resolved.
        if (yf.Value is not CallExpr { Callee: VariableExpr callee } call
            || !genByName.TryGetValue(callee.Name, out var inner))
            throw new SyntaxError(
                "`yield from` needs a direct call to a generator function defined in this " +
                "module (`yield from inner(...)`): the delegate is expanded at compile time, " +
                "so there is no generator object to take from a variable or another module.",
                0, 0);

        if (!active.Add(inner.Name))
            throw new SyntaxError(
                $"`yield from {inner.Name}(...)` is recursive (directly or through another " +
                "generator). Delegation is expanded inline, so a cycle has no finite " +
                "expansion; rewrite the generator as a loop.", call.Line, call.Column);

        // `return` inside a delegated generator ends the DELEGATION, not the delegating
        // generator -- a different jump target than the one the splitter emits for a
        // `return`. Refused rather than silently ending the outer generator early.
        if (ContainsReturn(inner.Body))
        {
            active.Remove(inner.Name);
            throw new SyntaxError(
                $"`yield from {inner.Name}(...)`: '{inner.Name}' contains a `return`, which " +
                "ends the delegation and not the delegating generator. That distinction is " +
                "not implemented yet -- let the delegate fall off the end of its body, or " +
                "consume it with `for v in " + inner.Name + "(...): yield v` in a plain loop.",
                0, 0);
        }

        string prefix = "__yf" + counter++ + "_";

        var owned = new List<string>();
        foreach (var p in inner.Params) owned.Add(p.Name);
        CollectAssignedLocals(inner.Body, new HashSet<string>(), owned);
        var renames = new Dictionary<string, string>();
        foreach (var n in owned) renames[n] = prefix + n;

        var repl = new Block { Line = inner.Line };
        for (int pi = 0; pi < inner.Params.Count; pi++)
        {
            var p = inner.Params[pi];
            Expression? arg = pi < call.Args.Count ? call.Args[pi]
                : p.DefaultValue;
            if (arg == null)
                throw new SyntaxError(
                    $"`yield from {inner.Name}(...)`: no argument for parameter '{p.Name}' " +
                    "and it has no default.", call.Line, call.Column);
            repl.Statements.Add(new VarDecl(renames[p.Name], p.Type, arg));
        }

        var renamer = new Renamer(renames);
        var body = new List<Statement>();
        foreach (var st in inner.Body.Statements) body.Add(renamer.Stmt(st));

        // The delegate may itself delegate.
        ExpandYieldFrom(body, genByName, active, ref counter);
        repl.Statements.AddRange(body);

        active.Remove(inner.Name);
        return repl;
    }

    private static bool ContainsReturn(Statement s)
    {
        switch (s)
        {
            case ReturnStmt: return true;
            case Block b: return b.Statements.Any(ContainsReturn);
            case IfStmt iff:
                return ContainsReturn(iff.ThenBranch)
                    || (iff.ElseBranch != null && ContainsReturn(iff.ElseBranch))
                    || iff.ElifBranches.Any(e => ContainsReturn(e.Item2));
            case WhileStmt w: return ContainsReturn(w.Body);
            case ForStmt f: return ContainsReturn(f.Body);
            case MatchStmt m: return m.Branches.Any(br => br.Body != null && ContainsReturn(br.Body));
            case TryStmt t:
                return t.Body.Any(ContainsReturn)
                    || t.Handlers.Any(h => h.Handler.Any(ContainsReturn))
                    || (t.Finally != null && t.Finally.Any(ContainsReturn))
                    || (t.ElseBody != null && t.ElseBody.Any(ContainsReturn));
            case WithStmt ws: return ContainsReturn(ws.Body);
            // A nested `def`/`class` opens a scope of its own: its `return` ends THAT
            // function, never the enclosing machine, so it is no reason to split.
            default: return false;
        }
    }

    // Copies a delegated generator's body, renaming the names it owns. Anything this does
    // not know how to copy is refused rather than passed through unrenamed: a missed name
    // would silently bind to the delegating generator's variable of the same name.
    private sealed class Renamer
    {
        private readonly Dictionary<string, string> _map;
        public Renamer(Dictionary<string, string> map) => _map = map;

        private string N(string n) => _map.TryGetValue(n, out var r) ? r : n;

        public Statement Stmt(Statement s)
        {
            switch (s)
            {
                case ExprStmt es: return new ExprStmt(E(es.Expr)) { Line = es.Line };
                case AssignStmt a:
                    return new AssignStmt(E(a.Target), E(a.Value))
                        { Line = a.Line, AnnotatedType = a.AnnotatedType };
                case AugAssignStmt ag:
                    return new AugAssignStmt(E(ag.Target), ag.Op, E(ag.Value)) { Line = ag.Line };
                case VarDecl vd:
                    return new VarDecl(N(vd.Name), vd.VarType, vd.Init == null ? null : E(vd.Init))
                        { Line = vd.Line };
                case AnnAssign aa:
                    return new AnnAssign(N(aa.Target), aa.Annotation,
                        aa.Value == null ? null : E(aa.Value)) { Line = aa.Line };
                case IfStmt iff:
                    return new IfStmt(E(iff.Condition), Stmt(iff.ThenBranch),
                        iff.ElifBranches.Select(e => (E(e.Condition), Stmt(e.Body))).ToList(),
                        iff.ElseBranch == null ? null : Stmt(iff.ElseBranch)) { Line = iff.Line };
                case WhileStmt w:
                    return new WhileStmt(E(w.Condition), Stmt(w.Body)) { Line = w.Line };
                case ForStmt f:
                {
                    var nf = new ForStmt(N(f.VarName),
                        f.RangeStart == null ? null : E(f.RangeStart),
                        f.RangeStop == null ? null : E(f.RangeStop),
                        f.RangeStep == null ? null : E(f.RangeStep),
                        Stmt(f.Body)) { Line = f.Line, Var2Name = f.Var2Name };
                    if (f.Iterable != null)
                        throw new SyntaxError(
                            "`yield from`: the delegated generator iterates something other " +
                            "than range(...), which the delegation expansion cannot copy yet.",
                            0, 0);
                    return nf;
                }
                case Block b:
                {
                    var nb = new Block { Line = b.Line };
                    foreach (var st in b.Statements) nb.Statements.Add(Stmt(st));
                    return nb;
                }
                case BreakStmt: return new BreakStmt { Line = s.Line };
                case ContinueStmt: return new ContinueStmt { Line = s.Line };
                case PassStmt: return new PassStmt { Line = s.Line };
                default:
                    throw new SyntaxError(
                        $"`yield from`: the delegated generator uses {PythonConstruct(s)}, " +
                        "which the delegation expansion cannot copy yet.", s.Line, s.Column);
            }
        }

        private Expression E(Expression e)
        {
            switch (e)
            {
                case VariableExpr v: return new VariableExpr(N(v.Name)) { Line = v.Line };
                case BinaryExpr b: return new BinaryExpr(E(b.Left), b.Op, E(b.Right)) { Line = b.Line };
                case UnaryExpr u: return new UnaryExpr(u.Op, E(u.Operand)) { Line = u.Line };
                case YieldExpr y:
                    return new YieldExpr(y.Value == null ? null : E(y.Value), y.IsDelegate) { Line = y.Line };
                case CallExpr c:
                    return new CallExpr(E(c.Callee), c.Args.Select(E).ToList()) { Line = c.Line };
                case MemberAccessExpr m: return new MemberAccessExpr(E(m.Object), m.Member) { Line = m.Line };
                case IndexExpr ix: return new IndexExpr(E(ix.Target), E(ix.Index)) { Line = ix.Line };
                case TernaryExpr t:
                    return new TernaryExpr(E(t.TrueVal), E(t.Condition), E(t.FalseVal)) { Line = t.Line };
                case KeywordArgExpr kw: return new KeywordArgExpr(kw.Key, E(kw.Value)) { Line = kw.Line };
                case IntegerLiteral or FloatLiteral or BooleanLiteral or StringLiteral or NoneLiteral:
                    return e;
                default:
                    throw new SyntaxError(
                        $"`yield from`: the delegated generator uses {PythonConstruct(e)}, " +
                        "which the delegation expansion cannot copy yet.", e.Line, e.Column);
            }
        }
    }

    internal static bool ContainsYieldStatic(Statement s) => ContainsYield(s);

    private static bool ContainsYield(Statement s)
    {
        switch (s)
        {
            case ExprStmt es: return es.Expr is YieldExpr;
            case Block b: return b.Statements.Any(ContainsYield);
            case IfStmt iff:
                return ContainsYield(iff.ThenBranch)
                    || (iff.ElseBranch != null && ContainsYield(iff.ElseBranch))
                    || iff.ElifBranches.Any(e => ContainsYield(e.Item2));
            case WhileStmt w: return ContainsYield(w.Body);
            case ForStmt f: return ContainsYield(f.Body);
            default: return false;
        }
    }

    // The first YieldExpr anywhere in a statement -- inside any statement container and any
    // expression position, not just the statement-level ones ContainsYield counts. Used by
    // the refusals that need to know a yield EXISTS, wherever it sits: a `yield` in `async
    // def` is an async generator no matter how deep the statement it is buried in.
    private static YieldExpr? FirstYield(Statement? s)
    {
        switch (s)
        {
            case null: return null;
            case ExprStmt es: return FirstYieldExpr(es.Expr);
            case AssignStmt a: return FirstYieldExpr(a.Value) ?? FirstYieldExpr(a.Target);
            case VarDecl vd: return FirstYieldExpr(vd.Init);
            case AnnAssign an: return FirstYieldExpr(an.Value);
            case AugAssignStmt ag: return FirstYieldExpr(ag.Value) ?? FirstYieldExpr(ag.Target);
            case TupleUnpackStmt tu: return FirstYieldExpr(tu.Value);
            case ReturnStmt r: return FirstYieldExpr(r.Value);
            case AssertStmt ast: return FirstYieldExpr(ast.Condition);
            case RaiseStmt rs: return FirstYieldExpr(rs.MessageExpr);
            case Block b: return b.Statements.Select(FirstYield).FirstOrDefault(x => x != null);
            case IfStmt iff:
                return FirstYieldExpr(iff.Condition)
                    ?? FirstYield(iff.ThenBranch)
                    ?? iff.ElifBranches.Select(e => FirstYieldExpr(e.Condition)
                        ?? FirstYield(e.Body)).FirstOrDefault(x => x != null)
                    ?? FirstYield(iff.ElseBranch);
            case WhileStmt w: return FirstYieldExpr(w.Condition) ?? FirstYield(w.Body);
            case ForStmt f:
                return FirstYieldExpr(f.Iterable) ?? FirstYieldExpr(f.RangeStart)
                    ?? FirstYieldExpr(f.RangeStop) ?? FirstYieldExpr(f.RangeStep)
                    ?? FirstYield(f.Body);
            case TryStmt t:
                return t.Body.Select(FirstYield).FirstOrDefault(x => x != null)
                    ?? t.Handlers.SelectMany(h => h.Handler).Select(FirstYield).FirstOrDefault(x => x != null)
                    ?? (t.ElseBody?.Select(FirstYield).FirstOrDefault(x => x != null))
                    ?? (t.Finally?.Select(FirstYield).FirstOrDefault(x => x != null));
            case WithStmt wi: return FirstYieldExpr(wi.ContextExpr) ?? FirstYield(wi.Body);
            case MatchStmt m:
                return FirstYieldExpr(m.Target)
                    ?? m.Branches.Select(br => FirstYieldExpr(br.Guard)
                        ?? FirstYield(br.Body)).FirstOrDefault(x => x != null);
            case FunctionDef nested: return FirstYield(nested.Body);
            case ClassDef cls: return FirstYield(cls.Body);
            default: return null;
        }
    }

    // The first YieldExpr in an expression, at any depth -- the shared finder both
    // DelegateYieldPosition and the definition-site refusals walk with. Keeping ONE copy is
    // the fix for the twin-drift bug the old pair warned about: a case added to one and not
    // the other made the diagnostic fire with no node, the silent half of the failure.
    private static YieldExpr? FirstYieldExpr(Expression? e)
    {
        switch (e)
        {
            case null: return null;
            case YieldExpr y: return y;
            case LambdaExpr lm: return FirstYieldExpr(lm.Body);
            case BinaryExpr b: return FirstYieldExpr(b.Left) ?? FirstYieldExpr(b.Right);
            case UnaryExpr u: return FirstYieldExpr(u.Operand);
            case CallExpr c:
                return FirstYieldExpr(c.Callee)
                    ?? c.Args.Select(FirstYieldExpr).FirstOrDefault(x => x != null);
            case MemberAccessExpr m: return FirstYieldExpr(m.Object);
            case IndexExpr ix: return FirstYieldExpr(ix.Target) ?? FirstYieldExpr(ix.Index);
            case SliceExpr sx:
                return FirstYieldExpr(sx.Start) ?? FirstYieldExpr(sx.Stop)
                    ?? FirstYieldExpr(sx.Step);
            case TernaryExpr t:
                return FirstYieldExpr(t.Condition) ?? FirstYieldExpr(t.TrueVal)
                    ?? FirstYieldExpr(t.FalseVal);
            case KeywordArgExpr kw: return FirstYieldExpr(kw.Value);
            case StarArgExpr sa: return FirstYieldExpr(sa.Value);
            case DoubleStarArgExpr ds: return FirstYieldExpr(ds.Value);
            case TupleExpr tu: return tu.Elements.Select(FirstYieldExpr).FirstOrDefault(x => x != null);
            case ListExpr le: return le.Elements.Select(FirstYieldExpr).FirstOrDefault(x => x != null);
            case SetExpr se: return se.Elements.Select(FirstYieldExpr).FirstOrDefault(x => x != null);
            case DictExpr de:
                return de.Entries.Select(kv => FirstYieldExpr(kv.Key)
                    ?? FirstYieldExpr(kv.Value)).FirstOrDefault(x => x != null);
            case FStringExpr fs:
                return fs.Parts.Where(p => p.IsExpr).Select(p => FirstYieldExpr(p.Expr))
                    .FirstOrDefault(x => x != null);
            case ListCompExpr lc:
                return FirstYieldExpr(lc.Element) ?? FirstYieldExpr(lc.Iterable)
                    ?? FirstYieldExpr(lc.Iterable2) ?? FirstYieldExpr(lc.Filter);
            case GeneratorExpr ge:
                return FirstYieldExpr(ge.Element) ?? FirstYieldExpr(ge.Iterable)
                    ?? FirstYieldExpr(ge.Iterable2) ?? FirstYieldExpr(ge.Filter);
            case WalrusExpr wz: return FirstYieldExpr(wz.Value);
            case AwaitExpr aw: return FirstYieldExpr(aw.Operand);
            default: return null;
        }
    }

    // The local name a module bound to the asyncio module, or null if not imported.
    private static string? FindAsyncioAlias(ProgramNode prog)
    {
        foreach (var imp in prog.Imports)
        {
            // `import asyncio` / `import asyncio as aio` / `import pymcu.asyncio as aio`
            //
            // `uasyncio` is the same module under the spelling most of the existing MicroPython
            // code base uses, and the one every pre-1.13 tutorial shows. Without it here,
            // `import uasyncio as asyncio` resolved the module and then failed with "this
            // module uses `async def` but never imports asyncio" -- pointing at an import the
            // program had already written, under the other name.
            if (imp.ModuleName is "asyncio" or "uasyncio" or "pymcu.asyncio")
                return string.IsNullOrEmpty(imp.ModuleAlias) ? imp.ModuleName.Split('.')[^1] : imp.ModuleAlias;
            // `from pymcu import asyncio` / `from pymcu import asyncio as aio`
            if ((imp.ModuleName == "pymcu" || imp.ModuleName == "") && imp.Symbols.Contains("asyncio"))
                return imp.Aliases.TryGetValue("asyncio", out var a) ? a : "asyncio";
        }
        return null;
    }

    private sealed class State
    {
        public int Id;
        public List<Statement> Raw = new();   // statements with locals still unrewritten
    }

    public static ClassDef TransformFunction(FunctionDef fn, string? asyncioAlias)
    {
        var paramNames = fn.Params.Select(p => p.Name).ToList();

        // ── Phase A: split the body into states (locals kept raw) ────────────────
        var b = new Builder(asyncioAlias, fn.Name);
        b.Build(fn.Body);

        // ── Phase B: decide which locals must be fields ──────────────────────────
        // A local becomes a field only when it must survive a state boundary: it is
        // touched in more than one state, or its first touch within its single state
        // is a READ (its value flows in from a previous activation / the zero init).
        // Params are always fields (initialized once in __init__).
        var localNames = new List<string>();
        var localTypes = new Dictionary<string, string>();
        // A name declared `global` is the module global, not a local: promoting it to a
        // machine field made `T = 9` inside the body write `self.T` and leave the global
        // untouched -- a silent wrong program. Keep such names out of the local set so the
        // rewriter leaves them alone; the `global` statement itself stays in the state Raw
        // and reaches the IR as it does in any other function.
        var declaredGlobals = new HashSet<string>(paramNames);
        CollectDeclaredGlobals(fn.Body, declaredGlobals);
        CollectAssignedLocals(fn.Body, declaredGlobals, localNames, localTypes);

        var touchStates = new Dictionary<string, HashSet<int>>();
        var firstTouchIsRead = new Dictionary<string, bool>();
        var tracked = new HashSet<string>(localNames);
        foreach (var st in b.States)
            foreach (var s in st.Raw)
                TrackTouches(s, st.Id, tracked, touchStates, firstTouchIsRead);

        var fields = new HashSet<string>(paramNames);
        foreach (var l in localNames)
        {
            bool multiState = touchStates.TryGetValue(l, out var ts) && ts.Count > 1;
            bool readFirst = firstTouchIsRead.TryGetValue(l, out var rf) && rf;
            if (multiState || readFirst) fields.Add(l);
        }

        // ── Phase C: rewrite field references to self.<name> ─────────────────────
        var rw = new Rewriter(fields);
        foreach (var st in b.States)
            for (int i = 0; i < st.Raw.Count; i++)
                st.Raw[i] = rw.RewriteStmt(st.Raw[i]);

        // __init__(self, <params>): _state=0, params, field locals, machinery fields.
        // Field WIDTHS matter enormously on 8-bit targets: a blanket uint32 quadruples
        // the state and drags 4-byte load/store chains into every poll() -- a two-yield
        // generator once cost 4.2 KB of flash from this alone. _state only ever holds
        // small ids plus the 0x7FFF terminal (uint16); lifted locals keep their declared
        // annotation; _value is inferred from the yielded/returned expressions and falls
        // back to uint32 only when one of them cannot be classified.
        var initBody = new Block();
        initBody.Statements.Add(SelfDecl("_state", "uint16", Int(0)));
        foreach (var p in fn.Params)
            initBody.Statements.Add(SelfDecl(p.Name, ScalarType(p.Type), new VariableExpr(p.Name)));
        foreach (var l in localNames)
            if (fields.Contains(l))
                initBody.Statements.Add(SelfDecl(l,
                    localTypes.TryGetValue(l, out var lt) ? ScalarType(lt) : "uint32", Int(0)));
        if (b.NeedsStart)
            initBody.Statements.Add(SelfDecl(StartField, "uint32", Int(0)));
        if (b.NeedsDuration)
            initBody.Statements.Add(SelfDecl(DurationField, "uint32", Int(0)));
        if (b.NeedsValue)
            initBody.Statements.Add(SelfDecl("_value",
                InferValueFieldType(b, localTypes, fn.Params), Int(0)));

        var initParams = new List<Param> { new Param("self", "") };
        initParams.AddRange(fn.Params);
        // Constructors are force-inlined (expanded at the construction site), matching how
        // the parser marks a hand-written __init__; otherwise it gets outlined and slot
        // construction can't find it. The return type must be "void" for the same reason:
        // an empty one makes the expansion allocate a result temp and hand THAT back as the
        // value of `fast()`, so `gather(fast(), slow())` binds the parameter to a classless
        // temporary and `a.poll()` has no class to dispatch on.
        var initFn = new FunctionDef("__init__", initParams, "void", initBody, isInline: true);

        // poll(self) -> uint32: flat state dispatch. Each state body ends with a
        // suspend (`return 1`), a done (`return 0`) or a goto (`_state = n; return 1`).
        // Unknown/terminal states fall through to `return 0`.
        var dispatch = new Block();
        foreach (var st in b.States)
        {
            var blk = new Block();
            blk.Statements.AddRange(st.Raw);
            dispatch.Statements.Add(new IfStmt(
                new BinaryExpr(SelfRef("_state"), BinaryOp.Equal, Int(st.Id)), blk));
        }
        dispatch.Statements.Add(new ReturnStmt(Int(0)));
        // poll() only ever returns the protocol codes 0/1/2 -- a byte, not a uint32.
        var pollFn = new FunctionDef("poll", new List<Param> { new Param("self", "") }, "uint8", dispatch);

        var classBody = new Block();
        classBody.Statements.Add(initFn);
        classBody.Statements.Add(pollFn);
        return new ClassDef(fn.Name, new List<string>(), classBody) { Line = fn.Line };
    }

    // ── Phase A: CFG-of-AST state splitting ─────────────────────────────────────
    private sealed class Builder
    {
        private readonly string? _aio;
        private readonly string _fnName;
        public readonly List<State> States = new();
        public bool NeedsStart;
        public bool NeedsDuration;
        public bool NeedsValue;
        private State _cur = null!;
        private int _nextId;
        // Flattened-loop context for break/continue rewriting: (headId, afterId).
        private readonly Stack<(int Head, int After)> _loops = new();
        private const int Terminal = 0x7FFF;   // never emitted as a state -> poll returns 0

        public Builder(string? asyncioAlias, string fnName)
        {
            _aio = asyncioAlias;
            _fnName = fnName;
        }

        public void Build(Block body)
        {
            SwitchTo(NewState());
            EmitSeq(body.Statements);
            // Fall off the end of the body: DONE.
            _cur.Raw.Add(SelfAssign("_state", Int(Terminal)));
            _cur.Raw.Add(new ReturnStmt(Int(0)));
        }

        private int NewState()
        {
            var st = new State { Id = _nextId++ };
            States.Add(st);
            return st.Id;
        }

        private void SwitchTo(int id) => _cur = States.First(s => s.Id == id);

        // Transfer control to state `id` and re-dispatch within the same poll call.
        // `continue` targets poll's `while True:` dispatch loop -- inside a state body it
        // is always the nearest loop, because flattened source loops no longer exist and
        // un-flattened ones keep their own break/continue untouched.
        private void Goto(int id)
        {
            _cur.Raw.Add(SelfAssign("_state", Int(id)));
            _cur.Raw.Add(new ReturnStmt(Int(1)));
        }

        private void EmitSeq(List<Statement> stmts)
        {
            foreach (var s in stmts) EmitStmt(s);
        }

        private void EmitStmt(Statement s)
        {
            // `return [expr]` terminates the coroutine wherever it appears.
            if (s is ReturnStmt ret)
            {
                if (ret.Value != null)
                {
                    NeedsValue = true;
                    _cur.Raw.Add(SelfAssign("_value", ret.Value));
                }
                _cur.Raw.Add(SelfAssign("_state", Int(Terminal)));
                _cur.Raw.Add(new ReturnStmt(Int(0)));
                return;
            }

            // `yield [v]` -- a generator suspension: publish the value and return 2
            // ("yielded"). Internal state transitions return 1 ("working"), so the
            // for-in consumer can tell a fresh value from machine bookkeeping.
            if (s is ExprStmt { Expr: YieldExpr y })
            {
                NeedsValue = true;
                _cur.Raw.Add(SelfAssign("_value", y.Value ?? Int(0)));
                int afterY = NewState();
                _cur.Raw.Add(SelfAssign("_state", Int(afterY)));
                _cur.Raw.Add(new ReturnStmt(Int(2)));
                SwitchTo(afterY);
                return;
            }

            if (!ContainsAwait(s) && !ContainsYieldStatic(s) && !ContainsReturn(s))
            {
                // Await-free statement: keep it whole (nested ifs/loops compile normally
                // inside the state), but break/continue that target a FLATTENED loop must
                // become state transitions.
                _cur.Raw.Add(_loops.Count > 0 ? RewriteLoopExits(s) : s);
                return;
            }

            switch (s)
            {
                case ExprStmt or AssignStmt when _aio != null && TryGetAwaitSleep(s, _aio, out var durUs):
                    EmitAwaitSleep(durUs);
                    return;

                // A bare block carrying suspension points: the `yield from` expansion
                // splices the delegate's body in as one, and there is no scope to open --
                // the statements belong to the enclosing state sequence.
                case Block blk:
                    EmitSeq(blk.Statements);
                    return;

                case IfStmt iff:
                    EmitIf(iff);
                    return;

                case WhileStmt w:
                    EmitWhile(w.Condition, w.Body is Block wb ? wb.Statements : new List<Statement> { w.Body });
                    return;

                case ForStmt f:
                    EmitFor(f);
                    return;

                case ExprStmt { Expr: AwaitExpr } or AssignStmt { Value: AwaitExpr }:
                    // TryGetAwaitSleep already threw for a non-sleep awaitable.
                    throw new SyntaxError(
                        $"async def '{_fnName}': only `await {_aio}.sleep(n)` / `sleep_ms(n)` " +
                        "can be awaited (awaiting another coroutine/future is not supported yet).",
                        s.Line, s.Column);

                default:
                    // A generator reaches here for a statement that carries a `return` the
                    // splitter cannot take (the yield-position refusals already caught the
                    // yield shapes); the message names `return` in a coroutine only because
                    // `await` is the suspension kind it was written for.
                    throw new SyntaxError(_aio != null
                        ? $"async def '{_fnName}': {AwaitContext(s)}."
                        : $"generator '{_fnName}': {ReturnContext(s)}.", s.Line, s.Column);
            }
        }

        // ── await asyncio.sleep[_ms](n) ─────────────────────────────────────────
        // One `_deadline` field serves every await in the coroutine, because only one
        // of them can be suspended at a time. Storing the wake-up time rather than the
        // start timestamp is what makes that sharing possible: a start timestamp is only
        // meaningful next to its own duration, so it needed a field per await site (4
        // bytes each on top of the 2 for _state), while a deadline is self-contained.
        // It also moves the duration out of the hot path -- `ms * 1000` with a run-time
        // `ms` is a __mul32 call, and the old wait state paid for it on every single
        // poll instead of once when the await was armed.
        private void EmitAwaitSleep(Expression durUsExpr)
        {
            NeedsStart = true;

            // One `_start` serves every await in the coroutine: only one of them can be
            // suspended at a time, so the timestamp of whichever armed last is the only
            // one that means anything. The earlier shape gave each site its own `_startN`,
            // which cost 4 bytes of state per await for no gain.
            //
            // A literal duration stays inline in the comparison, exactly as before, so the
            // wait state is unchanged and the whole 2^32 us range the counter can express
            // is still available. Only a run-time duration needs storing, and storing it
            // is itself a win: `ms * 1000` is a __mul32 call, and leaving it in the wait
            // state paid for it on every poll instead of once when the await was armed.
            _cur.Raw.Add(SelfAssign(StartField, AioCall("ticks")));

            Expression waitAgainst;
            if (durUsExpr is IntegerLiteral)
            {
                waitAgainst = durUsExpr;
            }
            else
            {
                NeedsDuration = true;
                _cur.Raw.Add(SelfAssign(DurationField, durUsExpr));
                waitAgainst = SelfRef(DurationField);
            }

            int waitId = NewState();
            int afterId = NewState();
            Goto(waitId);

            // Wait state: stay PENDING until `ticks() - start >= duration`, in wrapping
            // uint32 arithmetic so a counter roll-over during the wait is handled.
            SwitchTo(waitId);
            _cur.Raw.Add(new IfStmt(
                new BinaryExpr(
                    new BinaryExpr(AioCall("ticks"), BinaryOp.Sub, SelfRef(StartField)),
                    BinaryOp.Less,
                    waitAgainst),
                ReturnBlock(1)));
            Goto(afterId);

            SwitchTo(afterId);
        }

        // ── if/elif/else containing awaits ──────────────────────────────────────
        private void EmitIf(IfStmt iff)
        {
            int joinId = NewState();

            var branches = new List<(Expression Cond, Statement Body, int Id)>();
            branches.Add((iff.Condition, iff.ThenBranch, NewState()));
            foreach (var (c, body) in iff.ElifBranches) branches.Add((c, body, NewState()));
            int elseId = iff.ElseBranch != null ? NewState() : joinId;

            // Dispatch replica: same conditions, each branch body replaced by a goto.
            Statement DispatchGoto(int id)
            {
                var blk = new Block();
                blk.Statements.Add(SelfAssign("_state", Int(id)));
                blk.Statements.Add(new ReturnStmt(Int(1)));
                return blk;
            }
            var elifGotos = branches.Skip(1)
                .Select(br => (br.Cond, DispatchGoto(br.Id))).ToList();
            _cur.Raw.Add(new IfStmt(branches[0].Cond, DispatchGoto(branches[0].Id), elifGotos,
                DispatchGoto(elseId)));

            foreach (var br in branches)
            {
                SwitchTo(br.Id);
                EmitSeq(br.Body is Block bb ? bb.Statements : new List<Statement> { br.Body });
                Goto(joinId);
            }
            if (iff.ElseBranch != null)
            {
                SwitchTo(elseId);
                EmitSeq(iff.ElseBranch is Block eb ? eb.Statements : new List<Statement> { iff.ElseBranch });
                Goto(joinId);
            }

            SwitchTo(joinId);
        }

        // ── while <cond> containing awaits ──────────────────────────────────────
        private void EmitWhile(Expression cond, List<Statement> body)
        {
            int headId = NewState();
            int bodyId = NewState();
            int afterId = NewState();

            Goto(headId);

            SwitchTo(headId);
            var enter = new Block();
            enter.Statements.Add(SelfAssign("_state", Int(bodyId)));
            enter.Statements.Add(new ReturnStmt(Int(1)));
            _cur.Raw.Add(new IfStmt(cond, enter));
            Goto(afterId);

            _loops.Push((headId, afterId));
            SwitchTo(bodyId);
            EmitSeq(body);
            Goto(headId);
            _loops.Pop();

            SwitchTo(afterId);
        }

        // ── for i in range(...) containing awaits: desugar to a while ───────────
        private void EmitFor(ForStmt f)
        {
            if (f.Iterable != null || f.RangeStop == null)
                throw new SyntaxError(
                    $"async def '{_fnName}': `await` inside a for-loop is only supported for " +
                    "`for i in range(...)`.", f.Line, f.Column);
            int step = 1;
            if (f.RangeStep != null)
            {
                if (ConstantInt(f.RangeStep) is { } stepVal && stepVal > 0 && stepVal <= int.MaxValue)
                    step = (int)stepVal;
                else throw new SyntaxError(
                    $"async def '{_fnName}': for-range with `await` needs a positive constant step.",
                    f.Line, f.Column);
            }

            var iv = new VariableExpr(f.VarName);
            _cur.Raw.Add(new AssignStmt(iv, f.RangeStart ?? Int(0)));
            var body = f.Body is Block fb ? new List<Statement>(fb.Statements) : new List<Statement> { f.Body };
            body.Add(new AssignStmt(iv, new BinaryExpr(iv, BinaryOp.Add, Int(step))));
            EmitWhile(new BinaryExpr(iv, BinaryOp.Less, f.RangeStop), body);
        }

        // break/continue inside an await-free statement nested in a FLATTENED loop:
        // rewrite to state transitions. Recurses through ifs/blocks but NOT into nested
        // while/for loops -- their break/continue belong to them.
        private Statement RewriteLoopExits(Statement s)
        {
            var (head, after) = _loops.Peek();
            switch (s)
            {
                case BreakStmt:
                {
                    var blk = new Block();
                    blk.Statements.Add(SelfAssign("_state", Int(after)));
                    blk.Statements.Add(new ReturnStmt(Int(1)));
                    return blk;
                }
                case ContinueStmt:
                {
                    var blk = new Block();
                    blk.Statements.Add(SelfAssign("_state", Int(head)));
                    blk.Statements.Add(new ReturnStmt(Int(1)));
                    return blk;
                }
                case Block b:
                {
                    var nb = new Block();
                    foreach (var st in b.Statements) nb.Statements.Add(RewriteLoopExits(st));
                    return nb;
                }
                case IfStmt iff:
                    return new IfStmt(iff.Condition, RewriteLoopExits(iff.ThenBranch),
                        iff.ElifBranches.Select(e => (e.Condition, RewriteLoopExits(e.Body))).ToList(),
                        iff.ElseBranch == null ? null : RewriteLoopExits(iff.ElseBranch)) { Line = iff.Line };
                default:
                    return s;
            }
        }

        // `<asyncio>.<method>()` -- a dotted call on the imported asyncio module.
        private Expression AioCall(string method) =>
            new CallExpr(new MemberAccessExpr(new VariableExpr(_aio), method), new List<Expression>());
    }

    // ── Phase B: per-state touch tracking (ordered: reads before writes) ────────
    private static void TrackTouches(Statement s, int stateId, HashSet<string> tracked,
        Dictionary<string, HashSet<int>> touchStates, Dictionary<string, bool> firstTouchIsRead)
    {
        void Touch(string name, bool isRead)
        {
            if (!tracked.Contains(name)) return;
            if (!touchStates.TryGetValue(name, out var set))
            {
                touchStates[name] = set = new HashSet<int>();
                firstTouchIsRead[name] = isRead;
            }
            set.Add(stateId);
        }

        void Expr(Expression? e)
        {
            switch (e)
            {
                case null: return;
                case VariableExpr v: Touch(v.Name, isRead: true); return;
                case BinaryExpr b: Expr(b.Left); Expr(b.Right); return;
                case UnaryExpr u: Expr(u.Operand); return;
                case CallExpr c:
                    // The RECEIVER of a method call is a use of the name like any other. Walking
                    // only the arguments left an object a coroutine only ever calls methods on
                    // uncounted, so phase B never lifted it into the state.
                    if (c.Callee is MemberAccessExpr recv) Expr(recv.Object);
                    foreach (var a in c.Args) Expr(a is KeywordArgExpr kw ? kw.Value : a);
                    return;
                case MemberAccessExpr m: Expr(m.Object); return;
                case IndexExpr ix: Expr(ix.Target); Expr(ix.Index); return;
                case TernaryExpr t: Expr(t.Condition); Expr(t.TrueVal); Expr(t.FalseVal); return;
                case AwaitExpr aw: Expr(aw.Operand); return;
            }
        }

        switch (s)
        {
            case ExprStmt es: Expr(es.Expr); break;
            case AssignStmt a:
                Expr(a.Value);
                if (a.Target is VariableExpr tv) Touch(tv.Name, isRead: false);
                else Expr(a.Target);
                break;
            case AugAssignStmt ag:
                // x += v reads x first.
                if (ag.Target is VariableExpr av) Touch(av.Name, isRead: true);
                else Expr(ag.Target);
                Expr(ag.Value);
                break;
            case VarDecl vd: Expr(vd.Init); Touch(vd.Name, isRead: false); break;
            case AnnAssign aa: Expr(aa.Value); Touch(aa.Target, isRead: false); break;
            case ReturnStmt r: Expr(r.Value); break;
            case IfStmt iff:
                Expr(iff.Condition);
                TrackTouches(iff.ThenBranch, stateId, tracked, touchStates, firstTouchIsRead);
                foreach (var (c, body) in iff.ElifBranches)
                {
                    Expr(c);
                    TrackTouches(body, stateId, tracked, touchStates, firstTouchIsRead);
                }
                if (iff.ElseBranch != null)
                    TrackTouches(iff.ElseBranch, stateId, tracked, touchStates, firstTouchIsRead);
                break;
            case WhileStmt w:
                Expr(w.Condition);
                TrackTouches(w.Body, stateId, tracked, touchStates, firstTouchIsRead);
                break;
            case ForStmt f:
                Expr(f.RangeStart); Expr(f.RangeStop); Expr(f.RangeStep); Expr(f.Iterable);
                Touch(f.VarName, isRead: false);
                TrackTouches(f.Body, stateId, tracked, touchStates, firstTouchIsRead);
                break;
            case Block b:
                foreach (var st in b.Statements)
                    TrackTouches(st, stateId, tracked, touchStates, firstTouchIsRead);
                break;
        }
    }

    // ── Phase C: local -> self.field rewriting ──────────────────────────────────
    private sealed class Rewriter
    {
        private readonly HashSet<string> _fields;
        public Rewriter(HashSet<string> fields) => _fields = fields;

        public Statement RewriteStmt(Statement s)
        {
            switch (s)
            {
                case ExprStmt es: return new ExprStmt(Rewrite(es.Expr)) { Line = es.Line };
                case AssignStmt asg:
                    return new AssignStmt(Rewrite(asg.Target), Rewrite(asg.Value))
                        { Line = asg.Line, AnnotatedType = asg.AnnotatedType };
                case AugAssignStmt aug:
                    return new AugAssignStmt(Rewrite(aug.Target), aug.Op, Rewrite(aug.Value)) { Line = aug.Line };
                case VarDecl vd when _fields.Contains(vd.Name):
                    // A declared local promoted to a field: `x: T = v` -> `self.x = v`.
                    return new AssignStmt(new MemberAccessExpr(new VariableExpr("self"), vd.Name),
                        Rewrite(vd.Init ?? new IntegerLiteral(0))) { Line = vd.Line };
                case VarDecl vd2:
                    return new VarDecl(vd2.Name, vd2.VarType, vd2.Init == null ? null : Rewrite(vd2.Init))
                        { Line = vd2.Line };
                case ReturnStmt r:
                    return r.Value == null ? r : new ReturnStmt(Rewrite(r.Value)) { Line = r.Line };
                case IfStmt iff:
                    return new IfStmt(Rewrite(iff.Condition), RewriteStmt(iff.ThenBranch),
                        iff.ElifBranches.Select(e => (Rewrite(e.Condition), RewriteStmt(e.Body))).ToList(),
                        iff.ElseBranch == null ? null : RewriteStmt(iff.ElseBranch)) { Line = iff.Line };
                case WhileStmt w:
                    return new WhileStmt(Rewrite(w.Condition), RewriteStmt(w.Body)) { Line = w.Line };
                case ForStmt f:
                {
                    // The loop VAR stays local to the state: it is assigned before every use
                    // inside one state, so it never needs to be a field. Its BODY is another
                    // matter -- a local promoted to a field is still a field in there, and
                    // passing the loop through whole left the body accumulating into a
                    // different variable from the one the rest of the coroutine reads.
                    bool varWasField = _fields.Remove(f.VarName);
                    bool var2WasField = !string.IsNullOrEmpty(f.Var2Name) && _fields.Remove(f.Var2Name);
                    ForStmt rewritten = f.Iterable != null
                        ? new ForStmt(f.VarName, Rewrite(f.Iterable), RewriteStmt(f.Body))
                            { Var2Name = f.Var2Name, Line = f.Line }
                        : new ForStmt(f.VarName,
                            f.RangeStart == null ? null : Rewrite(f.RangeStart),
                            f.RangeStop == null ? null : Rewrite(f.RangeStop),
                            f.RangeStep == null ? null : Rewrite(f.RangeStep),
                            RewriteStmt(f.Body)) { Var2Name = f.Var2Name, Line = f.Line };
                    if (varWasField) _fields.Add(f.VarName);
                    if (var2WasField) _fields.Add(f.Var2Name);
                    return rewritten;
                }
                case Block b:
                {
                    var nb = new Block();
                    foreach (var st in b.Statements) nb.Statements.Add(RewriteStmt(st));
                    return nb;
                }
                default:
                    return s;
            }
        }

        private Expression Rewrite(Expression e)
        {
            switch (e)
            {
                case VariableExpr v:
                    return _fields.Contains(v.Name) ? SelfRef(v.Name) : v;
                case BinaryExpr b:
                    return new BinaryExpr(Rewrite(b.Left), b.Op, Rewrite(b.Right));
                case UnaryExpr u:
                    return new UnaryExpr(u.Op, Rewrite(u.Operand));
                case CallExpr c:
                    // A bare callee name is a function, never a field, so it is left alone. The
                    // RECEIVER of a method call is a value and is rewritten like any other.
                    return new CallExpr(
                        c.Callee is MemberAccessExpr mc
                            ? new MemberAccessExpr(Rewrite(mc.Object), mc.Member)
                            : c.Callee,
                        c.Args.Select(Rewrite).ToList());
                case MemberAccessExpr m:
                    return new MemberAccessExpr(Rewrite(m.Object), m.Member);
                case IndexExpr ix:
                    return new IndexExpr(Rewrite(ix.Target), Rewrite(ix.Index));
                case TernaryExpr t:
                    return new TernaryExpr(Rewrite(t.TrueVal), Rewrite(t.Condition), Rewrite(t.FalseVal));
                case AwaitExpr:
                    throw new SyntaxError(
                        "`await` is only valid as a statement (e.g. `await sleep(n)`).", e.Line, e.Column);
                default:
                    return e;
            }
        }
    }

    // ── helpers ──────────────────────────────────────────────────────────────
    // Recognize `await asyncio.sleep(n)` / `asyncio.sleep_ms(n)` and return the delay
    // converted to MICROSECONDS (asyncio.ticks() units): sleep(n)=n*1_000_000,
    // sleep_ms(n)=n*1000.
    private static bool TryGetAwaitSleep(Statement s, string aio, out Expression durUsExpr)
    {
        durUsExpr = null!;
        Expression? val = s switch
        {
            ExprStmt es => es.Expr,
            AssignStmt asg => asg.Value, // `x = await asyncio.sleep(n)` -- the result is None
            _ => null,
        };
        if (val is not AwaitExpr aw) return false;

        if (aw.Operand is CallExpr c && c.Args.Count == 1
            && c.Callee is MemberAccessExpr m && m.Object is VariableExpr mod && mod.Name == aio
            && (m.Member == "sleep" || m.Member == "sleep_ms"))
        {
            int scale = m.Member == "sleep" ? 1_000_000 : 1000;
            // A literal duration is folded here rather than left for the optimizer: it
            // keeps a __mul32 out of the arm state on 8-bit targets, and it is the only
            // point where the duration can be range-checked before it silently wraps.
            durUsExpr = new BinaryExpr(c.Args[0], BinaryOp.Mul, new IntegerLiteral(scale));
            // `-5` reaches here as a negation around the literal, not as a negative one.
            if (ConstantInt(c.Args[0]) is { } lit)
            {
                long us = lit * scale;
                if (us < 0)
                    throw new SyntaxError(
                        $"`await {aio}.{m.Member}({lit})`: the duration cannot be negative.", s.Line, s.Column);
                // The wait compares `ticks() - start` against the duration in wrapping
                // uint32 arithmetic, so the whole 2^32 us range is usable, about 71
                // minutes. Past that the subtraction lands back inside the window and the
                // await would return immediately instead of waiting.
                if (us > uint.MaxValue)
                    throw new SyntaxError(
                        $"`await {aio}.{m.Member}({lit})` is longer than a single await can wait " +
                        "(the limit is 4294 seconds, about 71 minutes). Split it into shorter sleeps, " +
                        "or count them in a loop.", s.Line, s.Column);
                // IntegerLiteral is 32-bit signed, so only the lower half can be folded
                // here; the rest keeps the multiply, which the backend widens correctly.
                if (us > int.MaxValue) return true;
                durUsExpr = new IntegerLiteral((int)us);
            }
            return true;
        }
        return false;
    }

    // The compile-time value of an integer expression, or null when it is a run-time one.
    // Matching IntegerLiteral alone is not enough: `-5` arrives as a negation around the
    // literal, and `1 + 1` as a BinaryExpr, so a check written against the bare literal
    // silently lets the first through and needlessly refuses the second. Mirrors
    // IRGenerator.TryLiteralInt, which is the same folding the rest of the compiler does.
    private static long? ConstantInt(Expression e) => e switch
    {
        IntegerLiteral i => i.Value,
        BooleanLiteral b => b.Value ? 1 : 0,
        UnaryExpr { Op: UnaryOp.Negate } u when ConstantInt(u.Operand) is { } v => -v,
        BinaryExpr { Op: BinaryOp.Add } a when ConstantInt(a.Left) is { } l && ConstantInt(a.Right) is { } r => l + r,
        BinaryExpr { Op: BinaryOp.Sub } a when ConstantInt(a.Left) is { } l && ConstantInt(a.Right) is { } r => l - r,
        BinaryExpr { Op: BinaryOp.Mul } a when ConstantInt(a.Left) is { } l && ConstantInt(a.Right) is { } r => l * r,
        _ => null,
    };

    private static bool ContainsAwait(Statement s)
    {
        switch (s)
        {
            case ExprStmt es: return ContainsAwait(es.Expr);
            case AssignStmt a: return ContainsAwait(a.Value) || ContainsAwait(a.Target);
            case AugAssignStmt ag: return ContainsAwait(ag.Value);
            case ReturnStmt r: return r.Value != null && ContainsAwait(r.Value);
            case VarDecl vd: return vd.Init != null && ContainsAwait(vd.Init);
            case AnnAssign aa: return aa.Value != null && ContainsAwait(aa.Value);
            case IfStmt iff:
                return ContainsAwait(iff.Condition) || ContainsAwait(iff.ThenBranch)
                    || (iff.ElseBranch != null && ContainsAwait(iff.ElseBranch))
                    || iff.ElifBranches.Any(e => ContainsAwait(e.Item1) || ContainsAwait(e.Item2));
            case WhileStmt w: return ContainsAwait(w.Condition) || ContainsAwait(w.Body);
            case ForStmt f: return ContainsAwait(f.Body);
            case TryStmt t:
                return t.Body.Any(ContainsAwait)
                    || t.Handlers.Any(h => h.Handler.Any(ContainsAwait))
                    || (t.Finally != null && t.Finally.Any(ContainsAwait))
                    || (t.ElseBody != null && t.ElseBody.Any(ContainsAwait));
            case WithStmt ws: return ContainsAwait(ws.Body);
            case MatchStmt m: return m.Branches.Any(c => c.Body != null && ContainsAwait(c.Body));
            case Block b: return b.Statements.Any(ContainsAwait);
            default: return false;
        }
    }

    private static bool ContainsAwait(Expression e) => e switch
    {
        AwaitExpr => true,
        BinaryExpr b => ContainsAwait(b.Left) || ContainsAwait(b.Right),
        UnaryExpr u => ContainsAwait(u.Operand),
        CallExpr c => c.Args.Any(ContainsAwait) || ContainsAwait(c.Callee),
        MemberAccessExpr m => ContainsAwait(m.Object),
        IndexExpr ix => ContainsAwait(ix.Target) || ContainsAwait(ix.Index),
        TernaryExpr t => ContainsAwait(t.Condition) || ContainsAwait(t.TrueVal) || ContainsAwait(t.FalseVal),
        _ => false,
    };

    private static void CollectDeclaredGlobals(Statement s, HashSet<string> into)
    {
        switch (s)
        {
            case GlobalStmt g: foreach (var n in g.Names) into.Add(n); break;
            case Block b: foreach (var st in b.Statements) CollectDeclaredGlobals(st, into); break;
            case IfStmt iff:
                CollectDeclaredGlobals(iff.ThenBranch, into);
                if (iff.ElseBranch != null) CollectDeclaredGlobals(iff.ElseBranch, into);
                foreach (var e in iff.ElifBranches) CollectDeclaredGlobals(e.Item2, into);
                break;
            case WhileStmt w: CollectDeclaredGlobals(w.Body, into); break;
            case ForStmt f: CollectDeclaredGlobals(f.Body, into); break;
            case TryStmt t:
                foreach (var st in t.Body) CollectDeclaredGlobals(st, into);
                foreach (var (_, handler) in t.Handlers)
                    foreach (var st in handler) CollectDeclaredGlobals(st, into);
                if (t.ElseBody != null) foreach (var st in t.ElseBody) CollectDeclaredGlobals(st, into);
                if (t.Finally != null) foreach (var st in t.Finally) CollectDeclaredGlobals(st, into);
                break;
        }
    }

    private static void CollectAssignedLocals(Statement s, HashSet<string> exclude, List<string> outList,
        Dictionary<string, string>? outTypes = null)
    {
        void Add(string n, string? declared = null)
        {
            if (!exclude.Contains(n) && !outList.Contains(n)) outList.Add(n);
            if (outTypes != null && !string.IsNullOrEmpty(declared) && !outTypes.ContainsKey(n))
                outTypes[n] = declared!;
        }
        switch (s)
        {
            case AssignStmt a when a.Target is VariableExpr v: Add(v.Name); break;
            case VarDecl vd: Add(vd.Name, vd.VarType); break;
            case AnnAssign aa: Add(aa.Target, aa.Annotation); break;
            case Block b: foreach (var st in b.Statements) CollectAssignedLocals(st, exclude, outList, outTypes); break;
            case IfStmt iff:
                CollectAssignedLocals(iff.ThenBranch, exclude, outList, outTypes);
                if (iff.ElseBranch != null) CollectAssignedLocals(iff.ElseBranch, exclude, outList, outTypes);
                foreach (var e in iff.ElifBranches) CollectAssignedLocals(e.Item2, exclude, outList, outTypes);
                break;
            case WhileStmt w: CollectAssignedLocals(w.Body, exclude, outList, outTypes); break;
            case ForStmt f:
                Add(f.VarName);
                CollectAssignedLocals(f.Body, exclude, outList, outTypes);
                break;
        }
    }

    // The narrowest type that can hold every expression assigned to self._value (the
    // yield / return payloads). Classifiable: non-negative integer literals and
    // variables with a declared scalar type. Anything else -> uint32 (the historical
    // width) so no value can silently truncate.
    private static string InferValueFieldType(Builder b, Dictionary<string, string> localTypes,
        List<Param> pars)
    {
        static int Rank(string t) => t switch
        {
            "uint8" or "int8" => 1,
            "uint16" or "int16" or "int" => 2,
            "float" => 4,
            _ => 3,
        };
        static bool Signed(string t) => t.StartsWith("int");

        int rank = 1;
        bool signed = false;
        foreach (var st in b.States)
            foreach (var raw in st.Raw)
            {
                if (raw is not AssignStmt { Target: MemberAccessExpr { Member: "_value" } } asg) continue;
                string? t = asg.Value switch
                {
                    IntegerLiteral il when il.Value >= 0 && il.Value <= 255 => "uint8",
                    IntegerLiteral il when il.Value >= 0 && il.Value <= 65535 => "uint16",
                    FloatLiteral => "float",
                    VariableExpr v when localTypes.TryGetValue(v.Name, out var lt) => lt,
                    VariableExpr v when pars.FirstOrDefault(p => p.Name == v.Name) is { } p
                                        && !string.IsNullOrEmpty(p.Type) => p.Type,
                    _ => null,
                };
                if (t == null || Rank(t) == 3) return "uint32";
                rank = Math.Max(rank, Rank(t));
                signed |= Signed(t);
            }
        // `yield 1.5` anywhere makes _value a float field -- the width is the same
        // four bytes uint32 was, but the consumer prints decimal digits, not the
        // payload's raw word.
        if (rank >= 4) return "float";
        if (signed) return rank == 1 ? "int8" : "int16";
        return rank == 1 ? "uint8" : "uint16";
    }

    // The single uint32 every `await asyncio.sleep(...)` in a coroutine shares. See
    // Builder.EmitAwaitSleep for why one pair is enough for any number of await sites.
    private const string StartField = "_start";
    private const string DurationField = "_duration";

    // What to tell someone who put an `await` where the state splitter cannot cut. The
    // statement's C# class name is not an answer: `VarDecl` is the annotated assignment they
    // wrote, and `ExprStmt` means the `await` was used as a VALUE inside an expression, which
    // is a different mistake with a different fix from an `await` in statement position.
    private static string AwaitContext(Statement s) => s switch
    {
        VarDecl or AnnAssign =>
            "an `await` in an annotated assignment is not supported yet; await on a line of "
            + "its own and assign afterwards",
        ExprStmt =>
            "`await` cannot be used as a value inside an expression; put it on a line of its own",
        TryStmt => "`await` inside `try`/`except` is not supported yet",
        WithStmt => "`await` inside a `with` block is not supported yet",
        MatchStmt => "`await` inside `match` is not supported yet",
        _ => "`await` is supported in the body of the coroutine, in `if`/`elif`/`else`, in "
             + "`while`, and in `for i in range(...)`",
    };

    // What to tell someone whose `return` sits where a GENERATOR's splitter cannot take it.
    // Reached only with _aio == null: the yield-position refusals already own the yield
    // shapes, so what is left is a kept-statement `return` inside a container the split
    // does not open.
    private static string ReturnContext(Statement s) => s switch
    {
        TryStmt => "a `return` inside `try`/`except`/`finally` cannot end the machine: the "
            + "exception region has no state to leave through. Move the `return` outside "
            + "the `try`",
        WithStmt => "a `return` inside `with` cannot end the machine: __exit__ would have "
            + "to run after it stopped. Move the `return` outside the `with` block",
        MatchStmt => "a `return` inside `match` is not supported yet. Move the `return` "
            + "outside the `match`",
        _ => "a `return` is supported at the top level of the generator, in `if`/`elif`/"
            + "`else`, in `while`, and in `for`",
    };

    // The Python name of a construct, for messages about a form that cannot be handled.
    private static string PythonConstruct(Statement s) => s switch
    {
        TryStmt => "`try`/`except`",
        WithStmt => "a `with` block",
        MatchStmt => "`match`",
        ClassDef => "a class definition",
        FunctionDef => "a nested function definition",
        GlobalStmt => "a `global` declaration",
        _ => "a statement it cannot copy",
    };

    private static string PythonConstruct(Expression e) => e switch
    {
        FStringExpr => "an f-string",
        ListExpr => "a list literal",
        AwaitExpr => "an `await`",
        _ => "an expression it cannot copy",
    };

    private static string ScalarType(string t) => string.IsNullOrEmpty(t) ? "uint32" : t;

    private static Expression SelfRef(string field) => new MemberAccessExpr(new VariableExpr("self"), field);
    private static Expression Int(int v) => new IntegerLiteral(v);

    // `self.f: T = init` -- annotated so the ZCA field gets its declared width.
    private static Statement SelfDecl(string field, string type, Expression init) =>
        new AssignStmt(SelfRef(field), init) { AnnotatedType = type };

    private static Statement SelfAssign(string field, Expression value) =>
        new AssignStmt(SelfRef(field), value);

    private static Block ReturnBlock(int v)
    {
        var b = new Block();
        b.Statements.Add(new ReturnStmt(Int(v)));
        return b;
    }

    /// <summary>
    /// Describes where a `yield from` that the expansion did not consume sits, or null when
    /// there is none left. The phrasing completes the sentence "`yield from` ...".
    /// </summary>
    // The message for the first unsupported yield form in `stmts`, with the line it sits on,
    // or null when there is none. The line matters: without it every one of these reads as
    // `file:0:1` and the caret block prints nothing, so a module with several generators does
    // not say which one is meant.
    private static (string Message, int Line, YieldExpr? At)? DelegateYieldPosition(List<Statement> stmts)
    {
        int foundLine = 0;
        YieldExpr? foundAt = null;
        static bool IsDelegate(Expression? e) => e is YieldExpr { IsDelegate: true };
        static bool IsYield(Expression? e) => e is YieldExpr;
        static string What(Expression? e) => e is YieldExpr { IsDelegate: true } ? "`yield from`" : "`yield`";

        // The two constructs are refused for different reasons and the advice has to say which.
        // `yield from` has a supported spelling; a `yield` whose value is consumed is asking for
        // what CPython's send() hands back, and PyMCU has no send() at all (see #46), so no
        // spelling of it can work.
        static string Advice(Expression? e) => e is YieldExpr { IsDelegate: true }
            ? "It is supported as a statement of its own, delegating to a generator defined in "
              + "this module and called by name: `yield from inner(a)`."
            : "The value a `yield` produces is what CPython's send() hands back, and PyMCU "
              + "generators have no send(): `yield` is a statement here, not an expression.";

        static string NoValue(Expression? e) =>
            What(e) + " has no value to assign. " + Advice(e);

        static string Nested(Expression? e) =>
            "`yield` (or `yield from`) cannot be used inside a larger expression. In PyMCU a "
            + "yield is a statement, not an expression: the value it would produce is what "
            + "CPython's send() hands back, and PyMCU generators have no send().";

        // A delegation nested inside a larger expression (`1 + (yield from g())`) is the same
        // unsupported thing as one on the right of an assignment, and it used to slip past a
        // check that only looked at the outermost node. The deep finder is the shared
        // FirstYieldExpr: the twin pair that used to live here drifted apart once already
        // (#243 -- `f = lambda: (yield 1)` was invisible to both), and a case added to one
        // and not the other made the diagnostic fire with no node to point at.
        static bool HasNestedYield(Expression? e) => FirstYieldExpr(e) != null;

        // Records the line of the DEEPEST statement that produced a message: the recursion
        // returns from the innermost match first, so the first line recorded is the one the
        // user wrote, not the `if` or `for` that contains it.
        string? Walk(Statement? st)
        {
            var found = WalkInner(st);
            if (found != null && foundLine == 0 && st != null)
            {
                foundLine = st.Line;
                // The `yield` itself, not the statement it sits in. Every message here is about
                // the construct: `x = yield from g()` is refused for the yield, and the
                // assignment around it is ordinary. The two callers both take whatever this
                // returns, so widening it here located both of them at once.
                foundAt = st switch
                {
                    AssignStmt a => FirstYieldExpr(a.Value),
                    VarDecl vd => FirstYieldExpr(vd.Init),
                    AnnAssign an => FirstYieldExpr(an.Value),
                    ReturnStmt r => FirstYieldExpr(r.Value),
                    ExprStmt es => FirstYieldExpr(es.Expr),
                    _ => null,
                };
            }
            return found;
        }

        string? WalkInner(Statement? st)
        {
            switch (st)
            {
                case null: return null;
                case Block b: return b.Statements.Select(Walk).FirstOrDefault(x => x != null);
                case ExprStmt es when IsDelegate(es.Expr):
                    return "`yield from` delegates to something this compiler cannot expand: the "
                           + "target must be a direct call to a generator defined in this module, "
                           + "called by name, and it must not be recursive.";
                case AssignStmt a when IsYield(a.Value): return NoValue(a.Value);
                case VarDecl vd when IsYield(vd.Init): return NoValue(vd.Init);
                case AnnAssign an when IsYield(an.Value): return NoValue(an.Value);
                case ReturnStmt r when IsYield(r.Value):
                    return What(r.Value) + " cannot be returned. " + Advice(r.Value);
                case AssignStmt a2 when HasNestedYield(a2.Value): return Nested(a2.Value);
                case VarDecl vd2 when HasNestedYield(vd2.Init): return Nested(vd2.Init);
                case AnnAssign an2 when HasNestedYield(an2.Value): return Nested(an2.Value);
                case ReturnStmt r2 when HasNestedYield(r2.Value): return Nested(r2.Value);
                // A `yield v` that IS the statement is the supported form; only a yield buried
                // inside a larger expression is refused here.
                case ExprStmt es2 when es2.Expr is not YieldExpr && HasNestedYield(es2.Expr):
                    return Nested(es2.Expr);
                case IfStmt i:
                    return Walk(i.ThenBranch)
                           ?? i.ElifBranches.Select(br => Walk(br.Item2)).FirstOrDefault(x => x != null)
                           ?? Walk(i.ElseBranch);
                case WhileStmt w: return Walk(w.Body);
                case ForStmt f: return Walk(f.Body);
                case WithStmt wi: return Walk(wi.Body);
                case TryStmt t:
                    return t.Body.Select(Walk).FirstOrDefault(x => x != null)
                           ?? t.Handlers.SelectMany(h => h.Item2).Select(Walk).FirstOrDefault(x => x != null)
                           ?? (t.ElseBody?.Select(Walk).FirstOrDefault(x => x != null))
                           ?? (t.Finally?.Select(Walk).FirstOrDefault(x => x != null));
                default: return null;
            }
        }

        var msg = stmts.Select(Walk).FirstOrDefault(x => x != null);
        return msg == null ? null : (msg, foundLine, foundAt);
    }

}
