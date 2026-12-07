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
using PyMCU.IR;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    // The keywords input() really has, named for the same reason PrintKeywords is: the loop
    // that accepts them and the refusal that lists them must not drift apart.
    private static readonly string[] InputKeywords = { "prompt", "maxlen" };

    private void VisitAssign(AssignStmt stmt)
    {
        // `self.v: T = x`. A BARE name annotation on an assignment never becomes an AnnAssign
        // -- both front ends build one only when the annotation contains a '[' -- so it
        // arrives here as AnnotatedType and was the position the check never saw (#278).
        CheckAnnotationNames(stmt.AnnotatedType ?? "", stmt);

        // `v: list = 0` -- a bare container annotation promises a run-time sequence
        // whose element type the VALUE supplies. A literal scalar supplies neither
        // element type nor heap object, so the name would keep a byte where `v[i]`
        // expects a list. Refuse the literal here; a non-literal initializer that is
        // not a sequence is refused where the value is known (EmitScalarVarAssign).
        if (stmt.AnnotatedType is "list" or "tuple"
            && stmt.Value is IntegerLiteral or FloatLiteral or StringLiteral
                or BooleanLiteral or NoneLiteral)
            throw UserError(
                $"'{(stmt.Target as VariableExpr)?.Name}: {stmt.AnnotatedType} = ...' needs a "
                + $"{stmt.AnnotatedType} value -- the element type comes from the initializer, "
                + "and this one has none", stmt);

        // Assigning to a plain name binds it, whatever the right-hand side turns out to be and
        // whichever of the shapes below claims the statement. The undefined-name check reads
        // this: an unannotated `x = f()` files no type anywhere, and without the record a later
        // read of `x` would look exactly like a typo.
        List<string>? bufferScalarStamped = null;
        if (stmt.Target is VariableExpr bindTgt)
        {
            string bindKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + bindTgt.Name
                : (!string.IsNullOrEmpty(currentFunction)
                    ? currentFunction + "." + bindTgt.Name
                    : bindTgt.Name);
            // The loop variable of a loop over instances is the element; binding the NAME to something else
            // ends that, and only attribute stores go through to the element. The new value is built into the
            // name's own storage, so it must not find the element's through the alias.
            // A name rebound after a loop that left early is an ordinary name again (the RHS is lowered first, so a
            // read of the old loop variable in it was already refused).
            if (loopVarLeftEarly.Count > 0 && !ReadsName(stmt.Value, bindTgt.Name))
                foreach (string earlyKey in new[] { bindKey, "main." + bindTgt.Name, bindTgt.Name })
                    loopVarLeftEarly.Remove(earlyKey);
            foreach (string loopKey in new[] { bindKey, "main." + bindTgt.Name, bindTgt.Name }.Distinct())
                if (loopVarAliasKeys.Contains(loopKey) && variableAliases.ContainsKey(loopKey))
                {
                    if (ReadsName(stmt.Value, bindTgt.Name))
                        throw UserError(
                            $"'{bindTgt.Name}' is the loop variable of a loop over instances, so it is the element itself; "
                            + "rebinding it from its own value is not supported. Bind the new value to another name.", stmt);
                    ForgetInstanceFacts(loopKey);
                }
            string bindBookKey = KeyDecidedByPass("AssignTarget", bindTgt.Name,
                () => BookkeepingKey(bindTgt.Name, bindKey));
            MarkBound(bindKey, bindBookKey);
            // `r = <not a row>` ends a row alias bound earlier in the block --
            // the scan stopped at this statement, and what binds now is an
            // ordinary value.
            KillRowAlias(bindTgt.Name);

            // `alias = buf` where `buf` is itself a bytearray/bytes PARAMETER (it travels as
            // the buffer's address) makes `alias` a buffer under another name too --
            // forwarding it to a callee declared to take the same type is not "one element".
            // BindArrayAlias already propagates this same fact for an @inline parameter
            // binding or a sequence field, and CopyArrayIdentity for a function's array
            // RETURN value, but neither fires for a plain local-to-local copy inside a
            // REGULAR function: `alias` reached NameIsScalarAtThisSite with no record
            // anywhere that it is a buffer, and a buffer forwarded through a second local
            // name was refused as a scalar reaching a bytearray parameter.
            if (stmt.Value is VariableExpr bufAliasSrc)
            {
                string srcKey = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + bufAliasSrc.Name
                    : (!string.IsNullOrEmpty(currentFunction)
                        ? currentFunction + "." + bufAliasSrc.Name
                        : bufAliasSrc.Name);
                if (bytearrayParams.Contains(srcKey) || bytearrayParams.Contains(bufAliasSrc.Name))
                {
                    bytearrayParams.Add(bindKey);
                    (bufferScalarStamped ??= new List<string>()).Add(bindKey);
                }
                // The refusal-side fact above (bytearrayParams) is not the same as having
                // real storage identity: `alias = buf; head(alias)` compiled and never
                // refused, but passed `alias`'s own (never-aliased, scalar-copied) slot
                // instead of buf's address -- CPython's 10 came back as 0. A plain name
                // resolves to array storage the SAME way a field's does (ResolveNameKey
                // follows whatever alias chain already exists), so alias it the same
                // way, through BindArrayAlias.
                //
                // The TARGET key here is NOT bindKey: an array/buffer name is flat --
                // "main" is the top-level script itself, not a qualifying prefix for one
                // (IndexTargetHoldsScalarElements's own prefix computation treats "main"
                // the same way) -- while bindKey follows the ordinary SCALAR convention
                // ("main.alias"). Aliasing under bindKey left the array-side lookups
                // (TryResolveArrayStorageKey, the call-argument marshaling, a later
                // for-loop's size resolution) asking about the bare name and never
                // finding it.
                string arrBindKey = !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix + bindTgt.Name
                    : (string.IsNullOrEmpty(currentFunction) || currentFunction == "main" ? bindTgt.Name
                        : currentFunction + "." + bindTgt.Name);
                string resolvedSrc = ResolveNameKey(bufAliasSrc.Name);
                if (resolvedSrc != arrBindKey
                    && (arraySizes.ContainsKey(resolvedSrc) || bytearrayParams.Contains(resolvedSrc))
                    && !instanceClasses.ContainsKey(resolvedSrc + "__0"))
                    // BindArrayAlias also mirrors the resolved size onto
                    // arraySizes[arrBindKey] -- which a DIFFERENT, earlier
                    // argument-marshaling branch (the plain-VariableExpr-argument
                    // shape in EmitRegularFunctionCall/EmitInlineFunctionCall) reads
                    // DIRECTLY, with no alias-chase of its own at all: `arraySizes.
                    // ContainsKey(argQualified)` was true for "alias" and it built
                    // ArrayBase("alias") right there, never asking variableAliases
                    // whether "alias" stands for something else. BindSequenceAlias
                    // only (no mirrored size) keeps that branch from matching, so it
                    // falls through to the later, alias-aware one that resolves to
                    // "buf". ResolveAliasedArraySize's own bare-name fallback (this
                    // commit) is what keeps a FIELD's for-loop/len() still finding the
                    // size without the mirror.
                {
                    BindSequenceAlias(arrBindKey, resolvedSrc);
                    everAliasedToBuffer.Add(arrBindKey);
                    // Module-level only (arrBindKey bare, no dot): this statement is now
                    // fully handled -- "alias" is a pure compile-time name for buf's flat
                    // storage, with no scalar value of its own to copy. Falling through let
                    // the generic "x = y" scalar-copy bookkeeping below ALSO process the
                    // same statement, which resolves "buf" under the dot-qualified key
                    // ("main.buf") the ordinary SCALAR convention uses, and records that
                    // spelling as an alias target too -- verify_ir's one-storage-key check
                    // catches it ("buf" reachable under two keys in the raw generated IR,
                    // even though the optimizer deletes the redundant instruction before it
                    // reaches the backend and the runtime value is correct either way).
                    // Returning here keeps a MODULE buffer reachable under exactly one key
                    // from generation on. NOT done for the in-function/parameter-forwarding
                    // case (arrBindKey dot-qualified, e.g. "forward.alias"): there the
                    // generic code's own write-tracking is what the verifier's
                    // read-never-written check expects to see (probe 660).
                    if (!arrBindKey.Contains('.'))
                        return;
                }
            }

            // Positive proof the name holds ONE scalar element of a buffer, for
            // NameIsScalarAtThisSite (Call.cs): any shape ExpressionIsProvenScalarElement
            // proves -- a direct element subscript (`one = buf[0]`), a copy from a name
            // already proven that way (`two = one`, which also walks a longer alias chain
            // than a single hop), a walrus, a ternary whose arms both prove it, or a call
            // to a function proven to always return one element.
            // The stamp describes the NEW binding, so it rides the rebind sweep's
            // keep list the way the str and tuple marks do.
            if (ExpressionIsProvenScalarElement(stmt.Value))
            {
                provenScalarElements.Add(bindKey);
                (bufferScalarStamped ??= new List<string>()).Add(bindKey);
            }
            else provenScalarElements.Remove(bindKey);
        }

        // Rebinding the name of a module-level `def`. The name is bound at compile time and
        // every call through it lowers to a direct CALL, so the assignment cannot change what
        // a call means -- and nothing refused it, so the program compiled with the name
        // meaning two different things at once. Measured on atmega328p:
        //
        //   def helper() -> uint8: return 1
        //   def main() -> None:
        //       global helper
        //       helper = 5
        //       GPIOR1.value = helper()   # CALL helper -> 1
        //       GPIOR2.value = helper     # LDI R24, 5  -> 5
        //
        // CPython raises TypeError on that call, so neither reading agrees with Python. The
        // function-valued form is worse than the value one: `helper = other` through `global`
        // silently redirects the call to `other`, which is the dispatch table the sibling
        // check below exists to refuse and which reached it only through an alias name.
        //
        // Only the MODULE-LEVEL binding is refused. `helper = 5` inside a function with no
        // `global` is an ordinary local shadowing the name, exactly as in Python, and keeps
        // compiling to the value.
        // Two ways to reach the module-level binding. `global name` inside a function is the
        // explicit one. The other is an assignment written at module level, which cannot be
        // recognised by scope here because those statements are lowered INTO main's body, so
        // it is recognised by its effect instead: the scan records a module-level assignment
        // in mutableGlobals, and a name that is both a module global and a function is the
        // signature of this bug. A function-local shadow is never recorded there.
        if (stmt.Target is VariableExpr fnRebindTgt
            && string.IsNullOrEmpty(currentInlinePrefix)
            && DispatchStoreSlot(fnRebindTgt.Name) == null
            && (currentFunctionGlobals.Contains(fnRebindTgt.Name)
                || mutableGlobals.ContainsKey(currentModulePrefix + fnRebindTgt.Name)))
        {
            string rebindResolved = ResolveCallee(fnRebindTgt.Name);
            if (functionParams.ContainsKey(rebindResolved) || inlineFunctions.ContainsKey(rebindResolved))
                throw UserError(
                    $"'{fnRebindTgt.Name}' is bound to a function at compile time, so it cannot be "
                    + "rebound. A call through the name is lowered to a direct call and never reads "
                    + "the assignment, so the name would mean the function where it is called and "
                    + "the new value everywhere else. Give the value a different name.",
                    fnRebindTgt);
        }

        // `f = a` where `a` is a function: bind the NAME, do not evaluate it as a value. A
        // function could be passed as a Callable argument but not stored, and `f()` then said
        // "'f' is not callable (it is a value, not a function)" -- which is what the compiler
        // had made of it. The binding is compile-time, so the later call is direct and costs
        // nothing; a run-time function pointer is what funcref() is for.
        if (stmt.Target is VariableExpr fnTgt && stmt.Value is VariableExpr fnSrc)
        {
            string srcKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + fnSrc.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + fnSrc.Name : fnSrc.Name);
            bool srcIsVariable = variableTypes.ContainsKey(srcKey) || variableTypes.ContainsKey(fnSrc.Name)
                || mutableGlobals.ContainsKey(currentModulePrefix + fnSrc.Name)
                || constantVariables.ContainsKey(srcKey);
            // A name rebound at run time is a function-pointer slot: the store puts the address in it.
            if (DispatchStoreSlot(fnTgt.Name) is { } slotKey && !srcIsVariable)
            {
                string storedFn = loopFunctionAliases.TryGetValue(srcKey, out var storedViaAlias)
                    ? storedViaAlias
                    : ModuleFnAlias(fnSrc.Name) is { } storedModuleFn && !LocalScopeBinds(fnSrc.Name)
                        ? storedModuleFn : ResolveCallee(fnSrc.Name);
                if (functionParams.ContainsKey(storedFn) && !inlineFunctions.ContainsKey(storedFn))
                {
                    Emit(new Copy(new FunctionRef(storedFn), new Variable(slotKey, DataType.FUNCREF)));
                    return;
                }
            }
            if (!srcIsVariable)
            {
                // The source may itself be a name bound to a function (`cb2 = cb` after `cb = h2`).
                string resolvedFn = loopFunctionAliases.TryGetValue(srcKey, out var srcViaAlias)
                    ? srcViaAlias
                    : ModuleFnAlias(fnSrc.Name) is { } srcModuleFn && !LocalScopeBinds(fnSrc.Name)
                        ? srcModuleFn : ResolveCallee(fnSrc.Name);
                if (functionParams.ContainsKey(resolvedFn) || inlineFunctions.ContainsKey(resolvedFn))
                {
                    string tgtKey = !string.IsNullOrEmpty(currentInlinePrefix)
                        ? currentInlinePrefix + fnTgt.Name
                        : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + fnTgt.Name : fnTgt.Name);

                    // The binding is compile-time, so it can only mean ONE function. Rebinding
                    // the name to a different one, or binding it inside a runtime branch, is a
                    // dispatch table: taking the last binding seen would compile a program that
                    // silently ignores the condition, which is worse than refusing it.
                    bool rebound = loopFunctionAliases.TryGetValue(tgtKey, out var already)
                                   && already != resolvedFn;
                    if (rebound || _runtimeBranchDepth > 0)
                        throw UserError(
                            $"'{fnTgt.Name}' is bound to a function at compile time, so it cannot "
                            + (rebound
                                ? $"be rebound to a different one ('{already}' then '{resolvedFn}')."
                                : "be bound inside a run-time branch.")
                            + " For a dispatch table, declare the parameter or array as Callable "
                            + "and pass the function, or take its address with funcref().", fnTgt);

                    ForgetBindingFacts(fnTgt.Name);
                    // The name no longer holds None: `cb = None` then `cb = f` leaves `cb is None` False.
                    noneValuedNames.Remove(tgtKey);
                    noneValuedNames.Remove(fnTgt.Name);
                    noneValuedNames.Remove("main." + fnTgt.Name);
                    // ... and it is no run-time Optional any more: the tag the None binding gave it is stale.
                    foreach (var staleKey in new[] { tgtKey, fnTgt.Name, "main." + fnTgt.Name })
                    {
                        optionalTagSlots.Remove(staleKey);
                        optionalMembersByName.Remove(staleKey);
                        narrowedOptionals.Remove(staleKey);
                    }
                    loopFunctionAliases[tgtKey] = resolvedFn;
                    MarkBound(tgtKey);
                    return;
                }
            }
        }

        // A name declared with a `const[...]` annotation is immutable; reassigning it is a
        // user error (previously this was silently accepted, overwriting the constant).
        if (stmt.Target is VariableExpr constTgt && IsDeclaredConst(constTgt.Name))
            throw UserError($"cannot assign to constant '{constTgt.Name}' (declared const)", constTgt);

        // The same refusal one level in: an enum member. It was already refused where the enum
        // is declared in the same file, but only by falling through to the ordinary member
        // store, which evaluated the enum class as a value and reported "name 'Color' is not
        // defined" about a name the file declares above. Imported, it was not refused at all:
        // `from cfg import Color` then `Color.RED = 9` built, dropped the write and read the
        // old value (#273). Here, before anything is lowered, and saying what is wrong.
        if (EnumMemberAssignTarget(stmt.Target) is { } enumTgt)
            throw UserError(EnumMemberAssignMessage(enumTgt.Cls, enumTgt.Member), enumTgt.At);

        // `g = [[0]*W] * H`: CPython makes H aliases of ONE row object, so
        // g[0][1] = v writes every row -- refused with the comprehension
        // spelling, never lowered as if the rows were independent.
        if (IsAliasedRowRepeat(stmt.Value))
            // The outer `* H` BinaryExpr's span differs between the two front
            // ends; the statement's does not -- point at it so file:line:col
            // is identical on both.
            throw AliasedRowRepeatError(stmt);

        // `s = f"..."` with runtime interpolations: expand into a fixed buffer + strfmt calls.
        if (stmt.Target is VariableExpr fsvTgt && TryExpandFStringValue(fsvTgt.Name, stmt.Value))
            return;

        // `x = str(seq)` on a literal list/tuple in fixed slots: the repr is runtime
        // text built into the same buffer pair an f-string value gets.
        if (stmt.Target is VariableExpr strRvTgt && TryExpandStrReprValue(strRvTgt.Name, stmt.Value))
            return;

        // `x = hex(v)` / `bin(v)` / `oct(v)` on a run-time v: same buffer, bound.
        if (stmt.Target is VariableExpr baseRvTgt && TryExpandBaseReprValue(baseRvTgt.Name, stmt.Value))
            return;

        // `s = sep.join([...])`: constant fold for all-static strings, and the canonical
        // bytes-to-string idiom `''.join([chr(b) for b in buf])` as a runtime string.
        if (stmt.Target is VariableExpr joinTgt && TryEmitJoinAssign(joinTgt.Name, stmt.Value))
            return;

        // `msg = "hello"`: remember the text against the name. Only the ANNOTATED form
        // (`msg: str = "hello"`) recorded it, so print(msg) could not tell this was a string
        // and streamed the flash id as a decimal number: the program printed 256 for "hello",
        // clean build, no diagnostic. Re-binding the name to anything else clears it.
        List<string>? strStampedKeys = null;
        if (stmt.Target is VariableExpr strTgt)
        {
            string strKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + strTgt.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + strTgt.Name : strTgt.Name);
            // What the right-hand side IS, not whether it was spelled as a literal. `b = a`
            // and `c = BANNER` and `n = cfg.name` all hold a text the compiler knows, and
            // clearing it here is what made print stream the interned id as a decimal: a
            // two-line program printed 256 for "abc" (#209).
            string? boundText = StaticStringOf(stmt.Value);
            if (boundText != null)
            {
                strConstantVariables[strKey] = boundText;
                (strStampedKeys ??= new List<string>()).Add(strKey);
                // `state = "running"` on a multi-str global from inside a function:
                // the resolved binding keeps its dispatch marks -- the write is
                // string-typed, so they describe THIS binding's shape. The binding
                // key itself records no const text (one would hide the dispatch);
                // it only rides the sweep exemption so ForgetValueFacts spares it.
                string boundKey = StrBindingKey(strTgt.Name);
                if (boundKey != strKey && multiStrVariables.ContainsKey(boundKey))
                    strStampedKeys.Add(boundKey);
                // A module level runs inside the synthesized `__module_init`, so strKey
                // is function-scoped while the name is a module global -- file the
                // module-global spelling too, or `mod.attr` resolves to the never-written
                // slot (adafruit_mcp3xxx's `mcp3xxx.__version__` printed 0). Restricted
                // to the init itself: a module FUNCTION rebinding the same global is
                // multiStr territory, where a recorded text would hide the dispatch.
                if (currentFunction.EndsWith("__module_init", StringComparison.Ordinal))
                {
                    string modStrKey = currentModulePrefix + strTgt.Name;
                    if (modStrKey != strKey
                        && (mutableGlobals.ContainsKey(modStrKey) || ModuleGlobalKey(strTgt.Name) == modStrKey)
                        && !multiStrVariables.ContainsKey(modStrKey))
                    {
                        strConstantVariables[modStrKey] = boundText;
                        strStampedKeys.Add(modStrKey);
                    }
                }
                // A name that was None-marked and now holds a string is not None: the
                // mark clears on the Variable-target path below, but a compile-time
                // string resolves to a Constant, not a Variable, so the clear never
                // ran and `pixel_order = "GRB" ...` kept answering "this is None" to
                // SourceIsNoneInThisScope -- which then bound the NEXT parameter it
                // was passed to as None (neopixel's pixel_order -> byteorder hop).
                noneValuedNames.Remove(strKey);
            }
            else
            {
                strConstantVariables.Remove(strKey);
                // `main` is the entry file's own top level, not a scope OVER its globals
                // the way a function is (see LocalScopeKeys/TryGetMultiStr's own comments on
                // this): `main.<n>` and the bare `<n>` name a single binding, so clearing one
                // without the other left the stale one behind. ScanGlobals' module-level
                // pre-scan (run once, before generation, over `name = "literal"` and `name:
                // str = "literal"`) files a STRING LITERAL initializer's text under the bare
                // key regardless of `currentFunction` -- the per-statement clear here ran
                // only for `__module_init` (an imported module's OWN init, a real second
                // scope), so a later reassignment of the SAME entry-file global to anything
                // else (an int, a runtime f-string...) cleared "main.text" but left the bare
                // "text" entry from that one-time pre-scan exactly as it was. A read that
                // falls back to the bare name (StaticStringOf's VariableExpr case does, last)
                // then answered with the FIRST assignment's text forever after -- `text =
                // "long..."` then `text = f"{n}"` kept printing "long..." (#p2avr-3).
                if (currentFunction.EndsWith("__module_init", StringComparison.Ordinal)
                    || currentFunction == "main")
                {
                    string modStrKey2 = currentModulePrefix + strTgt.Name;
                    if (modStrKey2 != strKey && mutableGlobals.ContainsKey(modStrKey2)
                        && !multiStrVariables.ContainsKey(modStrKey2))
                        strConstantVariables.Remove(modStrKey2);
                }
            }

            // DISPATCH is a different question from what the name holds, and only this half
            // was ever load-bearing. A name bound to anything but a literal must stop
            // selecting const[str] overloads (#144) and must keep refusing when it is rebound
            // to a different text on another path (#145). That stays exactly as it was: the
            // two removals below run for every non-literal right-hand side, including the
            // ones whose text is now kept.
            if (stmt.Value is not StringLiteral)
            {
                multiStrVariables.Remove(strKey);
                multiStrVariables.Remove(StrBindingKey(strTgt.Name));
            }

            // `label = "mono" if k == 0 else "none"`: the name holds one of two texts, decided
            // at run time. That is the binding an if/else STATEMENT makes, and that one goes
            // through the merge in ControlFlow which records the alternatives so a read can
            // dispatch on the stored id. A conditional EXPRESSION reaches no merge, so the
            // name kept a single compile-time value and the read folded one arm's id into a
            // bare number -- 260 and 261 where "mono" and "none" were meant (#378).
            //
            // After the two removals above, not before: they exist to stop a NON-LITERAL
            // right-hand side selecting a const[str] overload, and a conditional expression
            // whose arms are texts is the one non-literal that has something to record.
            // StaticStringOf of the whole expression answers whenever the CONDITION folds,
            // and then the name really does hold one text and nothing here applies.
            if (stmt.Value is TernaryExpr strTern && StaticStringOf(stmt.Value) == null
                && StaticStringOf(strTern.TrueVal) is { } ternArmA
                && StaticStringOf(strTern.FalseVal) is { } ternArmB)
            {
                string ternKey = StrBindingKey(strTgt.Name);
                MarkMultiStr(ternKey, new[] { ternArmA, ternArmB });
                (strStampedKeys ??= new List<string>()).Add(ternKey);
            }

            // `s = d[k]` with a run-time k over a dict of strings: one of the dict's texts,
            // decided at run time -- the same binding the conditional expression makes, and
            // stored the same way, so a read dispatches on the id instead of printing it.
            if (DictOfStringsLookup(stmt.Value) is { } dictTexts)
            {
                string dKey = StrBindingKey(strTgt.Name);
                multiStrCandidates[dKey] = dictTexts;
                MarkMultiStr(dKey, dictTexts);
                (strStampedKeys ??= new List<string>()).Add(dKey);
            }
        }

        // `objs = [A(s), A(s + 1)]`: a list of instances. Build each element as an instance of
        // its own under `<name>__<k>` and record the count, which is the shape `for o in objs`
        // already knows how to unroll. Written straight into the `for` the same literal is
        // rejected ("elements must be compile-time integer constants"); through a name it used
        // to compile and read every field as zero, because nothing ever constructed the
        // elements and the loop copied out of an array that was never filled.
        if (stmt.Target is VariableExpr instSeqTgt && stmt.Value is ListExpr instSeqList
            && instSeqList.Elements.Count is > 0 and <= ConstSequenceUnrollLimit
            && instSeqList.Elements.All(e => e is CallExpr { Callee: VariableExpr ce }
                                             && classFieldLayout.ContainsKey(ResolveCallee(ce.Name))))
        {
            string instSeqKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + instSeqTgt.Name
                : (!string.IsNullOrEmpty(currentFunction)
                    ? currentFunction + "." + instSeqTgt.Name
                    : instSeqTgt.Name);

            ForgetBindingFacts(instSeqTgt.Name);
            for (int k = 0; k < instSeqList.Elements.Count; k++)
                VisitStatement(new AssignStmt(
                    new VariableExpr(instSeqTgt.Name + "__" + k), instSeqList.Elements[k]));

            arraySizes[instSeqKey] = instSeqList.Elements.Count;
            bufferLogicalLen[instSeqKey] = instSeqList.Elements.Count;
            arrayElemTypes[instSeqKey] = DataType.UINT8;
            return;
        }

        // `pins = [11, 12, 13]` / `(11, 12, 13)`: remember the elements against the name so a
        // later `for p in pins:` unrolls, which is what the same literal written inline at the
        // `for` already does. Only short, all-constant sequences qualify -- past that the loop
        // is better off as a loop, and a non-constant element has no compile-time value to bind.
        if (stmt.Target is VariableExpr seqTgt && stmt.Value is ListExpr or TupleExpr)
        {
            var seqElements = stmt.Value is ListExpr sl ? sl.Elements : ((TupleExpr)stmt.Value).Elements;
            string seqKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + seqTgt.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + seqTgt.Name : seqTgt.Name);

            // A rebinding sweeps the name's stale binding facts once the elements have
            // folded (`x = [x, 1]` folded against the OLD binding above), before the
            // fresh sequence marks land on the empty record.
            ForgetBindingFacts(seqTgt.Name);

            // The one place the tuple-ness of the name exists (#299). Recorded for BOTH lengths,
            // before the unroll-limit test below splits them, because the two paths differ only
            // in how the elements are stored and not in what the name is.
            NoteSequenceMutability(seqKey, seqTgt.Name, isTuple: stmt.Value is TupleExpr);

            // `x = []` is a definite-value write: the noneValued record a prior
            // `x = None` left has to clear for ANY name -- the list paths below
            // all return early, so EmitScalarVarAssign's clear never sees this
            // assignment (`received = None` then `received = []` in
            // `_read_pulses_non_blocking` returned the built list with a
            // constant None tag). A name that is also optional-capable gets the
            // member-0 tag emitted alongside the payload.
            noneValuedNames.Remove(seqKey);
            if (IsOptionalCapableName(seqKey, seqTgt.Name))
                EmitOptionalTagWrite(new Variable(seqKey, DataType.GC_REF),
                    stmt.Value, new Constant(0));

            // A module-level list is a global, spelled the way every other path names it --
            // the same remap EmitListAnnAssign applies. The scan files the pending entry
            // under this key too, so the gate and the emit must ask for it by the same name.
            string promoKey = seqKey;
            if (!string.IsNullOrEmpty(currentFunction)
                && string.IsNullOrEmpty(currentInlinePrefix)
                && (currentFunction == "main" || currentFunctionGlobals.Contains(seqTgt.Name))
                && mutableGlobals.ContainsKey(currentModulePrefix + seqTgt.Name))
                promoKey = currentModulePrefix + seqTgt.Name;
            // A literal the function appends to is not a compile-time sequence even when
            // every element is a constant: its length changes at run time.
            bool appendedLiteral = stmt.Value is ListExpr && promotableEmptyLists.Contains(promoKey);

            if (seqElements.Count is > 0 and <= ConstSequenceUnrollLimit
                && !appendedLiteral
                && seqElements.All(e => TryFoldConstElement(e, out _)))
            {
                // Names bound to constants fold to their literal so every consumer of the
                // sequence (membership, unrolled for, indexing) sees a number and not a
                // spelling that only resolves in the module that wrote it. The fold runs
                // against the OLD binding (`x = [x, 1]` keeps the tuple's snapshot
                // semantics), then the binding sweep runs before the new fact lands.
                var foldedSeqElements = seqElements
                    .Select(e => TryFoldConstElement(e, out int v)
                        ? (Expression)new IntegerLiteral(v) { Line = e.Line }
                        : e)
                    .ToList();
                constSequenceBindings[seqKey] = foldedSeqElements;

                // A tuple has no run-time value on this target, so evaluating the right-hand
                // side would reject the program ("tuples are not supported as runtime
                // values"). The binding IS the whole meaning of the statement: record it and
                // emit nothing, the way a dict or set literal binding does.
                if (stmt.Value is TupleExpr) return;
            }
            else
            {
                constSequenceBindings.Remove(seqKey);

                // `x = []` in a function that later calls x.append(...): the program
                // wants a runtime heap list, and the element type is knowable only at
                // the first append. Emit the empty object now -- count 0, capacity 0,
                // no payload -- and leave the element type pending; the append learns
                // it and the grow path sizes the real buffer. A `x = []` nothing
                // mutates stays the compile-time sequence it always was.
                if (appendedLiteral && seqElements.Count == 0)
                {
                    string listKey = promoKey;
                    if (listKey != seqKey)
                        mutableGlobals[listKey] = DataType.GC_REF;

                    listVarElemTypes[listKey] = DataType.UNKNOWN;
                    variableTypes[listKey] = DataType.GC_REF;
                    promotedEmptyLists.Add(listKey);

                    Temporary emptyPtr = MakeTemp(DataType.GC_REF);
                    Emit(new GcAlloc(new Constant(2), emptyPtr));

                    // gc_alloc returns 0 on OOM; the header stores below write through the
                    // pointer unchecked, so a null result would land count/capacity at
                    // address 0x0000 -- the register file (R0/R1) on AVR, SPH included.
                    // Every other GcAlloc call site in this generator checks this already
                    // (list append/slice/concat/comprehension/[x]*n/literal); this one and
                    // the annotated-literal one below (EmitListAnnAssign) did not.
                    Val emptyPtrU16Chk = emptyPtr with { Type = DataType.UINT16 };
                    Temporary emptyAllocOk = MakeTemp(DataType.UINT8);
                    Emit(new Binary(BinaryOp.NotEqual, emptyPtrU16Chk, new Constant(0), emptyAllocOk));
                    string emptyAllocOkLabel = MakeLabel();
                    Emit(new JumpIfNotZero(emptyAllocOk, emptyAllocOkLabel));
                    EmitRuntimeRaise("MemoryError", "empty list out of memory");
                    Emit(new Label(emptyAllocOkLabel));

                    EmitListStore(emptyPtr, 0, new Constant(0));
                    EmitListStore(emptyPtr, 1, new Constant(0));
                    Emit(new Copy(emptyPtr, new Variable(listKey, DataType.GC_REF)));
                    return;
                }

                // `value = [a, b, c]` that the function later appends to: the length is a
                // run-time fact, so the literal is a heap list whose element type the
                // elements give. An append of a wider value is refused at the append
                // (inferredLiteralLists) rather than stored in the elements' width.
                if (appendedLiteral)
                {
                    string listKey = promoKey;
                    if (listKey != seqKey)
                        mutableGlobals[listKey] = DataType.GC_REF;

                    Variable litVar = MaterializeSequenceLiteral(seqElements, null, stmt.Value);
                    listVarElemTypes[listKey] = listVarElemTypes[litVar.Name];
                    if (listInnerElemTypes.TryGetValue(litVar.Name, out var litInner))
                        listInnerElemTypes[listKey] = litInner;
                    PropagateListPair(listKey, litVar.Name);
                    variableTypes[listKey] = DataType.GC_REF;
                    inferredLiteralLists.Add(listKey);
                    Emit(new Copy(litVar, new Variable(listKey, DataType.GC_REF)));
                    return;
                }

                // `bins = [[pulses[0], 0]]`: an element that is itself a literal
                // cannot flatten into a `bins__0` slot -- a slot answers only a
                // compile-time index, and `bins[b]` behind a run-time `b` is a
                // real dereference. Materialize the whole literal as a heap
                // list of lists; the element type infers from the elements.
                if (seqElements.Any(e => e is ListExpr or TupleExpr))
                {
                    string listKey = seqKey;
                    if (!string.IsNullOrEmpty(currentFunction)
                        && string.IsNullOrEmpty(currentInlinePrefix)
                        && mutableGlobals.ContainsKey(currentModulePrefix + seqTgt.Name))
                    {
                        listKey = currentModulePrefix + seqTgt.Name;
                        mutableGlobals[listKey] = DataType.GC_REF;
                    }

                    Variable litVar = MaterializeSequenceLiteral(seqElements, null, stmt.Value);
                    listVarElemTypes[listKey] = listVarElemTypes[litVar.Name];
                    if (listInnerElemTypes.TryGetValue(litVar.Name, out var litInner))
                        listInnerElemTypes[listKey] = litInner;
                    PropagateListPair(listKey, litVar.Name);
                    variableTypes[listKey] = DataType.GC_REF;
                    Emit(new Copy(litVar, new Variable(listKey, DataType.GC_REF)));
                    return;
                }

                // `bufs = [buf]`: an element that is itself a buffer name falls
                // through every case above (it is not constant-foldable, this literal
                // is never appended to, and it is not a nested list/tuple) all the way
                // to the generic scalar path below, which copies each element's FIRST
                // BYTE into a `seqKey__0` slot instead of keeping the buffer's own
                // address -- `for b in bufs: head(b)` then passed that stray byte
                // where head() needed buf's address (CPython iterates the real
                // bytearray object). Refused by name instead of left to produce that
                // silently; aliasing each element the way a field or a plain copy
                // does (BindSequenceAlias) is the fix for a later round.
                foreach (var seqElem in seqElements)
                {
                    if (seqElem is not VariableExpr seqElemVe) continue;
                    string seqElemKey = ResolveNameKey(seqElemVe.Name);
                    if (arraySizes.ContainsKey(seqElemKey) || bytearrayParams.Contains(seqElemKey))
                        throw UserError(
                            $"'{seqTgt.Name}' holds '{seqElemVe.Name}', a buffer, as one of its "
                            + "elements -- a list/tuple literal has no lowering yet for an "
                            + "element that is itself a bytearray/bytes/fixed array (it would "
                            + "need each slot to alias that element's own address, the way a "
                            + "field or a plain copy already does, instead of copying its first "
                            + "byte). Keep the buffers in separate names, or index them without "
                            + "going through this list.", stmt.Value);
                }
            }
        }

        // `y = tuple(x)` / `y = list(x)`: the copy-ctor builtin emits the fresh
        // heap object for the value; what remains here is the NAME's mutability
        // -- the same bookkeeping a tuple literal gets, so `y[i] = v` on a
        // tuple-bound name meets the refusal IsTupleBound exists for.
        // No ForgetBindingFacts here: the argument still has to evaluate against
        // the OLD binding (`x = list(unpack(bytes(x)))`), and the binding path
        // below sweeps the name after that evaluation. The tuple mark this
        // records survives that sweep through keepTupleMark.
        if (stmt.Target is VariableExpr ctorTgt
            && stmt.Value is CallExpr { Callee: VariableExpr { Name: "tuple" or "list" } } ctorCall
            && ctorCall.Args.Count == 1)
        {
            string ctorKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + ctorTgt.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + ctorTgt.Name : ctorTgt.Name);
            NoteSequenceMutability(ctorKey, ctorTgt.Name,
                isTuple: ((VariableExpr)ctorCall.Callee).Name == "tuple");
        }

        // `order = range(2, 0, -1)` and `order = reversed(order)`: a compile-time sequence under
        // a name (#363). A range has no run-time value, so the binding IS the whole meaning of
        // the statement -- the same shape as the tuple literal above, and the reason both emit
        // nothing. Refused before this, the two lines were reported as "range() is not a value"
        // on a program whose only use of the name is the `for` the message asks for.
        if (stmt.Target is VariableExpr rngTgt && ConstSequenceFromRange(stmt.Value) is { } rngElems)
        {
            string rngKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + rngTgt.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + rngTgt.Name : rngTgt.Name);

            // Past the unroll limit the elements would become that many loop iterations, which
            // is the reason the limit exists. Such a name falls through and keeps the refusal.
            if (rngElems.Count > 0 && rngElems.Count <= ConstSequenceUnrollLimit)
            {
                ForgetBindingFacts(rngTgt.Name);
                NoteSequenceMutability(rngKey, rngTgt.Name, isTuple: false);
                constSequenceBindings[rngKey] = rngElems;
                rangeBoundSequences.Add(rngKey);
                return;
            }
        }

        // `d = {...}` binds a compile-time lookup table (dict) or membership set: register
        // the literal AST against the name; nothing runs at runtime.
        if (stmt.Target is VariableExpr dsTgt && stmt.Value is DictExpr or SetExpr)
        {
            RegisterDictSetBinding(dsTgt.Name, stmt.Value);
            return;
        }

        // Unannotated `name = bytearray(N)` / `= bytearray([...])`: MicroPython declares
        // buffers without an annotation. Route through the VarDecl path so the fixed
        // buffer is laid out instead of evaluating bytearray() as a runtime call.
        if (stmt.Target is VariableExpr baTgt
            && stmt.Value is CallExpr { Callee: VariableExpr { Name: "bytearray" } })
        {
            VisitVarDecl(new VarDecl(baTgt.Name, "bytearray", stmt.Value) { Line = stmt.Line });
            return;
        }

        // `name = struct.pack(fmt, v...)`: a fixed bytearray of calcsize bytes with the
        // fields stored into it -- pack_into's writes onto a fresh name, which is all a
        // heap-free `pack` can mean (seesaw: `cmd = struct.pack(">I", pins)`).
        if (stmt.Target is VariableExpr packTgt
            && stmt.Value is CallExpr packCall && IsStructCall(packCall, "pack"))
        {
            EmitStructPackToName(packTgt.Name, packCall, stmt.Line, stmt.Column);
            return;
        }

        // Unannotated `name = array.array(typecode[, initializer])`: the same MicroPython
        // shape as the bytearray case above, mapped onto the heap-bounded list[T] the
        // compiler already has, with T decided by the typecode.
        if (stmt.Target is VariableExpr arrTgt
            && stmt.Value is CallExpr { Callee: MemberAccessExpr { Object: VariableExpr { Name: "array" }, Member: "array" } } arrCall)
        {
            string elemTypeName = ArrayTypecodeToTypeName(arrCall);
            Expression ctorArg = arrCall.Args.Count > 1 ? arrCall.Args[1] : new CallExpr(new VariableExpr("list"), new List<Expression>());
            VisitAnnAssign(new AnnAssign(arrTgt.Name, $"list[{elemTypeName}]", ctorArg) { Line = stmt.Line });
            return;
        }

        // Mutating a dict-literal binding (`d[k] = v`) has no runtime structure to write to.
        if (stmt.Target is IndexExpr { Target: VariableExpr mutVe }
            && TryGetDictBinding(mutVe.Name, out _))
            throw UserError(
                $"'{mutVe.Name}' is a compile-time dict literal (read-only lookup table). " +
                "For a mutable dict use pymcu.collections.FixedDict(capacity) -- fixed " +
                "footprint, no heap.", mutVe);

        // A65: when `c = a OP b` invokes an operator dunder that returns a SLOT-class instance,
        // the result is built as a Model-A (flattened) instance, so a later method call on c
        // passes the fields where a self pointer is expected. Remember the target/class so that,
        // after the construction, c is materialized into a real slot (see end of VisitAssign).
        string slotMatName = "";    // unqualified target name
        string slotMatCls = "";     // slot class of the result

        // RFC 0001 Model B (SRAM slot): `s = MultiFieldZCA(a, b)`. Box the instance into a
        // fixed SRAM slot and store each field at its offset. Handled as a self-contained
        // path (early return) so it never touches the virtual-constructor machinery.
        if (stmt.Target is VariableExpr slotTgt && stmt.Value is CallExpr slotCall
            && slotCall.Callee is VariableExpr slotCallee
            && slotClasses.Contains(ResolveCallee(slotCallee.Name)))
        {
            string slotCls = ResolveCallee(slotCallee.Name);
            if (classInitCallsSuper.Contains(slotCls))
            {
                // The ctor delegates to super().__init__(): the positional slot fill can't see a
                // base-set field (it has no param of this class). Run the real __init__ via the
                // normal (flattened) constructor machinery -- where super expansion works -- then
                // materialize the resulting fields into the slot (see the slotMat hook below).
                slotMatName = slotTgt.Name;
                slotMatCls = slotCls;
            }
            else
            {
                // The positional EmitSlotConstruction shortcut only fills fields that
                // are initialised directly from a constructor parameter (self.x = p).
                // If any field is a constant or a computed expression (self.y = 100000,
                // self.z = a + b), run the REAL __init__ via the flattened machinery and
                // materialize the fields into the slot, so they get their actual values.
                bool allFromParam = classFieldLayout.TryGetValue(slotCls, out var slotLay)
                    && slotLay.Count > 0
                    && slotLay.All(f => !string.IsNullOrEmpty(f.SourceParam));
                if (allFromParam)
                {
                    EmitSlotConstruction(slotTgt, slotCls, slotCall.Args);
                    return;
                }
                slotMatName = slotTgt.Name;
                slotMatCls = slotCls;
            }
        }

        // RFC 0001 Model B (sret): `s = make(args)` where make is a non-@inline factory
        // returning a MULTI-field (slot) ZCA. The caller allocates the slot, passes its address
        // as the hidden __self pointer, and tracks s as a slot instance. (Single-field factories
        // return a register handle instead -- handled in the factory block below.)
        if (stmt.Target is VariableExpr sfTgt && stmt.Value is CallExpr sfCall
            && sfCall.Callee is VariableExpr sfCallee)
        {
            string sfFn = ResolveCallee(sfCallee.Name);
            if (functionReturnTypes.TryGetValue(sfFn, out var sfRt) && sfRt != null
                && slotClasses.Contains(sfRt) && !inlineFunctions.ContainsKey(sfFn))
            {
                EmitSlotFactoryCall(sfTgt, sfFn, sfRt, sfCall.Args);
                return;
            }
        }

        // RFC 0001 Model B (Class[N]): `arr[i] = C(args)` constructs into element i of an
        // instance array -- store each field at i*stride + offset. Constant index uses a flat
        // ArrayStore; a runtime index computes the element address and stores through it.
        if (stmt.Target is IndexExpr ciTgt && ciTgt.Target is VariableExpr ciArr
            && stmt.Value is CallExpr ciCall && ciCall.Callee is VariableExpr ciCallee)
        {
            string ciQ = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + ciArr.Name
                : (string.IsNullOrEmpty(currentFunction) ? ciArr.Name : currentFunction + "." + ciArr.Name);
            if (!instanceArrayClass.ContainsKey(ciQ) && instanceArrayClass.ContainsKey(ciArr.Name)) ciQ = ciArr.Name;
            if (instanceArrayClass.TryGetValue(ciQ, out var ciCls)
                && ResolveCallee(ciCallee.Name) == ciCls)
            {
                EmitInstanceArrayStore(ciQ, ciCls, ciTgt.Index, ciCall.Args);
                return;
            }
        }

        // `b = a[lo:hi]` with no array annotation: infer `b` as a fixed-size array of the slice's
        // length and copy its elements (Python needs no annotation). Without this the slice built
        // element temps that were never bound to `b`, so a later `b[i]` silently read 0.
        if (stmt.Target is VariableExpr sliceTgt
            && stmt.Value is IndexExpr { Index: SliceExpr sliceIdx, Target: VariableExpr sliceSrc })
        {
            // A grid row window has no storage of its own -- refuse before the
            // slice copies a span of the flat array into a real one.
            if (ResolveGridKey(sliceSrc) != null)
                throw UserError(
                    "a 2-D grid cannot be sliced -- g[a:b] would have to be a window of " +
                    "rows, and rows are views, not values. Write the loop.", sliceIdx);
            if (TryEmitInferredSliceArray(sliceTgt, sliceSrc, sliceIdx))
                return;
        }

        // `first_row = cells[0][:]` / `old_row = cells[y][:]`: a real copy of a 2-D
        // grid's row, the row-shaped sibling of the slice-copy just above. A Python
        // list slice is a fresh list, never a view -- the row itself has no storage
        // to alias, so the fix is a copy, not a refusal.
        if (stmt.Target is VariableExpr rowSliceTgt
            && stmt.Value is IndexExpr { Index: SliceExpr rowSliceIdx, Target: IndexExpr rowSliceSrc }
            && ResolveGridKey(rowSliceSrc.Target) is { } rowSliceGridKey
            && rowSliceSrc.Index is not SliceExpr and not TupleExpr
            && TryEmitInferredRowSliceArray(rowSliceTgt, rowSliceGridKey, rowSliceSrc.Index, rowSliceIdx))
            return;

        if (stmt.Target is IndexExpr indexExpr) { EmitIndexAssign(stmt, indexExpr); return; }

        // `cls.string = {}` inside a @classmethod: a dict/set literal is not a value.
        if (stmt.Target is MemberAccessExpr clsTableMem
            && stmt.Value is DictExpr or SetExpr
            && ClassNameOf(clsTableMem.Object) is { })
        {
            EmitMemberAssign(stmt, clsTableMem, new NoneVal());
            return;
        }

        string? ctorTaggedKey = null;
        if (stmt.Target is VariableExpr varExprCtor) { ctorTaggedKey = EmitConstructorTargetSetup(stmt, varExprCtor); }

        if (!string.IsNullOrEmpty(pendingConstructorTarget))
        {
        }
        else if (stmt.Target is VariableExpr varExprBin)
        {
            if (stmt.Value is BinaryExpr binExpr)
            {
                // The left operand's class, found either under a bound name (`a + b`) or,
                // for `Num(2) + Num(5)` (#395), by asking what the construction itself
                // builds -- there is no bound name to look an instance class up under
                // before a freshly constructed operand even exists. Without this second
                // form, the dunder dispatch in VisitBinary ran and constructed a correct
                // Num(7) under its own anonymous anchor, but nothing here told it to build
                // directly into `c`'s own storage instead, so `c.v` read a name (`c_v`)
                // nothing had ever written.
                string? cls = null;
                if (binExpr.Left is VariableExpr lhsVar)
                {
                    string lhsQ = !string.IsNullOrEmpty(currentInlinePrefix)
                        ? currentInlinePrefix + lhsVar.Name
                        : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + lhsVar.Name : lhsVar.Name);
                    instanceClasses.TryGetValue(lhsQ, out cls);
                }
                else if (binExpr.Left is CallExpr lhsCtorCall)
                {
                    cls = ConstructedClassKey(lhsCtorCall);
                }
                {
                    if (!string.IsNullOrEmpty(cls))
                    {
                        string dunder = binExpr.Op switch
                        {
                            Frontend.BinaryOp.Add => "__add__",
                            Frontend.BinaryOp.Sub => "__sub__",
                            Frontend.BinaryOp.Mul => "__mul__",
                            Frontend.BinaryOp.Div => "__truediv__",
                            Frontend.BinaryOp.Pow => "__pow__",
                            Frontend.BinaryOp.FloorDiv => "__floordiv__",
                            Frontend.BinaryOp.Mod => "__mod__",
                            Frontend.BinaryOp.BitAnd => "__and__",
                            Frontend.BinaryOp.BitOr => "__or__",
                            Frontend.BinaryOp.BitXor => "__xor__",
                            Frontend.BinaryOp.LShift => "__lshift__",
                            Frontend.BinaryOp.RShift => "__rshift__",
                            _ => ""
                        };
                        if (!string.IsNullOrEmpty(dunder))
                        {
                            var funcKey = cls + "_" + dunder;
                            if (inlineFunctions.TryGetValue(funcKey, out var dfunc))
                            {
                                var returnsCtor = false;
                                if (dfunc?.Body.Statements != null)
                                    foreach (var bs in TypeInference.WalkStatements(dfunc.Body.Statements))
                                    {
                                        if (bs is not ReturnStmt ret || ret.Value is not CallExpr rc ||
                                            rc.Callee is not VariableExpr rv) continue;
                                        var resolved = ResolveCallee(rv.Name);
                                        if (inlineFunctions.ContainsKey(resolved + "___init__") ||
                                            overloadedFunctions.Contains(resolved + "___init__"))
                                            returnsCtor = true;
                                    }

                                if (returnsCtor)
                                {
                                    var qualifiedName = !string.IsNullOrEmpty(currentInlinePrefix)
                                        ? currentInlinePrefix + varExprBin.Name
                                        : (!string.IsNullOrEmpty(currentFunction)
                                            ? currentFunction + "." + varExprBin.Name
                                            : varExprBin.Name);
                    // Use the global name when the target is a module-level mutable global.
                                    if (!string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix))
                                    {
                                        string mutableGlobalKey = currentModulePrefix + varExprBin.Name;
                                        if (mutableGlobals.ContainsKey(mutableGlobalKey))
                                            qualifiedName = mutableGlobalKey;
                                    }
                                    instanceClasses[qualifiedName] = cls;
                                    pendingConstructorTarget = qualifiedName;
                                    virtualInstances.Add(qualifiedName);
                                    // A65: a slot class can't live as flattened Model-A fields and
                                    // still answer method calls (which pass a self pointer).
                                    // Materialize it into a slot after the construction.
                                    if (slotClasses.Contains(cls)) { slotMatName = varExprBin.Name; slotMatCls = cls; }
                                }
                            }
                        }
                    }
                }
            }
        }

        if (stmt.Target is MemberAccessExpr memExpr)
        {
            if (stmt.Value is CallExpr call)
            {
                if (call.Callee is VariableExpr calleeVar)
                {
                    // RFC 0008: `self._font = open(name, "rb")` -- the field is the
                    // handle's name, flattened the same way a constructor target is.
                    string resolvedClass = calleeVar.Name == "open"
                        && !functionParams.ContainsKey("open") && !inlineFunctions.ContainsKey("open")
                        ? RomfsClassMark : ResolveCallee(calleeVar.Name);
                    if (resolvedClass == RomfsClassMark ||
                        inlineFunctions.ContainsKey(resolvedClass + "___init__") ||
                        overloadedFunctions.Contains(resolvedClass + "___init__"))
                    {
                        var objVal = VisitExpression(memExpr.Object);
                        var baseName = objVal is Variable v ? v.Name : (objVal is Temporary t ? t.Name : "");
                        if (!string.IsNullOrEmpty(baseName))
                        {
                            while (baseName != null && variableAliases.TryGetValue(baseName, out var alias))
                                baseName = alias;
                            var flattenedName = baseName + "_" + memExpr.Member;
                            instanceClasses[flattenedName] = resolvedClass;
                            pendingConstructorTarget = flattenedName;
                            virtualInstances.Add(flattenedName);
                        }
                    }
                }
            }
        }

        if (stmt.Target is MemberAccessExpr memTarget
            && (propertySetters.Count > 0 || propertyGetters.Count > 0)
            && EmitPropertySetterAssign(stmt, memTarget)) return;

        if (stmt.Value is LambdaExpr lamRhs)
        {
            // `self.f = lambda: ...` binds the lambda to the FIELD, keyed by the
            // flattened field name so `self.f()` later expands it per-instance
            // (adafruit_debouncer's self.function). Same compile-time binding as
            // the local form -- and the free names it captured get snapshotted,
            // because the scope it was written in is gone at the call site.
            string? lamTgtKey = stmt.Target switch
            {
                VariableExpr ve => !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + ve.Name
                    : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + ve.Name : ve.Name),
                MemberAccessExpr lamMem => FlattenedCallableFieldKey(lamMem),
                _ => null,
            };
            if (lamTgtKey != null)
            {
                // One field, one callable -- a second write on the same
                // instance's field is the dispatch-table shape the local
                // binding already refuses.
                if (stmt.Target is MemberAccessExpr
                    && (lambdaVariableNames.TryGetValue(lamTgtKey, out var lamAlready)
                        || loopFunctionAliases.ContainsKey(lamTgtKey)))
                    throw UserError(
                        $"this field is already bound to a callable at compile time; " +
                        "binding it again makes a dispatch table, which needs a "
                        + "Callable array or funcref()", stmt.Target);
                pendingLambdaKey = "";
                VisitLambdaExpr(lamRhs);
                if (!string.IsNullOrEmpty(pendingLambdaKey))
                {
                    if (stmt.Target is VariableExpr lamTgtVe) ForgetBindingFacts(lamTgtVe.Name);
                    lambdaVariableNames[lamTgtKey] = pendingLambdaKey;
                    RecordLambdaCaptures(pendingLambdaKey, lamRhs);
                }
                pendingLambdaKey = "";
                return;
            }
        }

        // `self.f = fn` stores a callable on the instance. The field is
        // compile-time, so `self.f()` calls whatever this write bound -- the
        // same rule as the local form above: one field, one function.
        if (stmt.Target is MemberAccessExpr fnFieldTgt
            && stmt.Value is VariableExpr fnFieldSrc
            && DispatchMemberSlot(fnFieldTgt) == null
            && FlattenedCallableFieldKey(fnFieldTgt) is { } fnFieldKey)
        {
            // `Sensor.read = read` (#426): the receiver names the CLASS ITSELF, not an
            // instance -- attaching a function to a class after its body has already
            // closed. FlattenedCallableFieldKey makes no distinction between "self" (an
            // instance, the shape this whole check exists for) and a bare class name, so
            // this silently registered a loopFunctionAliases entry nothing downstream
            // reads for an INSTANCE METHOD CALL (`s.read()` resolves through the
            // compile-time-mangled Class_method dispatch, never through this field-alias
            // table) and returned, leaving the later call to fail on the undefined
            // `Sensor_read` with no explanation of why.
            if (fnFieldTgt.Object is VariableExpr fnFieldClsVe && classNames.Contains(fnFieldClsVe.Name))
                throw UserError(
                    $"'{fnFieldClsVe.Name}.{fnFieldTgt.Member} = ...' attaches a function to the "
                    + "class after its body has already closed. PyMCU resolves every method call "
                    + "directly, at compile time, to the class body's own methods -- there is no "
                    + $"dynamic dispatch through a function attached this way. Write "
                    + $"'{fnFieldTgt.Member}' as a method inside 'class {fnFieldClsVe.Name}:' "
                    + "instead.",
                    stmt);

            // The source resolves under the same qualifications the read side
            // uses: inline prefix, enclosing function, bare -- and a Callable
            // param forwarded through super() is filed in loopFunctionAliases,
            // which the storage-key resolver does not consult.
            string? fnFieldFn = null;
            string? fnFieldLam = null;
            foreach (var cand in new[]
            {
                string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + fnFieldSrc.Name,
                string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + fnFieldSrc.Name,
                fnFieldSrc.Name,
                ResolveNameKey(fnFieldSrc.Name),
            })
            {
                if (cand == null) continue;
                if (loopFunctionAliases.TryGetValue(cand, out var lf)) { fnFieldFn = lf; break; }
                if (lambdaVariableNames.TryGetValue(cand, out var ll)) { fnFieldLam = ll; break; }
                // A name bound to a compile-time VALUE in this scope shadows
                // any function it would resolve to -- `self._n =
                // number_of_shift_registers` stores the parameter's int, not
                // the same-named property getter ResolveCallee would find
                // (adafruit_74hc595). Runtime-slot maps (variableTypes et al.)
                // cannot disqualify: a Callable param lives in them too.
                // boundNames can: it marks every `x = ...` binding in the
                // scope, which is how `auto_write = self._auto_write` inside
                // Seg14x4._number lands -- the snapshot files no value-map
                // entry once the field write kills its alias, but the name is
                // still a local value, so `self._auto_write = auto_write`
                // stores it rather than binding the field to the auto_write
                // property setter. A bound name that still resolves to a
                // function (`x = obj.method` aliased through variableAliases)
                // keeps the callable path.
                var behind = FunctionNameBehind(cand);
                if (constantVariables.ContainsKey(cand) || strConstantVariables.ContainsKey(cand)
                    || floatConstantVariables.ContainsKey(cand) || constantAddressVariables.ContainsKey(cand)
                    || (behind == null && boundNames.Contains(cand)))
                    break;
                if (behind is { } bf) { fnFieldFn = bf; break; }
            }
            if (fnFieldFn != null || fnFieldLam != null)
            {
                // One field, one callable -- same rule as the local binding.
                if ((lambdaVariableNames.TryGetValue(fnFieldKey, out var fAlready)
                     && fAlready != fnFieldLam)
                    || (loopFunctionAliases.TryGetValue(fnFieldKey, out var ffAlready)
                        && ffAlready != fnFieldFn))
                    throw UserError(
                        "this field is already bound to a callable at compile time; " +
                        "binding it again makes a dispatch table, which needs a "
                        + "Callable array or funcref()", fnFieldTgt);
                if (fnFieldFn != null) loopFunctionAliases[fnFieldKey] = fnFieldFn;
                else lambdaVariableNames[fnFieldKey] = fnFieldLam!;
                return;
            }
        }

        // `self.f = obj.method` stores a BOUND METHOD on the instance
        // (adafruit_onewire's `self._readbit = self._ow.read_bit` -- caching the
        // lookup so the hot loop calls it without the member hop). The pair
        // (receiver, method) is compile-time, so `self.f(args)` re-emits the
        // recorded `obj.method(args)` and the generic member-call path resolves
        // it, outlined or inline. Without this the member fell to
        // EmitMemberAssign, which stored a meaningless scalar, and the later
        // call died as "undefined function '<Class>__<field>'" -- a message
        // that reads as a missing import.
        if (stmt.Target is MemberAccessExpr bmTgt
            && stmt.Value is MemberAccessExpr bmRhs
            && FlattenedCallableFieldKey(bmTgt) is { } bmFieldKey
            && BoundMethodBehind(bmRhs) is { } bm)
        {
            if (lambdaVariableNames.ContainsKey(bmFieldKey)
                || loopFunctionAliases.ContainsKey(bmFieldKey)
                || (boundMethodFields.TryGetValue(bmFieldKey, out var bmAlready)
                    && (bmAlready.Fn != bm.Fn || bmAlready.Recv != bm.Recv)))
                throw UserError(
                    "this field is already bound to a callable at compile time; " +
                    "binding it again makes a dispatch table, which needs a "
                    + "Callable array or funcref()", bmTgt);
            boundMethodFields[bmFieldKey] = bm;
            return;
        }

        // Untyped assignment of a list / list-comprehension to a name, e.g.
        //   outs = [digitalio.DigitalInOut(p) for p in (board.D5, board.D6, board.D7)]
        // The compile-time-unrolled array path (slots name__k + instanceClasses for ZCA
        // elements) is normally reached only through an annotated target; handle the plain
        // form here so CircuitPython-style code compiles.
        //
        // A TUPLE right-hand side arrives here too. Up to ConstSequenceUnrollLimit constant
        // elements the binding above already claimed it (the `for` unrolls and nothing is
        // stored), but past that limit a LIST fell through to this path and became a real
        // array while a tuple fell through to the expression visitor and was refused as a
        // runtime value -- so `DUTIES = (256, 383, ...)` with ten elements did not compile
        // and `DUTIES = [256, 383, ...]` did. Immutability is a Python-level property of the
        // name, not of the storage: the elements go into the same array either way, which is
        // already what a short tuple's binding does one screen up.
        if (stmt.Target is VariableExpr listTarget)
        {
            // `coeff = list(struct.unpack(fmt, bytes(buf)))`, `t = struct.unpack(fmt, buf)`
            // and `xs = list(arr)`: a compile-time sequence of reads stored into element
            // slots, each keeping its field width and sign (#361).
            if (TryStructUnpackSeq(stmt.Value, out var unpackElems, out var unpackTypes)
                && TryVisitCtListAssign(listTarget, unpackElems, unpackTypes,
                    keepTupleMark: stmt.Value is not CallExpr
                        { Callee: VariableExpr { Name: "list" } })) return;

            // `g = [[v]*W for _ in range(H)]` / `g = [bytearray(W) for _ in
            // range(H)]`: a compile-time 2-D grid, lowered to ONE flat array of
            // W*H elements. `g[y][x]` is `g[y*W + x]` -- the same arithmetic the
            // hand-flattened spelling emits.
            if (stmt.Value is ListCompExpr gridComp && IsGridComprehension(gridComp))
            {
                EmitLocalGridInit(listTarget.Name, gridComp, listTarget);
                return;
            }

            List<Expression>? elemExprs = stmt.Value switch
            {
                ListExpr le => le.Elements,
                TupleExpr te => te.Elements,
                ListCompExpr lc => ExpandCtListComp(lc),
                _ => null
            };
            if (elemExprs == null && TryExpandRepeatedList(stmt.Value, out var repeated))
            {
                // `[None] * 18` / `[0] * n`: a scratch array filled by a later runtime
                // index (adafruit_dps310's coeffs, adafruit_pca9685's channel cache).
                // The repeat is the size; SRAM so a `for i in range(n)` store lands.
                string repKey = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + listTarget.Name
                    : (!string.IsNullOrEmpty(currentFunction)
                        ? currentFunction + "." + listTarget.Name : listTarget.Name);
                arraysWithVariableIndex.Add(repKey);
                elemExprs = repeated;
            }
            if (elemExprs != null && TryVisitCtListAssign(listTarget, elemExprs,
                keepTupleMark: stmt.Value is TupleExpr, isBytes: stmt.Value is ListExpr { IsBytes: true })) return;

            // `[e for v in xs if c]` over a runtime heap list, or `[e] * n`
            // with a runtime count: no compile-time element list exists, but a
            // heap list needs no fixed size -- each emits a counted loop that
            // fills a fresh object.
            Variable? rtSeq = stmt.Value switch
            {
                ListCompExpr rtComp => TryEmitRuntimeListComp(rtComp),
                BinaryExpr { Op: Frontend.BinaryOp.Mul } rtMul => TryEmitRuntimeListRepeat(rtMul),
                _ => null,
            };
            if (rtSeq is { } compRes)
            {
                // A rebind of a module-level global lands on the global slot,
                // exactly like EmitScalarVarAssign's mutableGlobals branch --
                // qualifying it as `main.x` mints a phantom second slot, and a
                // later `other = x` reads the stale global while `x[i]` reads
                // the phantom (decode_bits filtered `even_bins` that way).
                string compGlobalName = currentModulePrefix + listTarget.Name;
                string compKey;
                if (string.IsNullOrEmpty(currentInlinePrefix)
                    && AtModuleLevelScope
                    && mutableGlobals.ContainsKey(compGlobalName))
                {
                    compKey = compGlobalName;
                    // The global's storage width lives in mutableGlobals:
                    // without this the slot is allocated one byte and the next
                    // global overlaps the pointer's high byte (outliers at +17
                    // collided with pulse_bins at +18 that way).
                    widenableGlobals.Remove(compGlobalName);
                    mutableGlobals[compGlobalName] = DataType.GC_REF;
                }
                else
                {
                    compKey = !string.IsNullOrEmpty(currentInlinePrefix)
                        ? currentInlinePrefix + listTarget.Name
                        : (!string.IsNullOrEmpty(currentFunction)
                            ? currentFunction + "." + listTarget.Name : listTarget.Name);
                }
                ForgetBindingFacts(listTarget.Name);
                variableTypes[compKey] = DataType.GC_REF;
                listVarElemTypes[compKey] = listVarElemTypes[compRes.Name];
                if (listInnerElemTypes.TryGetValue(compRes.Name, out var compInner))
                    listInnerElemTypes[compKey] = compInner;
                PropagateListPair(compKey, compRes.Name);
                Emit(new Copy(compRes, new Variable(compKey, DataType.GC_REF)));
                return;
            }
        }

        // `pattern = self.digits[num]`: a row of a rectangular dict. A constant key folds to
        // the row's values; a run-time key binds a ROW VIEW, which is the flash table, the row
        // width and the run-time row index, because seven bytes have nothing to be held in.
        if (stmt.Target is VariableExpr rowTgt && stmt.Value is IndexExpr rowIdx
            && TryGetDictFor(rowIdx.Target, out var rowDict)
            && DictKeyedRows(rowDict) is { } keyedRows)
        {
            string rowKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + rowTgt.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + rowTgt.Name : rowTgt.Name);
            string rowSource = rowIdx.Target is MemberAccessExpr rm ? rm.Member
                             : (rowIdx.Target is VariableExpr rv ? rv.Name : rowTgt.Name);
            string rowCache = SequenceKeyOf(rowIdx.Target) ?? rowSource;
            Val rowKeyVal = VisitExpression(rowIdx.Index);
            ForgetBindingFacts(rowTgt.Name);
            rowViews.Remove(rowKey);
            constSequenceBindings.Remove(rowKey);

            if (rowKeyVal is Constant rowConst)
            {
                int at = keyedRows.FindIndex(r => r.Key == rowConst.Value);
                if (at < 0)
                    throw UserError(
                        $"KeyError: {DescribeDictKey(rowIdx.Index, rowConst)} is not a key of "
                        + "this dict literal (checked at compile time)", rowIdx.Index);
                constSequenceBindings[rowKey] =
                    keyedRows[at].Row.Select(v => (Expression)new IntegerLiteral(v)).ToList();
                return;
            }

            if (MaterialiseDictRows("dictrows:" + rowCache, rowSource,
                                    keyedRows.Select(r => r.Row).ToList()) is { } rowTable)
            {
                Val rowIndex = EmitDictRowIndex(keyedRows, rowCache, rowSource, rowKeyVal);
                rowViews[rowKey] = (rowTable, keyedRows[0].Row.Count, rowIndex);
                return;
            }
        }

        // `self._pins = pins` / `self._levels = levels`: a FIELD that holds a compile-time
        // sequence. The field is another name for the sequence, not a scalar: before this it
        // became one, and every `self._pins[0]` read the zero that nothing had written -- built
        // clean, ran wrong, which is the shape a driver taking a list of pins always has.
        if (stmt.Target is MemberAccessExpr { Object: VariableExpr } seqMem
            && MemberFlatKey(seqMem) is { } seqFieldKey)
        {
            // `self.cells = [[v]*W for _ in range(H)]` / `[bytearray(W) ...]`:
            // a grid FIELD -- one flat `<instance>_<member>` array of W*H
            // elements, exactly like `self.buf = bytearray(n)`.
            if (stmt.Value is ListCompExpr gridFieldComp && IsGridComprehension(gridFieldComp))
            {
                EmitMemberGridInit(seqMem, gridFieldComp);
                return;
            }

            string? seqSourceBase = null;
            if (stmt.Value is ListExpr seqFieldLit && IsInstanceSequenceLiteral(seqFieldLit))
                seqSourceBase = HoistInstanceSequence(seqFieldLit);
            else if (stmt.Value is ListCompExpr seqFieldComp && IsInstanceComprehension(seqFieldComp))
                seqSourceBase = HoistInstanceComprehension(seqFieldComp);
            else if (stmt.Value is not ListExpr
                     && TryResolveInstanceSequence(stmt.Value, out var seqBoundBase, out _))
                seqSourceBase = seqBoundBase;

            if (seqSourceBase != null)
            {
                BindSequenceAlias(seqFieldKey, seqSourceBase);
                return;
            }

            // `self.digits = {...}`: a dict or set literal kept in a FIELD. It is a
            // compile-time lookup table, and a driver keeps its table where it keeps
            // everything else. Bound to a name it already worked, read from a method
            // included; only the field turned it into a value position and refused it.
            if (stmt.Value is DictExpr fieldDict)
            {
                dictLiteralBindings[seqFieldKey] = fieldDict;
                setLiteralBindings.Remove(seqFieldKey);
                return;
            }
            if (stmt.Value is SetExpr fieldSet)
            {
                setLiteralBindings[seqFieldKey] = fieldSet;
                dictLiteralBindings.Remove(seqFieldKey);
                return;
            }

            // `self.pin_mapping = SAMD09_Pinmap`: the field holds a CLASS OBJECT, not an
            // instance. Its layout byte stores a tag -- the bound class's index in the
            // candidate list the scan recorded -- and a read like
            // `self.pin_mapping.analog_pins` resolves the attribute on each candidate and
            // selects on the tag. Every write to such a field must name a class known at
            // compile time; anything else is a located error, never a silent scalar.
            if (ClassObjectFieldOwner(seqMem) is { } coOwner
                && (classObjectFields.ContainsKey(coOwner + "|" + seqMem.Member)
                    || ClassObjectExprClass(stmt.Value) != null))
            {
                EmitClassObjectFieldStore(seqMem, seqFieldKey, stmt.Value, coOwner);
                return;
            }

            // `self._data = data`: a field handed a bytearray or a fixed array. It keeps the
            // storage it was given -- before this the address went into a scalar field and
            // `self._data[i]` was read as a bit index into that scalar.
            if (stmt.Value is VariableExpr seqArrVe)
            {
                // `self._post_brightness_buffer = buf` where `buf = bytearray(n)` arena-
                // allocated the line above (adafruit_pixelbuf): the field becomes another
                // name for the arena region, so `self.f[i]` lowers to arena.read8/write8
                // exactly like the direct `self.f = bytearray(n)` hook already arranges.
                // The field still takes the offset as its scalar value below --
                // TryResolveArenaBufferField's reads load the offset from it -- so this
                // only registers the name and falls through to the ordinary write.
                if (TryResolveArenaBuffer(seqArrVe.Name, out string arenaSrcQ))
                {
                    arenaBufferNames.Add(seqFieldKey);
                    if (arenaBufferLenVar.TryGetValue(arenaSrcQ, out var fieldLenVar))
                        arenaBufferLenVar[seqFieldKey] = fieldLenVar;
                }

                string seqArrSrc = ResolveNameKey(seqArrVe.Name);
                // The alias chain can end on a stale qualified name (`main.buf`) while the
                // scanner filed the storage under the bare module name (`buf`) -- the same
                // split #460 fixed at the declaration site. Only the qualified -> bare
                // direction is safe: the reverse (bare `levels` -> `main.levels`) can land on
                // a const-sequence size record that has no SRAM behind it, and binding the
                // field to that makes every subscript read zeros.
                if (!arraySizes.ContainsKey(seqArrSrc) && !bytearrayParams.Contains(seqArrSrc))
                {
                    int d = seqArrSrc.LastIndexOf('.');
                    if (d >= 0)
                    {
                        string seqArrBare = seqArrSrc[(d + 1)..];
                        if (arraySizes.ContainsKey(seqArrBare) || bytearrayParams.Contains(seqArrBare))
                            seqArrSrc = seqArrBare;
                    }
                }
                if (seqArrSrc != seqFieldKey
                    && (arraySizes.ContainsKey(seqArrSrc) || bytearrayParams.Contains(seqArrSrc))
                    && !instanceClasses.ContainsKey(seqArrSrc + "__0"))
                {
                    // BindArrayAlias: aliases the field to the buffer's real storage
                    // AND mirrors its size onto arraySizes[seqFieldKey] for len()'s
                    // sake. TryResolveArrayStorageKey now checks the alias before a
                    // bare arraySizes hit (see its own comment), so the mirrored size
                    // no longer shadows the alias the way it used to when passing the
                    // field on WHOLE (`head(box.buf)`) -- that used to stop at the
                    // field's own (arraySizes-mirrored but otherwise undeclared)
                    // flattened name instead of following through to the real bytes.
                    // BindSequenceAlias, not BindArrayAlias: see the comment on the
                    // plain-local-alias case above (around arrBindKey) for the exact
                    // reason -- a mirrored arraySizes[seqFieldKey] is read DIRECTLY by
                    // an earlier, alias-blind argument-marshaling branch.
                    BindSequenceAlias(seqFieldKey, seqArrSrc);
                    return;
                }
            }

            // A list of NUMBERS keeps its elements against the field, so a constant subscript
            // folds, `for v in self._levels` unrolls and `len()` answers -- the same three
            // things the name outside the class already answers.
            if (stmt.Value is not ListExpr && ResolveConstSequenceExpr(stmt.Value) is { } seqConstElems)
            {
                constSequenceBindings[seqFieldKey] = seqConstElems;
                variableAliases.Remove(seqFieldKey);
                return;
            }

            // `self._xs = arr[a:b]`: the read path already materialises a slice into a fixed
            // `__slice_N` array (a real copy, which is what a Python slice is), and the field
            // keeps it as a compile-time sequence of its element slots, so `self._xs[k]`
            // folds to one of them without an indexed load on unrolled storage (#361).
            if (stmt.Value is IndexExpr { Index: SliceExpr } fieldSlice)
            {
                Val sliceVal = VisitExpression(fieldSlice);
                if (sliceVal is Variable sliceArr
                    && arraySizes.TryGetValue(sliceArr.Name, out int sliceN))
                {
                    // A memoryview window is the original bytes. Binding it as a
                    // compile-time sequence would copy the slots and lose writes
                    // (ssd1306's FrameBuffer.buf).
                    if (arrayViewBase.ContainsKey(sliceArr.Name)
                        || arraysWithVariableIndex.Contains(sliceArr.Name))
                    {
                        BindArrayAlias(seqFieldKey, sliceArr.Name);
                        return;
                    }
                    constSequenceBindings[seqFieldKey] =
                        FixedArrayElementExprs(new VariableExpr(sliceArr.Name), sliceN);
                    variableAliases.Remove(seqFieldKey);
                    return;
                }
                throw UserError(
                    "a slice assigned to a field needs a named fixed-size array as its source",
                    fieldSlice);
            }
        }

        // `self.data = bytearray(N)` / `= bytearray([...])` / `= bytearray(b"...")` inside
        // __init__ (#392): the same call bound to a local already routes through VisitVarDecl
        // (see the `baTgt` case above), which lays out a fixed SRAM buffer instead of trying to
        // evaluate bytearray() as a runtime call. A field target reached the generic expression
        // visitor instead, which has no lowering for the bytearray() builtin and fell into the
        // "unsupported Python builtin" fallback -- the same diagnostic #380 reports for a call
        // argument, fired here because Assign.cs never routes a MemberAccessExpr target through
        // the bytearray-recognizing path at all. Only a compile-time-sized buffer is handled
        // here; a runtime-sized `bytearray(n)` is a different (arena-allocated) shape.
        if (stmt.Target is MemberAccessExpr baFieldTgt
            && stmt.Value is CallExpr { Callee: VariableExpr { Name: "bytearray" or "bytes" } } baFieldCall)
        {
            Expression? baFieldSizeSource = null;
            var baFieldInit = new List<int>();
            int baFieldCount = 0;

            if (((VariableExpr)baFieldCall.Callee).Name == "bytes")
            {
                // Same immutable spelling as the local-variable case above: refuses a
                // run-time size itself, naming bytearray.
                var bytesElems = TryBytesLiteralElements(baFieldCall);
                if (bytesElems != null)
                {
                    baFieldSizeSource = baFieldCall.Args.Count > 0 ? baFieldCall.Args[0] : baFieldCall;
                    baFieldCount = bytesElems.Count;
                    foreach (var e in bytesElems)
                        baFieldInit.Add(TryEvalElemConst(e, out int ev) ? ev : 0);
                }
            }
            else if (baFieldCall.Args.Count > 0)
            {
                var baArg0 = baFieldCall.Args[0];
                baFieldSizeSource = baArg0;
                if (baArg0 is ListExpr baList)
                {
                    baFieldCount = baList.Elements.Count;
                    foreach (var e in baList.Elements)
                        baFieldInit.Add(TryEvalElemConst(e, out int ev) ? ev : 0);
                }
                // Integer literal or any compile-time constant (bytearray(WINDOW)).
                else if (TryEvalElemConst(baArg0, out int baConstN))
                {
                    baFieldCount = baConstN;
                    baFieldInit.AddRange(Enumerable.Repeat(0, baFieldCount));
                }
                // `bytearray(self._n)` where _n is a field whose constant was recorded when
                // `self._n = <literal>` ran -- a constructor arg that folded at the call site
                // (adafruit_74hc595's `bytearray(self._number_of_shift_registers)`). The size
                // is every bit as compile-time as the literal spelling.
                else if (baArg0 is MemberAccessExpr baMc && baMc.Object is VariableExpr baMv
                    && constantVariables.TryGetValue(
                        ResolveNameKey(baMv.Name) + "_" + baMc.Member, out int baFieldN))
                {
                    baFieldCount = baFieldN;
                    baFieldInit.AddRange(Enumerable.Repeat(0, baFieldCount));
                }
            }

            // A compile-time-shaped size that does not fold (`self._n * len(self.devs)`
            // where `devs` is no sequence): name the operand that stopped the fold rather
            // than take the arena path, which would refuse inside a loop saying nothing
            // about WHY, or allocate a runtime-sized buffer the field never asked for.
            if (baFieldCount <= 0 && baFieldSizeSource != null
                && UnfoldableLenOperand(baFieldSizeSource) is { } badLenOperand)
                throw UserError(
                    "bytearray size: 'len(" + (DescribeOperand(badLenOperand) ?? "...") +
                    ")' does not fold -- '" + (DescribeOperand(badLenOperand) ?? "the operand") +
                    "' is not a compile-time sequence or a fixed array", badLenOperand);

            // docs/rfcs/0004-arena-allocator.md: `self.buf = bytearray(n)` with a runtime n,
            // once #392 (above) made the field-assignment form reach this bytearray-aware
            // code at all. Rewritten as a hidden local (which the once-rule-checked,
            // arena-allocating VarDecl path above already handles end to end) followed by an
            // ordinary field write of that local's value -- reusing the ENTIRE existing
            // scalar-field-assignment machinery instead of teaching this block its own
            // field-storage resolution. `self.buf` then holds the arena offset exactly the
            // way `self.off = buf` already did in the fixture this generalizes.
            if (baFieldCount <= 0 && baFieldSizeSource is not (null or ListExpr)
                && !TryEvalElemConst(baFieldSizeSource, out _))
            {
                string hiddenLocal = $"__arena_field_{arenaFieldTempId++}";
                VisitStatement(new VarDecl(hiddenLocal, "bytearray", baFieldCall) { Line = stmt.Line });
                // AnnotatedType = "uint16": the field holds an arena OFFSET (up to the
                // arena's size, which can exceed 255 on a part with more than 255 bytes of
                // SRAM), not a byte value -- without this the ZCA field-layout pass defaults
                // an unannotated field to uint8 from the assigned value's width.
                VisitStatement(new AssignStmt(baFieldTgt, new VariableExpr(hiddenLocal))
                    { Line = stmt.Line, AnnotatedType = "uint16" });

                // PyMCU#418: the field write above lands in EmitMemberAssign's flattened
                // "<object>_<member>" fallback variable, a SEPARATE name from hiddenLocal's
                // own arena-buffer registration -- so self.buf[i] / d.buf[i] fell through
                // to the generic bit-index path and silently compiled to a bit operation
                // instead of a byte access. Registered under the same flattened-name
                // computation EmitMemberAssign itself uses (Assign.cs, the
                // "flattenedName = baseName + '_' + member" fallback), so
                // TryResolveArenaBufferField (Expr.cs / Assign.cs / Call.cs) matches it.
                if (TryResolveArenaBuffer(hiddenLocal, out string hiddenQualified))
                {
                    Val fieldObjVal = VisitExpression(baFieldTgt.Object);
                    string fieldBase = fieldObjVal is Variable fov ? fov.Name
                                      : fieldObjVal is Temporary fot ? fot.Name : "";
                    while (!string.IsNullOrEmpty(fieldBase)
                           && variableAliases.TryGetValue(fieldBase, out var fieldAlias))
                        fieldBase = fieldAlias;
                    if (!string.IsNullOrEmpty(fieldBase))
                    {
                        string flattenedField = fieldBase + "_" + baFieldTgt.Member;
                        arenaBufferNames.Add(flattenedField);
                        if (arenaBufferLenVar.TryGetValue(hiddenQualified, out var lenVar))
                            arenaBufferLenVar[flattenedField] = lenVar;
                    }
                }
                return;
            }

            if (baFieldCount <= 0)
                throw UserError(
                    "bytearray: could not determine buffer size from initializer.",
                    baFieldSizeSource);

            EmitMemberArrayInit(baFieldTgt.Object, baFieldTgt.Member, DataType.UINT8,
                baFieldCount, baFieldInit, FormatMemberTarget(baFieldTgt));
            return;
        }

        // `self.buf = [0, 0, 0]` / `self.scale = (524288, ...)`: a list or tuple FIELD with
        // no annotation. A list reached the generic expression visitor and answered
        // "Unknown Expression type: ListExpr"; a tuple answered "tuples are not supported
        // as runtime values" -- true of a tuple used as a value, and not what this
        // statement does. Adafruit DPS310 writes the oversample table that way. The
        // literal carries the length, and the widest element carries the type, so the
        // field is the same fixed array that `self.buf: list[uint8] = [...]` declares.
        // Only all-constant literals qualify: a list of instances is a different shape
        // with its own path. A list whose size cannot be read still asks for the
        // annotation by name; a non-constant tuple falls through to the value refusal.
        // `ma.x = [..]` / `ma.x = (..)` names another module's global. The member-array path
        // below would mint a second array under the flattened name that the module never reads.
        if (stmt.Target is MemberAccessExpr { Object: VariableExpr listModVe } listModMem
            && stmt.Value is ListExpr or TupleExpr && IsModuleReference(listModVe.Name, listModMem.Member))
            throw UserError(
                $"'{listModVe.Name}.{listModMem.Member}' is a global of another module, and a list or tuple "
                + "cannot be stored into it from here: the module's own code reads storage typed by its own "
                + "assignments. Assign it inside the module that defines it.", stmt.Value);

        if (stmt.Target is MemberAccessExpr listMem && stmt.Value is ListExpr or TupleExpr)
        {
            var fieldElems = stmt.Value is ListExpr fieldList
                ? fieldList.Elements
                : ((TupleExpr)stmt.Value).Elements;

            // `registers.tuple_of_numbers = (0, 0x00FF)` where `tuple_of_numbers` is a
            // class attribute holding a Struct (adafruit_register): a data descriptor
            // takes precedence over instance storage, so the write IS
            // `__set__(obj, value)` and the tuple binds to its `value` parameter the
            // way any tuple argument binds. Only then is a tuple RHS field storage.
            if (fieldElems.Count > 0 && TryDescriptorSeqWrite(listMem, stmt.Value))
                return;

            if (fieldElems.Count > 0
                && fieldElems.All(e => TryEvalElemConst(e, out _))
                && ResolveMemberArrayName(listMem) is null)
            {
                var fieldVals = new List<int>();
                foreach (var e in fieldElems) { TryEvalElemConst(e, out int ev); fieldVals.Add(ev); }
                EmitMemberArrayInit(listMem.Object, listMem.Member,
                    WidestElemType(fieldVals), fieldVals.Count, fieldVals,
                    FormatMemberTarget(listMem));
                return;
            }

            // `self._pulses = []`, `self._xs = [a, b]` with run-time elements: the field holds a
            // growable heap list, as the same literal bound to a local does. The literal is
            // built into a hidden local that the empty-list promotion owns, and the field takes
            // that reference exactly like `self.f = xs` does for a list handed in.
            if (stmt.Value is ListExpr heapFieldLit
                && !heapFieldLit.Elements.Any(e => InstanceClassOfValueExpr(e) is not null))
            {
                string heapFieldTmp = $"__field_list_{arenaFieldTempId++}";
                promotableEmptyLists.Add(!string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + heapFieldTmp
                    : (!string.IsNullOrEmpty(currentFunction)
                        ? currentFunction + "." + heapFieldTmp : heapFieldTmp));
                VisitStatement(new AssignStmt(new VariableExpr(heapFieldTmp), heapFieldLit)
                    { Line = stmt.Line });
                VisitStatement(new AssignStmt(listMem, new VariableExpr(heapFieldTmp))
                    { Line = stmt.Line });
                return;
            }

            if (stmt.Value is ListExpr refusedList)
            {
                throw UserError(
                    $"a list literal assigned to '{FormatMemberTarget(listMem)}' needs a declared size. "
                    + $"Write `{FormatMemberTarget(listMem)}: uint8[{refusedList.Elements.Count}] = [...]` "
                    + "(or another element type), which reserves the storage in the instance and is "
                    + "indexable at run time.", listMem);
            }
        }

        // `self._channels = [None] * len(self)`: the same field array as `self.buf = [0, 0, ...]`,
        // with the length coming from the repeat rather than from writing the zeros out.
        if (stmt.Target is MemberAccessExpr repMem && TryExpandRepeatedList(stmt.Value, out var repFieldElems)
            && repFieldElems.Count > 0
            && repFieldElems.All(e => TryEvalElemConst(e, out _))
            && ResolveMemberArrayName(repMem) is null)
        {
            var repVals = new List<int>();
            foreach (var e in repFieldElems) { TryEvalElemConst(e, out int ev); repVals.Add(ev); }
            EmitMemberArrayInit(repMem.Object, repMem.Member,
                WidestElemType(repVals), repVals.Count, repVals,
                FormatMemberTarget(repMem));
            return;
        }

        // `framebuf.buf = [fill for i in range(len(framebuf.buf))]`: a list
        // comprehension as a VALUE is refused (no array to fill). Assigned to a
        // field that already is a fixed array, it fills that storage.
        // adafruit GS2HMSBFormat.fill writes this.
        if (stmt.Target is MemberAccessExpr lcMem && stmt.Value is ListCompExpr lcVal
            && TryEmitMemberListComp(lcMem, lcVal))
            return;

        // RFC 0008 bindings. A write to this name ends whatever it pointed at: a stale
        // view under a rebound name would answer a subscript with bytes the name no
        // longer stands for.
        if (SequenceKeyOf(stmt.Target) is { } romWKey)
            romfsViews.Remove(romWKey);

        // `hdr = f.read(2)` binds the view the read minted -- a window over the flash
        // blob, not a buffer of its own, so `hdr[i]` reads program memory.
        if (stmt.Value is CallExpr romReadAssign && TryRomfsReadCall(romReadAssign, out var romReadH))
        {
            if (SequenceKeyOf(stmt.Target) is { } romViewKey)
            {
                if (stmt.Target is VariableExpr romVTgt) ForgetBindingFacts(romVTgt.Name);
                romfsViews[romViewKey] = romfsViews[EmitRomfsReadView(romReadH, romReadAssign)];
                return;
            }
            throw UserError(
                "the result of f.read(n) must be bound to a name -- it is a view over the "
                + "embedded blob and has no storage of its own", stmt.Target);
        }

        // `st = os.stat(name)` / `names = os.listdir(dir)`: a compile-time sequence the
        // binding keeps, so `st[6]` and `names[i]` fold the way a literal tuple's do.
        if (stmt.Value is CallExpr romSeqAssign
            && (IsOsFsCall(romSeqAssign, "stat") || IsOsFsCall(romSeqAssign, "listdir"))
            && SequenceKeyOf(stmt.Target) is { } romSeqKey)
        {
            Val seqMark = IsOsFsCall(romSeqAssign, "stat")
                ? EmitOsStat(romSeqAssign) : EmitOsListdir(romSeqAssign);
            if (stmt.Target is VariableExpr romSeqTgt) ForgetBindingFacts(romSeqTgt.Name);
            string markName = ((Variable)seqMark).Name;
            constSequenceBindings[romSeqKey] = constSequenceBindings[markName];
            constSequenceBindings.Remove(markName);
            return;
        }

        // `t = f()` / `t = obj.prop` where the value is a multi-return call: ask
        // the expansion for the tuple's slots (the same sentinel `f()[k]` uses)
        // and, when they arrive, bind the name to materialised copies so it
        // indexes, measures and prints like the tuple CPython would have built.
        // A value that is not a tuple return simply leaves lastTupleResults
        // empty and takes the ordinary path below.
        Val value;
        if (stmt.Target is VariableExpr tupBindTgt
            && stmt.Value is CallExpr or MemberAccessExpr)
        {
            lastTupleResults = new List<string>();
            pendingTupleCount = -1;
            value = VisitExpression(stmt.Value);
            pendingTupleCount = 0;
            if (lastTupleResults.Count > 0)
            {
                ForgetBindingFacts(tupBindTgt.Name);
                BindNamedTuple(tupBindTgt.Name);
                return;
            }
        }
        else value = EvalOptionalCarry(stmt.Value);

        // `x = f()` where f inlined `return <its local buffer>`: the call's value is a
        // Variable naming that fixed slot. Bind `x` as another NAME for the same bytes --
        // a scalar copy of the name would write nothing -- and the alias makes `x[i]`,
        // `x[i] = v`, `len(x)` and `for` all answer the callee's storage.
        //
        // Through a SECOND inline hop the value arrives as the outer expansion's
        // ResultTemp instead -- `__getitem__`'s `return self._getitem(index)` copies the
        // inner buffer's name into a Temporary and aliases it there (neopixel's px[i]).
        // The alias entry is structural, so it survives; what the check below could not
        // see was that the Temporary's terminal IS the returned buffer, and `x[0]`
        // fell to a bit test on a slot the expansion never wrote.
        {
            string? retBufName = value switch
            {
                Variable rv2 => rv2.Name,
                Temporary rt2 => rt2.Name,
                _ => null,
            };
            if (retBufName != null) retBufName = FollowAliases(retBufName);
            // A bare `alias = buf` (stmt.Value itself a plain name, no call/slice/view
            // in between) is the plain-local-buffer-alias shape the block above this
            // one already owns, with the flat (non-"main."-qualified) array-name
            // convention a VIEW's own key does not need the same way: skip it here so
            // this block's own "main."-qualified bufKey -- which len()/arrayViewBase
            // for a memoryview slice or a twice-inlined buffer return DOES key off of
            // -- is not overwritten by a plain copy reaching the same condition below
            // through "value already is a Variable naming an array" rather than
            // through an actual call or slice.
            if (retBufName != null && arraySizes.ContainsKey(retBufName)
                && stmt.Target is VariableExpr bufTgt && stmt.Value is not VariableExpr)
            {
                ForgetBindingFacts(bufTgt.Name);
                string bufKey = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + bufTgt.Name
                    : (!string.IsNullOrEmpty(currentFunction)
                        ? currentFunction + "." + bufTgt.Name : bufTgt.Name);
                // A buffer born inside the callee's frame is one cell every call
                // shares: the target takes the bytes home, or `x = f(1); z = f(2)`
                // would make both names the same object. Storage that outlives the
                // call keeps the alias -- the object identity CPython gives it.
                if (lastCallReturnedBufferLocal)
                    EmitSequenceCopy(bufKey, retBufName);
                else
                {
                    BindSequenceAlias(bufKey, retBufName);
                    everAliasedToBuffer.Add(bufKey);
                }
                return;
            }
        }

        if (stmt.Target is VariableExpr varExpr) { EmitScalarVarAssign(stmt, varExpr, value, ctorTaggedKey, strStampedKeys, bufferScalarStamped); }
        else if (stmt.Target is MemberAccessExpr memExpr2) { EmitMemberAssign(stmt, memExpr2, value); }
        else if (stmt.Target is UnaryExpr unExpr && unExpr.Op == Frontend.UnaryOp.Deref)
        {
            Val ptr = VisitExpression(unExpr.Operand);
            Emit(new StoreIndirect(value, ptr, RuntimePtrElem(ptr)));
        }
        else throw UserError("Invalid assignment target", stmt.Target);

        if (!string.IsNullOrEmpty(slotMatName))
            MaterializeSlotFromFlattened(slotMatName, slotMatCls);
    }

    // A65: turn a slot-class instance that was built as Model-A flattened fields (the result of an
    // operator dunder, e.g. `c = a + b`) into a real SRAM slot: read each field at its current
    // (flattened) location, allocate the slot, store the fields, and register c as a slot instance
    // so method calls pass the slot pointer instead of the flattened fields. Reads happen first,
    // while the flattened alias is still in place.
    private void MaterializeSlotFromFlattened(string name, string cls)
    {
        if (!classFieldLayout.TryGetValue(cls, out var layout)) return;
        string qn = SlotInstanceKey(name);
        if (slotInstances.ContainsKey(qn)) return;   // already a slot

        // Snapshot current field values (flattened/aliased) before we repoint the instance.
        // A union field reads as a tagged val -- payload var plus its `$tag` -- and the
        // slot keeps both: payload at the payload width, then the tag byte beside it.
        var fieldVals = new List<(string Field, int Off, DataType Ty, int TagOff, Val V, Expression? Src)>();
        int off = 0;
        foreach (var (field, type, _) in layout)
        {
            DataType dt = SlotFieldPayloadType(cls, field, type);
            var fieldRead = new MemberAccessExpr(new VariableExpr(name), field);
            Val v = VisitExpression(fieldRead);
            bool un = IsUnionField(cls, field, out _);
            // A union field the flat storage still holds as None must be boxed as None: with no source
            // expression the value read as its payload member and the slot's tag said "number".
            fieldVals.Add((field, off, dt, un ? off + dt.SizeOf() : -1, v, un && IsNoneValued(fieldRead) ? fieldRead : null));
            off += dt.SizeOf() + (un ? 1 : 0);
        }

        int total = off;
        string slot = qn + "__slot";
        arraySizes[slot] = total;
        bufferLogicalLen[slot] = total;
        arrayElemTypes[slot] = DataType.UINT8;
        moduleSramArrays.Add(slot);

        // Repoint the instance to the slot BEFORE storing, so the stores (and later reads) resolve
        // through the slot rather than the now-stale flattened alias.
        variableAliases.Remove(qn);
        virtualInstances.Remove(qn);
        instanceClasses[qn] = cls;
        slotInstances[qn] = slot;

        foreach (var (ffield, foff, fty, ftag, fv, fsrc) in fieldVals)
        {
            if (ftag >= 0)
                EmitSlotUnionFieldStore(slot, false, foff, fty, ftag, cls, ffield,
                    fsrc, fv, total, byteWise: true);
            else
                EmitSlotFieldStore(slot, false, foff, fty, fv, total, byteWise: true);
        }
    }

    // A name that stands for an INSTANCE has no byte of its own to copy: a flattened
    // instance's storage lives under `<name>_<field>` and a boxed one's in its `__slot`
    // array -- the bare name is a namespace, not a value. Copying it emits a read of a
    // slot nothing ever wrote (the verifier's read-never-written shape; the
    // `with self._device` manager bind in adafruit_tcs34725 read the anchor that way).
    // The alias registration still binds the target name -- only the dead byte move is
    // skipped. Byte-valued exceptions: a single-field factory handle IS its field's
    // scalar (RFC 0001) and an open() romfs handle is a real index; both keep their copy.
    private bool NamesInstanceAnchor(string name)
        => (virtualInstances.Contains(name) || slotInstances.ContainsKey(name))
           && !factoryHandleInstances.Contains(name)
           && !romfsHandles.ContainsKey(name)
           // A single-field flattened instance's anchor IS the field's byte (the class
           // collapses to its one scalar): `return cls()` where cls has one field hands
           // the caller a real value, not a namespace. Boxed slot instances never
           // collapse -- their byte lives inside the __slot array.
           && !(virtualInstances.Contains(name)
                && instanceClasses.TryGetValue(name, out var anchorCls)
                && anchorCls != null
                && classFieldLayout.TryGetValue(anchorCls, out var anchorLay)
                && anchorLay.Count == 1);

    // NamesInstanceAnchor plus a definite class: a merge that left the name an
    // instance on only SOME path keeps it in virtualInstances but drops the
    // instanceClasses record. Such a name has no fields a structural alias could
    // point at, so it cannot be the source of an instance binding -- the maybe
    // record is what a consumer must answer instead.
    private bool ClassedInstanceAnchor(string name)
        => NamesInstanceAnchor(name)
           && instanceClasses.TryGetValue(name, out var classedCls)
           && classedCls != null;

    // `obj.prop = v` where prop has a registered @property setter: expand the setter.
    // Returns true when a matching setter was applied; false to fall through to the
    // normal member/assignment handling.
    // True when the class (or one it inherits from) defines `member` as a method. Overloads are
    // registered under suffixed keys and the bare key is vacated, so both spellings count.
    private bool ClassDefinesMethod(string cls, string member)
    {
        string bare = cls + "_" + member;
        if (inlineFunctions.ContainsKey(bare) || functionParams.ContainsKey(bare)) return true;
        string overloadPfx = bare + "___";
        foreach (var key in inlineFunctions.Keys)
            if (key.StartsWith(overloadPfx, StringComparison.Ordinal)) return true;
        return classDirectMethods.TryGetValue(cls, out var direct) && direct.Contains(member);
    }

    // Assigning to a name the class defines as a METHOD wrote a phantom field that shadowed the
    // method, and the write went nowhere. `p.value = 1` on a HAL Pin is the CircuitPython
    // spelling and `Pin.value` is an overloaded method here (value() reads, value(x) writes), so
    // the program built clean and drove nothing: measured on the Uno, firmware.gas.asm held the
    // DDR bit from the constructor and no write to the port at all (#316).
    private void RejectAssignmentToAMethod(MemberAccessExpr memTarget)
    {
        if (memTarget.Object is not VariableExpr) return;
        string owner = ResolveNameKey(((VariableExpr)memTarget.Object).Name);
        if (!instanceClasses.TryGetValue(owner, out var cls) || string.IsNullOrEmpty(cls)) return;
        string concrete = ResolveConcreteClass(cls) ?? cls;
        if (!ClassDefinesMethod(concrete, memTarget.Member)) return;
        // A class that also declares the name as a FIELD is not this mistake; the layout is what
        // decides, and a name in it is storage whatever else shares the spelling.
        if (classFieldLayout.TryGetValue(concrete, out var layout)
            && layout.Any(f => f.Item1 == memTarget.Member)) return;

        int seg = concrete.LastIndexOf('_');
        string shownCls = seg >= 0 ? concrete[(seg + 1)..] : concrete;
        string target = FormatMemberTarget(memTarget);
        throw UserError(
            $"'{memTarget.Member}' is a method on '{shownCls}', not a field: assigning to it "
            + "would hide the method and the write would go nowhere. Call it instead, "
            + $"`{target}(...)` to set and `{target}()` to read.", memTarget);
    }

    /// <summary>
    /// The setter registered for <paramref name="cls"/>.<paramref name="member"/>, or for the
    /// concrete / inherited class that actually defines it.
    /// </summary>
    private bool TryLookupPropertySetter(string cls, string member, out string? inlineKey)
    {
        if (propertySetters.TryGetValue(cls + "." + member, out inlineKey)) return true;
        string? concrete = ResolveConcreteClass(cls);
        if (!string.IsNullOrEmpty(concrete) && concrete != cls
            && propertySetters.TryGetValue(concrete + "." + member, out inlineKey))
            return true;
        string? cur = cls;
        for (int depth = 0; cur != null && depth < 20; depth++)
        {
            if (propertySetters.TryGetValue(cur + "." + member, out inlineKey)) return true;
            if (!classBasePrefixes.TryGetValue(cur, out var bp) || string.IsNullOrEmpty(bp)) break;
            cur = bp.EndsWith("_") ? bp[..^1] : bp;
        }
        inlineKey = null;
        return false;
    }

    private bool EmitPropertySetterAssign(AssignStmt stmt, MemberAccessExpr memTarget)
    {
        bool isCtor = false;
        if (stmt.Value is CallExpr call)
        {
            if (call.Callee is VariableExpr cv)
            {
                string rc = ResolveCallee(cv.Name);
                if (!string.IsNullOrEmpty(rc) && (inlineFunctions.ContainsKey(rc + "___init__") ||
                                                  overloadedFunctions.Contains(rc + "___init__")))
                    isCtor = true;
            }
        }

        if (!isCtor)
            return TryExpandPropertySetter(memTarget, () => VisitExpression(stmt.Value));
        return false;
    }

    // Expand a `@property` setter for `obj.prop` when one is registered for the instance's
    // class, binding `self` to the instance and the setter's value param to `getArg()`.
    // `getArg` is invoked lazily, only once a matching setter is confirmed (so the rhs is not
    // evaluated for a non-property member). Returns true when a setter was applied. Shared by
    // plain assignment (`obj.prop = v`) and augmented assignment (`obj.prop OP= v`).
    private bool TryExpandPropertySetter(MemberAccessExpr memTarget, Func<Val> getArg)
    {
        var objVal = IsInstanceArrayElemObject(memTarget.Object)
            ? null
            : VisitExpression(memTarget.Object);
        var @base = objVal is Variable v ? v.Name : (objVal is Temporary t ? t.Name : "");
        while (!string.IsNullOrEmpty(@base) && variableAliases.TryGetValue(@base, out var alias))
            @base = alias;
        // A name bound to a single-field instance evaluates to that FIELD (`lcd_rs__pin`),
        // not the object -- the evaluated Val is the right scalar but the wrong receiver.
        // Prefer the name resolution, which follows the alias to the instance key itself;
        // keep the evaluated base when it is the one carrying a class (call results, member
        // chains) and the name resolves to nothing with one.
        if (memTarget.Object is VariableExpr recvVe)
        {
            string recvKey = ResolveNameKey(recvVe.Name);
            if (recvKey != @base
                && (instanceClasses.ContainsKey(recvKey)
                    || string.IsNullOrEmpty(@base) || !instanceClasses.ContainsKey(@base)))
                @base = recvKey;
        }
        if (string.IsNullOrEmpty(@base)
            || !instanceClasses.TryGetValue(@base, out var cls) || cls == null)
            return false;
        // Walk the MRO: `propertySetters`/`propertyGetters` are keyed by the DEFINING class,
        // so `lcd.message = s` on a subclass instance must find the base's setter.
        string? propCls = ResolveMROPropertyClass(cls, memTarget.Member);
        if (propCls == null || !propertySetters.TryGetValue(propCls + "." + memTarget.Member, out string? inlineKey))
        {
            // No setter. If the member IS a @property getter, the assignment targets a read-only
            // property -- Python raises AttributeError. Reject clearly instead of silently writing
            // a phantom field that then shadows the getter (r.value = 200 used to "stick" as 200).
            if (propCls != null && propertyGetters.Contains(propCls + "." + memTarget.Member))
                throw UserError(
                    $"cannot assign to read-only property '{memTarget.Member}': it has a @property " +
                    $"getter but no @{memTarget.Member}.setter", memTarget);
            return false;
        }

        var argVal = getArg();
        if (inlineKey == null) return true;
        var setter = inlineFunctions[inlineKey];
        var exitLabel = MakeLabel();
        var newDepth = inlineDepth + 1;
        var newPrefix = $"inline{newDepth}.{InlineFrameScope(".")}{setter?.Name}__setter.";

        // Every expansion of this setter at this depth reuses the prefix: drop the
        // compile-time bindings the previous one left under it (see EmitDunderCall).
        CleanCtState(newPrefix[..^1]);

        variableAliases[newPrefix + "self"] = @base;
        instanceClasses[newPrefix + "self"] = cls;

        if (setter is { Params.Count: >= 2 })
        {
            var paramName = newPrefix + setter.Params[1].Name;
            var paramType = DataTypeExtensions.StringToDataType(setter.Params[1].Type);
            variableTypes[paramName] = paramType;
            constantVariables.Remove(paramName);
            variableAliases.Remove(paramName);
            // Cleared like the two above, and for the same reason: this key is the inline
            // prefix plus the parameter name, and it is reused by every setter expansion at
            // the same depth, so a None left by an earlier assignment would answer for this
            // one (#306).
            noneValuedNames.Remove(paramName);
            // And the same key in the string table -- an earlier expansion of this setter
            // (same inline depth, same prefix) that received text would otherwise answer
            // for an argument that carries none.
            strConstantVariables.Remove(paramName);
            switch (argVal)
            {
                case Constant c:
                    constantVariables[paramName] = c.Value;
                    // A string literal lowers to its interned id: hand the parameter the
                    // text so `for c in s` and `s == "..."` inside the setter fold. A
                    // ONE-CHARACTER literal never interns -- it is already its own char
                    // code, so the text is the character itself.
                    if (stringIdToStr.TryGetValue(c.Value, out var idStr))
                        strConstantVariables[paramName] = idStr;
                    else if (setter?.Params[1].Type == "str" && c.Value is >= 0 and <= 0xFFFF)
                        strConstantVariables[paramName] = ((char)c.Value).ToString();
                    break;
                case NoneVal:
                    // `obj.prop = None`. None has no runtime representation, so there is
                    // nothing to copy: record the parameter as None-valued, which is what lets
                    // `p is None` fold inside the setter and what lets a `match p:` be decided
                    // instead of lowering every arm. Leaving it unbound is how
                    // `pin.pull = None` reached the Pull.DOWN arm and was refused with
                    // "Pull-down resistor not supported on AVR" (#306).
                    noneValuedNames.Add(paramName);
                    break;
                case Variable vv:
                    variableAliases[paramName] = vv.Name;
                    PropagateScalarMask(paramName, vv);
                    // Same as the constant case, for a name that already carries the text
                    // (`msg = "..."` then `lcd.message = msg`).
                    if (ResolveStrConstant(vv.Name) is { } varStr)
                        strConstantVariables[paramName] = varStr;
                    break;
                case FloatConstant fc:
                    // The same split an ordinary call binds with: an int-typed param
                    // truncates to it, anything else keeps the float (the annotation can
                    // be Optional[float], which StringToDataType reads as UNKNOWN).
                    // `s.fraction = 0.5` used to fall through every arm here, so `value`
                    // inside the setter read a slot nothing wrote and the duty was 0.
                    if (setter?.Params[1].Type is "uint8" or "uint16" or "uint32"
                        or "int8" or "int16" or "int32" or "int")
                        constantVariables[paramName] = (int)fc.Value;
                    else
                        floatConstantVariables[paramName] = fc.Value;
                    break;
                case Temporary tt:
                    // Materialize the runtime value into the param's own SRAM slot.
                    // A bare alias (val -> tmp_N) would resolve to a dead temporary
                    // across the inline boundary, so the setter body would read an
                    // uninitialized variable (always 0) -- the root cause of
                    // `led.value = buf[0] & 1` collapsing to a single branch.
                    Emit(new Copy(tt, new Variable(paramName, paramType)));
                    break;
            }
        }

        inlineDepth++;
        var savedPrefix = currentInlinePrefix;
        var savedModulePrefix = currentModulePrefix;
        var savedSourcePath = currentSourcePath;
        var savedSourceFile = currentSourceFile;
        currentInlinePrefix = newPrefix;
        currentModulePrefix = propCls + "_";

        // The setter's body is text in the file the setter is DEFINED in, and every other
        // expansion says so while it lowers one. This one did not, so a call inside the body
        // looked to the rest of the generator like a call the user had written: the guard that
        // drops an argument's position when the call is inside a library saw an empty path and
        // kept it, and a refusal reached through the setter was reported at the LIBRARY's line
        // and column against the USER's file. `pin.pull = Pull.DOWN` on line 6 of a nine-line
        // program came out as main.py:109:32, the position of the `2` in digitalio.py (#306).
        if (setter != null && functionSourcePath.TryGetValue(setter, out var setterPath))
        {
            currentSourcePath = setterPath ?? "";
            currentSourceFile = SourceFileLabel(currentSourcePath);
        }

        var setterCtx = new InlineContext { ExitLabel = exitLabel,
            CallerSourcePath = savedSourcePath, FinallyDepth = finallyStack.Count };
        inlineStack.Add(setterCtx);
        bool savedSeqTerminated = _seqTerminated;
        _seqTerminated = false;
        if (setter?.Body != null) VisitBlock(setter.Body);
        _seqTerminated = savedSeqTerminated;
        Emit(new Label(exitLabel));
        inlineStack.RemoveAt(inlineStack.Count - 1);

        // `obj.prop = None` is the disable idiom these properties use, and a later read --
        // or a dependent getter's `self.prop is None` -- must see it. The setter body can
        // write the backing field through a call that makes it runtime (killedConstants),
        // after which the getter's `field == 0` is a real branch and its result a union
        // the result slot cannot tag: the mark is the only compile-time record that the
        // property now holds None. Recorded only after the body completes, so a `raise`
        // inside the setter unwinds past this point and keeps the property's prior state.
        //
        // A non-None write clears the mark of EVERY property on the instance, not just the
        // one written: siblings derive from shared state (`s.fraction = 0.5` re-derives
        // `s.angle`), and the write may have changed what any getter returns. Field marks
        // stay -- a field read is the field's storage, not a computation over it.
        string propNoneKey = @base + "_" + memTarget.Member;
        if (argVal is NoneVal)
        {
            noneValuedNames.Add(propNoneKey);
        }
        else
        {
            foreach (string pm in PropertyMembersOf(cls))
                noneValuedNames.Remove(@base + "_" + pm);
            noneValuedNames.Remove(propNoneKey);
        }

        inlineDepth--;
        currentInlinePrefix = savedPrefix;
        currentModulePrefix = savedModulePrefix;
        currentSourcePath = savedSourcePath;
        currentSourceFile = savedSourceFile;
        EmitRaiseLandings(setterCtx);

        return true;
    }

    /// <summary>
    /// Walk the base-class chain starting at <paramref name="cls"/> and return the first class
    /// for which a property getter or setter is registered under <paramref name="member"/>.
    /// The property tables are keyed by the DEFINING class, so a property inherited from a
    /// base (`lcd.message` on a subclass) only resolves by walking -- same chain
    /// <see cref="ResolveMROMethod"/> walks for plain methods. Null when no ancestor
    /// declares the member as a property at all.
    /// </summary>
    private string? ResolveMROPropertyClass(string cls, string member)
    {
        string? current = cls;
        for (int depth = 0; current != null && depth < 32; depth++)
        {
            if (propertySetters.ContainsKey(current + "." + member)
                || propertyGetters.Contains(current + "." + member))
                return current;
            if (!classBasePrefixes.TryGetValue(current, out var parentPrefix)
                || string.IsNullOrEmpty(parentPrefix))
                break;
            current = parentPrefix!.EndsWith("_") ? parentPrefix[..^1] : parentPrefix;
        }
        return null;
    }

    /// <summary>
    /// Every member name registered as a @property (getter or setter) on
    /// <paramref name="cls"/> or an ancestor. A write to one can re-derive what the
    /// others read (`s.fraction` and `s.angle` share the duty-cycle state), which is
    /// what a successful non-None setter call invalidates against.
    /// </summary>
    private IEnumerable<string> PropertyMembersOf(string cls)
    {
        string? current = cls;
        for (int depth = 0; current != null && depth < 32; depth++)
        {
            string prefix = current + ".";
            foreach (var key in propertyGetters)
                if (key.StartsWith(prefix)) yield return key[prefix.Length..];
            foreach (var key in propertySetters.Keys)
                if (key.StartsWith(prefix)) yield return key[prefix.Length..];
            if (!classBasePrefixes.TryGetValue(current, out var parentPrefix)
                || string.IsNullOrEmpty(parentPrefix))
                break;
            current = parentPrefix!.EndsWith("_") ? parentPrefix[..^1] : parentPrefix;
        }
    }

    // `x = value` to a plain (scalar) variable target: type/alias resolution, constant
    // tracking and the Copy. Receives the pre-computed rhs `value`. Terminal for the
    // chain (completes -> VisitAssign returns).
    private bool IsMemoryAddressGlobal(string name) =>
        globals.TryGetValue(name, out var sym) && sym.IsMemoryAddress;

    /// <summary>
    /// The width of a FRESH local inside an @inline expansion, taken from what is stored in it.
    ///
    /// Such a name has no recorded type, and the binding the fallback hands back is a BYTE, so
    /// the store truncated whatever was put there: a uint16 came back as its low byte and a
    /// float as 0. The same method compiled as a shared subroutine answers correctly, which is
    /// why this only ever showed up in a body that something forced inline -- `timestamp =
    /// time.monotonic()` in adafruit_hcsr04, whose method is expanded because it reaches
    /// through a field, read back 0 and made every measurement after the first time out (#385).
    ///
    /// Only when the name resolved to THIS expansion's own local. A name that resolved to a
    /// parameter, a constant, an enclosing frame or a module global already has a width, and
    /// that width is not ours to change.
    /// </summary>
    private Val WidenInlineLocalToValue(VariableExpr varExpr, Val target, Val value)
    {
        if (target is not Variable tv) return target;
        string key = currentInlinePrefix + varExpr.Name;

        // `pulses = self.get_pulses()` inside a force-inlined method, where get_pulses is
        // ALSO force-inlined and its `return pulses` hands back the callee's own list[T]
        // variable directly (no fresh temp for a plain `return <local>`): `value` here is
        // that Variable, already registered in listVarElemTypes under ITS OWN name. `key`
        // needs the same registration, and GC_REF, regardless of whatever scalar width an
        // earlier scan gave it -- a list is never the "prior scalar use" the width-only
        // check below exists for. Adafruit_dht's array.array-returning methods are exactly
        // this shape (PyMCU#433).
        string? valueListKey = value switch
        {
            Variable lv when listVarElemTypes.ContainsKey(lv.Name) => lv.Name,
            Temporary lt when listVarElemTypes.ContainsKey(lt.Name) => lt.Name,
            _ => null,
        };
        if (valueListKey != null)
        {
            listVarElemTypes[key] = listVarElemTypes[valueListKey];
            if (listInnerElemTypes.TryGetValue(valueListKey, out var innerElem))
                listInnerElemTypes[key] = innerElem;
            if (listVarElemClass.TryGetValue(valueListKey, out var valueListCls))
                listVarElemClass[key] = valueListCls;
            PropagateListPair(key, valueListKey);
            variableTypes[key] = DataType.GC_REF;
            // The bound name inherits the source's mutability class: a tuple-returning
            // call's result must print `( ... )` and refuse `x[i] = v`, not read as
            // a list because both happen to be heap objects.
            // lastCallReturnTypeText is only fresh when the value IS the call's
            // result temp -- a plain `x = otherList` must not inherit whichever
            // annotation text the last call in the function happened to leave.
            NoteSequenceMutability(key, varExpr.Name,
                isTuple: IsTupleBound(valueListKey)
                         || value is Temporary
                            && lastCallReturnTypeText is { } wlrt
                            && (wlrt.Contains("tuple") || wlrt.Contains("Tuple")));
            return new Variable(key, DataType.GC_REF);
        }

        if (tv.Name != key || variableTypes.ContainsKey(key)) return target;

        DataType vt = value switch
        {
            Temporary t => t.Type,
            Variable v => v.Type,
            FloatConstant => DataType.FLOAT,
            Constant cc => NarrowestTypeFor(cc.Value, cc.Value),
            _ => DataType.UNKNOWN,
        };

        // The width this expansion's own evidence gives the fresh local: `tv.Type` is the
        // ladder's byte default, not a binding somebody chose, so only a wider value -- or an
        // equal-width one whose sign the byte would lose -- replaces it.
        DataType chosen = tv.Type;
        if (vt != DataType.UNKNOWN && vt != tv.Type
            && (vt == DataType.FLOAT || vt.SizeOf() > tv.Type.SizeOf()
                // Equal width is still a truncation when the SIGN differs: `dot = s.find(".")`
                // hands back -1, which a fresh uint8 slot would store as 255 and read back as
                // a number that is never negative. The value's own narrowest type is the one
                // the binding takes (adafruit_ht16k33's _number does exactly this).
                || (value is Constant ncc && !FitsInScalar(ncc.Value, tv.Type.ToString().ToLower()))))
            chosen = vt;

        // ...and under it the floor an earlier run already proved for this same generated
        // name. Every expansion of the callee mints the slot name at whatever width ITS
        // value happens to carry, so a narrow first expansion would leave a byte store
        // under a name a later expansion -- or the earlier run that filed the seed --
        // already reads at full width (neopixel's `_set_item.offset`: uint8 vs int32).
        chosen = InferredSlot(key, chosen);
        if (chosen == tv.Type) return target;
        variableTypes[key] = chosen;
        return new Variable(key, chosen);
    }

    // `x = <val>` / `return <val>` where the value carries a list[T]: the element
    // type comes from the value's own registration (an inlined callee's returned
    // local or result temp, or `x = otherList` aliasing the same heap list), the
    // call's declared `-> list[...]` text, or the element type an outlined
    // unannotated callee recorded when it emitted `return <list var>`. Null when
    // nothing says the value is a list (PyMCU#433's bare-name binding, extended
    // to module globals and to unannotated callees).
    private DataType? ListReturnElemType(Expression? source, Val value)
    {
        string? valueListKey = value switch
        {
            Variable lv when listVarElemTypes.ContainsKey(lv.Name) => lv.Name,
            Temporary lt when listVarElemTypes.ContainsKey(lt.Name) => lt.Name,
            _ => null,
        };
        if (valueListKey != null) return listVarElemTypes[valueListKey];
        if (source is not CallExpr) return null;
        if (lastCallReturnTypeText is { } lcrt && lcrt.StartsWith("list[") && lcrt.EndsWith("]"))
            return DataTypeExtensions.StringToDataType(lcrt.Substring(5, lcrt.Length - 6));
        return lastCallReturnListElem;
    }

    // RFC 0015 / RFC 0001: the class-tag counterpart of ListReturnElemType, for `return xs`
    // where `xs` holds single-field class instances (funcListReturnClass/listVarElemClass).
    private string? ListReturnElemClass(Expression? source, Val value)
    {
        string? valueListKey = value switch
        {
            Variable lv when listVarElemClass.ContainsKey(lv.Name) => lv.Name,
            Temporary lt when listVarElemClass.ContainsKey(lt.Name) => lt.Name,
            _ => null,
        };
        if (valueListKey != null) return listVarElemClass[valueListKey];
        if (source is not CallExpr) return null;
        return lastCallReturnListClass;
    }

    // The inner element type for a value that is itself a list[list[T]] -- the
    // same three answer paths as ListReturnElemType, one annotation level down.
    private DataType? ListReturnInnerElemType(Expression? source, Val value)
    {
        string? valueListKey = value switch
        {
            Variable lv when listVarElemTypes.ContainsKey(lv.Name) => lv.Name,
            Temporary lt when listVarElemTypes.ContainsKey(lt.Name) => lt.Name,
            _ => null,
        };
        if (valueListKey != null)
            return listInnerElemTypes.TryGetValue(valueListKey, out var ie) ? ie : null;
        if (source is not CallExpr) return null;
        if (lastCallReturnTypeText is { } lcrt && lcrt.StartsWith("list[") && lcrt.EndsWith("]"))
        {
            string e = lcrt.Substring(5, lcrt.Length - 6);
            if (e.StartsWith("list[") && e.EndsWith("]"))
                return DataTypeExtensions.StringToDataType(e.Substring(5, e.Length - 6));
        }
        return null;
    }

    private void EmitScalarVarAssign(AssignStmt stmt, VariableExpr varExpr, Val value,
        string? ctorTaggedKey = null, IReadOnlyCollection<string>? strStampedKeys = null,
        IReadOnlyCollection<string>? keepBufferScalarMarks = null)
    {
        // The constant tables keep an int and no Unsigned mark; the name keeps it instead.
        if (value is Constant { Unsigned: true }) unsignedConstNames.Add(varExpr.Name);
        else unsignedConstNames.Remove(varExpr.Name);

        if (stmt.AnnotatedType is { Length: > 0 } declared
            && !declared.Contains("ptr") && !declared.Contains("PIORegister"))
            RejectBareRegisterRead(stmt.Value);

        // `v: list = 0` -- a bare container annotation promises a run-time sequence
        // whose element type the VALUE supplies. A scalar (or string, or register)
        // initializer supplies neither element type nor heap object: the name would
        // keep a byte where `v[i]` expects a list. A list-valued right side carries
        // both, so it binds exactly as `v = xs` does.
        if (stmt.AnnotatedType is "list" or "tuple")
        {
            string? seqName = value switch
            {
                Variable lv => lv.Name,
                Temporary lt => lt.Name,
                _ => null,
            };
            if (seqName == null || ResolveListVarQualified(seqName).Length == 0)
                throw UserError(
                    $"'{varExpr.Name}: {stmt.AnnotatedType} = ...' needs a {stmt.AnnotatedType} "
                    + "value -- the element type comes from the initializer, and this one has "
                    + "none", stmt);
        }

        // Assigning to a name that is a ptr[T] register alias NEVER writes the register:
        // it rebinds the Python name and the store is silently dead-code-eliminated.
        // This broke Timer.set_compare (OCR1AH = hi) in the stdlib itself, so make it
        // a located error instead of a silent no-op.
        {
            string q = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + varExpr.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + varExpr.Name : varExpr.Name);
            bool isRegister = constantAddressVariables.ContainsKey(varExpr.Name)
                || constantAddressVariables.ContainsKey(q);
            if (!isRegister && !variableTypes.ContainsKey(q))
                isRegister = IsMemoryAddressGlobal(varExpr.Name)
                    || IsMemoryAddressGlobal(currentModulePrefix + varExpr.Name);
            if (isRegister)
                throw UserError(
                    $"assigning to '{varExpr.Name}' rebinds the name and never writes the register; " +
                    $"use {varExpr.Name}.value = ... to write the whole register, or {varExpr.Name}[bit] = ... for one bit", varExpr);

            // `p = ptr(0x0620)` on a name that holds a RUN-TIME pointer rebinds it to that
            // address: the slot receives the address itself. A MemoryAddress as a Copy source
            // means the byte AT the address, so `p` was loaded with the contents of 0x0620.
            if (value is MemoryAddress rebindAddr && runtimePtrVars.ContainsKey(q))
                value = new Constant(rebindAddr.Address);
        }

        // RFC 0008: `x = open(...)` (or `x = f`, the same handle under another name) --
        // the value is a marker variable for a compile-time object with no storage to
        // copy, so the target aliases the handle rather than receiving its "value".
        if (value is Variable romH && romfsHandles.ContainsKey(romH.Name))
        {
            string romKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + varExpr.Name
                : (!string.IsNullOrEmpty(currentFunction)
                    ? currentFunction + "." + varExpr.Name : varExpr.Name);
            ForgetBindingFacts(varExpr.Name, ctorTaggedKey);
            if (romKey != romH.Name) variableAliases[romKey] = romH.Name;
            instanceClasses[romKey] = RomfsClassMark;
            constantVariables.Remove(romKey);
            strConstantVariables.Remove(romKey);
            return;
        }

        // A write creates a NEW binding: kill the target's value-tracking alias BEFORE
        // resolving it (else the store itself is redirected through a stale alias), and
        // every alias that resolves TO it (their recorded value is about to change).
        // Without this, `free = i` inside an @inline loop left free -> i standing while i
        // kept changing, and the sibling expansion's `free = 255` even WROTE into i (the
        // FixedDict.__setitem__ corruption). Nonlocal write-through aliases are exempt.
        // A tuple literal RHS keeps the tuple mark the sequence preamble recorded:
        // the new binding really is a tuple. So does `x = tuple(y)` -- the
        // copy-ctor preamble above marked the name tuple-bound before the value
        // evaluated, and the mark describes the binding this write creates.
        // bufferScalarStamped rides the same exemption: the bind preamble filed
        // the bytearray-param forward / proven-scalar-element marks for THIS
        // binding, and sweeping them back down left `one = buf[0]; head(one)`
        // unprovable as a scalar at the buffer-parameter refusal (probe 615).
        ForgetBindingFacts(varExpr.Name, ctorTaggedKey, strStampedKeys,
            keepBufferScalarMarks: keepBufferScalarMarks,
            keepTupleMark: stmt.Value is TupleExpr
                || stmt.Value is CallExpr { Callee: VariableExpr { Name: "tuple" }, Args.Count: 1 });

        // `buffer = self._post_brightness_buffer` / `b2 = buf` / the ternary pick
        // between two fields that adafruit_pixelbuf's `_getitem` opens with: a local
        // bound to an arena-backed buffer receives the arena OFFSET scalar in its
        // slot. Registering the new name lets `buffer[i]`, `buffer[i] = v` and
        // `len(buffer)` resolve through the same arena path the source name does --
        // the propagation call-argument binding already performs in Call.cs.
        // Without it the subscript fell to the register-bit path and refused a
        // non-constant index.
        if (ArenaOffsetSource(stmt.Value) is { } arenaSrcQ)
        {
            string arenaTgtQ = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + varExpr.Name
                : (!string.IsNullOrEmpty(currentFunction)
                    ? currentFunction + "." + varExpr.Name
                    : varExpr.Name);
            if (arenaSrcQ != arenaTgtQ)
            {
                arenaBufferNames.Add(arenaTgtQ);
                if (arenaBufferLenVar.TryGetValue(arenaSrcQ, out var arenaSrcLen))
                    arenaBufferLenVar[arenaTgtQ] = arenaSrcLen;
            }
        }

        // `s = "running"` on a name that other paths bind to another text: the id goes to the
        // name's 16-bit slot, whatever scope the name lives in. Without this the store either
        // resolved to the id it was storing (a copy with no destination) or landed in a slot
        // one byte wide, which printed the id truncated.
        // A conditional expression whose arms are texts stores its id in the SAME slot a
        // literal binding stores into. Without it the store took the ordinary module-global
        // path, which writes the name's own slot, while a read dispatches on the multi-str
        // slot -- the id landed in one and the comparison chain read the other, matched none
        // of the texts and wrote nothing at all (#378).
        if ((stmt.Value is StringLiteral
             || (stmt.Value is TernaryExpr
                 && multiStrVariables.ContainsKey(StrBindingKey(varExpr.Name))))
            && MultiStrStoreTarget(varExpr.Name) is Variable strSlot)
        {
            Emit(new Copy(value, strSlot));
            constantVariables.Remove(strSlot.Name);
            return;
        }

        // A name whose only binding so far is None has no WIDTH, because None is not a value:
        // `x = None` emits no store at all, and the byte the empty binding left behind is a
        // placeholder rather than a measurement. The store that finally gives the name a value
        // is the one that decides how wide it is. Without this, `pulselen = None` ahead of
        // `pulselen = self._echo[0]` -- how every CircuitPython driver declares an optional
        // result -- kept a byte, and a 570 us echo was read back as 58 (#385). Recorded before
        // the target is resolved, so every scope reads the same width: a local, a name inside
        // an @inline expansion, and a module global all resolve through variableTypes here.
        if (stmt.Value is not NoneLiteral && string.IsNullOrEmpty(stmt.AnnotatedType))
        {
            string noneKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + varExpr.Name
                : (!string.IsNullOrEmpty(currentFunction)
                    ? currentFunction + "." + varExpr.Name
                    : varExpr.Name);
            if (noneValuedNames.Contains(noneKey))
            {
                DataType noneWidth = value switch
                {
                    Temporary vt => vt.Type,
                    Variable vv => vv.Type,
                    FloatConstant => DataType.FLOAT,
                    Constant nc => NarrowestTypeFor(nc.Value, nc.Value),
                    _ => DataType.UNKNOWN,
                };
                if (noneWidth != DataType.UNKNOWN
                    && (!variableTypes.TryGetValue(noneKey, out var hadWidth)
                        || noneWidth.SizeOf() > hadWidth.SizeOf()))
                    variableTypes[noneKey] = noneWidth;
            }
        }

        Val target;
        if (!string.IsNullOrEmpty(currentFunction))
        {
            if (currentFunctionGlobals.Contains(varExpr.Name))
            {
                target = ResolveBinding(varExpr.Name, varExpr);
            }
            else
            {
                if (!string.IsNullOrEmpty(currentInlinePrefix))
                {
                    storeTargetProbe = true;
                    try { target = ResolveBinding(varExpr.Name, varExpr); }
                    finally { storeTargetProbe = false; }
                    // A store binds THIS expansion's local, but ResolveBinding is a READ
                    // path: for a name the expansion has not written yet its
                    // closure-capture walk can answer with an enclosing scope's
                    // compile-time constant -- never a writable target. `character =
                    // ord(char) - 48` inside ht16k33's _put resolved to the enclosing
                    // _text loop's `character` constant, the Copy stored into a literal,
                    // and the name stayed unbound so a later read folded the wrong
                    // scope's value. Mint the local when the answer names no slot of
                    // this expansion's own (a write-through alias is the one exception:
                    // its foreign name IS the point).
                    string localKey = currentInlinePrefix + varExpr.Name;
                    if (target is not Variable wv
                        || (wv.Name != localKey && !writeThroughAliases.Contains(localKey)))
                    {
                        DataType lt = value switch
                        {
                            Temporary t => t.Type,
                            Variable v => v.Type,
                            FloatConstant => DataType.FLOAT,
                            Constant cc => NarrowestTypeFor(cc.Value, cc.Value),
                            _ => DataType.UINT8,
                        };
                        lt = InferredSlot(localKey, lt);
                        variableTypes[localKey] = lt;
                        target = new Variable(localKey, lt);
                    }
                }
                else
                {
                    // Check if the variable is a module-level mutable global.
                    // e.g. _millis_count defined at module scope should be accessed
                    // as a global even when assigned inside a non-inline function.
                    string moduleGlobalName = currentModulePrefix + varExpr.Name;
                    if (mutableGlobals.ContainsKey(moduleGlobalName) && !IsUserMainLocal(varExpr.Name)
                        && AtModuleLevelScope)
                    {
                        // The module's top level (`main`, a module's init): a bare store to a
                        // global is its init. Any other function binds its own local (the else
                        // arm), unless it declared the name `global`.

                        // First top-level store into an unannotated global that ScanGlobals
                        // could not type: adopt the RHS's real width. As uint8, a uint16
                        // getter result wrapped at the store (pwm.freq() printed 232 for
                        // 1000 on a real Uno).
                        // `x = None` is not that first store: None has no width, so spending the
                        // one chance to widen on it left the name a byte and the assignment
                        // that DID carry a value truncated into it (#385).
                        if (stmt.Value is not NoneLiteral && widenableGlobals.Remove(moduleGlobalName))
                        {
                            DataType rhsT = value switch
                            {
                                Temporary wt => wt.Type,
                                Variable wv => wv.Type,
                                // A compile-time float. Without this case the switch answered
                                // with the global's own (1-byte) type, the store folded the
                                // float to an integer, and the name read back as a small int
                                // (#379).
                                FloatConstant => DataType.FLOAT,
                                Constant when stmt.Value is CallExpr && lastInlineReturnType != DataType.UNKNOWN
                                    => lastInlineReturnType,
                                _ => mutableGlobals[moduleGlobalName]
                            };
                            if (rhsT.SizeOf() > mutableGlobals[moduleGlobalName].SizeOf())
                                mutableGlobals[moduleGlobalName] = rhsT;
                        }

                        // `x = f()` at module level where f hands back a list[T] --
                        // declared `-> list[...]`, an inlined callee's returned list
                        // variable, or an outlined unannotated `return <list var>`:
                        // the same registration the function-local branch gives its
                        // qualified name -- without it `x` is a widened global that
                        // len()/x[i]/for refuse to see as a list.
                        if (ListReturnElemType(stmt.Value, value) is { } mgListElem)
                        {
                            listVarElemTypes[moduleGlobalName] = mgListElem;
                            if (ListReturnElemClass(stmt.Value, value) is { } mgListCls)
                                listVarElemClass[moduleGlobalName] = mgListCls;
                            mutableGlobals[moduleGlobalName] = DataType.GC_REF;
                            if (ListReturnInnerElemType(stmt.Value, value) is { } mgInner)
                                listInnerElemTypes[moduleGlobalName] = mgInner;
                            PropagateListPair(moduleGlobalName, ListPairSourceKey(stmt.Value, value));
                            // `x = f()` with f declared `-> tuple`: the name is
                            // tuple-bound even though the heap object shares a
                            // list's shape -- the repr and indexed stores look
                            // the mutability class up on the name itself.
                            if (stmt.Value is CallExpr
                                && lastCallReturnTypeText is { } mgRt
                                && (mgRt.Contains("tuple") || mgRt.Contains("Tuple")))
                                tupleBoundNames.Add(moduleGlobalName);
                            else
                                tupleBoundNames.Remove(moduleGlobalName);
                        }

                        target = new Variable(moduleGlobalName, mutableGlobals[moduleGlobalName]);
                    }
                    else
                    {
                        string qualifiedName = currentFunction + "." + varExpr.Name;
                        DataType type = DataType.UINT8;
                        if (variableTypes.TryGetValue(qualifiedName, out var t)) type = t;
                        else
                        {
                            // `x = f()` where f hands back a list[T]: the result temp
                            // is already GC_REF (see EmitRegularFunctionCall/
                            // EmitInlineFunctionCall), but `x` also needs its OWN
                            // listVarElemTypes entry -- len(x)/x[i]/x.append() all resolve the
                            // qualified NAME, not the temp that flows through the Copy below.
                            // Left unregistered, x kept UNKNOWN-turned-uint8 and a subscript
                            // silently fell to the register-bit-index path (adafruit_dht's
                            // `pulses = self._get_pulses_pulseio()`, PyMCU#433). The element
                            // type may come from the value itself (inlined callee or `x =
                            // otherList`), the declared `-> list[...]` text, or an outlined
                            // unannotated callee's recorded `return <list var>`.
                            if (ListReturnElemType(stmt.Value, value) is { } listElem)
                                listVarElemTypes[qualifiedName] = listElem;
                            if (ListReturnElemClass(stmt.Value, value) is { } qualListCls)
                                listVarElemClass[qualifiedName] = qualListCls;
                            if (ListReturnInnerElemType(stmt.Value, value) is { } innerElem)
                                listInnerElemTypes[qualifiedName] = innerElem;
                            PropagateListPair(qualifiedName, ListPairSourceKey(stmt.Value, value));
                            // `x = f()` with f declared `-> tuple`: the name is
                            // tuple-bound even though the heap object shares a
                            // list's shape -- the repr and indexed stores look
                            // the mutability class up on the name itself.
                            if (stmt.Value is CallExpr
                                && lastCallReturnTypeText is { } qRt
                                && (qRt.Contains("tuple") || qRt.Contains("Tuple")))
                                tupleBoundNames.Add(qualifiedName);
                            else
                                tupleBoundNames.Remove(qualifiedName);

                            if (listVarElemTypes.ContainsKey(qualifiedName)) type = DataType.GC_REF;
                            else if (value is Temporary tmp) type = tmp.Type;
                            else if (value is Variable vv) type = vv.Type;
                            // A float literal with no annotation. There was no case for it, so
                            // it fell past every branch below and kept the UINT8 default: the
                            // name was typed an integer and the store truncated, so `f = 1.5`
                            // printed 1 with no error (#216). The annotated form is refused
                            // outright (`f: uint8 = 1.5` is a TypeError), and float arithmetic
                            // types its result correctly, which is why this survived -- it needs
                            // a bare literal, no annotation, and no arithmetic before the read.
                            else if (value is FloatConstant) type = DataType.FLOAT;
                            else if (stmt.Value is IntegerLiteral)
                                type = literalOnlyLocalWidths.TryGetValue(varExpr.Name, out var litW)
                                    ? litW
                                    : DataType.INT32;
                            else if (value is Constant
                                     && stmt.Value is CallExpr { Callee: VariableExpr castFn }
                                     && CastTypes.TryGetValue(castFn.Name, out var castDt))
                                type = castDt;
                            else if (value is Constant && stmt.Value is not IntegerLiteral)
                                type = DataType.INT32;
                            type = InferredSlot(qualifiedName, type);
                            variableTypes[qualifiedName] = type;
                            if (type != DataType.UINT8 && string.IsNullOrEmpty(currentInlinePrefix))
                                Logger.Verbose("IRGen", $"'{varExpr.Name}' inferred as {type.ToString().ToLower()}; annotate explicitly to suppress");
                        }

                        target = new Variable(qualifiedName, type);
                    }
                }
            }
        }
        else
        {
            target = ResolveBinding(varExpr.Name, varExpr);
        }

        if (!string.IsNullOrEmpty(currentInlinePrefix))
            target = WidenInlineLocalToValue(varExpr, target, value);

        // A name bound to a compile-time value -- an @inline parameter given a
        // literal, or a folded local/global -- is being REBOUND here, and the
        // constant it resolved to is not a storage location. Copy(v, <const>)
        // stores to a bogus absolute address for an int, and to nothing at all
        // for a float (a bare `STS` with no operand), while the stale binding
        // keeps answering later reads with the OLD value: `v = v + 1` on an
        // @inline param bound to 5 returned 5. A compile-time value just
        // updates the binding; anything else needs a real slot -- the same
        // shape the AugAssign path materializes for `x += 1` below.
        if (target is Constant or FloatConstant or FunctionRef)
        {
            string rebindQ = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + varExpr.Name
                : (!string.IsNullOrEmpty(currentFunction)
                    ? currentFunction + "." + varExpr.Name
                    : varExpr.Name);
            // strConstantVariables is NOT touched here: VisitAssign's preamble
            // already answered "what text does this name hold" for THIS statement
            // (StaticStringOf sees through names and compile-time ternaries, where
            // `value` below may be a bare Constant whose Text never rode along).
            // Removing it on that say-so wiped the record the preamble had just
            // written -- `p = GRB if c else "GRBW"` then `len(p)` refused.
            if (value is Constant rc)
            {
                constantVariables[rebindQ] = rc.Value;
                floatConstantVariables.Remove(rebindQ);
                noneValuedNames.Remove(rebindQ);
                if (rc.Text is { } rcText) strConstantVariables[rebindQ] = rcText;
                return;
            }
            if (value is FloatConstant rfc)
            {
                floatConstantVariables[rebindQ] = rfc.Value;
                constantVariables.Remove(rebindQ);
                noneValuedNames.Remove(rebindQ);
                return;
            }
            constantVariables.Remove(rebindQ);
            floatConstantVariables.Remove(rebindQ);
            if (value is NoneVal)
            {
                NoteNoneValued(rebindQ);
                return;
            }
            noneValuedNames.Remove(rebindQ);
            DataType rebindT = GetValType(value);
            if (rebindT == DataType.UNKNOWN) rebindT = DataType.UINT8;
            if (variableTypes.TryGetValue(rebindQ, out var priorT)
                && priorT != DataType.UNKNOWN && priorT != DataType.FLOAT
                && rebindT != DataType.FLOAT && priorT.SizeOf() > rebindT.SizeOf())
                rebindT = priorT;
            rebindT = InferredSlot(rebindQ, rebindT);
            variableTypes[rebindQ] = rebindT;
            target = new Variable(rebindQ, rebindT);
        }
        // RFC 0009: a union slot's payload write uses the member's width, not the
        // slot's -- a widest-typed Copy would convert an int member to float bits.
        if (target is Variable payTgt && optionalMembersByName.ContainsKey(payTgt.Name))
            target = UnionPayloadStoreTarget(payTgt, value, stmt.Value);

        // `s = <instance>` -- the value's name resolves to a constructed instance's
        // anchor: `return Cls(...)` inside an @inline `__get__` mints `__cN` and the
        // expansion's result temp ALIASES it, so a descriptor read assigned to a name
        // arrived here as `s = tmp` with the instance already built behind the alias.
        // The anchor has no byte to copy -- its storage lives under flattened field
        // names -- so the target becomes another NAME for the instance, the same way
        // `self.f = <instance>` files its field instead of copying a byte. Without the
        // alias the scalar copy below read the temp's slot, which nothing ever wrote.
        string? instSrcName = value switch
        {
            Variable ivv => ivv.Name,
            Temporary itv => itv.Name,
            _ => null,
        };
        // The anchor has to carry a class, not just live in virtualInstances: a merge
        // like `x = 7 / x = Pair()` keeps the name virtual (the union records "may be
        // an instance on some path") but drops its instanceClasses entry, so aliasing
        // to it binds the target to an anchor whose fields were never written on the
        // scalar arm. A classless "anchor" is exactly the ambiguous shape the maybe
        // check below refuses -- it is not a structural source.
        string? instAnchor = instSrcName != null
            && ClassedInstanceAnchor(FollowAliases(instSrcName))
            ? FollowAliases(instSrcName) : null;
        // `h = xs[i]` where the element read back is the handle of a single-field class held in
        // a heap list: the name receives the handle, so it carries the class and the handle tag
        // the temp carried (the read tagged only the temp).
        if (target is Variable listHandleTgt && value is Temporary listHandleSrc
            && factoryHandleInstances.Contains(listHandleSrc.Name)
            && instanceClasses.TryGetValue(listHandleSrc.Name, out var listHandleCls)
            && listHandleCls != null && ptrRecordClassSize.ContainsKey(listHandleCls))
        {
            instanceClasses[listHandleTgt.Name] = listHandleCls;
            factoryHandleInstances.Add(listHandleTgt.Name);
        }
        else if (target is Variable recordTgt && value is Temporary recordSrc
            && recordHandles.Contains(recordSrc.Name)
            && instanceClasses.TryGetValue(recordSrc.Name, out var recordHandleCls) && recordHandleCls != null)
            TagListElement(recordTgt.Name, recordHandleCls);
        if (target is Variable instTgt && instAnchor != null)
        {
            variableAliases[instTgt.Name] = instAnchor;
            if (instanceClasses.TryGetValue(instAnchor, out var instCls) && instCls != null)
                instanceClasses[instTgt.Name] = instCls;
            virtualInstances.Add(instTgt.Name);
        }
        else if (value is ArrayBase abRet && target is Variable arrTgt)
            CopyArrayIdentity(arrTgt.Name, abRet.ArrayName);
        else if (!(value is NoneVal)
            && !(value is Variable arrVal && arraySizes.ContainsKey(arrVal.Name))
            && !(value is Variable anchorV && ClassedInstanceAnchor(anchorV.Name)))
        {
            // The value may still BE an instance on some path -- `y = x or 0`,
            // `y = x if c else 0` -- and then this scalar Copy would read the
            // object's missing scalar byte. The name target asks the question the
            // tuple return asks. A source the definite record already answers
            // (`c = a` where a is a constructed instance) is exempt: for it the
            // Copy+alias below is the intended lowering -- the single-field
            // collapse hands the field's own byte, and a multi-field carrier was
            // diverted into the anchor-alias branch above before reaching here.
            if (InstanceClassOfValueExpr(stmt.Value) is null
                && MaybeInstanceClassOfExpr(stmt.Value) is { } assignMaybeCls)
            {
                throw UserError(
                    $"the assignment source for '{varExpr.Name}' cannot be an instance of "
                    + $"'{assignMaybeCls}': a PyMCU instance is flattened to compile-time "
                    + "storage -- its fields live at their own slots and the name itself "
                    + "has no bytes a scalar slot can hold", stmt.Value);
            }
            storeReadsItsTarget = ReadsName(stmt.Value, varExpr.Name);
            try { Emit(new Copy(value, target)); }
            finally { storeReadsItsTarget = false; }
        }

        // RFC 0015: a buffer pointer that lands here -- by the copy just emitted or
        // by the alias the tail below records -- brings its length with it as a
        // fact of the value. Recording it under the target's resolved name keeps
        // `len(x)` answerable even where the value-tracking alias is the part that
        // does not survive a loop's labels. A non-buffer value arriving under the
        // same name clears whatever fact a previous binding left.
        if (target is Variable pairTgt)
            NoteBufferLen(pairTgt.Name, BufferLenOfVal(value));

        // RFC 0009: a name that can hold a runtime optional gets its tag byte written
        // alongside every payload write -- including `x = None`, which emits no payload
        // copy at all. Capable-by-precompute covers the ordering hole (a definite write
        // on the arm that lowers before the optional one); TagOfVal covers names the
        // precompute could not see, like a result temp bound mid-expression.
        if (target is Variable optTgt
            && (IsOptionalCapableName(optTgt.Name, varExpr.Name) || TagOfVal(value) != null))
            EmitOptionalTagWrite(optTgt, stmt.Value, value);

        // A call that hands back None, stored into a module global from inside a function: the
        // store lowers to nothing (None has no byte), so the global keeps its old value and every
        // later `is None` test answers for a state the program does not reach. The prepass
        // refuses the calls it can read; this one catches the rest (an imported function).
        if (value is NoneVal && stmt.Value is CallExpr { Callee: VariableExpr noneCallee } && target is Variable noneStoreTgt
            && mutableGlobals.ContainsKey(noneStoreTgt.Name) && !AtModuleLevelScope
            && !IsOptionalCapableName(noneStoreTgt.Name, varExpr.Name)
            && !noneValuedNames.Contains(noneStoreTgt.Name)
            && ResolveCallee(noneCallee.Name) is { } noneFn
            && (functionParams.ContainsKey(noneFn) || inlineFunctions.ContainsKey(noneFn))
            && !classNames.Contains(noneFn) && !classFieldLayout.ContainsKey(noneFn))
            throw UserError(
                $"'{varExpr.Name}' is a module global and this call hands back None: the assignment "
                + "would be dropped and the global would keep its old value. A module global that can be "
                + $"None has to say so: declare it `{varExpr.Name}: Optional[{(mutableGlobals.TryGetValue(noneStoreTgt.Name, out var noneSlot) && noneSlot is not (DataType.FLOAT or DataType.GC_REF or DataType.UNKNOWN) ? TypeName(noneSlot) : "uint8")}] = ...` "
                + "where it is first assigned.", stmt);

        // RFC 0001 Model B (register handle): `x = make()` where make is a non-@inline
        // factory returning a single-field ZCA (VisitReturn already lowers the callee's
        // body to hand back the field as a scalar; see Statements.cs). `x` IS that scalar,
        // tracked as a factory-handle instance so a call site that finds the method already
        // outlined passes `x` itself as the field (Call.cs). But a method call site that
        // reaches this same instance through the ordinary force-inline/virtual-construction
        // path instead resolves `self.<field>` to the flattened `<inst>_<field>` convention
        // every DIRECTLY-constructed instance uses -- a name this assignment never wrote, so
        // it read as zero. Mirror the handle into that name too, so either dispatch finds the
        // right value (#429).
        if (target is Variable handleTgt && factoryHandleInstances.Contains(handleTgt.Name)
            && instanceClasses.TryGetValue(handleTgt.Name, out var handleCls) && handleCls != null
            && classFieldLayout.TryGetValue(handleCls, out var handleLayout) && handleLayout.Count == 1
            && !(value is NoneVal))
        {
            var (hField, hType, _) = handleLayout[0];
            Emit(new Copy(value, new Variable(handleTgt.Name + "_" + hField,
                DataTypeExtensions.StringToDataType(hType))));
        }

        // `x = None` on an UNANNOTATED local, and its mirror.
        //
        // None-ness is a compile-time property here: a parameter defaulting to None, a field
        // assigned None and an annotated local all record it, and `x is None` and `if x:` read
        // that record. The bare `x = None` was the one binding that did not, so the record
        // said nothing, `if x is None:` answered FALSE, and the branch that would have given
        // `x` a value was dropped -- leaving a read of a name nothing ever wrote. That is the
        // shape `if end is None: end = len(buf)` has, which is how a bus driver spells an
        // optional bound.
        //
        // The Remove is the half that matters just as much: `x = None` then `x = 5` has to stop
        // being None, or the assignment that fixed it is the one the compiler ignores.
        // The SOURCE has to be the None literal, not a NoneVal result. A constructor whose
        // `__init__` returns void also hands back NoneVal, and marking the instance as None
        // made `match p:` report that the subject's class was not known -- for a program that
        // had just built it one line above.
        if (target is Variable noneTgt)
        {
            // The CallExpr clause is `x = getattr(module, "x", None)` with the attribute
            // missing: the call resolves to its None default at compile time, so the name
            // is None-valued the same as if the literal had been written (IsNoneValued
            // knows the shape; a constructor call returns false there and stays exempt).
            if (stmt.Value is NoneLiteral
                || (stmt.Value is CallExpr && IsNoneValued(stmt.Value))
                || (stmt.Value is CallExpr && ReferenceEquals(value, lastNoneCallResult))
                // `w = alarm.wake_alarm`: a module global or a field the marks call None.
                || (stmt.Value is MemberAccessExpr && IsNoneValued(stmt.Value, bareNameFallback: false)))
            {
                NoteNoneValued(noneTgt.Name);
            }
            else if (value is not NoneVal) noneValuedNames.Remove(noneTgt.Name);
        }

        if (value is Variable vv2 && target is Variable tv2)
        {
            variableAliases[tv2.Name] = instAnchor ?? vv2.Name;
            // `y = x.n` on a single-field collapse: the val is the field's byte sharing
            // the carrier's name -- the alias still tracks the byte, but the class must
            // not follow it onto y.
            if (ValIsScalarView(value)) scalarMaskedNames.Add(tv2.Name);
            // An alias to an INSTANCE is structural, not value-tracking: WHICH OBJECT the name
            // stands for does not depend on which path ran, so it has to survive a label. Filed
            // as value-tracking, it was dropped by the first label a loop emits, and
            // `wd = microcontroller.watchdog` followed by `wd.feed()` inside a `while` became a
            // method call on an integer -- while the same two lines with no loop between them
            // compiled (#259). That binding is how every compat-layer namespace is spelled:
            // `alarm.pin`, `alarm.time`, `microcontroller.cpu`, `microcontroller.watchdog`.
            //
            // A write to either name still clears it, through ForgetBindingFacts.
            // A produced carrier counts the same as an anchored instance: `x = Pair()
            // if flag else Pair()` lands as `x = tN` where tN only CARRIES the class,
            // and dropping the alias at the next label makes x answer as a scalar
            // slot the construction never wrote (silentfix5).
            // An alias to a BUFFER is structural for the identical reason an instance
            // alias is: WHICH ARRAY the name stands for does not depend on which path
            // ran. Filed as value-tracking, the alias this statement's own preamble
            // bound above (`alias = buf`, BindSequenceAlias) was dropped by the very
            // next label the surrounding code emits -- UART's own TX/retry loop inside
            // the next statement's print() did it here -- and `head(alias)` read
            // alias's own unbacked scalar slot instead of buf's address (fieldbuf
            // rebase onto silentfix5, probe 786).
            if (instAnchor == null && ReceiverClassThroughAliases(vv2.Name) is null
                && ProducedInstanceClassOf(value) is null
                && !IsBufferStorageName(vv2.Name))
                valueTrackingAliases.Add(tv2.Name);
        }
        else if (value is Temporary tSrc && target is Variable tDst)
        {
            if (instAnchor == null && listVarElemTypes.TryGetValue(tSrc.Name, out var carriedListElem))
            {
                // `row = cells[y]` on a list[list[T]]: the value is a scratch temp
                // carrying an inner-list pointer, and copy propagation folds the
                // Copy into the load so the temp's slot is never written -- an
                // alias to it resolves later subscripts to a dead name. The
                // receiving name is itself the list var: its own slot holds the
                // pointer, which is where len()/row[i]/append must look.
                listVarElemTypes[tDst.Name] = carriedListElem;
                if (listVarElemClass.TryGetValue(tSrc.Name, out var carriedListCls))
                    listVarElemClass[tDst.Name] = carriedListCls;
                if (listInnerElemTypes.TryGetValue(tSrc.Name, out var carriedInner))
                    listInnerElemTypes[tDst.Name] = carriedInner;
                else
                    listInnerElemTypes.Remove(tDst.Name);
                if (IsTupleBound(tSrc.Name)) tupleBoundNames.Add(tDst.Name);
                else tupleBoundNames.Remove(tDst.Name);
            }
            else
            {
                // instAnchor, not tSrc: a mid-chain scratch name is where member reads
                // stop (Temporary.IsScratchName ends the walk), so `s = <call>` would
                // flatten `s.field` to a slot the constructor never wrote.
                variableAliases[tDst.Name] = instAnchor ?? tSrc.Name;
                // The text a call result holds is filed under the result temp, and this alias is
                // value-tracking: the next label (the exit of any later @inline expansion) drops
                // it, and `print(t)` then streamed the interned id. The binding owns the text.
                if (instAnchor == null && CompileTimeTextOf(tSrc) is { } retText)
                    strConstantVariables[tDst.Name] = retText;
                // The temp stands for a scalar view of shared storage (`y = make().n`):
                // the byte aliases across, the class does not.
                if (ValIsScalarView(value)) scalarMaskedNames.Add(tDst.Name);
                // The same rule the Variable branch applies: an alias to an INSTANCE
                // is structural -- which object the name stands for does not depend
                // on which path ran, so it must survive a label. `r = decode_bits(p)`
                // binds r to the handle the inlined call returned; filed as
                // value-tracking, the first label a later statement emitted dropped
                // it, and `r.code[i]` resolved to a phantom `r_code` slot. A produced
                // carrier is structural for the same reason (`x = Pair() if flag
                // else Pair()` arrives as `x = tN`, tN stamped but no anchor).
                if (instAnchor == null && ReceiverClassThroughAliases(tSrc.Name) is null
                    && ProducedInstanceClassOf(value) is null)
                    valueTrackingAliases.Add(tDst.Name);
            }
        }

        if (string.IsNullOrEmpty(currentFunction))
        {
            if (value is Constant c && target is Variable tv3)
            {
                if (!mutableGlobals.ContainsKey(tv3.Name)) constantVariables[tv3.Name] = c.Value;
            }
        }
        else if (target is Variable tv4)
        {
            constantVariables.Remove(tv4.Name);
            // Not folded into constantVariables -- see localConstantValues -- but remembered,
            // so a call that passes this name can bind the callee's parameter as the constant
            // it is (PyMCU#327).
            RecordLocalConstant(tv4.Name, value, stmt.Value, stmt.AnnotatedType, tv4.Type);
        }
    }

    // The class a CallExpr delivers to its assignment target: a constructor's own
    // (`x = Pin(...)`), a base-class method's declared ZCA return, `mod.Cls(...)`, a
    // method whose body returns `Cls(...)` (`pcf.get_pin`), a module-level singleton's
    // nested class (`mod.singleton.Nested(...)`), or a factory function's
    // `return Cls(...)`. "" when the call hands back a plain value.
    private string ResolveAssignedCallClass(CallExpr call)
    {
        string resolvedClass = "";
        if (call.Callee is VariableExpr calleeVar)
        {
            resolvedClass = ResolveCallee(calleeVar.Name);
        }
        // A base-class call whose declared return type is a ZCA class, in either spelling:
        // `super().split(raw)` and `Base.split(self, raw)`. Without this the target is never
        // registered as that class, so the constructor inside the base body builds into an
        // anonymous `__cN` and the caller reads `p_a` / `p_b`, names nothing ever writes. It
        // read two unwritten slots as zero, silently (PyMCU#157). The module branch below
        // covers `m.Pin(...)`; a CLASS receiver is a different thing and had no branch.
        if (string.IsNullOrEmpty(resolvedClass)
            && TryResolveBaseCallClass(call) is { } baseRt)
        {
            resolvedClass = baseRt;
        }

        if (call.Callee is MemberAccessExpr calleeMem && calleeMem.Object is VariableExpr objVar)
        {
            if (modules.ContainsKey(objVar.Name))
            {
                // Resolve a module alias (import machine as m) to the real module
                // name so `m.Pin(...)` resolves the machine_Pin class.
                string realMod = TryImportedAlias(objVar.Name, out var rm) && rm != null
                    ? rm : objVar.Name;
                string mangled = realMod.Replace('.', '_');
                resolvedClass = mangled + "_" + calleeMem.Member;
            }
            else if (string.IsNullOrEmpty(resolvedClass)
                     && TryResolveInstanceMethodAst(objVar.Name, calleeMem.Member) is { } factoryMethod
                     && factoryMethod.Body?.Statements != null)
            {
                // `led = pcf.get_pin(7)`: an ordinary METHOD -- not a constructor -- whose
                // body constructs and returns a class instance. adafruit_pcf8574.py's
                // `get_pin` is exactly this shape: it validates the pin number and hands
                // back `DigitalInOut(pin, self)`. Nothing tagged the assignment target
                // with a class before, so the first method called on it (`led
                // .switch_to_output(...)`) mangled to the undefined `led_switch_to_output`
                // -- the free-function factory case just above resolves the same shape
                // for a bare function name; a method call had no equivalent.
                //
                // Read statically, the same way the free-function factory case does:
                // find a `return ClassName(...)` in the method's own body. The call
                // itself still runs normally (the method is force-inlined at its call
                // site like any other instance method, and validation code such as the
                // assert above executes); this only tells the ASSIGNMENT TARGET what
                // class the value it receives is.
                //
                // Resolved under the DEFINING module's prefix, not the caller's: a
                // cross-module `pcf.get_pin(...)` (adafruit_pcf8574's own shape --
                // PCF8574 and its DigitalInOut return type are both defined in
                // adafruit_pcf8574.py, used from main.py) has `Pin`/`DigitalInOut`
                // written unqualified inside a method that belongs to the OTHER module,
                // and ResolveCallee reads a name against `currentModulePrefix`, which at
                // this assignment is the CALLER's module, not the one that wrote it.
                string savedFactoryPrefix = currentModulePrefix;
                // classModuleMap is keyed by the BARE class name (however InstanceClassOfName
                // answers qualified, e.g. "pinlib_Owner" for a cross-module receiver) -- find
                // the entry whose prefix + bare name reconstructs it, rather than assuming
                // either spelling.
                if (InstanceClassOfName(objVar.Name) is { } recvCls)
                {
                    foreach (var (bareName, modPrefix) in classModuleMap)
                    {
                        if (modPrefix + bareName == recvCls || bareName == recvCls)
                        {
                            currentModulePrefix = modPrefix;
                            break;
                        }
                    }
                }
                try
                {
                    foreach (var fbs in TypeInference.WalkStatements(factoryMethod.Body.Statements))
                        if (fbs is ReturnStmt fr && fr.Value is CallExpr frcall
                            && frcall.Callee is VariableExpr frcv)
                        {
                            string frc = ResolveCallee(frcv.Name);
                            if (inlineFunctions.ContainsKey(frc + "___init__")
                                || overloadedFunctions.Contains(frc + "___init__")
                                || classFieldLayout.ContainsKey(frc))
                                resolvedClass = frc;
                        }
                }
                finally
                {
                    currentModulePrefix = savedFactoryPrefix;
                }
            }
        }

        // `mod.singleton.Nested(...)` -- a nested class reached through a module-level
        // singleton, which is how a compat layer spells a submodule (alarm.time.TimeAlarm,
        // alarm.pin.PinAlarm). The branch above resolves `m.Pin(...)`, ONE member access
        // deep; this is two, and nothing covered it.
        //
        // The consequence was not a diagnostic about the constructor. With resolvedClass
        // empty, the assignment never set pendingConstructorTarget, so the constructor
        // minted an anonymous `__cN`, tagged THAT with the class, and left the named
        // variable untagged. A later `o.field` then resolved against a name carrying no
        // class and reported "'field' is not a member of a numeric value" -- pointing at
        // the field read, one function away from the assignment that lost the type.
        //
        // Ordering made it look like something else entirely: whether the read reached the
        // untagged name or the tagged `__cN` depended on what had been expanded first, so
        // an @inline call before the read failed and the same call after it passed
        // (PyMCU#271).
        if (string.IsNullOrEmpty(resolvedClass)
            && call.Callee is MemberAccessExpr nestMem
            && nestMem.Object is MemberAccessExpr ownerMem
            && ownerMem.Object is VariableExpr ownerModVar
            && modules.ContainsKey(ownerModVar.Name))
        {
            string ownerMod = TryImportedAlias(ownerModVar.Name, out var orm) && orm != null
                ? orm : ownerModVar.Name;
            string ownerKey = ownerMod.Replace('.', '_') + "_" + ownerMem.Member;
            if (instanceClasses.TryGetValue(ownerKey, out var ownerCls) && ownerCls != null)
                resolvedClass = ownerCls + "_" + nestMem.Member;
        }

        // Factory: `a = setup()` where setup returns ClassName(...) -- an @inline
        // function, or a plain one force-inlined because its return is a ZCA
        // construction with no ABI form (Core.cs ForceInlineClassReturningFactories).
        // Resolve to the returned ZCA class so the tracking below treats `a` as that
        // instance and its methods inline (otherwise `a.read()` mangles to an
        // undefined flattened name like main.a_read and fails at link).
        //
        // The body's `return ClassName(...)` is read under the DEFINING module's
        // prefix, the same gap the instance-method factory above carries: a class
        // defined in the factory's own module (`def make(): return I2C(1, 2)` in
        // layer.py) resolves to nothing under the caller's imports.
        if (!string.IsNullOrEmpty(resolvedClass)
            && !inlineFunctions.ContainsKey(resolvedClass + "___init__")
            && !overloadedFunctions.Contains(resolvedClass + "___init__")
            && inlineFunctions.TryGetValue(resolvedClass, out var factoryFn)
            && factoryFn?.Body?.Statements != null)
        {
            string savedFactoryPrefix = currentModulePrefix;
            if (functionModulePrefix.TryGetValue(resolvedClass, out var factoryPrefix))
                currentModulePrefix = factoryPrefix;
            try
            {
                foreach (var bs in TypeInference.WalkStatements(factoryFn.Body.Statements))
                    if (bs is ReturnStmt r && r.Value is CallExpr rcall && rcall.Callee is VariableExpr rcv)
                    {
                        var rc = ResolveCallee(rcv.Name);
                        if (inlineFunctions.ContainsKey(rc + "___init__") || overloadedFunctions.Contains(rc + "___init__")
                            || classFieldLayout.ContainsKey(rc))
                            resolvedClass = rc;
                    }
            }
            finally
            {
                currentModulePrefix = savedFactoryPrefix;
            }
        }

        return resolvedClass;
    }

    // `x = ClassName(args)` constructor target: set up the (virtual) constructor
    // expansion state. Falls through to the inline-expansion path that follows.
    // Returns the instanceClasses key this setup tagged, or null when the call
    // builds no instance -- the generic write sweep needs the exemption: it runs
    // AFTER this mark and must not take it back down with the stale ones.
    private string? EmitConstructorTargetSetup(AssignStmt stmt, VariableExpr varExprCtor)
    {
        if (stmt.Value is CallExpr call)
        {
            // RFC 0008: `x = open("file", "rb")` names its handle like a constructor
            // names its instance -- the handle is a compile-time object, and this is
            // the channel that tells open() which key to mint it under.
            if (call.Callee is VariableExpr { Name: "open" }
                && !functionParams.ContainsKey("open") && !inlineFunctions.ContainsKey("open"))
            {
                string openName = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + varExprCtor.Name
                    : (!string.IsNullOrEmpty(currentFunction)
                        ? currentFunction + "." + varExprCtor.Name
                        : varExprCtor.Name);
                if (!string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix))
                {
                    string mutableGlobalKey = currentModulePrefix + varExprCtor.Name;
                    if (mutableGlobals.ContainsKey(mutableGlobalKey))
                        openName = mutableGlobalKey;
                }
                instanceClasses[openName] = RomfsClassMark;
                pendingConstructorTarget = openName;
                virtualInstances.Add(openName);
                return openName;
            }

            string resolvedClass = ResolveAssignedCallClass(call);

            if (!string.IsNullOrEmpty(resolvedClass) && (inlineFunctions.ContainsKey(resolvedClass + "___init__") ||
                                                         overloadedFunctions.Contains(resolvedClass + "___init__")))
            {
                string qualifiedName = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + varExprCtor.Name
                    : (!string.IsNullOrEmpty(currentFunction)
                        ? currentFunction + "." + varExprCtor.Name
                        : varExprCtor.Name);
                // When the target variable is a module-level mutable global (e.g. declared at
                // top level in an entrypoint-less script), use its global name so that later
                // method lookups on the global variable resolve the class type correctly.
                if (!string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix))
                {
                    string mutableGlobalKey = currentModulePrefix + varExprCtor.Name;
                    if (mutableGlobals.ContainsKey(mutableGlobalKey))
                        qualifiedName = mutableGlobalKey;
                }
                instanceClasses[qualifiedName] = resolvedClass;
                pendingConstructorTarget = qualifiedName;
                virtualInstances.Add(qualifiedName);
                return qualifiedName;
            }
            else if (call.Callee is VariableExpr facVar
                     && functionReturnTypes.TryGetValue(ResolveCallee(facVar.Name), out var facRt)
                     && facRt != null && zcaFactoryClasses.ContainsKey(facRt)
                     && !inlineFunctions.ContainsKey(ResolveCallee(facVar.Name)))
            {
                // RFC 0001 Model B: `x = make()` where make is a non-@inline factory
                // returning a single-field ZCA. The call yields the packed field as a
                // scalar; track `x` as a handle instance so x.method() (which must be
                // @outline) passes that scalar as the field arg. Crucially we do NOT set
                // pendingConstructorTarget or add to virtualInstances -- the assignment
                // proceeds normally so `x` actually receives the returned handle.
                //
                // SlotInstanceKey, not a bare currentFunction/currentInlinePrefix
                // qualification: a module-level `led = get_pin(7)` runs inside the
                // synthesized/explicit main as module init, and every LATER reference to
                // `led` resolves it as a module global under its bare name -- the same
                // reason SlotInstanceKey exists for a direct constructor target a few
                // lines up. Tracking the handle under the function-qualified "main.led"
                // pointed the class tag at a name the call site never looked up, so
                // `led.value(1)` found no class and mangled to the undefined `led_value`
                // (adafruit_pcf8574's `pcf.get_pin(7)` is exactly this shape).
                string qn = SlotInstanceKey(varExprCtor.Name);
                instanceClasses[qn] = facRt;
                factoryHandleInstances.Add(qn);
                return qn;
            }
        }
        return null;
    }

    // The class a base-class method call returns, for the two spellings of one construct:
    // `super().m(...)` and `Base.m(self, ...)`. Returns null when the call is not one of those,
    // or when its declared return type is not a class this compiler builds with a constructor.
    private string? TryResolveBaseCallClass(CallExpr call)
    {
        if (call.Callee is not MemberAccessExpr mem) return null;

        string callee;
        if (mem.Object is CallExpr { Callee: VariableExpr { Name: "super" } })
        {
            string childClass = methodInstanceTypes.TryGetValue(currentFunction, out var mit)
                ? mit
                : (string.IsNullOrEmpty(currentModulePrefix)
                    ? ""
                    : currentModulePrefix[..^1]);
            if (!classBasePrefixes.TryGetValue(childClass, out var basePrefix)) return null;
            callee = basePrefix + mem.Member;
        }
        else if (mem.Object is VariableExpr clsVe && classNames.Contains(clsVe.Name))
        {
            callee = ResolveCallee(clsVe.Name) + "_" + mem.Member;
        }
        else return null;

        if (!functionReturnTypes.TryGetValue(callee, out var rt) || string.IsNullOrEmpty(rt)) return null;
        if (rt is "None" or "void") return null;

        foreach (var key in new[] { ResolveCallee(rt), currentModulePrefix + rt, rt })
            if (inlineFunctions.ContainsKey(key + "___init__")
                || overloadedFunctions.Contains(key + "___init__"))
                return key;

        return null;
    }

    // `obj.member = v`: assign through a member-access target — ZCA field stores
    // (slot/Model A), property-less member writes, and the related dispatch.
    // `self.buf` as the program spells it, for a diagnostic. Falls back to the member name
    // alone when the receiver is not a plain name.
    private static string FormatMemberTarget(MemberAccessExpr mem)
        => mem.Object is VariableExpr mv ? mv.Name + "." + mem.Member : mem.Member;

    // True while lowering a constructor body, at any nesting depth inside it. A method is
    // named `<Class>___init__` when compiled on its own and carries an `...__init__` inline
    // prefix when force-inlined at a construction site, so both spellings are checked.
    private bool IsInsideInit()
    {
        // Ordinary @inline uses `inlineN.__init__.`. super()/unbound expansion of a
        // base ctor uses `inlineN___init___` (underscore form). Either one is still
        // the constructor: `self.format = MVLSBFormat()` in adafruit_framebuf is
        // written in FrameBuffer.__init__, and refusing it as "not a field" after
        // super() expanded is the same write the layout skips inside __init__.
        static bool IsInit(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            if (s == "__init__") return true;
            if (s.EndsWith("___init__", StringComparison.Ordinal)) return true;
            if (s.EndsWith(".__init__", StringComparison.Ordinal)) return true;
            if (s.Contains(".__init__.", StringComparison.Ordinal)) return true;
            if (s.Contains("___init___", StringComparison.Ordinal)) return true;
            return false;
        }

        if (IsInit(currentFunction)) return true;
        if (string.IsNullOrEmpty(currentInlinePrefix)) return false;
        if (IsInit(currentInlinePrefix)) return true;
        // The prefix is a dotted chain of expansions (`inline1.__init__.`); any __init__ link
        // in it means this statement came from a constructor body.
        foreach (var part in currentInlinePrefix.Split('.'))
            if (IsInit(part)) return true;
        return false;
    }

    /// <summary>
    /// The enum member an assignment target names, or null when it names anything else.
    ///
    /// BOTH spellings, because they were three different programs. `Color.RED = 9` with the
    /// enum in the same file reported a name-resolution failure; imported by name it built and
    /// dropped the write; and reached through the module -- `import cfg` then
    /// `cfg.Color.RED = 9` -- the write LANDED and the member read 9, which is the one answer
    /// CPython never gives. One statement, three outcomes, chosen by how the enum was
    /// imported. The caret goes on the first token of the target, as the const-reassignment
    /// guard above puts it.
    /// </summary>
    private (string Cls, string Member, ASTNode At)? EnumMemberAssignTarget(Expression target)
    {
        if (target is not MemberAccessExpr mem) return null;
        return mem.Object switch
        {
            // `Color.RED = ...`
            VariableExpr cv when IsEnumMemberTarget(cv.Name, mem.Member)
                => (cv.Name, mem.Member, (ASTNode)cv),
            // `cfg.Color.RED = ...`
            MemberAccessExpr { Object: VariableExpr mv } dotted
                when IsEnumMemberTarget(dotted.Member, mem.Member)
                => (dotted.Member, mem.Member, (ASTNode)mv),
            _ => null,
        };
    }

    /// <summary>
    /// True when `cls.member` names an EXISTING member of an enum.
    ///
    /// Existing is the whole test, and it is CPython's: `Color.RED = 9` raises
    /// `AttributeError: cannot reassign member 'RED'`, while `Color.NOPE = 9` on the same enum
    /// is allowed, because only a member is protected. Measured against CPython 3.14 rather
    /// than assumed, so a name that is not a member keeps whatever this compiler already does
    /// with it instead of being refused by a rule Python does not have.
    /// </summary>
    private bool IsEnumMemberTarget(string cls, string member)
    {
        if (!enumClassNames.Contains(cls)) return false;
        string pfx = classModuleMap.TryGetValue(cls, out var p) ? p : currentModulePrefix;
        return globals.ContainsKey(pfx + cls + "_" + member)
            || globals.ContainsKey(cls + "_" + member);
    }

    /// <summary>CPython's sentence, plus the thing to do instead.</summary>
    private static string EnumMemberAssignMessage(string cls, string member) =>
        $"cannot reassign enum member '{cls}.{member}' -- a member IS its value, and the name " +
        "is fixed to it. Bind a variable to the member if you need something that changes " +
        $"(`limit = {cls}.{member}`), or use a plain class attribute for a value meant to be " +
        "written.";

    /// Whether `name.member` names a member of the module `name` (an import or its alias) rather
    /// than a field of a local that shares the spelling.
    private bool IsModuleReference(string name, string member) =>
        modules.ContainsKey(name)
        && (InstanceClassOfName(name) == null ? !LocalScopeBinds(name) : NamesAModuleMember(name, member));

    private void EmitMemberAssign(AssignStmt stmt, MemberAccessExpr memExpr2, Val value)
    {
        RejectAssignmentToAMethod(memExpr2);
        NoteFieldStore(memExpr2, stmt.Value, value);

        // `m.x = v` / `import m as q; q.x = v`: a store into another module's global. It fell
        // through to the field-store tracking below, which recorded the value as a constant and
        // emitted nothing, so the module's own functions kept reading the old value.
        if (memExpr2.Object is VariableExpr storeMod && IsModuleReference(storeMod.Name, memExpr2.Member))
        {
            string storeBase = TryImportedAlias(storeMod.Name, out var storeReal) && storeReal != null
                ? storeReal.Replace('.', '_') : storeMod.Name;
            string storeKey = storeBase + "_" + memExpr2.Member;
            if (moduleFnDispatch.ContainsKey(storeKey) && stmt.Value is VariableExpr crossStored)
            {
                string crossFn = ModuleFnAlias(crossStored.Name) is { } crossModuleFn && !LocalScopeBinds(crossStored.Name)
                    ? crossModuleFn : ResolveCallee(crossStored.Name);
                Emit(new Copy(new FunctionRef(crossFn), new Variable(storeKey, DataType.FUNCREF)));
                return;
            }
            if (moduleFnAliases.TryGetValue(storeKey, out var storeFn))
                throw UserError(
                    $"'{storeMod.Name}.{memExpr2.Member}' is bound to the function '{storeFn}' at compile time, "
                    + "so it cannot be assigned from another module: a call through the name is lowered to a "
                    + "direct call and never reads the assignment.", memExpr2);
            if (IsTaggedGlobalKey(storeKey) && mutableGlobals.TryGetValue(storeKey, out var sharedType))
            {
                // An optional module global of that module: the payload when there is one, then the tag,
                // exactly as the module's own functions store it.
                var sharedTgt = new Variable(storeKey, sharedType);
                RefuseNonNumberStoreToSharedGlobal(sharedTgt, stmt.Value, value);
                if (stmt.Value is not NoneLiteral && value is not NoneVal)
                    Emit(new Copy(value, UnionPayloadStoreTarget(sharedTgt, value, stmt.Value)));
                EmitOptionalTagWrite(sharedTgt, stmt.Value, value);
                constantVariables.Remove(storeKey);
                return;
            }
            if (mutableGlobals.TryGetValue(storeKey, out var storeType)
                && !strConstantVariables.ContainsKey(storeKey) && !floatModuleConstants.ContainsKey(storeKey))
            {
                // The module's own scan typed this global from the module's own assignments, which
                // never saw this store, so only a value the slot's type holds is stored. A float into
                // an integer slot, a str, a tuple, a list or None cannot be, and each used to be
                // dropped or stored as an id.
                bool holds = value is Constant or Variable or Temporary
                    && stmt.Value is not (StringLiteral or TupleExpr or ListExpr or DictExpr or SetExpr)
                    && !(GetValType(value) == DataType.FLOAT && storeType != DataType.FLOAT);
                if (!holds)
                    throw UserError(
                        $"'{storeMod.Name}.{memExpr2.Member}' is a number slot of module '{storeBase}', typed by that "
                        + "module's own assignments, so a store from another module can only put a number of that "
                        + "kind in it (a float, str, tuple, list or None cannot be stored here). Assign it inside "
                        + "the module that defines it, where its type is decided.", stmt.Value);
                Emit(new Copy(value, new Variable(storeKey, storeType)));
                constantVariables.Remove(storeKey);
                return;
            }
            if (globals.ContainsKey(storeKey) || floatModuleConstants.ContainsKey(storeKey))
                throw UserError(
                    $"'{storeMod.Name}.{memExpr2.Member}' is a compile-time constant of module '{storeBase}', "
                    + "so a store from another module would change nothing the module's own code reads. "
                    + "Assign it inside the module that defines it, or give it a value that changes "
                    + "at run time.", memExpr2);
            if (importedModuleAsts.TryGetValue(storeReal ?? storeMod.Name, out var storeAst))
            {
                if (!ModuleBindsName(storeAst, memExpr2.Member))
                    throw UserError(
                        $"a module attribute cannot be created from another module: '{storeBase}' binds no "
                        + $"'{memExpr2.Member}'. Define '{memExpr2.Member}' in '{storeBase}' (a global with a "
                        + "starting value) and assign it from here.", memExpr2);
                throw UserError(
                    $"'{storeMod.Name}.{memExpr2.Member}' is bound in module '{storeBase}' to something that is not a "
                    + "number slot (a function, class, list or instance), and a store from another module "
                    + "would change nothing that module reads. Assign it inside that module.", memExpr2);
            }
        }

        // RFC 0009: an Optional field is phase 2 -- a field store that kept only the
        // payload would drop the tag silently, so the unnarrowed case refuses by name.
        // A union field DOES carry a tag byte, so the store below keeps it honest.
        if (!IsUnionFieldTarget(memExpr2))
            RefuseOptionalPayloadStore(value, stmt.Value);

        // Class variable write: `ClassName.attr = value` and `cls.attr = value` inside a
        // @classmethod. A dict/set literal is a compile-time lookup table (Adafruit CV:
        // `cls.string = {}`); a scalar is a class global.
        if (ClassNameOf(memExpr2.Object) is { } clsOwner)
        {
            string cvName = ClassAttrKey(clsOwner, memExpr2.Member);
            if (stmt.Value is DictExpr de)
            {
                dictLiteralBindings[cvName] = FoldDictConstEntries(de);
                return;
            }
            if (stmt.Value is SetExpr se)
            {
                setLiteralBindings[cvName] = se;
                return;
            }
            if (mutableGlobals.TryGetValue(cvName, out var cvType))
            {
                Emit(new Copy(value, new Variable(cvName, cvType)));
                constantVariables.Remove(cvName);
                return;
            }
            Expression lit = LiteralizeClassAttrValue(stmt.Value);
            if (lit is IntegerLiteral ilCls)
            {
                globals[cvName] = new SymbolInfo { IsMemoryAddress = false, Value = ilCls.Value };
                return;
            }
            if (lit is FloatLiteral flCls)
            {
                floatConstantVariables[cvName] = flCls.Value;
                return;
            }
            if (lit is StringLiteral slCls)
            {
                strConstantVariables[cvName] = slCls.Value;
                // The class body's own `attr = "text"` ALSO reserves a runtime slot
                // (RecordClassAttrInit/Scan.cs always does, whatever case ends up filing the
                // text) and stores the interned id into it, so a GENERIC read -- one that does
                // not go through a compile-time text extractor -- still resolves. A write that
                // happens only after the body closes skipped that half: strConstantVariables
                // alone answers print(), but `x = Fake.attr` (or `x = inst.attr`) still visited
                // this member generically, found no slot and no writer, and copied out of a
                // fabricated, never-written variable (#verify_ir "read-never-written"). Mirror
                // the class body's own shape so both write sites leave the same real storage.
                if (!mutableGlobals.ContainsKey(cvName))
                {
                    mutableGlobals[cvName] = DataType.UINT8;
                    Emit(new Copy(value, new Variable(cvName, DataType.UINT8)));
                }
                return;
            }
        }

        // Class variable write: `ClassName.attr = value`. The read side resolves ClassName.attr
        // to the mutable class global (via classModuleMap); mirror it here with a real store.
        // Without this the write fell through to the ZCA-field path and was constant-folded into
        // oblivion -- `Counter.count = Counter.count + 1` emitted nothing and the counter stayed 0.
        if (memExpr2.Object is VariableExpr clsVar && classNames.Contains(clsVar.Name))
        {
            string cvPfx = classModuleMap.TryGetValue(clsVar.Name, out var p) ? p : currentModulePrefix;
            string cvName = cvPfx + clsVar.Name + "_" + memExpr2.Member;
            if (mutableGlobals.TryGetValue(cvName, out var cvType))
            {
                Emit(new Copy(value, new Variable(cvName, cvType)));
                constantVariables.Remove(cvName);
                return;
            }
        }

        // RFC 0001 Model B (SRAM slot): inside a slot method, `self.<field> = v` stores back to
        // the instance slot via the `self` pointer at the field's byte offset. The read side
        // (VisitMemberAccess) had this but the write side did not, so a multi-field ZCA's mutating
        // method compiled to nothing -- the mutation was silently dropped (move() left x/y intact).
        if (memExpr2.Object is VariableExpr slotSelf && slotSelf.Name == "self"
            && slotMethodFieldOffsets.TryGetValue(currentFunction, out var slotOffs)
            && slotOffs.TryGetValue(memExpr2.Member, out int slotOff))
        {
            // RFC 0009 Model B: a union field's slot record carries the tag byte
            // next to the payload -- the write keeps both in step.
            if (methodInstanceTypes.TryGetValue(currentFunction, out var mthCls) && mthCls != null
                && IsUnionField(mthCls, memExpr2.Member, out var mthDecl))
            {
                var mPayTy = mthDecl != null ? UnionPayloadType(mthDecl) : DataType.FLOAT;
                EmitSlotUnionFieldStore(currentFunction + ".self", true, slotOff, mPayTy,
                    slotOff + mPayTy.SizeOf(), mthCls, memExpr2.Member, stmt.Value, value, 0);
                return;
            }
            EmitSlotFieldStore(currentFunction + ".self", true, slotOff,
                SlotMethodFieldType(currentFunction, memExpr2.Member), value, 0);
            return;
        }

        // Direct field write on a slot instance outside a method (`p.x = v`): store into the
        // instance slot, mirroring the direct read in VisitMemberAccess. Otherwise it wrote a
        // flattened `p_x` variable disjoint from the slot the methods read.
        if (memExpr2.Object is VariableExpr recordInst)
        {
            string recordKey = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + recordInst.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + recordInst.Name : recordInst.Name);
            foreach (string rk in new[] { recordKey, recordInst.Name })
                if (recordHandles.Contains(rk) && instanceClasses.TryGetValue(rk, out var recordClsW)
                    && TryGetSlotFieldLayout(recordClsW, memExpr2.Member, out int recordOffW, out var recordTyW, out _))
                {
                    EmitSlotFieldStore(rk, true, recordOffW, recordTyW, value, 0);
                    return;
                }
        }
        // `objs[0].f = v` on a list of boxed instances: the element's slot, found by its constant index.
        string? slotElementKey = memExpr2.Object is IndexExpr { Target: VariableExpr slotElemArr } slotElemIdx
            && TryEvalElemConst(slotElemIdx.Index, out int slotElemK)
            ? ResolveNameKey(slotElemArr.Name) + "__" + slotElemK : null;
        if (memExpr2.Object is VariableExpr or IndexExpr && (memExpr2.Object is VariableExpr || slotElementKey != null))
        {
            string slotInstName = memExpr2.Object is VariableExpr slotInstV ? slotInstV.Name : slotElementKey!;
            // Resolve the instance like the read side does: qualify with the inline prefix /
            // current function FIRST (so `self` inside a force-inlined method resolves to the
            // bound slot instance), then fall back to the bare name. Without the qualified form,
            // `self._field = v` in a force-inlined method chased a non-existent alias for bare
            // "self" and the slot store was silently dropped (e.g. sample()'s self._reads += 1).
            string Chase(string s) { while (s != null && variableAliases.TryGetValue(s, out var a)) s = a; return s; }
            string qualified = slotElementKey != null ? slotInstName
                : !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + slotInstName
                    : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + slotInstName : slotInstName);
            string sb = Chase(qualified);
            if (sb == null || !slotInstances.ContainsKey(sb)) sb = Chase(slotInstName);
            if (sb != null && slotInstances.TryGetValue(sb, out var slotArrW)
                && instanceClasses.TryGetValue(sb, out var slotClsW)
                && TryGetSlotFieldLayout(slotClsW, memExpr2.Member, out int slotOffW,
                    out var slotTyW, out int slotTagW))
            {
                // The slot is now the field's storage, whatever the flat name was folded to before: a
                // stale None fact on it made a later read through another name for the same instance
                // (a loop variable over the list) answer `is None` without looking at the slot.
                noneValuedNames.Remove(sb + "_" + memExpr2.Member);
                constantVariables.Remove(sb + "_" + memExpr2.Member);
                // Direct SRAM array (not a pointer): byte-offset store, matching construction.
                int slotTotW = arraySizes.TryGetValue(slotArrW, out var tszW) ? tszW : 0;
                if (slotTagW >= 0)
                    EmitSlotUnionFieldStore(slotArrW, false, slotOffW, slotTyW, slotTagW,
                        slotClsW, memExpr2.Member, stmt.Value, value, slotTotW);
                else
                    EmitSlotFieldStore(slotArrW, false, slotOffW, slotTyW, value, slotTotW);
                return;
            }
        }

        // RFC 0001 Model B (Class[N]): a direct field write on an instance-array element,
        // `arr[i].x = v`. Store through the computed element field address.
        if (memExpr2.Object is IndexExpr iaIdxW
            && TryInstanceArrayFieldAddr(iaIdxW, memExpr2.Member, out var iaWTy,
                out var iaWCls) is { } iaAddrW)
        {
            // A union field's record is payload + trailing tag byte.
            if (iaWCls != null && IsUnionField(iaWCls, memExpr2.Member, out _))
            {
                EmitSlotUnionFieldStoreAddr(iaAddrW, iaWTy, iaWCls, memExpr2.Member,
                    stmt.Value, value);
                return;
            }
            Emit(new StoreIndirect(value, iaAddrW));
            return;
        }

        // The descriptor protocol wins over the `.value` MMIO/collapsed-scalar write below, the
        // same priority Expr.cs gives it on the read side. Without this, `b.value = 5` on a
        // class attribute whose class defines __set__ (adafruit_register's Struct/RWBits/RWBit,
        // or any user descriptor spelled the CircuitPython way) took the register path instead
        // of calling __set__, silently dropping the store into a collapsed scalar the
        // descriptor's own reads never look at (#419).
        if (memExpr2.Member == "value" && IsDescriptorMemberWrite(memExpr2))
        {
            Val descrReceiver = VisitExpression(memExpr2.Object);
            string? descrBaseName = descrReceiver switch
            {
                Variable dv => dv.Name,
                Temporary dt => dt.Name,
                _ => null,
            };
            if (TryDescriptorWrite(descrBaseName, descrReceiver, memExpr2, value))
                return;
        }

        // A class attribute whose class defines __get__ but not __set__ is a NON-DATA
        // descriptor. In CPython, `b.value = v` there creates a per-instance override in
        // `b.__dict__` that shadows the class attribute for every later read through `b` --
        // the class's __get__ is never called again for this instance. PyMCU lays instances
        // out at compile time and has no per-instance dict to create that override in, so
        // there is no correct lowering for this write. Refused by name, the same way an
        // ordinary undeclared field is refused below (out of the `.value` special case,
        // which would otherwise silently take the MMIO/collapsed-scalar path and write to
        // storage the descriptor's __get__ never reads back (#419) -- every later
        // `b.value` keeps answering through __get__ as if the write never happened).
        if (memExpr2.Member == "value" && IsNonDataDescriptorMember(memExpr2, out var ndOwner))
            throw UserError(
                $"'{ndOwner}' has no field 'value' -- assigning it here creates a name of its "
                + "own rather than reaching the object, because PyMCU lays instances out at "
                + "compile time. 'value' is a non-data descriptor here (its class defines "
                + "__get__ but not __set__); CPython would let this write shadow it with a "
                + "per-instance attribute, which PyMCU has no per-instance storage to create. "
                + "Add a __set__ method to make it a data descriptor, or correct the spelling.",
                memExpr2);

        // A field literally named "value" (Base/Sub's `self.value` in #430, but any class is
        // exposed to this) collides with the MMIO/pointer `.value` write below, which has no
        // guard at all here (unlike its read-side counterpart in Expr.cs): every write to
        // `self.value` took the register path regardless of whether the receiver was an
        // actual ZCA instance. For an instance whose fields folded away as compile-time
        // constants (no runtime slot to fail the earlier slot-write check either), the
        // register path's own fallback silently dropped the store: the field never received
        // its value AND was never registered as a constant, so a later read landed on an
        // uninitialized flattened variable. Same guard as the read side.
        if (memExpr2.Member == "value" && !IsKnownInstanceField(memExpr2.Object, "value"))
        {
            var target = VisitExpression(memExpr2.Object);
            var varType = DataType.UINT8;
            var originalName = memExpr2.Object is VariableExpr veObj ? veObj.Name : null;

            // A collapsed single-field anchor IS the field's scalar, not a pointer: `x.value = v`
            // stores at the field's declared (or seed-widened) width, the same store a plain
            // `x = v` does. The pointer rules below minted it at the u8 default (annotated
            // fields truncated at construction) or refused a 16/32-bit write outright. An
            // anchor filed as a pointer alias (`self.value = ptr(addr)`, unannotated) keeps
            // the register-write contract and falls through.
            if (target is Variable anchorVar && IsCollapsedFieldAnchor(memExpr2.Object)
                && !constantAddressVariables.ContainsKey(anchorVar.Name))
            {
                var aw = CollapsedAnchorWidth(memExpr2.Object, anchorVar, stmt.AnnotatedType);
                RegisterAnchorWidth(anchorVar.Name, aw);
                Emit(new Copy(value, new Variable(anchorVar.Name, aw)));
                return;
            }

            // Runtime pointer (from ptr(<runtime addr>), e.g. ptr(BASE + x)): the target
            // Val holds a 16-bit address computed at runtime, so write through it with a
            // StoreIndirect rather than to a compile-time MemoryAddress.
            string? rptName = target switch { Variable rv => rv.Name, Temporary rt => rt.Name, _ => null };
            // The target is a runtime pointer if either the resolved Val or the source
            // variable name is registered as one. Prefer the annotated variable's
            // element width (`p: ptr[uint32]`) over a bare ptr() temp's UINT8 default,
            // so the store uses the declared width instead of a truncated byte.
            DataType? rptElem = null;
            if (rptName != null && runtimePtrVars.TryGetValue(rptName, out var e1)) rptElem = e1;
            if (originalName != null)
            {
                foreach (var k in new[]
                {
                    string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + originalName,
                    string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + originalName,
                    originalName,
                })
                {
                    if (k != null && runtimePtrVars.TryGetValue(k, out var e2)) { rptElem = e2; break; }
                }
            }
            if (rptElem != null)
            {
                Temporary sv = MakeTemp(rptElem.Value);
                Emit(new Copy(value, sv));
                Emit(new StoreIndirect(sv, target, rptElem.Value));
                return;
            }

            // Resolve local ptr[T] compile-time constant address variable
            if (target is Variable ptrVar && constantAddressVariables.TryGetValue(ptrVar.Name, out int ptrAddr))
            {
                DataType elemType = DataType.UINT8;
                if (variableTypes.TryGetValue(ptrVar.Name, out var et)) elemType = et;
                target = new MemoryAddress(ptrAddr, elemType);
                varType = elemType;
            }
            else if (originalName != null && variableTypes.TryGetValue(originalName, out var typeGlob))
                varType = typeGlob;
            else if (originalName != null && !string.IsNullOrEmpty(currentInlinePrefix) &&
                     variableTypes.TryGetValue(currentInlinePrefix + originalName, out var typeInline))
                varType = typeInline;
            else if (target is Variable v2 && variableTypes.TryGetValue(v2.Name, out var vt2))
                varType = vt2;
            else if (target is MemoryAddress m2)
                varType = m2.Type;

            var byteCount = varType.SizeOf();
            switch (byteCount)
            {
                case 1 when target is MemoryAddress ma:
                    Emit(new Copy(value, new MemoryAddress(ma.Address, varType)));
                    break;
                case 1 when target is Variable:
                    Emit(new Copy(value, target));
                    break;
                case 1:
                    throw UserError("Cannot assign to .value of this expression type", memExpr2);
                case 2 when target is MemoryAddress addr:
                {
                    // On 32-bit cores (ARM/RISC-V) MMIO must be a single word-
                    // aligned access; splitting a constant into byte stores would
                    // both break peripheral semantics and miss the atomic register
                    // aliases. Only split on 8-bit AVR (PointerWidth == 2).
                    if (value is Constant constVal && DataTypeExtensions.PointerWidth < 4)
                    {
                        // HIGH byte first, LOW byte second. An 8-bit core reaches a 16-bit
                        // peripheral register through a shared TEMP latch: the high half goes
                        // to TEMP and the write of the LOW byte commits both at once. Storing
                        // low first committed the pair with whatever TEMP held from an earlier
                        // access, so `TCNT1.value = 0x1234` landed as 0x??34 and the high
                        // store that followed only refilled TEMP. Reads keep the opposite
                        // order (low first, which is what latches the high half to read back).
                        int fullValue = constVal.Value;
                        int lowByte = fullValue & 0xFF;
                        int highByte = (fullValue >> 8) & 0xFF;
                        Emit(new Copy(new Constant(highByte), new MemoryAddress(addr.Address + 1, DataType.UINT8)));
                        Emit(new Copy(new Constant(lowByte), new MemoryAddress(addr.Address, DataType.UINT8)));
                    }
                    else
                    {
                        Emit(new Copy(value, new MemoryAddress(addr.Address, DataType.UINT16)));
                    }

                    break;
                }
                case 2:
                    throw UserError("16-bit .value assignment requires constant address", memExpr2);
                case 4 when target is MemoryAddress addr32:
                {
                    // See the 16-bit case: keep 32-bit MMIO stores atomic on
                    // 32-bit targets; only AVR byte-splits constant words.
                    if (value is Constant constVal32 && DataTypeExtensions.PointerWidth < 4)
                    {
                        Emit(new Copy(new Constant(constVal32.Value & 0xFF),         new MemoryAddress(addr32.Address,     DataType.UINT8)));
                        Emit(new Copy(new Constant((constVal32.Value >> 8)  & 0xFF), new MemoryAddress(addr32.Address + 1, DataType.UINT8)));
                        Emit(new Copy(new Constant((constVal32.Value >> 16) & 0xFF), new MemoryAddress(addr32.Address + 2, DataType.UINT8)));
                        Emit(new Copy(new Constant((constVal32.Value >> 24) & 0xFF), new MemoryAddress(addr32.Address + 3, DataType.UINT8)));
                    }
                    else
                    {
                        Emit(new Copy(value, new MemoryAddress(addr32.Address, DataType.UINT32)));
                    }
                    break;
                }
                case 4:
                    throw UserError("32-bit .value assignment requires constant address", memExpr2);
                default:
                    throw UserError("Unsupported type size for .value assignment", memExpr2);
            }
        }
        else
        {
            var objVal = VisitExpression(memExpr2.Object);
            var baseName = objVal is Variable v3 ? v3.Name : (objVal is Temporary t3 ? t3.Name : "");
            if (string.IsNullOrEmpty(baseName)) baseName = AnchorNameOf(memExpr2.Object);
            if (string.IsNullOrEmpty(baseName))
                throw UserError("Unknown member access in assignment: " + memExpr2.Member, memExpr2);
            while (baseName != null && variableAliases.TryGetValue(baseName, out var alias)) baseName = alias;
            if (memExpr2.Object is VariableExpr leftEarlyRecv
                && (loopVarLeftEarly.Contains(ModuleQualifiedLocalKey(leftEarlyRecv.Name))
                    || loopVarLeftEarly.Contains("main." + leftEarlyRecv.Name) || loopVarLeftEarly.Contains(leftEarlyRecv.Name))
                && !variableAliases.ContainsKey(ModuleQualifiedLocalKey(leftEarlyRecv.Name)))
                throw UserError(
                    $"'{leftEarlyRecv.Name}' was the loop variable of a loop over instances that can end early (break or "
                    + "return), so after the loop it is the element where the loop stopped, which is a run-time fact "
                    + "this compiler does not track. Store through the element's list instead.", memExpr2);
            var flattenedName = baseName + "_" + memExpr2.Member;
            // The store twin of the read refusal: a name bound from a call that returned an instance holds only the
            // handle, and `q.v = 5` wrote a field of nothing.
            if (memExpr2.Object is VariableExpr handleRecv && objVal is Variable handleVar && baseName == handleVar.Name
                && !instanceClasses.ContainsKey(baseName) && string.IsNullOrEmpty(InstanceClassOfName(handleRecv.Name))
                && !variableAliases.ContainsKey(baseName) && !producedInstanceClasses.ContainsKey(baseName)
                && !maybeInstanceClasses.ContainsKey(baseName)
                && !variableTypes.ContainsKey(flattenedName) && !mutableGlobals.ContainsKey(flattenedName)
                && !loopVarLeftEarly.Contains(ModuleQualifiedLocalKey(handleRecv.Name))
                && !(functionParams.TryGetValue(currentFunction ?? "", out var handleParams)
                     && handleParams.Any(pn => pn == handleRecv.Name || pn.EndsWith("." + handleRecv.Name)))
                && assignedMemberNamesByClass.Any(kv => kv.Value.Contains(memExpr2.Member)))
                throw UserError(
                    $"'{handleRecv.Name}' is a number here, so a store to its member '{memExpr2.Member}' would write a field of "
                    + "nothing: it holds only the handle of an object a call returned, and the fields of that object live "
                    + "under the callee's own names. Store where the object is bound.", memExpr2);

            // A field write kills the aliases that pointed AT it, exactly as a scalar
            // write does through ForgetBindingFacts: `x = self._f` files
            // variableAliases[x] = <obj>_f for tracking, and this store must end it --
            // otherwise a later `self._f = x` resolves x back to the field itself and
            // folds to a self-copy that emits nothing (an outlined S_m's
            // `self._auto_write = auto_write` restore in adafruit_ht16k33). The field's
            // own OUTGOING alias is untouched: a param-threaded field forwards its
            // writes to the caller's storage through it (held-instance-field).
            localConstantValues.Remove(flattenedName);
            InvalidateAliasesPointingAt(flattenedName);
            // RFC 0015: whatever buffer-pair length this field carried belongs to
            // the value it is about to lose. Every path below that binds a buffer
            // pointer records the new fact itself; the ones that bind anything
            // else must not let the old one answer for them.
            bufferPairLen.Remove(flattenedName);

            // Reaching here on a known class means the member is not one of its fields: every real
            // field write (slot store, write-back, instance array) returned above. The write lands
            // in a flattened `<obj>_<member>` of its own, disjoint from the object, so a misspelled
            // name compiles to a new variable and the field the author meant keeps its old value.
            //
            // Scoped by WHERE the assignment is, not by what the field set says. Inside __init__ an
            // assignment DEFINES a field, so a typo and a new field are the same shape there and
            // nothing can be said; outside it, a `self.<name>` that no __init__ introduced is either
            // a typo or a field that should have been declared, and the fix is the same for both.
            //
            // That scoping is also what keeps this independent of how complete the layout is:
            // inside __init__ an assignment DEFINES a field (at any depth now -- #488 made the
            // layout walk nested blocks), so asking it about a constructor write could never
            // have told a typo from a new field anyway. Outside __init__ the map is the
            // authority this check needs.
            // A class attribute whose class defines __set__ is a DESCRIPTOR, and writing it is
            // calling that method rather than creating a field (#360). Asked here, where the
            // receiver's name is resolved and both it and the value are already lowered, so the
            // rewrite can hand them over without emitting either a second time.
            if (TryDescriptorWrite(baseName, objVal, memExpr2, value))
                return;

            if (deviceConfig.Arch.Length > 0 && !deviceConfig.Arch.Contains("pio")
                && !IsInsideInit()
                && baseName != null
                && instanceClasses.TryGetValue(baseName, out var fieldCls)
                && fieldCls != null
                && classFieldLayout.TryGetValue(fieldCls, out var fieldLay)
                && fieldLay.Count > 0
                && !fieldLay.Any(f => f.Field == memExpr2.Member)
                && !(classBufferFields.TryGetValue(fieldCls, out var bufFlds)
                     && bufFlds.Contains(memExpr2.Member))
                && !(classInstanceFields.TryGetValue(fieldCls, out var objFlds)
                     && objFlds.Contains(memExpr2.Member))
                && !IsKnownMethodName(memExpr2.Member))
                throw UserError(
                    $"'{fieldCls}' has no field '{memExpr2.Member}' -- assigning it here creates a "
                    + "name of its own rather than reaching the object, because PyMCU lays instances "
                    + "out at compile time. Assign it in some method to make it a field, or correct the "
                    + $"spelling. Declared fields: {string.Join(", ", fieldLay.Select(f => f.Field))}",
                    memExpr2);

            // RFC 0009 phase 3: a field that holds BOTH None and scalars across the
            // class's writes is a tagged union -- payload at the widest member's
            // width plus a tag byte. Its stores and reads keep the tag in step;
            // the fold-only None bookkeeping below is the no-tag path.
            if (baseName != null
                && UnionOwnerClass(baseName) is { } ufCls
                && EnsureUnionField(flattenedName, ufCls, memExpr2.Member, out _))
            {
                EmitUnionFieldStore(flattenedName, memExpr2.Member, stmt.Value, value, memExpr2);
                return;
            }

            // A field assigned None has no runtime value; record the flattened name so
            // `obj.field is None` folds to True (IsNoneValued checks this set). A later non-None
            // write clears the mark (the field now holds a real value). Without this the field
            // read 0 and `is None` silently returned False (broke optional/sentinel fields).
            //
            // `self._pin = pin`, where `pin` is a parameter that arrived None, counts as one.
            // That is the whole shape `Optional[X] = None` has once a driver stores it, and the
            // value resolves to the parameter's BINDING rather than to a NoneVal, so testing the
            // Val alone missed it: a later `if self._pin is not None:` in a method then lowered
            // both sides, and the instance that has no pin ran the branch that uses one.
            //
            // A field assigned a bare reference to another recognized ZCA instance
            // (`self.i2c = i2c`: aliasing an existing object, not constructing a new
            // one) must keep that object's IDENTITY -- CPython gives `self.i2c is
            // i2c` True, and a mutation reached through either name is visible
            // through the other. This has to run BEFORE the None check below:
            // `IsNoneValued` chases the same alias/parameter-binding chain this
            // check does, and a source that ultimately resolves to a real,
            // registered instance (constructed with `X()`, whose runtime Val is a
            // placeholder NoneVal because RFC 0006's flattened representation for
            // instance fields does not exist yet) reads back as "None" to that
            // heuristic -- so the write fell into the None bucket below, which
            // marks the field itself None-valued and returns without recording any
            // alias. A later access through the field (`self.i2c.try_lock()`) then
            // resolved its receiver by NAME alone and materialized a SECOND,
            // disjoint copy of the aliased instance's fields instead of reaching
            // the original's storage: measured on adafruit_bus_device.I2CDevice.i2c
            // via Seesaw, where `ss.i2c_device.i2c` and the `i2c_bus` it was built
            // from diverged into two flattened names (`ss_i2c_device_i2c__locked`
            // and `i2c_bus__locked`) that a lock/unlock through one never updated
            // for the other. Checked against the AST (`stmt.Value`), not the
            // possibly-placeholder `value` Val, and against the same qualified-name
            // candidates and alias chase AnchorNameOf's VariableExpr case uses, so
            // an aliased parameter resolves inside a force-inline expansion too.
            if (stmt.Value is VariableExpr aliasSrcVe)
            {
                string? aliasKey = null;
                // Qualified candidates ONLY -- no bare-name fallback. A bare name
                // here can coincidentally collide with an UNRELATED module-level
                // instance of the same spelling (fixtures/float-compare-sole-use:
                // `Timeout.__init__(self, t: float)` binds a scalar parameter
                // named `t`, force-inlined for the module-level `t = Timeout(0.1)`
                // -- the bare candidate "t" then matched the OUTER instance's OWN
                // registration in instanceClasses, and `self._t` got aliased to
                // the Timeout instance itself instead of storing the float. The
                // qualified forms (inline-frame-scoped, function-scoped) cannot
                // make that mistake: a scalar parameter is never registered under
                // either of them, only a genuine aliased instance is.
                foreach (var aliasCand in new[]
                         {
                             currentInlinePrefix + aliasSrcVe.Name,
                             string.IsNullOrEmpty(currentFunction)
                                 ? null : currentFunction + "." + aliasSrcVe.Name,
                         })
                {
                    if (aliasCand == null) continue;
                    string aliasCur = aliasCand;
                    for (int ad = 0; ad < 20 && variableAliases.TryGetValue(aliasCur, out var aliasNx); ad++)
                    {
                        if (aliasNx == null || aliasNx.StartsWith("tmp_", StringComparison.Ordinal)) break;
                        aliasCur = aliasNx;
                    }
                    if (instanceClasses.ContainsKey(aliasCur)) { aliasKey = aliasCur; break; }
                }
                if (aliasKey != null)
                {
                    instanceClasses[flattenedName] = instanceClasses[aliasKey];
                    variableAliases[flattenedName] = FollowAliases(aliasKey);
                    virtualInstances.Add(flattenedName);
                    noneValuedNames.Remove(flattenedName);
                    return;
                }
            }

            // A call is the one NoneVal that is not a None source: a constructor's void
            // __init__ hands it back too, and `self._src = Counted(0)` is the field
            // receiving the instance the constructor built -- marking it None folded
            // `while not self._src:` to an always-true loop that polled nothing (the
            // plain-name assign guards `x = C()` the same way). Every other NoneVal --
            // the literal, a None-bound name, `Pin(p) if p else None` -- is a real None
            // the field holds, and IsNoneValued covers the call that resolves to one
            // (`getattr(module, "x", None)` missing the member).
            if (value is NoneVal || IsNoneValued(stmt.Value))
            {
                if (IsNoneValued(stmt.Value)
                    || (value is NoneVal && stmt.Value is not CallExpr))
                    noneValuedNames.Add(flattenedName);
                else
                    noneValuedNames.Remove(flattenedName);
                constantVariables.Remove(flattenedName);
                return;
            }
            noneValuedNames.Remove(flattenedName);

            // This write supersedes whatever the field was tracked as, so drop its compile-time
            // STRING identity up front; the paths below that do have a string set it again.
            //
            // Clearing has to happen here rather than in any one of those paths, because the key
            // is reused across call sites: a field of an instance built inside an @inline
            // flattens under that expansion's own prefix (`inline1.build.r__x`), so a later call
            // to the same @inline lands on exactly the same name. Whichever path this site takes,
            // the previous site's string must not survive into it -- a numeric field wearing the
            // earlier call's string selected the const[str] overload, which then rejected the
            // call outright. Same hazard the binder documents for the other maps (#144).
            strConstantVariables.Remove(flattenedName);

            // RFC 0001 (write-back): a field mutated by a write-back method needs a real runtime
            // home, not a folded compile-time constant -- otherwise the write-back copy has
            // nowhere to land and later reads (including loop iterations) would see the stale
            // constant. Promote it here: emit a real store at construction and stop tracking it
            // as a constant. Narrowly scoped to write-back fields, so non-mutated ZCA fields keep
            // their exact zero-cost folding.
            if (TryGetWriteBackFieldType(baseName, memExpr2.Member, out var wbType))
            {
                Emit(new Copy(value, new Variable(flattenedName, wbType)));
                constantVariables.Remove(flattenedName);
                killedConstants.Add(flattenedName);
                variableTypes[flattenedName] = wbType;
                // RFC 0013 phase 0c: not recorded here at all -- see the
                // reverted note beside the GC_REF branch above. The backend's
                // static-vs-automatic decision no longer reads StaticFields
                // (program.AutomaticLocals / StackAllocator's "static by
                // exclusion" pass owns it now), and this write-back field is,
                // if anything, MORE likely to be function-scoped (a mutated
                // ZCA field with no explicit return) than the general case.
                if (moduleInstanceMutableFields.Contains(flattenedName)
                    || (baseName != null && IsModuleInstanceStorage(baseName)))
                    staticFieldTypes[flattenedName] = wbType;
                return;
            }

            // A ONE-CHARACTER string never reaches the id table: VisitExpression turns it into
            // the character's code, which is what makes `c == 'x'` and uart.write('A') work. So
            // the stringIdToStr lookup below has nothing to give back for it and the field kept
            // only the number: a class holding `self.sep: str = ","` printed 44 where "," was
            // meant, and sep.join([...]) on that field was refused for a separator the compiler
            // was holding all along. Ask the AST what the value IS -- it can tell a character
            // from a string -- before the id table, which cannot.
            //
            // The numeric identity is untouched: the branches below still record the code, so
            // `o.sep == ","` and passing the field where a character is wanted keep folding.
            if (StaticStringOf(stmt.Value) is { } fieldText)
                strConstantVariables[flattenedName] = fieldText;

            // Where the value came from, filed under the same key the value itself is. A driver
            // stores its pin at construction and validates it at first use, so by the time the
            // refusal fires the argument is several expansions away; without this the origin is
            // dropped at the field store and the diagnostic lands on the `read()` line, which
            // holds nothing the reader can change (#193).
            if (stmt.Value is VariableExpr srcVe)
            {
                if (argumentOrigin.TryGetValue(currentInlinePrefix + srcVe.Name, out var fo)
                    || argumentOrigin.TryGetValue(srcVe.Name, out fo))
                    argumentOrigin[flattenedName] = fo;
            }
            else if (stmt.Value.Column > 0)
            {
                // Written at the construction site itself (`self.pin = "PA0"` is rare, but a
                // literal default in the class body is not), and that position is as good as an
                // argument's.
                argumentOrigin[flattenedName] = stmt.Value;
            }

            // A name the program has found to be mutable carries no constant: one left over from
            // the constructor (recorded before the first differing write killed the name) kept
            // folding every later read of the field to the value __init__ stored.
            if (killedConstants.Contains(flattenedName)) constantVariables.Remove(flattenedName);
            if (value is Constant c)
            {
                if (baseName != null && !virtualInstances.Contains(baseName))
                {
                    // Only track the constant if this field has not been written
                    // before. A field written with two different constant values
                    // at different points is a mutable runtime field (e.g.
                    // sensor.failed) — tracking it as a compile-time constant
                    // would cause the compiler to DCE branches incorrectly.
                    if (!killedConstants.Contains(flattenedName))
                    {
                        if (constantVariables.TryGetValue(flattenedName, out int existing) && existing != c.Value)
                        {
                            // Second write with a different value → mutable field.
                            constantVariables.Remove(flattenedName);
                            killedConstants.Add(flattenedName);
                        }
                        else if (!constantVariables.ContainsKey(flattenedName))
                        {
                            constantVariables[flattenedName] = c.Value;
                        }
                        // If existing == c.Value, keep the existing entry as-is.
                    }
                }
                else if (stringIdToStr.TryGetValue(c.Value, out var value1))
                {
                    constantVariables[flattenedName] = c.Value;
                    strConstantVariables[flattenedName] = value1;
                    return;
                }
                else
                {
                    // Virtual (ZCA) instance, non-string constant (e.g. bit
                    // index assigned in _PinRegs.__init__). Store it so that
                    // subscript expressions like self._ddr[self._bit] can
                    // resolve the bit index at compile time.
                    //
                    // Inline-prefixed temporaries (baseName starts with
                    // "inline") are short-lived per-call-site objects.  The
                    // same inline prefix can be reused across multiple call
                    // sites (e.g. _PinRegs for pin 13 then pin 2 both land
                    // in "inline2.hal_gpio_Pin_init._r").  Treating the
                    // second write as a "different-value mutation" would
                    // incorrectly kill the constant and break codegen.
                    // For these temporaries always overwrite — they are
                    // never truly mutable across call sites.
                    //
                    // For top-level virtual instances (sensor, data_pin._pin
                    // etc.) apply the killedConstants guard so that genuinely
                    // mutable fields (sensor.failed) are not folded away.
                    bool isInlineTemp = baseName != null && baseName.StartsWith("inline");
                    if (isInlineTemp)
                    {
                        constantVariables[flattenedName] = c.Value;
                    }
                    else if (!killedConstants.Contains(flattenedName))
                    {
                        if (constantVariables.TryGetValue(flattenedName, out int existingZca) && existingZca != c.Value)
                        {
                            constantVariables.Remove(flattenedName);
                            killedConstants.Add(flattenedName);
                        }
                        else if (!constantVariables.ContainsKey(flattenedName))
                        {
                            constantVariables[flattenedName] = c.Value;
                        }
                    }
                }
            }

            if (value is MemoryAddress ma2)
            {
                // A field declared with a scalar width holds the read byte, not the
                // register's address: `self.value: uint16 = GPIOR0.value` snapshots what
                // the register holds into the field. The pointer-alias below is the
                // unannotated spelling's contract (`self.tccrb = ptr(base + 1)`).
                if (stmt.AnnotatedType is { } annField
                    && WidthSeeds.IsInt(DataTypeExtensions.StringToDataType(annField)))
                {
                    var annFieldDt = DataTypeExtensions.StringToDataType(annField);
                    Emit(new Copy(value, new Variable(flattenedName, annFieldDt)));
                    variableTypes[flattenedName] = annFieldDt;
                    constantAddressVariables.Remove(flattenedName);
                    return;
                }
                // `self.c = REG.value` without an annotation READS the register the same
                // way: the field keeps a copy of what it held at that moment. Only the
                // register itself (`self._port = PORTB`) makes the field an alias of the
                // address. Both evaluate to the same MemoryAddress, so the source has to
                // say which: filed as an alias, `self.c += 1` in a loop wrote the register
                // and `print(o.c)` read it back live.
                if (stmt.Value is MemberAccessExpr { Member: "value" })
                {
                    DataType readT = variableTypes.TryGetValue(flattenedName, out var frt)
                        ? frt : ma2.Type;
                    Emit(new Copy(value, new Variable(flattenedName, readT)));
                    constantAddressVariables.Remove(flattenedName);
                    return;
                }
                constantAddressVariables[flattenedName] = ma2.Address;
                // The element width travels with the address, exactly as it does on the
                // aliased path below. Without this the field kept whatever width the class
                // scan had guessed for it -- UINT16, because what it holds is an address --
                // and every `.value` on the field became a TWO-BYTE access into I/O space:
                // `self.tccrb = ptr(base + 1)` wrote TCCR1B and then TCCR1C, `self.timsk =
                // ptr(0x6F)` wrote TIMSK2 on top of TIMSK1. Silent, and against the chip's
                // own register map. A ptr[uint16] register name keeps its two bytes because
                // its MemoryAddress carries UINT16.
                variableTypes[flattenedName] = ma2.Type;
                return;
            }

            var folded = value switch
            {
                Temporary t4 => TryTempName(t4.Name),
                Variable v4 => TryTempName(v4.Name),
                _ => false
            };
            if (folded) return;

            // Non-constant runtime assignment: if this field was previously
            // tracked as a compile-time constant (e.g. self.humidity = 0 in
            // __init__), kill the stale constant so later reads use the
            // runtime value.  Guard with "value is not Constant" to avoid
            // incorrectly killing constants like _bit that are set once as a
            // constant and never reassigned with a runtime value.
            if (value is not Constant && constantVariables.ContainsKey(flattenedName))
            {
                constantVariables.Remove(flattenedName);
                killedConstants.Add(flattenedName);
            }

            if (value is Variable vVal)
            {
                var clsKey = vVal.Name;
                var isZcaInstance = false;
                for (var depth = 0; depth < 20; ++depth)
                {
                    if (clsKey != null && instanceClasses.ContainsKey(clsKey))
                    {
                        isZcaInstance = true;
                        instanceClasses[flattenedName] = instanceClasses[clsKey];
                        virtualInstances.Add(flattenedName);
                        break;
                    }

                    if (clsKey != null && variableAliases.TryGetValue(clsKey, out var ak)) clsKey = ak;
                    else break;
                }

                if (isZcaInstance)
                {
                    // File the field against the alias's terminal (`pwm`), not the name as
                    // spelled at the write: inside an expansion that is
                    // `inlineK.__init__.pwm_out`, a callee-local binding the expansion-entry
                    // clean wipes when the prefix repeats -- stranding the field's second
                    // hop while its own key survives (`s._pwm_out` -> a dead name -> a
                    // minted `pwm_out_duty_cycle` slot instead of the property setter).
                    variableAliases[flattenedName] = FollowAliases(vVal.Name);
                    return;
                }
            }

            // `self.f = xs` where xs is a heap list or tuple: the field holds the
            // reference itself, so it files as a GC_REF carrying the source's
            // element type -- `m.f[i]`, `len(m.f)` and friends then lower against
            // the field the way they do against the name that fed it. The
            // layout's declared width (uint8 on an unannotated __init__ param,
            // which is what namedtuple() synthesizes) would truncate the 16-bit
            // pointer to its low byte.
            string? refSrc = value switch { Variable rv => rv.Name, Temporary rt => rt.Name, _ => null };
            string? refKey = null;
            for (string? cur = refSrc; cur != null;)
            {
                if (listVarElemTypes.ContainsKey(cur)) { refKey = cur; break; }
                if (!variableAliases.TryGetValue(cur, out var nxt)) break;
                cur = nxt;
            }
            if (refSrc != null
                && (refKey != null
                    || (value is Variable { Type: DataType.GC_REF }
                        or Temporary { Type: DataType.GC_REF })))
            {
                variableTypes[flattenedName] = DataType.GC_REF;
                listVarElemTypes[flattenedName] = refKey != null ? listVarElemTypes[refKey] : DataType.UNKNOWN;
                // A field that took a still-untyped empty list learns its element type at its
                // own first append, the way the promoted local it came from would have.
                if (refKey != null && promotedEmptyLists.Contains(refKey))
                    promotedEmptyLists.Add(flattenedName);
                if (refKey != null && listInnerElemTypes.TryGetValue(refKey, out var refInner))
                    listInnerElemTypes[flattenedName] = refInner;
                PropagateListPair(flattenedName, refKey);
                if (refSrc != null && IsTupleBound(refSrc)) tupleBoundNames.Add(flattenedName);
                else tupleBoundNames.Remove(flattenedName);
                if (moduleInstanceMutableFields.Contains(flattenedName))
                    mutableGlobals[flattenedName] = DataType.GC_REF;
                // RFC 0013 phase 0b recorded this unconditionally; reverted for
                // phase 0c (team-lead directive 2026-09-30): the backend no
                // longer decides static-vs-automatic from StaticFields at all
                // (see program.AutomaticLocals / StackAllocator's "static by
                // exclusion" pass), so widening this set only cost bytes for
                // no correctness gain -- measured on compat-mp-blink-toggle,
                // an expansion-scoped `inline2.__init__._r__bit` (a Pin's own
                // `_bit`, meant to fold to a compile-time constant, never given
                // real storage) got swept in here and materialized. Back to
                // the narrower, module-root-provable condition.
                if (moduleInstanceMutableFields.Contains(flattenedName)
                    || (baseName != null && IsModuleInstanceStorage(baseName)))
                    staticFieldTypes[flattenedName] = DataType.GC_REF;
                Emit(new Copy(value, new Variable(flattenedName, DataType.GC_REF)));
                return;
            }

            // Store the flattened field at its declared width; hard-coding uint8 truncated a
            // uint16/uint32 field (a no-method multi-field struct's `total` read back as total&0xFF).
            DataType fdt = FlattenedFieldType(baseName, memExpr2.Member);

            // A width written on the STATEMENT widens the layout's, and cannot narrow it. The
            // class layout is derived from the original class body, and a field the layout has
            // no entry for takes the uint8 default: `self.buf = bytearray(n)` is filed as a
            // BUFFER field and kept out of the layout, so the arena OFFSET it actually holds
            // was stored in one byte. The second runtime-sized buffer in a class starts past
            // 255 on any part with more than 256 bytes of arena, and its offset wrapped --
            // 300 became 44 and the two buffers silently aliased (PyMCU#418). The lowering
            // that synthesizes that write already says `uint16`; nothing read it.
            // Widen only: a per-statement `self.x: uint8 = 0` must not narrow a field the
            // layout widened from another write.
            if (!string.IsNullOrEmpty(stmt.AnnotatedType) && IsNumericWidthName(stmt.AnnotatedType)
                && IsNumericWidth(fdt))
            {
                DataType annotated = DataTypeExtensions.StringToDataType(stmt.AnnotatedType);
                if (IsNumericWidth(annotated) && annotated.SizeOf() > fdt.SizeOf()) fdt = annotated;
            }
            // A field of a module-level instance that some function assigns needs real storage:
            // without it the write is a dead store to a name nothing else in that function
            // reads, and the reader in another function folds the constructor's value instead.
            // The marker's set is one way to know; the write's own context is the other -- a
            // module-level instance's field stored inside ANY function (a bound-outlined
            // method writes from its own body, which the marker never walks) is cross-function
            // storage by construction.
            if (moduleInstanceMutableFields.Contains(flattenedName)
                || (baseName != null && IsModuleInstanceStorage(baseName)
                    && !string.IsNullOrEmpty(currentFunction) && currentFunction != "main"))
                mutableGlobals[flattenedName] = fdt;
            // RFC 0013 phase 0b recorded this unconditionally; reverted for
            // phase 0c (team-lead directive 2026-09-30) back to the narrower,
            // module-root-provable condition -- see the identical note beside
            // the GC_REF branch above for the measured regression (an
            // expansion-scoped Pin `_bit` on compat-mp-blink-toggle) that made
            // the unconditional version cost bytes for no correctness gain
            // once the backend stopped deciding static-vs-automatic from this
            // set at all.
            if (moduleInstanceMutableFields.Contains(flattenedName)
                || (baseName != null && IsModuleInstanceStorage(baseName)))
                staticFieldTypes[flattenedName] = fdt;

            Emit(new Copy(value, new Variable(flattenedName, fdt)));
            if (fdt != DataType.UINT8) variableTypes[flattenedName] = fdt;
            // RFC 0015: a buffer pointer stored in a field carries its length
            // with it -- a compile-time fact as map metadata, a run-time one as
            // the field's own `__len` word (RFC 0013: the pair is static state
            // when the field is, and this slot mints alongside it).
            NoteBufferLen(flattenedName, BufferLenOfVal(value));
            return;

            bool TryTempName(string tname)
            {
                // The value can arrive under an alias: an inline call's result temp
                // aliases whatever its `return` produced (tmp_N -> tmp_M), and the
                // constant lives under the target's name. Chase the chain so the
                // field folds to the same value -- without it the store emitted a
                // runtime Copy the optimizer dead-stored once this function's reads
                // folded, while a read in ANOTHER function kept the variable and
                // loaded a slot nothing wrote (pwmio.PWMOut._real_frequency read
                // through `pwm.frequency` inside a function printed 0).
                var aliasSeen = new HashSet<string>();
                while (variableAliases.TryGetValue(tname, out var aliasT)
                       && !string.IsNullOrEmpty(aliasT) && aliasSeen.Add(aliasT))
                    tname = aliasT;

                if (constantAddressVariables.TryGetValue(tname, out int cv))
                {
                    constantAddressVariables[flattenedName] = cv;
                    // The element width travels with the address: a ptr[T] aliased
                    // into a field is still T wide at its use sites.
                    if (variableTypes.TryGetValue(tname, out var tempType))
                        variableTypes[flattenedName] = tempType;
                    return true;
                }

                if (!constantVariables.TryGetValue(tname, out int cv2)) return false;
                constantVariables[flattenedName] = cv2;
                // A compile-time STRING travels as its interned id, so the id alone lands on the
                // field and the string itself is lost. Every use site that asks what the field
                // holds -- overload selection above all -- then types it numerically:
                // `self._name = name_for(n)` followed by `Low(self._name, k)` picked the numeric
                // overload with nothing reported. A string LITERAL assigned to the field already
                // took the Constant path above, which does carry it.
                string? tstr = ResolveStrConstant(tname)
                    ?? (stringIdToStr.TryGetValue(cv2, out var sidStr) ? sidStr : null);
                if (tstr != null) strConstantVariables[flattenedName] = tstr;
                return true;
            }
        }
    }

    // RFC 0001 (write-back): true (with the field's declared type) when `<baseName>.<member>`
    // is a field that a write-back mutator updates -- such fields must live at runtime, not as
    // a folded constant. Follows instance aliases to find the owning class, then matches the
    // field against zcaWriteBackFields and reads its type from the class layout.
    private bool TryGetWriteBackFieldType(string? baseName, string member, out DataType type)
    {
        type = DataType.UINT8;
        string? key = baseName;
        for (int depth = 0; depth < 20 && key != null; ++depth)
        {
            if (instanceClasses.TryGetValue(key, out var cls)
                && zcaWriteBackFields.TryGetValue(cls, out var fields)
                && fields.Contains(member))
            {
                if (classFieldLayout.TryGetValue(cls, out var layout))
                    foreach (var (f, t, _) in layout)
                        if (f == member) { type = DataTypeExtensions.StringToDataType(t); break; }
                return true;
            }

            if (variableAliases.TryGetValue(key, out var next)) key = next;
            else break;
        }

        return false;
    }

    // Declared type of a flattened (non-slot) ZCA field `<inst>.<member>`, from the owning class's
    // layout. The flattened store path otherwise hard-codes uint8, truncating a uint16/uint32 field.
    // An integer width, the only kind a per-statement annotation may widen a field to.
    private static bool IsNumericWidth(DataType t) => t is DataType.UINT8 or DataType.UINT16
        or DataType.UINT32 or DataType.INT8 or DataType.INT16 or DataType.INT32;

    private static bool IsNumericWidthName(string t) => t is "uint8" or "uint16" or "uint32"
        or "int8" or "int16" or "int32";

    private DataType FlattenedFieldType(string? baseName, string member)
    {
        string? key = baseName;
        for (int d = 0; d < 20 && key != null; ++d)
        {
            if (instanceClasses.TryGetValue(key, out var cls) && classFieldLayout.TryGetValue(cls, out var layout))
                foreach (var (f, t, _) in layout)
                    if (f == member) return DataTypeExtensions.StringToDataType(t);
            if (variableAliases.TryGetValue(key, out var nx)) key = nx;
            else break;
        }

        // `self.<f>` inside an outlined (shared-subroutine) method: the body's `self` has no
        // instanceClasses entry -- the class it is the self OF is the one the method belongs
        // to, kept in methodInstanceTypes. A helper that introduces a field under transitive
        // construction reach (DeriveFieldLayout now follows `self.<m>()` chains out of
        // __init__) otherwise wrote it through a uint8-typed var while the layout -- and the
        // synthesized self_<f> param the write lands in -- carried the real width.
        if (baseName == "self" || (baseName != null && baseName.EndsWith(".self")))
        {
            string? frameMethod = inlineStack.Count > 0 && !string.IsNullOrEmpty(inlineStack[^1].CalleeName)
                ? inlineStack[^1].CalleeName : currentFunction;
            if (frameMethod != null && methodInstanceTypes.TryGetValue(frameMethod, out var selfCls)
                && classFieldLayout.TryGetValue(selfCls, out var selfLay))
                foreach (var (f, t, _) in selfLay)
                    if (f == member) return DataTypeExtensions.StringToDataType(t);
        }

        return DataType.UINT8;
    }

    /// The width a collapsed single-field anchor holds: the field's declared layout width
    /// (already seed-adjusted), widened by a per-statement annotation and by whatever width
    /// the anchor variable itself was minted or registered at earlier in this run. Widening
    /// only -- it never picks something narrower than an existing registration.
    private DataType CollapsedAnchorWidth(Expression obj, Variable anchor, string? annotation)
    {
        DataType w = obj is VariableExpr ve ? FlattenedFieldType(ve.Name, "value") : DataType.UINT8;
        if (annotation is { Length: > 0 } ann && IsNumericWidthName(ann))
            w = PyMCU.Common.WidthSeeds.Join(w, DataTypeExtensions.StringToDataType(ann));
        if (IsNumericWidth(anchor.Type)) w = PyMCU.Common.WidthSeeds.Join(w, anchor.Type);
        if (variableTypes.TryGetValue(anchor.Name, out var rv) && IsNumericWidth(rv))
            w = PyMCU.Common.WidthSeeds.Join(w, rv);
        if (mutableGlobals.TryGetValue(anchor.Name, out var mg) && IsNumericWidth(mg))
            w = PyMCU.Common.WidthSeeds.Join(w, mg);
        // The anchor's own slot seed: an earlier run may already have widened this name past
        // what the field layout or the current binding shows -- the constructor's first
        // `self.value = 0` ran before the seed was consulted and stored a byte into a name
        // the loop then read at two (zca-method-loop-return's `main.f`: uint8 vs uint16).
        return SeedSlot(anchor.Name, w);
    }

    /// Record a collapsed anchor's width in every table a later read of the same name
    /// consults -- joining, never narrowing -- so the byte binding `x = C()` adopted at
    /// first sight of the ctor does not keep reads at u8 while writes store u16.
    private void RegisterAnchorWidth(string name, DataType w)
    {
        if (!IsNumericWidth(w)) return;
        if (variableTypes.TryGetValue(name, out var rv) && IsNumericWidth(rv))
            variableTypes[name] = PyMCU.Common.WidthSeeds.Join(rv, w);
        else if (w != DataType.UINT8)
            variableTypes[name] = w;
        if (mutableGlobals.TryGetValue(name, out var mg) && IsNumericWidth(mg))
            mutableGlobals[name] = PyMCU.Common.WidthSeeds.Join(mg, w);
        if (globals.TryGetValue(name, out var gi) && IsNumericWidth(gi.Type))
        {
            gi.Type = PyMCU.Common.WidthSeeds.Join(gi.Type, w);
            globals[name] = gi;
        }
    }

    // RFC 0001 Model B (Class[N]): the runtime address of `arr[idx].<member>` for an instance
    // array -- base + idx*stride + fieldOffset. Returns null when arr is not an instance array.
    // Mirrors the element-address computation used for arr[i].method() calls.
    private Val? TryInstanceArrayFieldAddr(IndexExpr idx, string member, out DataType fieldType,
        out string? elemCls)
    {
        fieldType = DataType.UINT8;
        elemCls = null;
        if (idx.Target is not VariableExpr arrVe) return null;
        string q = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + arrVe.Name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + arrVe.Name : arrVe.Name);
        if (!instanceArrayClass.ContainsKey(q) && instanceArrayClass.ContainsKey(arrVe.Name)) q = arrVe.Name;
        if (!instanceArrayClass.TryGetValue(q, out var cls)) return null;
        if (!TryGetSlotFieldLayout(cls, member, out int fieldOff, out fieldType, out _)) return null;
        elemCls = cls;

        int stride = instanceArrayStride[q];
        Val idxV = VisitExpression(idx.Index);
        Temporary baseT = MakeTemp(DataType.UINT16);
        Emit(new Copy(new ArrayBase(q), baseT));
        Temporary scaled = MakeTemp(DataType.UINT16);
        Emit(new Binary(BinaryOp.Mul, idxV, new Constant(stride), scaled));
        Temporary elemAddr = MakeTemp(DataType.UINT16);
        Emit(new Binary(BinaryOp.Add, baseT, scaled, elemAddr));
        if (fieldOff == 0) return elemAddr;
        Temporary fieldAddr = MakeTemp(DataType.UINT16);
        Emit(new Binary(BinaryOp.Add, elemAddr, new Constant(fieldOff), fieldAddr));
        return fieldAddr;
    }

    // RFC 0001 Model B (SRAM slot): byte offset and declared type of <field> within <cls>'s slot,
    // matching the layout order used by EmitSlotConstruction and the outlined methods. Used to
    // resolve a direct field access on a slot instance (outside a method) to a slot load/store.
    private bool TryGetSlotFieldOffset(string? cls, string field, out int offset, out DataType type)
        => TryGetSlotFieldLayout(cls, field, out offset, out type, out _);

    // The declared type of an outlined slot method's field (for multi-byte slot access). The
    // method's field layout carries the types; slotMethodFieldOffsets only carries offsets.
    private DataType SlotMethodFieldType(string method, string field)
    {
        if (outlineFieldLayout.TryGetValue(method, out var layout))
            foreach (var (f, t, _) in layout)
                if (f == field) return DataTypeExtensions.StringToDataType(t);
        return DataType.UINT8;
    }

    // RFC 0001 Model B (SRAM slot): load a field of `fieldTy` at BYTE offset `off`. The slot is
    // byte-packed, so a multi-byte field is assembled from consecutive bytes (b0 | b1<<8 | ...).
    // `isPtr`: arrName is a `self` pointer (BytearrayLoad); else it is the slot array (ArrayLoad).
    // The address of BYTE offset `off` inside a slot: the self pointer variable (outlined
    // slot methods) or the slot array's base, plus the constant offset. Pointer-width typed
    // so ARM's 32-bit addresses survive.
    private Val SlotFieldAddr(string arrName, bool isPtr, int off)
    {
        Val basePtr = isPtr ? new Variable(arrName, FlashPtrType) : new ArrayBase(arrName);
        if (off == 0 && isPtr) return basePtr;
        Temporary addr = MakeTemp(FlashPtrType);
        Emit(new Binary(BinaryOp.Add, basePtr, new Constant(off), addr));
        return addr;
    }

    private Val EmitSlotFieldLoad(string arrName, bool isPtr, int off, DataType fieldTy, int slotTotal)
    {
        int sz = fieldTy.SizeOf();
        if (sz <= 1)
        {
            Temporary b = MakeTemp(fieldTy);
            if (isPtr) Emit(new BytearrayLoad(arrName, new Constant(off), b));
            else Emit(new ArrayLoad(arrName, new Constant(off), b, DataType.UINT8, slotTotal));
            return b;
        }

        // Multi-byte field: ONE typed indirect load through the field's address. The
        // slot bytes are contiguous little-endian, exactly what LoadIndirect(Elem)
        // reads -- the old per-byte load + widen + shift + OR chain cost ~50
        // instructions per uint32 access on AVR.
        Temporary dst = MakeTemp(fieldTy);
        Emit(new LoadIndirect(SlotFieldAddr(arrName, isPtr, off), dst, fieldTy));
        return dst;
    }

    // RFC 0001 Model B (SRAM slot): store a field of `fieldTy` at BYTE offset `off`.
    // Multi-byte fields go through ONE typed StoreIndirect. `byteWise: true` keeps the
    // legacy per-byte ArrayStore split -- construction sites use it because those
    // ArrayStores carry the slot's Count and are the size/declaration channel the
    // backends' allocators and the ARM array-declaration scan read.
    private void EmitSlotFieldStore(string arrName, bool isPtr, int off, DataType fieldTy,
        Val value, int slotTotal, bool byteWise = false)
    {
        void StoreByte(int boff, Val b)
        {
            if (isPtr) Emit(new BytearrayStore(arrName, new Constant(boff), b));
            else Emit(new ArrayStore(arrName, new Constant(boff), b, DataType.UINT8, slotTotal));
        }

        int sz = fieldTy.SizeOf();
        if (sz <= 1) { StoreByte(off, value); return; }

        if (!byteWise)
        {
            Emit(new StoreIndirect(value, SlotFieldAddr(arrName, isPtr, off), fieldTy));
            return;
        }

        var (bits, bitsTy) = AsStorableBits(value, fieldTy);

        for (int i = 0; i < sz; ++i)
        {
            Temporary b = MakeTemp(DataType.UINT8);
            if (i == 0)
            {
                Emit(new Copy(bits, b));   // low byte (truncating copy)
            }
            else
            {
                // Byte i = (bits >> 8*i) & 0xFF. The truncating Copy to UINT8 keeps the low byte,
                // which equals byte i of bits regardless of the shift's sign behaviour.
                Temporary sh = MakeTemp(bitsTy);
                Emit(new Binary(BinaryOp.RShift, bits, new Constant(8 * i), sh));
                Emit(new Copy(sh, b));
            }

            StoreByte(off + i, b);
        }
    }

    /// <summary>
    /// The value to split into bytes for a field of <paramref name="fieldTy"/>, and the type to
    /// shift it as.
    ///
    /// For an integer field that is the value itself. For a FLOAT it is not: a float's bytes are
    /// its IEEE-754 representation and not an arithmetic quantity, so `value >> 8` is not an
    /// operation that exists on one. The AVR backend said so -- "no float lowering for RShift...
    /// an earlier pass rewrote a float operation into one, which is a bug in that pass" -- and
    /// this was that pass. It named the constructor's line and a pass rather than a cause, and it
    /// refused an ordinary class: a float field alongside ANY second field is enough, because one
    /// field alone collapses to a scalar and never reaches a slot at all (#404).
    ///
    /// A Bitcast is the reinterpretation the store wanted in the first place. It costs nothing at
    /// run time on a target whose float is already four little-endian bytes, and it is what the
    /// READ side has been doing all along: a multi-byte field is loaded back through ONE typed
    /// LoadIndirect over the same four bytes.
    /// </summary>
    private (Val Bits, DataType Ty) AsStorableBits(Val value, DataType fieldTy)
    {
        if (fieldTy != DataType.FLOAT) return (value, fieldTy);
        Temporary bits = MakeTemp(DataType.UINT32);
        Emit(new Bitcast(value, bits));
        return (bits, DataType.UINT32);
    }

    // `b = a[lo:hi]` without an array annotation. Infer `b` as a fixed-size array whose length is
    // the (compile-time) slice length and copy the selected elements, mirroring the annotated
    // `b: T[N] = a[lo:hi]` path but inferring N and the element type from the source. Returns false
    // when the source is not a known array (the normal scalar path then handles/reports it). A
    // target that needs SRAM (it is indexed by a runtime value elsewhere) requires the annotated
    // form's allocation, so that case is reported clearly rather than mis-lowered.
    private bool TryEmitInferredSliceArray(VariableExpr target, VariableExpr src, SliceExpr sl)
    {
        string srcQ = string.IsNullOrEmpty(currentFunction) ? src.Name : currentFunction + "." + src.Name;
        // A source some frame binds under another spelling -- an @inline parameter, whose
        // enclosing `main.<name>` is the module's array of the same name -- is left to the
        // general slice lowering, which resolves the binding; and a real function's own
        // binding never falls back to the bare module name.
        string? srcFrame = ShadowingFrameKey(src.Name);
        if (srcFrame != null && srcFrame != srcQ) return false;
        if (srcFrame == null && !arraySizes.ContainsKey(srcQ) && arraySizes.ContainsKey(src.Name)) srcQ = src.Name;
        if (!arraySizes.TryGetValue(srcQ, out int srcSize)) return false;

        string qualified = string.IsNullOrEmpty(currentFunction) ? target.Name : currentFunction + "." + target.Name;

        // Everything below reads the OLD bindings' facts -- the target's own
        // variable-index marks when `a = a[1:]` re-slices a name onto itself, the
        // source's element type, and any constants the bounds fold from -- so it
        // all has to be resolved before the rebind sweep erases them.
        if (arraysWithVariableIndex.Contains(qualified) || moduleSramArrays.Contains(qualified))
            throw UserError($"'{target.Name}' is indexed by a runtime value, so a slice assigned to "
                + $"it needs an explicit fixed-size annotation: '{target.Name}: <type>[N] = ...'", target);

        DataType srcEdt = arrayElemTypes[srcQ];
        int start = sl.Start != null ? EvaluateConstantExpr(sl.Start) : 0;
        int stop = sl.Stop != null ? EvaluateConstantExpr(sl.Stop) : srcSize;
        int step = sl.Step != null ? EvaluateConstantExpr(sl.Step) : 1;
        if (step == 0) throw UserError("Slice step cannot be zero", sl);
        ForgetBindingFacts(target.Name);

        if (start < 0) start += srcSize;
        if (stop < 0) stop += srcSize;
        start = Math.Max(0, Math.Min(start, srcSize));
        stop = Math.Max(0, Math.Min(stop, srcSize));
        int count = 0;
        for (int i = start; step > 0 ? i < stop : i > stop; i += step) ++count;

        arraySizes[qualified] = count;
        bufferLogicalLen[qualified] = count;
        arrayElemTypes[qualified] = srcEdt;
        variableTypes[qualified] = srcEdt;

        bool srcSram = arraysWithVariableIndex.Contains(srcQ) || moduleSramArrays.Contains(srcQ);
        int k = 0;
        for (int i = start; step > 0 ? i < stop : i > stop; i += step, ++k)
        {
            string dstElem = qualified + "__" + k;
            variableTypes[dstElem] = srcEdt;
            Val srcVal;
            if (srcSram)
            {
                Temporary tmp = MakeTemp(srcEdt);
                Emit(new ArrayLoad(srcQ, new Constant(i), tmp, srcEdt, srcSize));
                srcVal = tmp;
            }
            else srcVal = new Variable(srcQ + "__" + i, srcEdt);
            Emit(new Copy(srcVal, new Variable(dstElem, srcEdt)));
        }
        return true;
    }

    // `s = sep.join(<list>)`. Two supported shapes:
    //   1. Every element is a compile-time string: fold to one constant string.
    //   2. `''.join([chr(b) for b in buf])` over a known-size byte buffer -- the
    //      canonical MicroPython/CircuitPython bytes-to-string idiom. Lowered to a
    //      runtime string: a NUL-capped buffer copy registered in runtimeStrVars, so
    //      print()/len() treat the result exactly like an f-string-as-value.
    private bool TryEmitJoinAssign(string target, Expression value)
    {
        if (value is not CallExpr { Callee: MemberAccessExpr { Member: "join" } jm } jc) return false;
        // A `join` whose receiver is not a string is somebody's own method and belongs to the
        // ordinary call lowering. Asking that FIRST is what lets everything below speak about
        // str.join with no hedging: past this line the receiver is a string, so the refusals
        // can name the part that is unsupported instead of the shape of the statement.
        string? sep = StaticStringOf(jm.Object);
        if (sep == null) return false;
        if (jc.Args.Count != 1)
            throw UserError(
                "str.join takes one argument, the sequence to join; this call passes "
                + $"{jc.Args.Count}.", jm);

        if (jc.Args[0] is ListExpr jle && jle.Elements.All(e => StaticStringOf(e) != null))
        {
            string joined = string.Join(sep, jle.Elements.Select(e => StaticStringOf(e)!));
            string cq = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + target
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + target : target);
            ForgetBindingFacts(target);
            strConstantVariables[cq] = joined;
            constantVariables.Remove(cq);
            variableAliases.Remove(cq);
            return true;
        }

        if (sep.Length == 0
            && jc.Args[0] is ListCompExpr { Filter: null, Iterable2: null } lc
            && lc.Element is CallExpr { Callee: VariableExpr { Name: "chr" } } chrCall
            && chrCall.Args is [VariableExpr chrArg] && chrArg.Name == lc.VarName
            && lc.Iterable is VariableExpr srcVe
            && ResolveArrayVar(srcVe.Name) is { } srcArr)
        {
            int n = srcArr.Size;
            int bound = n + 1;
            string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + target
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + target : target);
            // The reusable buffer record belongs to the OLD binding -- read it
            // before the rebind sweep erases it.
            bool hasExisting = runtimeStrVars.TryGetValue(qualified, out var existing);
            ForgetBindingFacts(target);
            ClearStaleConstantText(qualified, target);
            string lenVar = "__jnlen_" + target;

            if (hasExisting)
            {
                if (bound > existing.Capacity)
                    throw UserError(
                        $"'{target}' is re-assigned a join result needing {bound} bytes but its " +
                        $"buffer was sized {existing.Capacity} by an earlier assignment", value);
                lenVar = existing.LenVar;
                runtimeStrVars[qualified] = existing;
            }
            else
            {
                VisitStatement(new VarDecl(target, "bytearray",
                    new CallExpr(new VariableExpr("bytearray"),
                                 new List<Expression> { new IntegerLiteral(bound) })));
                VisitStatement(new VarDecl(lenVar, "uint16", new IntegerLiteral(0)));
                runtimeStrVars[qualified] = (lenVar, bound);
            }

            for (int i = 0; i < n; i++)
                VisitStatement(new AssignStmt(
                    new IndexExpr(new VariableExpr(target), new IntegerLiteral(i)),
                    new IndexExpr(srcVe, new IntegerLiteral(i))));
            VisitStatement(new AssignStmt(
                new IndexExpr(new VariableExpr(target), new IntegerLiteral(n)),
                new IntegerLiteral(0)));
            VisitStatement(new AssignStmt(new VariableExpr(lenVar), new IntegerLiteral(n)));
            return true;
        }

        // `s = sep.join(f"{x}" for x in buf)` -- a generator or list comprehension over
        // a compile-time sequence, materialized into a runtime-string buffer the way an
        // f-string-as-value is.
        if (jc.Args[0] is GeneratorExpr or ListCompExpr)
        {
            EmitJoinRuntimeStr(target, sep, jc.Args[0], value);
            return true;
        }

        // The separator is a compile-time string, so this IS str.join in assignment form and
        // the SEQUENCE is what cannot be laid out. The refusal used to be left to the bare
        // expression path, which answers "assign the result to a variable before using it":
        // advice describing a property `s = ",".join([a, "b"])` already has, so a reader who
        // followed it rewrote the assignment they had and got the same error back.
        throw UserError(JoinSequenceRefusal(jc.Args[0]), jc.Args[0]);
    }

    // A PyMCU string has no heap to be built in, so str.join is a compile-time operation and
    // its result has to be spelled out while compiling. Both refusals share this, so the
    // reader gets one account of what str.join is rather than two half-descriptions.
    private const string JoinIsCompileTime =
        "str.join lays its result out at compile time (a PyMCU string lives in flash, and "
        + "there is no heap to build a new one in), so it needs a separator that is a "
        + "compile-time string and a list whose elements are all compile-time strings "
        + "(folded to one constant), or a generator/list comprehension over a "
        + "compile-time sequence producing strings -- f-strings, compile-time strings, "
        + "or chr(b) -- which materializes into a fixed buffer.";

    // Name the element that cannot be laid out, and what to write instead. Naming the FIRST
    // one is deliberate: a message that says "some element" leaves the reader checking each
    // in turn, which is the work the compiler already did.
    private string JoinSequenceRefusal(Expression seq)
    {
        if (seq is not ListExpr le)
            return "str.join needs a list written out at the call ([a, b, c]), "
                   + "[chr(b) for b in buf] over a fixed-size buffer, or a "
                   + "generator/comprehension over a compile-time sequence. " + JoinIsCompileTime;

        for (int i = 0; i < le.Elements.Count; i++)
        {
            if (StaticStringOf(le.Elements[i]) != null) continue;
            string what = le.Elements[i] switch
            {
                VariableExpr v => $"element {i} is '{v.Name}', which does not hold a "
                                  + "compile-time string",
                FStringExpr => $"element {i} is an f-string, which is built at run time",
                CallExpr => $"element {i} is a call result, which is only known at run time",
                _ => $"element {i} is only known at run time",
            };
            return $"str.join cannot build this text: {what}. {JoinIsCompileTime} Build text "
                   + "that depends on a run-time value with an f-string instead, which does "
                   + "have a run-time form: s = f\"{a},b\".";
        }

        return "str.join cannot build this text from the list given. " + JoinIsCompileTime;
    }

    // Compile-time __len__ of a class, when its body is a single constant return
    // (e.g. _NVM.__len__ -> 1024). Null when absent or not statically known.
    private int? DunderConstLen(string cls) => ConstReturnOfMethod(cls, "__len__", 0);

    /// <summary>
    /// The compile-time value a single-return method hands back, or null (#329).
    ///
    /// This used to be one AST pattern -- `[ReturnStmt { Value: IntegerLiteral }]` -- so the
    /// number had to be a literal REACHED WITHOUT LEAVING THE METHOD. A compile-time `if` chain
    /// worked only because the frontend prunes it before this runs, leaving one literal behind;
    /// a name, a class attribute or one method hop did not, and a part's EEPROM size is a chip
    /// fact that lives in the HAL, one hop away from the layer that has to ask for it.
    ///
    /// Three readings now, in the order they cost:
    ///   * a literal, unchanged;
    ///   * a NAME -- a module constant, a class attribute, an imported constant -- through the
    ///     constant evaluator the rest of the compiler uses, which already resolves all three;
    ///   * ONE HOP, `self._size()` or `Eeprom().size()`, by asking the callee the same question.
    ///
    /// The hop limit is one, and it is deliberate. This runs SPECULATIVELY from three call
    /// sites, one of them a probe that falls back on false, so it must stay pure: it reads the
    /// AST and the constant tables and emits nothing. Following an arbitrary chain would turn a
    /// cheap probe into a search, and a second hop has never been what any of these programs
    /// needed. Anything deeper keeps the sentence it has, which says the length is not a
    /// compile-time constant -- true of that program, and the honest answer.
    /// </summary>
    private int? ConstReturnOfMethod(string cls, string method, int depth)
    {
        if (depth > 1) return null;
        if (string.IsNullOrEmpty(cls)) return null;
        string key = cls + "_" + method;
        if (!inlineFunctions.TryGetValue(key, out var fn)
            && !methodAstByName.TryGetValue(key, out fn)
            && !instanceMethodDefs.TryGetValue(key, out fn))
            return null;
        if (fn.Body.Statements is not [ReturnStmt { Value: { } ret }]) return null;
        return ConstValueOfReturn(ret, cls, depth);
    }

    /// <summary>
    /// The compile-time value of `Owner.ATTR`, or null. A class attribute is stored under the
    /// UNDERSCORE-JOINED name, optionally under the defining module's prefix, which is the same
    /// pair of keys the dotted-constant reader in the expression path tries.
    /// </summary>
    private int? ConstClassAttribute(string owner, string member)
    {
        foreach (string key in new[] { owner + "_" + member, currentModulePrefix + owner + "_" + member })
        {
            if (key.Length == 0) continue;
            if (globals.TryGetValue(key, out var sym) && !sym.IsMemoryAddress) return sym.Value;
            if (constantVariables.TryGetValue(key, out int cv)) return cv;
        }
        return null;
    }

    /// The compile-time value of a `return` expression inside <paramref name="cls"/>, or null.
    private int? ConstValueOfReturn(Expression ret, string cls, int depth)
    {
        switch (ret)
        {
            case IntegerLiteral il:
                return il.Value;

            // A NAME: a module-level constant, or a constant imported from another module.
            // EvaluateConstantExpr resolves both, and it THROWS on anything it cannot read,
            // which here means "not a compile-time constant" rather than "this program is
            // wrong" -- the caller decides what to say about that.
            case VariableExpr:
                try { return EvaluateConstantExpr(ret); }
                catch (Exception) { return null; }

            // A CLASS ATTRIBUTE, `Table.SIZE` or `self.SIZE`. Through ProbeBinding, which is
            // the null-returning half of the name resolver: the constant evaluator has no
            // reading for a dotted name at all, so it would throw on every one of these.
            case MemberAccessExpr { Object: VariableExpr attrObj } attr:
                string owner = attrObj.Name == "self" ? cls : attrObj.Name;
                return ConstClassAttribute(owner, attr.Member);

            // One hop. `self._size()` asks this class; `Eeprom().size()` asks the class the
            // call constructs, which is the shape a layer uses to reach a HAL fact.
            case CallExpr { Callee: MemberAccessExpr hop, Args.Count: 0 }:
                string? hopClass = hop.Object switch
                {
                    VariableExpr { Name: "self" } => cls,
                    VariableExpr hv => ResolveCtorClass(new CallExpr(hv, new List<Expression>())),
                    CallExpr ctor => ResolveCtorClass(ctor),
                    _ => null,
                };
                return hopClass == null ? null : ConstReturnOfMethod(hopClass, hop.Member, depth + 1);

            default:
                return null;
        }
    }

    // `obj[a:b] = <list/bytes literal>` where obj's class defines __setitem__: unroll
    // to one obj[i] = v per element (each dispatches the dunder), so the canonical
    // CircuitPython `microcontroller.nvm[0:4] = b'...'` compiles to four EEPROM writes.
    // Bounds come from the slice; negative/omitted bounds need a compile-time __len__.
    private bool TryEmitDunderSliceAssign(AssignStmt stmt, IndexExpr tgt, SliceExpr sl)
    {
        Val tgtVal = VisitExpression(tgt.Target);
        string cls = GetValClass(tgtVal);
        if (string.IsNullOrEmpty(cls) || !inlineFunctions.ContainsKey(cls + "_" + "__setitem__"))
            return false;

        int? len = DunderConstLen(cls);
        if (len is null && (sl.Start is null || sl.Stop is null))
            throw UserError(
                "slice assignment on this object needs explicit start and stop " +
                "(its __len__ is not a compile-time constant)", sl);
        List<int> idx;
        try { idx = SliceIndices(sl, len ?? int.MaxValue); }
        catch (Exception) { return false; }

        if (stmt.Value is not ListExpr le)
            throw UserError(
                "slice assignment to an object with __setitem__ needs a bytes or list " +
                "literal source of the same length", sl);
        if (le.Elements.Count != idx.Count)
            throw UserError(
                $"slice assignment length mismatch: target selects {idx.Count} " +
                $"element(s), source has {le.Elements.Count}", sl);

        for (int k = 0; k < idx.Count; k++)
            VisitStatement(new AssignStmt(
                new IndexExpr(tgt.Target, new IntegerLiteral(idx[k])), le.Elements[k]));
        return true;
    }

    // Resolve a slice's [start, stop, step) over a known array size (Python semantics:
    // negatives from the end, clamped). Returns the ordered index list.
    private List<int> SliceIndices(SliceExpr sl, int size)
    {
        int start = sl.Start != null ? EvaluateConstantExpr(sl.Start) : 0;
        int stop = sl.Stop != null ? EvaluateConstantExpr(sl.Stop) : size;
        int step = sl.Step != null ? EvaluateConstantExpr(sl.Step) : 1;
        if (step == 0) throw UserError("Slice step cannot be zero", sl);
        if (start < 0) start += size;
        if (stop < 0) stop += size;
        start = Math.Max(0, Math.Min(start, size));
        stop = Math.Max(0, Math.Min(stop, size));
        var idx = new List<int>();
        for (int i = start; step > 0 ? i < stop : i > stop; i += step) idx.Add(i);
        return idx;
    }

    /// <summary>
    /// Make <paramref name="dst"/> another name for the same fixed buffer as <paramref name="src"/>
    /// (#464). The buffer is storage under a name; aliasing is how a returned bytearray
    /// reaches the caller after the callee is expanded into the call site.
    /// </summary>
    private void CopyArrayIdentity(string dst, string src)
    {
        string from = src;
        for (int d = 0; d < 20 && variableAliases.TryGetValue(from, out var nxt); d++)
            from = nxt;
        if (!arraySizes.ContainsKey(from) && arraySizes.ContainsKey(src))
            from = src;
        if (!arraySizes.ContainsKey(from)) return;
        // Alias only: a second arraySizes entry would be a SECOND buffer, and the
        // caller's loads would read zeros while the callee stored into the first.
        variableAliases[dst] = from;
    }

    // Qualified array name + size for a variable, or null when it is not a known array.
    // The size is the buffer's LOGICAL length when one is recorded: arraySizes keeps
    // the storage max across expansions sharing a key, while slice-assign, += and
    // len() need the count this code path's declarations and appends produce.
    private (string Name, int Size)? ResolveArrayVar(string name)
    {
        string term = TerminalAliasOf(name);
        if (arraySizes.TryGetValue(term, out int aliasedSz)) return (term, LogicalArrayLen(term, aliasedSz));

        foreach (var k in new[]
        {
            string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + name,
            string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + name,
        })
            if (k != null && arraySizes.TryGetValue(k, out int sz)) return (k, LogicalArrayLen(k, sz));

        // The bare name is the MODULE-level slot. A local binding of the same name shadows
        // it for every question this lookup answers: `return data` inside a function whose
        // `data` is a scalar local must not see the user's `data = bytearray(2)` (#458), and
        // `data[i] = v` must not write the global's storage through the local's name either.
        if (LocalScopeBinds(name)) return null;

        if (ArrayKey(name) is { } moduleKey && arraySizes.TryGetValue(moduleKey, out int bareSz))
            return (moduleKey, LogicalArrayLen(moduleKey, bareSz));

        // A module-level tuple/array (`fill = 17, 34, 51`) is filed as `main.fill`.
        // Slice assign from another function (`buf[i:i+3] = bytes(fill)` in blit)
        // arrives here with the bare name; the indexed-store path already falls
        // back through ModuleScopeArrayName, and this lookup has to too.
        if (!string.IsNullOrEmpty(currentFunction))
        {
            string mod = ModuleScopeArrayName(currentFunction + "." + name);
            if (arraySizes.TryGetValue(mod, out int modSz)) return (mod, LogicalArrayLen(mod, modSz));
        }
        return null;
    }

    // `arr[a:b] = <same-length source>` — element-wise copy.
    // Dest indices may be compile-time, or a run-time start whose LENGTH is
    // compile-time (`i:i+3`, adafruit_framebuf). Source: list/tuple literal,
    // named array, array slice, or `bytes(...)` of any of those. Destination:
    // a named array or an instance-member buffer (`self.buf` / `framebuf.buf`).
    // When source and destination are the SAME array (possibly overlapping
    // ranges), the source elements are snapshotted into temporaries first,
    // Python-style.
    private bool TryEmitSliceAssign(AssignStmt stmt, IndexExpr tgt, SliceExpr sl)
    {
        int dstSize;
        string dstStorage;
        if (tgt.Target is VariableExpr arrVe)
        {
            if (ResolveArrayVar(arrVe.Name) is not { } dst) return false;
            dstSize = dst.Size;
            dstStorage = dst.Name;
        }
        else if (tgt.Target is MemberAccessExpr mem
                 && ResolveMemberArrayName(mem) is { } flat)
        {
            dstSize = arraySizes[flat];
            dstStorage = flat;
        }
        else return false;

        Expression srcExpr = UnwrapBytesSliceSource(stmt.Value);

        List<int>? dstIdx = null;
        try { dstIdx = SliceIndices(sl, dstSize); }
        catch (Exception) { dstIdx = null; }

        Expression? runtimeStart = null;
        int count;
        if (dstIdx != null)
            count = dstIdx.Count;
        else if (TryStartPlusNSlice(sl, out runtimeStart, out count))
            { }
        else if (sl.Stop == null && (sl.Step == null || sl.Step is IntegerLiteral { Value: 1 })
                 && SliceSourceLength(srcExpr) is { } openCount)
        {
            // `dst[start:] = src` -- open end. The tail's length is the source's, which
            // every supported source knows at compile time; the start may still be
            // run-time (seesaw's `cmd[offset:] = struct.pack(">I", pins)`), and each
            // store lands at `dst[start + k]`. When both the start and the dest size are
            // compile-time the tail length is checkable; a run-time start cannot be
            // checked, so it writes the source's count and a caller that overflows is on
            // its own, the same risk `i:i+n` already takes.
            runtimeStart = sl.Start ?? new IntegerLiteral(0);
            if (runtimeStart is IntegerLiteral st
                && (st.Value < 0 || st.Value + openCount > dstSize))
                return false;
            count = openCount;
        }
        else
            return false;

        if (!TrySliceAssignSource(srcExpr, count, sl,
                out List<Expression>? srcElems, out VariableExpr? srcVe, out List<int>? srcIdx))
            return false;

        bool sameArray = srcVe != null
            && ResolveArrayVar(srcVe.Name) is { } srcWhole
            && srcWhole.Name == dstStorage;

        if (sameArray && dstIdx != null)
            return EmitSliceCopy(tgt.Target, dstIdx, srcVe!, srcIdx!, sameArray: true);

        if (sameArray)
        {
            var temps = new List<Val>(count);
            for (int k = 0; k < count; k++)
            {
                Val v = VisitExpression(srcElems != null
                    ? srcElems[k]
                    : new IndexExpr(srcVe!, new IntegerLiteral(srcIdx![k])));
                var t = MakeTemp(GetValType(v));
                Emit(new Copy(v, t));
                temps.Add(t);
            }
            var elemType = arrayElemTypes.TryGetValue(dstStorage, out var et) ? et : DataType.UINT8;
            for (int k = 0; k < count; k++)
            {
                Expression dIdx = k == 0
                    ? runtimeStart!
                    : new BinaryExpr(runtimeStart!, PyMCU.Frontend.BinaryOp.Add, new IntegerLiteral(k));
                Val idxVal = VisitExpression(dIdx);
                Emit(new ArrayStore(dstStorage, idxVal, temps[k], elemType, dstSize));
            }
            return true;
        }

        for (int k = 0; k < count; k++)
        {
            Expression dIdx = dstIdx != null
                ? new IntegerLiteral(dstIdx[k])
                : k == 0
                    ? runtimeStart!
                    : new BinaryExpr(runtimeStart!, PyMCU.Frontend.BinaryOp.Add, new IntegerLiteral(k));
            Expression sElem = srcElems != null
                ? srcElems[k]
                : new IndexExpr(srcVe!, new IntegerLiteral(srcIdx![k]));
            VisitStatement(new AssignStmt(new IndexExpr(tgt.Target, dIdx), sElem));
        }
        return true;
    }

    // `bytes(x)` as a slice source is the same copy `x` already is: a list/tuple
    // of elements, or the named array `bytes` was wrapping. `bytes(n)` with a
    // compile-time n still becomes n zeros via TryBytesLiteralElements.
    private Expression UnwrapBytesSliceSource(Expression src)
    {
        if (src is not CallExpr { Callee: VariableExpr { Name: "bytes" } } call
            || call.Args.Count != 1)
            return src;
        Expression a0 = call.Args[0];
        if (a0 is ListExpr or TupleExpr) return a0;
        if (a0 is VariableExpr ve
            && (ResolveArrayVar(ve.Name) != null || ResolveConstSequence(ve.Name) != null))
            return a0;
        if (TryBytesLiteralElements(call) is { } elems) return new ListExpr(elems);
        return a0;
    }

    // `i:i+n` (step omitted or 1): the start is only known at run time, the
    // length is n. Adafruit framebuf writes `buf[i:i+3]` and `buf[index:index+3]`.
    private static bool TryStartPlusNSlice(SliceExpr sl, out Expression start, out int n)
    {
        start = sl.Start ?? new IntegerLiteral(0);
        n = 0;
        if (sl.Step != null)
        {
            if (sl.Step is not IntegerLiteral { Value: 1 }) return false;
        }
        if (sl.Stop is not BinaryExpr { Op: PyMCU.Frontend.BinaryOp.Add } bin) return false;
        if (SameSliceStart(start, bin.Left) && bin.Right is IntegerLiteral ir && ir.Value > 0)
        {
            n = ir.Value;
            return true;
        }
        if (SameSliceStart(start, bin.Right) && bin.Left is IntegerLiteral il && il.Value > 0)
        {
            n = il.Value;
            return true;
        }
        return false;
    }

    private static bool SameSliceStart(Expression a, Expression b)
        => a is VariableExpr va && b is VariableExpr vb && va.Name == vb.Name;

    private bool TrySliceAssignSource(Expression src, int count, ASTNode? at,
        out List<Expression>? elems, out VariableExpr? arr, out List<int>? arrIdx)
    {
        elems = null;
        arr = null;
        arrIdx = null;
        switch (src)
        {
            case ListExpr le:
                if (le.Elements.Count != count)
                    throw UserError(
                        $"slice assignment length mismatch: target selects {count} " +
                        $"element(s), source list has {le.Elements.Count}", at);
                elems = le.Elements;
                return true;
            case TupleExpr te:
                if (te.Elements.Count != count)
                    throw UserError(
                        $"slice assignment length mismatch: target selects {count} " +
                        $"element(s), source tuple has {te.Elements.Count}", at);
                elems = te.Elements;
                return true;
            case VariableExpr srcVe when ResolveArrayVar(srcVe.Name) is { } srcWhole:
                if (srcWhole.Size != count)
                    throw UserError(
                        $"slice assignment length mismatch: target selects {count} " +
                        $"element(s), source selects {srcWhole.Size}", srcVe);
                arr = srcVe;
                arrIdx = Enumerable.Range(0, srcWhole.Size).ToList();
                return true;
            case VariableExpr srcVe when ResolveConstSequence(srcVe.Name) is { } seq:
                if (seq.Count != count)
                    throw UserError(
                        $"slice assignment length mismatch: target selects {count} " +
                        $"element(s), source selects {seq.Count}", srcVe);
                elems = seq;
                return true;
            case IndexExpr { Index: SliceExpr srcSl, Target: VariableExpr srcVe2 }
                when ResolveArrayVar(srcVe2.Name) is { } srcArr:
            {
                List<int> srcIdx;
                try { srcIdx = SliceIndices(srcSl, srcArr.Size); }
                catch (Exception) { return false; }
                if (srcIdx.Count != count)
                    throw UserError(
                        $"slice assignment length mismatch: target selects {count} " +
                        $"element(s), source selects {srcIdx.Count}", srcVe2);
                arr = srcVe2;
                arrIdx = srcIdx;
                return true;
            }
            // `dst[a:b] = struct.pack(fmt, v...)`: the fields' bytes are the source
            // elements -- the same per-byte stores pack_into writes, in buffer order.
            case CallExpr packCall when IsStructCall(packCall, "pack"):
            {
                const string who = "struct.pack()";
                var fields = ParseStructFormat(StructFormatArg(packCall, who), who, packCall.Callee);
                if (packCall.Args.Count != 1 + fields.Count)
                    throw UserError(
                        $"{who} writes one value per field: '{StructFormatArg(packCall, who)}' "
                        + $"describes {fields.Count} field{(fields.Count == 1 ? "" : "s")} and "
                        + $"{Math.Max(packCall.Args.Count - 1, 0)} value"
                        + $"{(packCall.Args.Count - 1 == 1 ? " was" : "s were")} given.",
                        packCall.Callee);
                var packElems = new List<Expression>();
                for (int fi = 0; fi < fields.Count; fi++)
                {
                    var f = fields[fi];
                    Expression value = packCall.Args[1 + fi];
                    for (int n = 0; n < f.Width; n++)
                    {
                        int shift = f.LittleEndian ? 8 * n : 8 * (f.Width - 1 - n);
                        packElems.Add(shift == 0
                            ? new BinaryExpr(value, PyMCU.Frontend.BinaryOp.BitAnd, new IntegerLiteral(0xFF))
                            : new BinaryExpr(
                                new BinaryExpr(value, PyMCU.Frontend.BinaryOp.RShift, new IntegerLiteral(shift)),
                                PyMCU.Frontend.BinaryOp.BitAnd, new IntegerLiteral(0xFF)));
                    }
                }
                if (packElems.Count != count)
                    throw UserError(
                        $"slice assignment length mismatch: target selects {count} " +
                        $"element(s), struct.pack source packs {packElems.Count}", packCall);
                elems = packElems;
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// The compile-time length of a slice-assign source, when it has one. `dst[a:]`
    /// consults this because an open-ended slice has no bounds to count from.
    /// </summary>
    private int? SliceSourceLength(Expression src)
    {
        switch (src)
        {
            case ListExpr le: return le.Elements.Count;
            case TupleExpr te: return te.Elements.Count;
            case VariableExpr ve:
                if (ResolveArrayVar(ve.Name) is { } a) return a.Size;
                if (ResolveConstSequence(ve.Name) is { } s) return s.Count;
                return null;
            case IndexExpr { Index: SliceExpr s2, Target: VariableExpr ve2 }:
                if (ResolveArrayVar(ve2.Name) is { } a2)
                {
                    try { return SliceIndices(s2, a2.Size).Count; }
                    catch (Exception) { return null; }
                }
                return null;
            case CallExpr pc when IsStructCall(pc, "pack"):
                var pf = ParseStructFormat(StructFormatArg(pc, "struct.pack()"), "struct.pack()", pc.Callee);
                return pf[^1].Offset + pf[^1].Width;
            default:
                return null;
        }
    }

    private bool EmitSliceCopy(Expression dstArr, List<int> dstIdx,
        VariableExpr srcArr, List<int> srcIdx, bool sameArray)
    {
        if (srcIdx.Count != dstIdx.Count)
            // The source, not the target: the target's length comes from a declaration that
            // may be anywhere, and the source slice is written here.
            throw UserError(
                $"slice assignment length mismatch: target selects {dstIdx.Count} " +
                $"element(s), source selects {srcIdx.Count}", srcArr);

        if (!sameArray)
        {
            for (int k = 0; k < dstIdx.Count; k++)
                VisitStatement(new AssignStmt(
                    new IndexExpr(dstArr, new IntegerLiteral(dstIdx[k])),
                    new IndexExpr(srcArr, new IntegerLiteral(srcIdx[k]))));
            return true;
        }

        // Same array: snapshot the source first so overlapping ranges copy Python-style.
        var temps = new List<Val>();
        foreach (int j in srcIdx)
        {
            Val v = VisitExpression(new IndexExpr(srcArr, new IntegerLiteral(j)));
            var t = MakeTemp(GetValType(v));
            Emit(new Copy(v, t));
            temps.Add(t);
        }
        var arr = ResolveArrayVar(srcArr.Name)!.Value;
        var elemType = arrayElemTypes.TryGetValue(arr.Name, out var et) ? et : DataType.UINT8;
        for (int k = 0; k < dstIdx.Count; k++)
            Emit(new ArrayStore(arr.Name, new Constant(dstIdx[k]), temps[k], elemType, arr.Size));
        return true;
    }

    // `arr[i] = v` / `port[bit] = v`: array/bytearray store, runtime/constant bit
    // subscript on a register, with target-address resolution. Always terminal.
    /// <summary>
    /// Record, or clear, that a name is bound to a tuple (#299).
    ///
    /// Both the scope-qualified key and the bare name, because the binding and the write do not
    /// always compute the same key: a module-level tuple is bound while the module's top level
    /// is being lowered and written from inside a function, and the array tables the write path
    /// normalizes against hold nothing for the short form. Clearing does both for the same
    /// reason, and clearing is what makes the wrong answer here an ACCEPTED write rather than a
    /// refused one: a name this misses is exactly where the compiler stands today.
    /// </summary>
    /// <summary>
    /// Whether the right-hand side is a NAME that is None IN THIS SCOPE.
    ///
    /// Deliberately NOT `IsNoneValued`, whose last resort is the BARE name: any scope that ever
    /// binds `value` to None would then make every `self.x = value` anywhere in the program a
    /// None field, and a ZCA bit index recorded that way stops being a constant. Measured on
    /// fixtures/compat-cp-bitbangio-i2c, which went from 272 bytes to "runtime bit index is
    /// only supported on a chip register".
    ///
    /// The scoped key is the one the parameter binding writes, which is the shape this exists
    /// for: `self._pin = pin` inside a constructor whose `pin` arrived None.
    /// </summary>
    private bool SourceIsNoneInThisScope(Expression? value)
    {
        if (value is not VariableExpr ve) return false;
        foreach (string? key in new[]
                 {
                     string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + ve.Name,
                     string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + ve.Name,
                 })
        {
            if (key != null && noneValuedNames.Contains(key)) return true;
        }
        return false;
    }

    /// Whether a write through this name is a write through a tuple, under any of the keys a
    /// binding may have recorded it as.
    /// <summary>
    /// `L = [7, 8]` at a module's top level is a compile-time sequence: every other frame reads the
    /// literal's elements back as constants and a store it makes lands in a slot nobody reads, so
    /// `L[0] = 3` from a function (or through `from m import L` / `m.L`) is lost, and one written at
    /// an imported module's own top level is not seen by its functions. The store has no meaning
    /// there, so it is refused; the entry file's own top level is the one frame that shares the slots.
    /// </summary>
    private void RefuseStoreIntoModuleSequence(IndexExpr target)
    {
        // Only a store the program wrote: the lowering builds element stores of its own.
        if (!writtenSubscripts.Contains(target)) return;
        string own = OwningModulePrefix();
        string? key = null;
        string shown = "", member = "";
        bool atModuleTop = own.Length > 0 && (currentFunction ?? "").EndsWith("___module_init", StringComparison.Ordinal);
        if (target.Target is VariableExpr ve && (atModuleTop || !LocalScopeBinds(ve.Name)))
        {
            shown = member = ve.Name;
            if (OwnImportsFromName(ve.Name) && ImportedGlobalKey(ve.Name) is { } gk)
            {
                member = AliasOriginal(ve.Name);
                key = ModuleTopKey(gk[..^member.Length], member);
            }
            else key = ModuleTopKey(own, ve.Name);
        }
        else if (target.Target is MemberAccessExpr { Object: VariableExpr mv } mm
                 && !OwnImportsFromName(mv.Name) && TryImportedAlias(mv.Name, out var realMod) && realMod != null)
        {
            shown = mv.Name + "." + mm.Member;
            member = mm.Member;
            key = ModuleTopKey(realMod.Replace('.', '_') + "_", mm.Member);
        }
        if (key == null || !(constSequenceBindings.ContainsKey(key)
                             || (arraySizes.ContainsKey(key) && ctArrayConstElements.ContainsKey(key)))) return;
        // The entry file's own top level shares the slots with its readers.
        if (key.StartsWith("main.", StringComparison.Ordinal) && currentFunction == "main"
            && string.IsNullOrEmpty(currentInlinePrefix)) return;
        throw UserError(
            $"'{shown}' is a module-level list literal, a compile-time sequence: a store into it from "
            + "here is lost (other functions read the literal's elements back as constants). Declare it "
            + $"with its storage, `{member}: list[uint8] = [...]` or `{member}: uint8[N] = [...]`.",
            target);
    }

    private readonly HashSet<IndexExpr> writtenSubscripts = new(ReferenceEqualityComparer.Instance);

    /// <summary>The subscript targets of every `x[i] = v` and `x[i] += v` the source files wrote.</summary>
    /// The names `extend()` is called on anywhere in the program, as a statement.
    private readonly HashSet<string> extendedNames = new();

    /// What to add to a constant-index range error on a list the program extends somewhere: the
    /// size seen here is the one the lowering has reached, and an extend lowered later (another
    /// module's top level, a function not yet reached) has not been counted.
    private string ExtendNote(string name) => !extendedNames.Contains(name) ? "" :
        $". '{name}' is grown by an extend() elsewhere in the program, and the size known here is the one "
        + "reached so far in lowering order, so a read of an element that extend adds is refused. "
        + $"Declare the final size ('{name}: uint8[N] = [...]') or read it after the extend in the same module";

    /// The bare names of the lists the program writes element-wise anywhere (`L[i] = v`, a swap, `L[i] += v`,
    /// `L.reverse()`): a literal list with such a write is not the sequence its literal spells.
    private readonly HashSet<string> writtenElementNames = new();

    /// The arrays declared with a list literal (`xs: uint8[3] = [1, 2, 3]`, or the module list a write promoted
    /// to one): CPython prints them as a list, where a bytearray prints `bytearray(b'..')`.
    private readonly HashSet<string> listInitialisedArrays = new();

    /// The arrays bound to a `b"..."` literal: they print as `b'..'`.
    private readonly HashSet<string> bytesBoundArrays = new();

    /// The keys a loop bound as an alias of an element instance: a rebinding of the name ends the alias.
    private readonly HashSet<string> loopVarAliasKeys = new();

    /// Loop variables whose alias ended with a loop that can leave early (break, return).
    private readonly HashSet<string> loopVarLeftEarly = new();

    private void CollectWrittenSubscripts(ProgramNode main, IEnumerable<ProgramNode> modules)
    {
        extendedNames.Clear();
        writtenElementNames.Clear();
        void NoteTarget(Expression? t)
        {
            switch (t)
            {
                case IndexExpr { Target: VariableExpr v } ie: writtenSubscripts.Add(ie); writtenElementNames.Add(v.Name); break;
                case IndexExpr { Target: MemberAccessExpr m } ie: writtenSubscripts.Add(ie); writtenElementNames.Add(m.Member); break;
                case IndexExpr ie: writtenSubscripts.Add(ie); break;
                case TupleExpr te: foreach (var e in te.Elements) NoteTarget(e); break;
            }
        }
        void Walk(IEnumerable<Statement> body)
        {
            foreach (var st in PyMCU.Frontend.TypeInference.WalkStatements(body))
                switch (st)
                {
                    case AssignStmt a: NoteTarget(a.Target); break;
                    case AugAssignStmt a: NoteTarget(a.Target); break;
                    case ExprStmt { Expr: CallExpr { Callee: MemberAccessExpr { Member: "reverse", Object: VariableExpr rv }, Args.Count: 0 } }:
                        writtenElementNames.Add(rv.Name); break;
                    case ExprStmt { Expr: CallExpr { Callee: MemberAccessExpr { Member: "extend" } em } }:
                        extendedNames.Add(em.Object is VariableExpr ev ? ev.Name
                            : em.Object is MemberAccessExpr eam ? eam.Member : ""); break;
                    case FunctionDef fd: Walk(fd.Body.Statements); break;
                    case ClassDef cd: Walk(new[] { cd.Body }); break;
                }
        }
        foreach (var ast in modules.Append(main))
        {
            Walk(ast.GlobalStatements);
            foreach (var fn in ast.Functions) Walk(fn.Body.Statements);
        }
    }

    /// The frame an entry file's (prefix "") or an imported module's top level is lowered in.
    private static string ModuleTopKey(string prefix, string name)
        => prefix.Length == 0 ? "main." + name : prefix + "__module_init." + name;

    private bool OwnImportsFromName(string name)
        => perModuleAliasToOriginal.TryGetValue(OwningModulePrefix(), out var t) && t.ContainsKey(name);

    private bool IsTupleBound(string name)
        => (!EntryBareHidden(name) && tupleBoundNames.Contains(name))
           || (!string.IsNullOrEmpty(currentFunction) && tupleBoundNames.Contains(currentFunction + "." + name))
           || (!string.IsNullOrEmpty(currentInlinePrefix) && tupleBoundNames.Contains(currentInlinePrefix + name));

    private void NoteSequenceMutability(string qualifiedKey, string bareName, bool isTuple)
    {
        if (isTuple)
        {
            tupleBoundNames.Add(qualifiedKey);
            tupleBoundNames.Add(bareName);
        }
        else
        {
            tupleBoundNames.Remove(qualifiedKey);
            tupleBoundNames.Remove(bareName);
        }
    }

    /// <summary>
    /// Refuse a store whose value is an INSTANCE: the element slot it lands in is a
    /// byte (or a GC payload slot of scalar width), and the instance's bare handle is
    /// a name nothing writes -- the element would read back shared/uninitialized
    /// storage. Asked once per store path with the expression (the AST spellings:
    /// ctor, name, field, instance-array element, declared-class-returning call) and,
    /// where it already exists, the evaluated value (the spellings the AST cannot
    /// see, like a member-callee factory).
    /// </summary>
    private void RefuseInstanceElementValue(Expression valExpr, string site, Val? evaluated = null)
    {
        // The evaluated-value net catches the spellings the AST cannot see (a member-callee
        // factory's `self.make()`), but it must not run on a MemberAccessExpr: `m.value` on a
        // single-field class evaluates to the instance's own storage, which is the FIELD's byte
        // -- a legal store. A member that is itself a nested instance is already refused by the
        // AST side (AnchorNameOf resolves `outer_member` through instanceClasses).
        if (InstanceClassOfValueExpr(valExpr) is { } instCls
            || (instCls = valExpr is MemberAccessExpr || evaluated == null
                    ? null
                    : InstanceClassOfVal(evaluated)) != null)
            throw UserError(
                $"{site} cannot take an instance of '{ShortClassNameOf(instCls)}': "
                + InstanceIsFlattened
                + ", so the element would read back storage that was never written. "
                + InstanceElementAdvice(instCls), valExpr);
    }

    private void EmitIndexAssign(AssignStmt stmt, IndexExpr indexExpr)
    {
        RefuseStoreIntoModuleSequence(indexExpr);
        if (bufferCopiedIntoList.Count > 0 && indexExpr.Target is VariableExpr copiedTgt
            && ResolveArrayVar(copiedTgt.Name) is { } copiedArr
            && bufferCopiedIntoList.TryGetValue(copiedArr.Name, out int copiedAtLine))
            throw UserError(
                $"'{copiedTgt.Name}' was copied into a list when it was appended (line {copiedAtLine}); "
                + "changing it afterwards would not change the list. CPython shares the object, so "
                + "this store means something different there. Bind a new buffer to the name "
                + "(`" + copiedTgt.Name + " = bytearray(N)`) before writing, or write the bytes before "
                + "appending.", stmt);
        // Every path below visits the subscript before the value, and CPython evaluates the
        // value first: `a[i()] = v()` calls v, then i. When both can have an effect the value
        // is evaluated here and carried as held. The elements of a sequence value are pinned
        // either way: `s[0] = (bump(), 2, 3)` binds them to a __setitem__ parameter that reads
        // them where it uses them, once per use.
        Expression pinnedValue = stmt.Value switch
        {
            ListExpr le => PinEffectfulElements(le),
            TupleExpr te when PinEffectfulElements(new ListExpr(te.Elements)) is var pte
                              && !ReferenceEquals(pte.Elements, te.Elements)
                => new TupleExpr(pte.Elements) { Line = te.Line },
            var v when OperandCanHaveAnEffect(v) && ValueCanBeHeld(v)
                       && (OperandCanHaveAnEffect(indexExpr.Index)
                           || OperandCanHaveAnEffect(indexExpr.Target)
                           || ReadsARegister(indexExpr.Index)
                           || indexExpr.Index is TupleExpr { Elements: var keyElems }
                              && keyElems.Any(k => OperandCanHaveAnEffect(k) || ReadsARegister(k)))
                => HeldAssignedValue(v),
            var v => v,
        };
        if (!ReferenceEquals(pinnedValue, stmt.Value))
            stmt = new AssignStmt(stmt.Target, pinnedValue)
                { Line = stmt.Line, Column = stmt.Column, AnnotatedType = stmt.AnnotatedType };
        // `m[bump(), 2] = v`: the key pair is bound to the dunder's parameter as a sequence.
        if (indexExpr.Index is TupleExpr keyPair
            && PinEffectfulElements(new ListExpr(keyPair.Elements)) is var pinnedKey
            && !ReferenceEquals(pinnedKey.Elements, keyPair.Elements))
            indexExpr = new IndexExpr(indexExpr.Target, new TupleExpr(pinnedKey.Elements) { Line = keyPair.Line })
                { Line = indexExpr.Line, Column = indexExpr.Column, Length = indexExpr.Length };

        // docs/rfcs/0004-arena-allocator.md: `buf[i] = v` on an arena-allocated runtime-sized
        // bytearray. `buf` is a plain uint16 holding an offset (not a pointer -- see
        // TryLowerArenaBytearray), so `buf + i` is ordinary integer arithmetic the normal
        // pipeline already evaluates correctly by re-visiting the SAME VariableExpr node;
        // write8() is the @inline helper (lib/src/pymcu/arena.py) that turns an offset into
        // the actual `_arena[offset] = v` store, inlined here at the call site.
        if (indexExpr.Target is VariableExpr arenaWriteVe && TryResolveArenaBuffer(arenaWriteVe.Name, out _))
        {
            string arenaMod = ResolveArenaModuleAlias(indexExpr);
            VisitExpression(new CallExpr(
                new MemberAccessExpr(new VariableExpr(arenaMod), "write8"),
                new List<Expression> {
                    new BinaryExpr(arenaWriteVe, PyMCU.Frontend.BinaryOp.Add, ArenaIndex(arenaWriteVe, indexExpr.Index)),
                    stmt.Value,
                }));
            return;
        }

        // PyMCU#418: the FIELD form, `self.buf[i] = v` / `d.buf[i] = v`. See
        // TryResolveArenaBufferField and the matching read-side hook in Expr.cs
        // VisitIndex. The field's value is read into an ORDINARY local first, rather
        // than passing the MemberAccessExpr straight through as write8's argument the
        // way the local-variable case passes its VariableExpr: an inline parameter bound
        // directly to a member-access expression re-resolves it INSIDE write8's own
        // expansion, where _arena's own resolution silently breaks (PyMCU#415's
        // symptom) even one level deep. A plain local sidesteps that -- it is exactly
        // the shape that already works.
        if (indexExpr.Target is MemberAccessExpr arenaWriteMem
            && TryResolveArenaBufferField(arenaWriteMem.Object, arenaWriteMem.Member, out _))
        {
            string tempOff = $"__arena_field_off_{arenaFieldTempId++}";
            VisitStatement(new VarDecl(tempOff, "uint16", arenaWriteMem) { Line = stmt.Line });
            string arenaMod = ResolveArenaModuleAlias(indexExpr);
            VisitExpression(new CallExpr(
                new MemberAccessExpr(new VariableExpr(arenaMod), "write8"),
                new List<Expression> {
                    new BinaryExpr(new VariableExpr(tempOff), PyMCU.Frontend.BinaryOp.Add, ArenaIndex(arenaWriteMem, indexExpr.Index)),
                    stmt.Value,
                }));
            return;
        }

        // A tuple does not support item assignment, here or in CPython (#299). Refused before
        // the slice and array paths below, which cannot tell a tuple from a list: the two share
        // their storage, and the name is the only place the difference is recorded.
        //
        // The refusal names the tuple and says what to write instead. The elements go into the
        // same array either way, so a list is not a workaround for a missing capability -- it is
        // the spelling that means "this is written to".
        // `m[x, y] = v` on a target whose class cannot take the pair (#352), refused before the
        // index is visited so the generic tuple sentence never claims it. Same site and same
        // text as the read path, so the two spellings of one mistake get one answer.
        if (indexExpr.Index is TupleExpr && !SubscriptTakesAPair(indexExpr.Target, "__setitem__"))
            throw UserError(TwoIndexSubscriptRefusal, indexExpr.Index);

        // `g[y][x] = v` on a compile-time 2-D grid: the flat store at
        // g[y*W + x]. A write that would touch a ROW -- `g[y] = <new row>`,
        // `g[a:b] = ...`, `g[y][a:b] = ...` -- has no object to land on: a row
        // is a view, not a variable, and it cannot be rebound or sliced.
        if (indexExpr.Target is IndexExpr gInner && ResolveGridKey(gInner.Target) != null)
        {
            if (gInner.Index is SliceExpr)
                throw UserError(
                    "a 2-D grid cannot be sliced -- g[a:b] would have to be a window of " +
                    "rows, and rows are views, not values. Write the loop.", gInner.Index);
            if (gInner.Index is TupleExpr)
                throw UserError(TwoIndexSubscriptRefusal, gInner.Index);
            if (indexExpr.Index is SliceExpr)
                throw UserError(
                    "a row of a 2-D grid cannot be sliced -- a slice would be a view object. " +
                    "Write the element stores one by one (g[y][x] = v, or a loop).",
                    indexExpr.Index);
            if (indexExpr.Index is TupleExpr)
                throw UserError(TwoIndexSubscriptRefusal, indexExpr.Index);
            EmitGridElemStore(ResolveGridKey(gInner.Target)!, gInner.Index, indexExpr.Index, stmt.Value);
            return;
        }

        // `bins[b][0] = v` on a list[list[T]]: load the inner list's heap pointer
        // out of the outer payload, then store into THAT list at the element's
        // offset. Without this the write fell to the register-bit path below.
        if (indexExpr.Target is IndexExpr innerSub
            && innerSub.Target is VariableExpr innerVe
            && ResolveListVarQualified(innerVe.Name) is { Length: > 0 } innerListQ
            && listVarElemTypes[innerListQ] == DataType.GC_REF
            && listInnerElemTypes.TryGetValue(innerListQ, out var innerElemDt))
        {
            Val outerPtr = new Variable(
                PreferListStorageSpelling(innerVe.Name, "", innerListQ, LocalScopeBinds(innerVe.Name)),
                DataType.GC_REF);
            Val innerIdxVal = VisitExpression(innerSub.Index);
            Temporary innerAddr = EmitElemAddr(outerPtr, innerIdxVal, DataType.GC_REF.SizeOf());
            Temporary innerRef = MakeTemp(DataType.GC_REF);
            Emit(new LoadIndirect(innerAddr, innerRef, DataType.GC_REF));
            Val idxVal = VisitExpression(indexExpr.Index);
            Val srcVal = VisitExpression(stmt.Value);
            RefuseInstanceElementValue(stmt.Value, $"an element of '{innerVe.Name}'", srcVal);
            Temporary elemAddr = EmitElemAddr(innerRef, idxVal, innerElemDt.SizeOf());
            Emit(new StoreIndirect(srcVal, elemAddr, innerElemDt));
            return;
        }

        // `r[x] = v` where r was bound to a row by `r = g[y]` or `for r in g`.
        if (indexExpr.Target is VariableExpr rowStoreVe
            && ResolveRowRef(rowStoreVe) is { } rowStoreRef)
        {
            if (indexExpr.Index is SliceExpr)
                throw UserError(
                    "a row of a 2-D grid cannot be sliced -- a slice would be a view object. " +
                    "Write the element stores one by one (r[x] = v, or a loop).",
                    indexExpr.Index);
            if (indexExpr.Index is TupleExpr)
                throw UserError(TwoIndexSubscriptRefusal, indexExpr.Index);
            if (rowStoreRef.Uses != null && !rowStoreRef.Uses.Contains(indexExpr))
                throw RowAliasNotAValue(indexExpr);
            EmitRowElemStore(rowStoreRef, indexExpr.Index, VisitExpression(stmt.Value));
            return;
        }
        // `g[y] = <new row>` / `g[a:b] = ...`: the row is a fixed view.
        if (ResolveGridKey(indexExpr.Target) != null)
        {
            if (indexExpr.Index is SliceExpr)
                throw UserError(
                    "a 2-D grid cannot be sliced -- g[a:b] would have to be a window of " +
                    "rows, and rows are views, not values. Write the loop.", indexExpr.Index);
            throw UserError(
                "a row of a 2-D grid is a view into the flat array, not a variable that " +
                "can be rebound -- write to its elements instead (g[y][x] = v)", indexExpr);
        }

        // `cls.string[k] = v` inside a @classmethod: accumulate a compile-time class dict.
        //
        // Only when the attribute IS one. The branch used to claim EVERY subscript write
        // whose receiver names a class, so `Store.buf[0] = 5` on a class-level bytearray
        // built a phantom dict entry and emitted no store: the SRAM array kept its zeros
        // while a read of the same subscript folded to the value just "written", so the
        // program agreed with itself at the one spot and disagreed everywhere else (a
        // runtime index, a loop, another function). A class-level register declaration
        // (`TIFR1: ptr[uint8] = ptr(0x36)`, RFC 0012) fell into the same hole and dropped
        // `Timer1.TIFR1[0] = 1` in silence. The empty `cls.string = {}` that opens the
        // Adafruit CV pattern registers the binding in EmitMemberAssign, and a class-body
        // dict/set literal registers in ScanClassBodyAttributes, so both arrive here known.
        if (indexExpr.Target is MemberAccessExpr dictMem
            && ClassNameOf(dictMem.Object) is { } dictCls
            && ClassAttrKey(dictCls, dictMem.Member) is { } dictAttrKey
            && (dictLiteralBindings.ContainsKey(dictAttrKey)
                || setLiteralBindings.ContainsKey(dictAttrKey)))
        {
            AccumulateClassDictEntry(dictAttrKey, indexExpr.Index, stmt.Value);
            return;
        }

        if (indexExpr.Target is VariableExpr tupTgt && IsTupleBound(tupTgt.Name))
            throw UserError(
                $"'{tupTgt.Name}' is a tuple, and a tuple does not support item assignment. "
                + $"Write the same elements as a list (`{tupTgt.Name} = [...]`): the storage is "
                + "identical, and a list is the spelling that says the name is written to.",
                indexExpr);

        // Slice assignment: a MATCHING-length source (list/tuple literal, named
        // array, `bytes(...)`, or array slice) copied element-wise. Dest bounds
        // are compile-time, or a run-time start whose length is compile-time
        // (`i:i+n`). Differing lengths would need a memmove/realloc, which has
        // no bare-metal representation; that case still reports clearly.
        if (indexExpr.Index is SliceExpr slA)
        {
            if (TryEmitSliceAssign(stmt, indexExpr, slA)) return;
            if (TryEmitDunderSliceAssign(stmt, indexExpr, slA)) return;
            throw UserError(
                "slice assignment needs a source of the SAME length " +
                "(list literal, array, bytes(...), or array slice) and a slice whose " +
                "length is known while compiling (constant bounds, or i:i+n); " +
                "inserting/deleting via slices is not supported — restructure with " +
                "explicit element assignments", indexExpr);
        }

        if (indexExpr.Target is VariableExpr ve)
        {
            string qualified = string.IsNullOrEmpty(currentFunction) ? ve.Name : currentFunction + "." + ve.Name;
            // A name no function scope claims is module scope: `poke.cfg` resolves to the
            // module array's canonical spelling (the bare `cfg` ScanGlobals filed), not a
            // per-function slot that would swallow the store (PyMCU#460).
            if (!arraySizes.ContainsKey(qualified))
                qualified = ModuleScopeArrayName(qualified);
            // `x[i] = v` where `x` was bound to a buffer a callee returned: the alias, not
            // a per-function slot, is the storage. Adopted only when the endpoint is real
            // array storage, same as the read path.
            if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified)
                && variableAliases.ContainsKey(qualified)
                && TryResolveArrayStorageKey(FollowAliases(qualified), out var aliasedStore))
                qualified = aliasedStore;
            // When inside an inline expansion, the target may be a parameter aliased to a
            // caller-side array (e.g., `buf` → `main.line`). Resolve the alias so the
            // array-store path fires instead of falling through to the bit-subscript path.
            if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified)
                && !string.IsNullOrEmpty(currentInlinePrefix))
            {
                string inlineQ = currentInlinePrefix + ve.Name;
                if (variableAliases.TryGetValue(inlineQ, out string? resolvedQ) && resolvedQ != null)
                    qualified = resolvedQ;
                else if (arraySizes.ContainsKey(inlineQ) || bytearrayParams.Contains(inlineQ))
                    qualified = inlineQ;
            }

            // The alias for an inline parameter bound to a MODULE-level array resolves to the
            // function-qualified name ("main.gbuf") while a module array is registered bare
            // ("gbuf"), so the lookup missed and the subscript fell through to the register
            // bit path. With a run-time index that failed as "Bit index must be constant";
            // with a constant index it compiled SILENTLY into a bit test of the array's
            // ADDRESS. Same normalization the qualified/bare fallback above does, and the
            // mirror of the one on the read path in Expr.cs.
            if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified))
            {
                int lastDot = qualified.LastIndexOf('.');
                if (lastDot >= 0)
                {
                    string bare = qualified[(lastDot + 1)..];
                    if (ArrayKeyIn(qualified[..lastDot], bare) is { } bareArray)
                        qualified = bareArray;
                    else if (bytearrayParams.Contains(bare))
                        qualified = bare;
                }
            }

            // An alias can land on a class attribute's canonical name (`Sensor__BUFFER`)
            // while the storage is filed under the module init (`main.Sensor__BUFFER`) --
            // the same normalization the read path in Expr.cs applies.
            if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified)
                && TryResolveArrayStorageKey(qualified, out var storeKey))
                qualified = storeKey;

            // Every probe above starts from a spelling some OUTER scope may own: `main.buf`
            // is the module's `buf` when a module-level call expands `fill(rb, v)`, and a
            // real function's unresolved `f.buf` normalizes to the bare global. A parameter
            // or local of the frame being lowered is the only thing its name can mean here.
            if (FrameArrayStorage(ve.Name, out bool frameBinds) is { } frameStore)
                qualified = frameStore;
            else if (frameBinds)
                qualified = ShadowingFrameKey(ve.Name)!;

            // `xs[i] = v` on an instance array (`xs: Cls[N]`) reaches here only when the
            // value was NOT a constructor of the element class -- `xs[i] = C(...)` is
            // dispatched to EmitInstanceArrayStore at the head of the assignment. Any
            // other value would land on the slot's first field byte.
            if (instanceArrayClass.TryGetValue(qualified, out var iaTgtCls) && iaTgtCls != null)
                throw UserError(
                    $"an element of '{ve.Name}' is a {ShortClassNameOf(iaTgtCls)} object, not "
                    + $"a byte -- '{ve.Name}[i] = v' would overwrite the slot's first field. "
                    + $"Construct in place (`{ve.Name}[i] = {ShortClassNameOf(iaTgtCls)}(...)`), "
                    + $"or write the field (`{ve.Name}[i].<field> = v`).", stmt.Value);

            // Bytearray parameter: indirect store through pointer.
            if (bytearrayParams.Contains(qualified))
            {
                Val idxVal = VisitExpression(indexExpr.Index);
                Val srcVal = VisitExpression(stmt.Value);
                // The element is a byte, not an object: an instance's bare handle is a
                // name nothing writes, and the store would land it where a byte belongs.
                RefuseInstanceElementValue(stmt.Value, $"an element of '{ve.Name}'", srcVal);
                Emit(new BytearrayStore(qualified, idxVal, srcVal));
                return;
            }

            // list[T] index assignment: x[i] = val → store at GC heap offset 2 + i*elemSize
            {
                // Same resolution as the read path: ResolveNameKey follows the alias a
                // bound parameter carries, so `xs[i] = v` inside an expansion writes the
                // caller's list rather than a same-named dead slot.
                string resolvedList = ResolveNameKey(ve.Name);
                string listQ = listVarElemTypes.ContainsKey(resolvedList) ? resolvedList
                             : listVarElemTypes.ContainsKey(qualified) ? qualified
                             : listVarElemTypes.ContainsKey(ve.Name) ? ve.Name
                             : "";
                listQ = PreferListStorageSpelling(ve.Name, qualified, listQ, LocalScopeBinds(ve.Name));
                if (!string.IsNullOrEmpty(listQ))
                {
                    DataType elemDt = listVarElemTypes[listQ];
                    // A promoted `x = []` learns its element type from the
                    // first store the way it does from the first append.
                    if (elemDt == DataType.UNKNOWN)
                    {
                        elemDt = InferListElemType(stmt.Value);
                        if (elemDt is DataType.UNKNOWN or DataType.VOID)
                            throw UserError(
                                $"cannot infer the element type of '{ve.Name}' from this store; " +
                                "declare it like `x: list[uint8] = []`", stmt.Value);
                        listVarElemTypes[listQ] = elemDt;
                        if (elemDt == DataType.GC_REF && promotedEmptyLists.Contains(listQ))
                            EmitRefPayloadFlag(new Variable(listQ, DataType.GC_REF));
                    }
                    // RFC 0015: a buffer-carrying value stored by index turns the
                    // elements into stored pairs the same way append does -- the
                    // slot type becomes the pointer half (uint16), and the flag
                    // must stand before EmitElemAddr computes the stride.
                    if (ElemCarriesBufferPair(stmt.Value))
                    {
                        listElemRuntimeBufPair.Add(listQ);
                        if (elemDt != DataType.UINT16)
                        {
                            elemDt = DataType.UINT16;
                            listVarElemTypes[listQ] = DataType.UINT16;
                        }
                    }
                    Val listPtr = new Variable(listQ, DataType.GC_REF);
                    Val idxVal = VisitExpression(indexExpr.Index);
                    Val srcVal = VisitExpression(stmt.Value);
                    RefuseInstanceElementValue(stmt.Value, $"an element of '{ve.Name}'", srcVal);
                    Temporary elemAddr = EmitElemAddr(listPtr, idxVal, ListElemStride(listQ, elemDt));
                    // RFC 0015: the pointer half lands the same way EmitListAppend's
                    // does -- the buffer's base address, not the variable's first
                    // bytes (a static `b` or a ctor anchor evaluated to a name).
                    if (listElemRuntimeBufPair.Contains(listQ)
                        && BufferPtrOfVal(srcVal) is { } storePairPtr)
                        srcVal = MarshalPairPtr(storePairPtr);
                    Emit(new StoreIndirect(srcVal, elemAddr, elemDt));
                    // RFC 0015: storing a buffer pointer into a stored-pair list
                    // writes the length half into the element's +2 word too, so
                    // the pair physically lands whole. A buffer that reaches the
                    // store without a length fact leaves a hole in the pair, so
                    // it refuses rather than write a word it cannot stand behind.
                    if (listElemRuntimeBufPair.Contains(listQ))
                    {
                        Val? storeElemLen = BufferLenOfVal(srcVal) ?? BufferLenOfExpr(stmt.Value);
                        if (storeElemLen == null)
                            throw UserError(
                                $"a buffer element of '{ve.Name}' has no length to " +
                                "store beside its pointer", stmt.Value);
                        EmitElemLenStore(elemAddr, storeElemLen);
                    }
                    return;
                }
            }

            if (arraySizes.ContainsKey(qualified))
            {
                if (arraysWithVariableIndex.Contains(qualified) || moduleSramArrays.Contains(qualified)
                    || arrayViewBase.ContainsKey(qualified))
                {
                    Val idxVal = ConstArrayIndex(qualified, VisitExpression(indexExpr.Index), indexExpr.Index, store: true);
                    Val srcVal = VisitExpression(stmt.Value);
                    RefuseInstanceElementValue(stmt.Value, $"an element of '{ve.Name}'", srcVal);
                    RemapArrayAccess(qualified, idxVal, out var storeName, out var storeIdx,
                        out var storeSize, out var storeDt);
                    Emit(new ArrayStore(storeName, storeIdx, srcVal, storeDt, storeSize));
                }
                else
                {
                    // Accept either a literal subscript or a variable that folds to a
                    // compile-time constant (e.g. the index from an unrolled
                    // `for i, _ in enumerate(buf)` loop, where `i` is constant per
                    // iteration). This lets inline functions write into a caller's
                    // fixed array via constant-index stores without SRAM indexing.
                    int elemIdx;
                    if (ConstArrayIndex(qualified, VisitExpression(indexExpr.Index), indexExpr.Index, store: true)
                        is Constant cc)
                        elemIdx = cc.Value;
                    else
                        throw UnrolledArrayIndexError(qualified, indexExpr.Target);
                    string elemName = qualified + "__" + elemIdx;
                    Val srcVal = VisitExpression(stmt.Value);
                    RefuseInstanceElementValue(stmt.Value, $"an element of '{ve.Name}'", srcVal);
                    Emit(new Copy(srcVal, new Variable(elemName, arrayElemTypes[qualified])));
                }

                return;
            }
        }

        // Instance-member array store: self._buf[i] = val (i runtime), where
        // self._buf was declared as a per-instance SRAM framebuffer.
        if (indexExpr.Target is MemberAccessExpr memStore
            && ResolveMemberArrayName(memStore) is string flatStore)
        {
            Val idxVal = ConstArrayIndex(flatStore, VisitExpression(indexExpr.Index), indexExpr.Index, store: true);
            Val srcVal = VisitExpression(stmt.Value);
            RefuseInstanceElementValue(stmt.Value, $"an element of '{memStore.Member}'", srcVal);
            RemapArrayAccess(flatStore, idxVal, out var storeName, out var storeIdx,
                out var storeSize, out var storeDt);
            if (bytearrayParams.Contains(storeName))
                Emit(new BytearrayStore(storeName, storeIdx, srcVal));
            else
                Emit(new ArrayStore(storeName, storeIdx, srcVal, storeDt, storeSize));
            return;
        }

        {
            Val tgtVal = VisitExpression(indexExpr.Target);
            string cls = GetValClass(tgtVal);
            if (!string.IsNullOrEmpty(cls))
            {
                string funcKey = cls + "_" + "__setitem__";
                // Outlined __setitem__: dispatch as a method call. Falling through wrote
                // through the built-in indexed-store path, which the later read did not see.
                if (!inlineFunctions.ContainsKey(funcKey)
                    && indexExpr.Target is VariableExpr sv
                    && stmt.Value is not ListExpr && stmt.Value is not TupleExpr
                    && TryResolveInstanceMethodAst(sv.Name, "__setitem__") != null)
                {
                    VisitCall(new CallExpr(
                        new MemberAccessExpr(sv, "__setitem__"),
                        new List<Expression> { indexExpr.Index, stmt.Value }) { Line = stmt.Line });
                    return;
                }

                if (inlineFunctions.ContainsKey(funcKey))
                {
                    string selfName = tgtVal is Variable v ? v.Name : (tgtVal is Temporary t ? t.Name : "");
                    // `m[x, y] = v` (#352). The KEY is bound as a compile-time sequence, the
                    // same way the VALUE already is below, so `x, y = key` in the dunder
                    // unpacks and no tuple exists at run time. Both may be sequences at once,
                    // which is `m[x, y] = (r, g, b)`.
                    if (indexExpr.Index is TupleExpr keyTup)
                    {
                        var seq = new Dictionary<int, ListExpr>
                        {
                            { 0, new ListExpr(keyTup.Elements) },
                        };
                        var args = new List<Val> { new NoneVal(), new NoneVal() };
                        if (stmt.Value is ListExpr vle) seq[1] = vle;
                        else if (stmt.Value is TupleExpr vte) seq[1] = new ListExpr(vte.Elements);
                        else args[1] = VisitExpression(stmt.Value);
                        EmitDunderCall(selfName, cls, funcKey, args, seq);
                        return;
                    }
                    Val idxVal = VisitExpression(indexExpr.Index);
                    // A tuple/list literal RHS (pixels[i] = (r, g, b)) is bound to the
                    // color parameter as a sequence literal so __setitem__ can read it
                    // by constant subscript; otherwise evaluate a scalar value.
                    ListExpr? seqRhs = stmt.Value as ListExpr
                        ?? (stmt.Value is TupleExpr tup ? new ListExpr(tup.Elements) : null);
                    Val? srcVal = null;
                    // `pixels[i] = wheel(...)`: a call whose expansion delivers tuple
                    // slots is the same value shape once the slots are read as its
                    // elements -- ask for them by sentinel and bind the slot names
                    // as the sequence literal the parameter expects.
                    if (seqRhs == null && stmt.Value is CallExpr)
                    {
                        lastTupleResults = new List<string>();
                        lastTupleResultBuffers = null;
                        lastTupleResultLocalBuffers = null;
                        pendingTupleCount = -1;
                        Val callRhs = VisitExpression(stmt.Value);
                        pendingTupleCount = 0;
                        if (lastTupleResults.Count > 0)
                        {
                            seqRhs = new ListExpr(lastTupleResults
                                .Select((s, k) => (Expression)new VariableExpr(
                                    lastTupleResultBuffers is { } rhsBufs
                                    && rhsBufs.TryGetValue(k, out var rhsBuf)
                                        ? FollowAliases(rhsBuf) : s)).ToList());
                            lastTupleResults.Clear();
                            lastTupleResultBuffers = null;
                            lastTupleResultLocalBuffers = null;
                        }
                        else srcVal = callRhs;
                    }
                    if (seqRhs != null)
                    {
                        EmitDunderCall(selfName, cls, funcKey, new List<Val> { idxVal, new NoneVal() },
                            new Dictionary<int, ListExpr> { { 1, seqRhs } });
                    }
                    else
                    {
                        srcVal ??= VisitExpression(stmt.Value);
                        EmitDunderCall(selfName, cls, funcKey, new List<Val> { idxVal, srcVal });
                    }
                    return;
                }
            }
        }

        // `x[i] = <instance>` on a plain scalar or a runtime pointer lands the instance's
        // bare handle in a bit or a byte -- the same flattened-storage hole the element
        // stores above refuse.
        RefuseInstanceElementValue(stmt.Value, "an indexed store");

        var target = VisitExpression(indexExpr.Target);
        var indexVal = VisitExpression(indexExpr.Index);

        target = ResolveTargetAddr(target);

        // `p[i] = v` through a RUNTIME pointer writes a bit of the byte it points at. The
        // bit instructions below take their operand as the storage to change, so they set a
        // bit of the variable holding the ADDRESS: `p: ptr[uint8] = ptr(a); p[0] = 1`
        // compiled to a `bset` on `p` and the register never changed.
        if (RuntimePtrTargetElem(target) is DataType rpElem)
        {
            EmitRuntimePtrBitStore(target, rpElem, indexVal, VisitExpression(stmt.Value));
            return;
        }

        var bit = 0;
        if (indexVal is Constant c2)
        {
            bit = c2.Value;
        }
        else
        {
            bool TryConst(string name)
            {
                if (!constantVariables.TryGetValue(name, out int cv)) return false;
                bit = cv;
                return true;
            }

            var resolved = indexVal switch
            {
                Temporary t => TryConst(t.Name),
                Variable v => TryConst(v.Name),
                _ => false
            };
            if (!resolved)
            {
                // Runtime bit index (e.g. `PORTB[i] = 1`). SBI/CBI require a constant
                // bit, so build a runtime mask (1 << i) and read-modify-write the
                // register. Supported for a MemoryAddress target (a chip register —
                // every real use). A runtime POINTER target (a ptr held in a variable,
                // e.g. a boxed Pin's port) would need a dereferenced LD/ST and proper
                // pointer typing; reject it clearly for now instead of miscompiling
                // the pointer value as if it were the port data.
                if (target is not MemoryAddress)
                    throw new TypeError(
                        "runtime bit index is only supported on a chip register (a constant " +
                        "port address); indexing a bit through a runtime pointer is not yet supported",
                        stmt.Line > 0 ? stmt.Line : lastLine, stmt.Column);
                Val rmwVal = VisitExpression(stmt.Value);
                Temporary mask = MakeTemp(DataType.UINT8);
                Emit(new Binary(BinaryOp.LShift, new Constant(1), indexVal, mask));
                Temporary cur = MakeTemp(DataType.UINT8);
                Emit(new Copy(target, cur));
                Temporary res = MakeTemp(DataType.UINT8);
                if (rmwVal is Constant rc && rc.Value == 0)
                {
                    Temporary inv = MakeTemp(DataType.UINT8);
                    Emit(new Unary(UnaryOp.BitNot, mask, inv));            // ~mask
                    Emit(new Binary(BinaryOp.BitAnd, cur, inv, res));      // clear bit
                }
                else if (rmwVal is Constant)
                {
                    Emit(new Binary(BinaryOp.BitOr, cur, mask, res));      // set bit
                }
                else
                {
                    // res = (cur & ~mask) | ((val & 1) * mask)
                    Temporary inv = MakeTemp(DataType.UINT8);
                    Emit(new Unary(UnaryOp.BitNot, mask, inv));
                    Temporary cleared = MakeTemp(DataType.UINT8);
                    Emit(new Binary(BinaryOp.BitAnd, cur, inv, cleared));
                    Temporary vbit = MakeTemp(DataType.UINT8);
                    Emit(new Binary(BinaryOp.BitAnd, rmwVal, new Constant(1), vbit));
                    Temporary vmask = MakeTemp(DataType.UINT8);
                    Emit(new Binary(BinaryOp.Mul, vbit, mask, vmask));
                    Emit(new Binary(BinaryOp.BitOr, cleared, vmask, res));
                }
                Emit(new Copy(res, target));
                return;
            }
        }

        var val = VisitExpression(stmt.Value);

        if (val is Constant cv2)
        {
            if (cv2.Value != 0) Emit(new BitSet(target, bit));
            else Emit(new BitClear(target, bit));
        }
        else
        {
            Emit(new BitWrite(target, bit, val));
        }

        return;

        Val ResolveTargetAddr(Val val)
        {
            string? name = val is Temporary t ? t.Name : (val is Variable vv ? vv.Name : null);
            if (name != null && constantAddressVariables.TryGetValue(name, out int addr))
            {
                DataType dt = DataType.UINT8;
                if (!string.IsNullOrEmpty(currentInlinePrefix) && variableTypes.TryGetValue(currentInlinePrefix + name, out var typeInline))
                    dt = typeInline;
                else if (variableTypes.TryGetValue(name, out var typeGlob))
                    dt = typeGlob;
                
                return new MemoryAddress(addr, dt);
            }
            return val;
        }
    }

    /// Stores <paramref name="value"/>'s truth into bit <paramref name="index"/> of the element
    /// a runtime pointer points at: load it, change the bit, store it back. A constant index
    /// uses the bit instructions on the loaded copy; a run-time one builds the mask.
    private void EmitRuntimePtrBitStore(Val ptrVal, DataType elem, Val index, Val value)
    {
        Temporary cur = MakeTemp(elem);
        Emit(new LoadIndirect(ptrVal, cur, elem));
        // The bit instructions address one byte; a wider element takes the mask below.
        if (ConstBitIndex(index) is int bit && elem.SizeOf() == 1)
        {
            if (value is Constant vc)
            {
                if (vc.Value != 0) Emit(new BitSet(cur, bit));
                else Emit(new BitClear(cur, bit));
            }
            else Emit(new BitWrite(cur, bit, value));
            Emit(new StoreIndirect(cur, ptrVal, elem));
            return;
        }
        // res = (cur & ~mask) | ((value & 1) * mask), mask = 1 << index
        Val mask;
        if (ConstBitIndex(index) is int wideBit)
            mask = new Constant(1 << wideBit);
        else
        {
            Temporary maskTmp = MakeTemp(elem);
            Emit(new Binary(BinaryOp.LShift, new Constant(1), index, maskTmp));
            mask = maskTmp;
        }
        Temporary inv = MakeTemp(elem);
        Emit(new Unary(UnaryOp.BitNot, mask, inv));
        Temporary cleared = MakeTemp(elem);
        Emit(new Binary(BinaryOp.BitAnd, cur, inv, cleared));
        Temporary vbit = MakeTemp(elem);
        Emit(new Binary(BinaryOp.BitAnd, value, new Constant(1), vbit));
        Temporary vmask = MakeTemp(elem);
        Emit(new Binary(BinaryOp.Mul, vbit, mask, vmask));
        Temporary res = MakeTemp(elem);
        Emit(new Binary(BinaryOp.BitOr, cleared, vmask, res));
        Emit(new StoreIndirect(res, ptrVal, elem));
    }

    // The value of an item assignment, evaluated ahead of its subscript. A call is asked for
    // its tuple slots, the way the __setitem__ path asks, so `pixels[i()] = wheel(x)` still
    // binds the three colour values as a sequence.
    // Whether evaluating the value ahead of its use hands back something to hold. A plain
    // @inline function returns its expansion's result even undeclared; an undeclared METHOD
    // leaves it in the return register for the next instruction (PyMCU#292), and moving it
    // ahead of a subscript that makes a call would lose it.
    private bool ValueCanBeHeld(Expression value) => ValueIsHandedBack(value);

    private Expression HeldAssignedValue(Expression value)
    {
        if (value is not CallExpr) return PinOnce(value);
        lastTupleResults = new List<string>();
        lastTupleResultBuffers = null;
        lastTupleResultLocalBuffers = null;
        pendingTupleCount = -1;
        Val held = VisitExpression(value);
        pendingTupleCount = 0;
        if (lastTupleResults.Count > 0)
        {
            var heldSlots = new ListExpr(lastTupleResults
                .Select((s, k) => (Expression)new VariableExpr(
                    lastTupleResultBuffers is { } heldBufs
                    && heldBufs.TryGetValue(k, out var heldBuf)
                        ? FollowAliases(heldBuf) : s) { Line = value.Line }).ToList())
                { Line = value.Line };
            lastTupleResults.Clear();
            lastTupleResultBuffers = null;
            lastTupleResultLocalBuffers = null;
            return heldSlots;
        }
        return HeldValue(held, value);
    }

    // Folds a literal integer expression to its value for the out-of-range check. Handles direct
    // literals (decimal/hex/bool, optionally negated) AND pure ARITHMETIC (+, -, *) of such, so an
    // overflowing constant value like `uint8 = 50 * 20` (= 1000) is caught exactly like a bare
    // out-of-range literal. Bitwise and shift operators are deliberately NOT folded here, so idioms
    // that intentionally use the full width (`~0`, `0xFFFF & 0xFF`, `1 << 7`) are never false-
    // flagged. The explicit `uint8(...)` cast is a CallExpr (not folded here), so it stays the
    // escape hatch for intentional wraparound. long arithmetic avoids masking the true magnitude.
    private static long? TryLiteralInt(Expression e) => e switch
    {
        IntegerLiteral il                                  => il.Value,
        BooleanLiteral b                                   => b.Value ? 1 : 0,
        // A minus sign is always a Negate around a POSITIVE literal: the parser never builds
        // a negative IntegerLiteral. So a negative value on the node can only be the 32-bit
        // bit pattern the parser stored for a literal in 2^31..2^32-1, and the magnitude the
        // program wrote is the unsigned reading of it. Negating the wrapped pattern instead
        // turned `-2147483648` into +2147483648, which was then rejected as out of range for
        // int32, the very type whose minimum it is.
        UnaryExpr { Op: Frontend.UnaryOp.Negate, Operand: IntegerLiteral lit } => -(long)(uint)lit.Value,
        UnaryExpr { Op: Frontend.UnaryOp.Negate } u when TryLiteralInt(u.Operand) is { } v => -v,
        BinaryExpr { Op: Frontend.BinaryOp.Add } a when TryLiteralInt(a.Left) is { } l && TryLiteralInt(a.Right) is { } r => l + r,
        BinaryExpr { Op: Frontend.BinaryOp.Sub } a when TryLiteralInt(a.Left) is { } l && TryLiteralInt(a.Right) is { } r => l - r,
        BinaryExpr { Op: Frontend.BinaryOp.Mul } a when TryLiteralInt(a.Left) is { } l && TryLiteralInt(a.Right) is { } r => l * r,
        _                                                  => null,
    };

    // Rejects an integer literal that cannot be represented in its annotated type
    // (e.g. `x: uint8 = 300`), which the backend would otherwise truncate silently.
    private void CheckIntLiteralRange(Expression? init, DataType type, int line)
    {
        if (init == null) return;
        if (TryLiteralInt(init) is not { } v) return;

        (long Min, long Max, string Name)? range = type switch
        {
            DataType.UINT8  => (0L, 255L, "uint8"),
            DataType.INT8   => (-128L, 127L, "int8"),
            DataType.UINT16 => (0L, 65535L, "uint16"),
            DataType.INT16  => (-32768L, 32767L, "int16"),
            DataType.UINT32 => (0L, 4294967295L, "uint32"),
            DataType.INT32  => (-2147483648L, 2147483647L, "int32"),
            _               => null,
        };
        if (range is not { } r) return;

        // A uint32 literal above 2^31-1 (e.g. 4000000000) arrives as its wrapped 32-bit
        // bit pattern (IntegerLiteral carries int); its UNSIGNED reading is the value
        // the user wrote, and every 32-bit pattern is representable in uint32.
        long shown = type == DataType.UINT32 && v < 0 ? (long)(uint)v : v;

        // `init` IS the literal the message quotes, and a literal is stamped, so this is the
        // one direct throw in the file that had a line and no column with a node in hand.
        if (shown < r.Min || shown > r.Max)
            throw new ValueError(
                $"integer literal {shown} is out of range for {r.Name} (valid range {r.Min}..{r.Max})",
                init.Line > 0 ? init.Line : line, init.Column, init.Length > 0 ? init.Length : 1);
    }

    // `s = f"..."` with runtime interpolations -- the f-string as a VALUE. Expands to a
    // compiler-managed fixed bytearray (named `s`, sized by the f-string's static bound) plus
    // chained pymcu.strfmt calls threading a length variable, then a NUL terminator:
    //     s: bytearray = bytearray(N)
    //     __fslen_s = _fs_text(s, 0, "t=");  __fslen_s = _fs_u32(s, __fslen_s, t);  ...
    //     s[__fslen_s] = 0
    // The surface stays pure CPython (no new syntax/builtins); the buffer size needs no
    // annotation because every part has a static width bound (literal length; 11 chars covers
    // any 32-bit decimal; a format spec bounds by max(width, natural-width-for-base)).
    // Returns false for fully-constant f-strings so the existing const-string path keeps
    // producing an interned string.
    // A name is about to hold a run-time buffer (an f-string value, a join result, a
    // hex()/bin()/oct()/str()/repr() digit buffer...), never text the compiler can answer
    // for statically. VisitAssign's own preamble clears exactly this bookkeeping on every
    // assignment whose right-hand side is NOT known text -- but TryExpandFStringValue and
    // its siblings below return true and make VisitAssign return EARLY, before that preamble
    // ever runs. Without this, a name first bound to constant text (`text = "xxxx...x"`, or
    // -- since the previous commit -- a fully compile-time f-string) and then reassigned to a
    // genuinely run-time one (`text = f"{n}"`) kept answering reads with the OLD text:
    // strConstantVariables still had the first assignment's string, runtimeStrVars now also
    // had the second's buffer, and whichever a reader consulted first (StaticStringOf does,
    // for print/len/string methods) won -- silently, the stale text, not the new value
    // (#p2avr-3). Mirrors VisitAssign's preamble else-branch exactly.
    private void ClearStaleConstantText(string qualified, string bareName)
    {
        strConstantVariables.Remove(qualified);
        multiStrVariables.Remove(qualified);
        multiStrVariables.Remove(StrBindingKey(bareName));
        // See the matching comment in VisitAssign's own preamble: `main` (the entry file's
        // top level) and `__module_init` (an imported module's) both need the bare
        // module-global key cleared too, or ScanGlobals' one-time pre-scan of a `name =
        // "literal"` initializer outlives every later reassignment.
        if (currentFunction.EndsWith("__module_init", StringComparison.Ordinal)
            || currentFunction == "main")
        {
            string modKey = currentModulePrefix + bareName;
            if (modKey != qualified && mutableGlobals.ContainsKey(modKey)
                && !multiStrVariables.ContainsKey(modKey))
                strConstantVariables.Remove(modKey);
        }
    }

    private bool TryExpandFStringValue(string target, Expression value)
    {
        if (value is not FStringExpr topFs) return false;

        var parts = FlattenFStringParts(topFs);

        // Fully constant (literals / static strings / declared consts): keep the const path.
        bool IsConstPart(FStringPart p) =>
            !p.IsExpr
            || StaticStringOf(p.Expr!) != null
            || p.Expr is IntegerLiteral
            || (p.Expr is VariableExpr cv &&
                (IsDeclaredConst(cv.Name)
                 || constantVariables.ContainsKey(currentInlinePrefix + cv.Name)
                 || constantVariables.ContainsKey(cv.Name)));
        if (parts.All(IsConstPart)) return false;

        string strfmtMod = RequireStrfmtMod(value);
        int bound = 1 + FStringPartsBound(parts);   // + NUL terminator

        string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + target
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + target : target);
        // Rebind: the old binding's facts die -- except the runtime-string record
        // itself, which the self-reference check below still has to read before this
        // statement's own write replaces it.
        ForgetBindingFacts(target, keepRuntimeStr: true);
        ClearStaleConstantText(qualified, target);
        string lenVar = "__fslen_" + target;

        // `s = f"{s}..."`: a part reads TARGET itself, while the assignment is about to
        // reset target's own length to 0 and start overwriting its bytes from the front.
        // Snapshot target's CURRENT bytes and length into a private temp buffer first,
        // then every self-referencing part reads the snapshot instead of target -- a plain
        // reset-and-reuse would have zeroed the very length a self-referencing part reads
        // (silently dropping the old text, not just for text written after the self-
        // reference: the reset happens before ANY part is emitted), and even preserving
        // the length alone would not save a self-reference that comes after some other
        // part already overwrote target's low bytes (`f"pre-{s}-post"`).
        bool selfRef = runtimeStrVars.ContainsKey(qualified) && parts.Any(p =>
            p.IsExpr && string.IsNullOrEmpty(p.FormatSpec)
            && p.Expr is VariableExpr srv && srv.Name == target);
        if (selfRef)
        {
            var oldInfo = runtimeStrVars[qualified];
            string snapBuf = "__fsself_" + target;
            string snapLen = "__fsselflen_" + target;
            VisitStatement(new VarDecl(snapBuf, "bytearray",
                new CallExpr(new VariableExpr("bytearray"),
                             new List<Expression> { new IntegerLiteral(oldInfo.Capacity) })));
            VisitStatement(new VarDecl(snapLen, "uint16", new VariableExpr(oldInfo.LenVar)));
            string cp = "__fsselfcp_" + fsCopyId++;
            var cpE = new VariableExpr(cp);
            VisitStatement(new VarDecl(cp, "uint16", new IntegerLiteral(0)));
            var copyBody = new Block();
            copyBody.Statements.Add(new AssignStmt(new IndexExpr(new VariableExpr(snapBuf), cpE),
                new IndexExpr(new VariableExpr(target), cpE)));
            copyBody.Statements.Add(new AssignStmt(cpE,
                new BinaryExpr(cpE, Frontend.BinaryOp.Add, new IntegerLiteral(1))));
            VisitStatement(new WhileStmt(
                new BinaryExpr(cpE, Frontend.BinaryOp.Less, new VariableExpr(snapLen)), copyBody));
            string snapQualified = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + snapBuf
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + snapBuf : snapBuf);
            runtimeStrVars[snapQualified] = (snapLen, oldInfo.Capacity);

            // Every part naming target, un-specced, now reads the snapshot instead.
            parts = parts.Select(p => p.IsExpr && string.IsNullOrEmpty(p.FormatSpec)
                    && p.Expr is VariableExpr prv && prv.Name == target
                ? new FStringPart { IsExpr = true, Expr = new VariableExpr(snapBuf) { Line = p.Expr.Line } }
                : p).ToList();
        }

        if (runtimeStrVars.TryGetValue(qualified, out var existing))
        {
            // Re-assignment: reuse the buffer when it fits; a bigger later f-string would
            // need a retroactively larger buffer, which a single pass cannot provide.
            if (bound > existing.Capacity)
                throw UserError(
                    $"'{target}' is re-assigned an f-string needing {bound} bytes but its " +
                    $"buffer was sized {existing.Capacity} by an earlier assignment; assign " +
                    "the longest f-string first (buffer size is fixed at the first assignment).", value);
            lenVar = existing.LenVar;
            VisitStatement(new AssignStmt(new VariableExpr(lenVar), new IntegerLiteral(0)));
        }
        else
        {
            VisitStatement(new VarDecl(target, "bytearray",
                new CallExpr(new VariableExpr("bytearray"),
                             new List<Expression> { new IntegerLiteral(bound) })));
            VisitStatement(new VarDecl(lenVar, "uint16", new IntegerLiteral(0)));
            runtimeStrVars[qualified] = (lenVar, bound);
        }

        EmitFStringPartsInto(strfmtMod, target, lenVar, parts);

        // NUL terminator (the bound reserves its byte).
        VisitStatement(new AssignStmt(
            new IndexExpr(new VariableExpr(target), new VariableExpr(lenVar)),
            new IntegerLiteral(0)));
        return true;
    }

    // The strfmt helpers must be loaded. `pymcu build` does not scan the source for this
    // (RFC 0014 decision 5) -- it compiles, and on [NEEDS_STRFMT] injects the import and
    // compiles again, the same protocol the arena allocator uses (see Logger.NeedsStrfmt).
    private string RequireStrfmtMod(Expression blame)
    {
        foreach (var kv in importedAliases)
            if (kv.Value == "pymcu.strfmt") return kv.Key;
        Logger.NeedsStrfmt();
        throw UserError(
            "building a string with runtime values needs the pymcu.strfmt helpers; " +
            "`pymcu build` injects them automatically -- if invoking the compiler by hand, " +
            "add `import pymcu.strfmt as _pymcu_strfmt` to the entry file.", blame);
    }

    // Flatten nested unspecced f-string parts into one part list.
    private List<FStringPart> FlattenFStringParts(FStringExpr topFs)
    {
        var parts = new List<FStringPart>();
        void Flatten(FStringExpr f)
        {
            foreach (var p in f.Parts)
            {
                if (p.IsExpr && p.Expr is FStringExpr nf && string.IsNullOrEmpty(p.FormatSpec)) Flatten(nf);
                else parts.Add(p);
            }
        }
        Flatten(topFs);
        return parts;
    }

    // Static size bound of one f-string's content (type-free, conservative): a plain
    // interpolation is at most 11 chars (sign + 10 decimal digits of a 32-bit value);
    // a spec part is bounded by max(width, natural digits for its base) + a possible
    // sign. The NUL terminator is the caller's byte to add.
    private int FStringPartsBound(List<FStringPart> parts)
    {
        int bound = 0;
        foreach (var p in parts)
        {
            if (!p.IsExpr) { bound += p.Text.Length; continue; }
            string? st = StaticStringOf(p.Expr!);
            if (st != null) { bound += st.Length; continue; }
            if (p.Expr is IntegerLiteral pil) { bound += pil.Value.ToString().Length; continue; }
            if (p.Expr is VariableExpr pSeqVe
                && ResolveArrayVar(pSeqVe.Name) is { } pSeq
                && literalSequenceArrays.Contains(pSeq.Name))
            { bound += SeqReprBound(pSeq.Name,
                    tupleBoundNames.Contains(pSeq.Name) || IsTupleBound(pSeqVe.Name)); continue; }
            if (RuntimeStrPart(p) is { } rsp) { bound += rsp.Capacity - 1; continue; }
            if (!string.IsNullOrEmpty(p.FormatSpec))
            {
                if (p.FormatSpec.EndsWith("f", StringComparison.Ordinal))
                {
                    var (w, prec, _) = ParseFloatFormatSpec(p.FormatSpec);
                    bound += Math.Max(w, 12 + prec);   // sign + 10 int digits + '.' + prec
                }
                else
                {
                    var (w, radix, _, _) = ParseFormatSpec(p.FormatSpec);
                    int natural = radix switch { 2 => 32, 8 => 11, 16 => 8, _ => 11 };
                    bound += Math.Max(w, natural) + 1;
                }
            }
            else bound += FStringPartIsFloat(p.Expr!) ? 19 : 11;
        }
        return bound;
    }

    // A float interpolation: a declared float, a literal, an expression whose inferred
    // type is float, or a call whose declared return is float. Emission and the static
    // bound MUST decide this identically -- _fs_frepr can write 19 bytes where the
    // decimal writers stop at 11, so a miss here would be a buffer overrun, not just
    // wrong text. A member-access float (obj.x) stays on the integer path it always
    // took, for the same reason: its type cannot be proven statically.
    private bool FStringPartIsFloat(Expression e) => e switch
    {
        _ when InferExprType(e) == DataType.FLOAT => true,
        UnaryExpr u => FStringPartIsFloat(u.Operand),
        CallExpr { Callee: VariableExpr fc } =>
            functionReturnTypes.TryGetValue(ResolveCallee(fc.Name), out var frt) && frt == "float",
        _ => false,
    };

    // A plain `{name}` part whose name holds a string built at run time.
    private (string LenVar, int Capacity)? RuntimeStrPart(FStringPart p) =>
        p.IsExpr && string.IsNullOrEmpty(p.FormatSpec) && p.Expr is VariableExpr v
        && TryGetRuntimeStr(v.Name, out var info) ? info : null;

    private int fsCopyId;

    // `lenVar = strfmtMod._fs_*(buf, lenVar, ...)` -- one chained strfmt call.
    private void EmitStrfmtCall(string strfmtMod, string lenVar, string fn, List<Expression> args) =>
        VisitStatement(new AssignStmt(new VariableExpr(lenVar),
            new CallExpr(new MemberAccessExpr(new VariableExpr(strfmtMod), fn), args)));

    // Emit the _fs_* calls that write an f-string's parts into buf at position lenVar,
    // threading lenVar through each call's return. No terminator -- that is the caller's.
    private void EmitFStringPartsInto(string strfmtMod, string bufName, string lenVar,
                                    List<FStringPart> parts)
    {
        var buf = new VariableExpr(bufName);
        var pos = new VariableExpr(lenVar);

        string pending = "";
        void FlushLit()
        {
            if (pending.Length == 0) return;
            EmitStrfmtCall(strfmtMod, lenVar, "_fs_text",
                new List<Expression> { buf, pos, new StringLiteral(pending) });
            pending = "";
        }

        foreach (var p in parts)
        {
            if (!p.IsExpr) { pending += p.Text; continue; }
            string? st = StaticStringOf(p.Expr!);
            if (st != null) { pending += st; continue; }
            if (p.Expr is IntegerLiteral il2 && string.IsNullOrEmpty(p.FormatSpec))
            { pending += il2.Value.ToString(); continue; }
            FlushLit();
            // A string built at run time copies its bytes. It went to the decimal writer
            // with the rest, which formatted the buffer's address: `f"{a},b"` with
            // a = f"{seed}" built "257,b".
            if (RuntimeStrPart(p) is { } rs)
            {
                // `s = f"{s}"` reuses s's own buffer and length variable; the length is
                // reset to 0 before the parts emit, so the copy loop's bound is already
                // zero and s's text is silently dropped. Refuse instead. (A self-reference
                // that grows past the buffer hits the fixed-size refusal above first.)
                if (((VariableExpr)p.Expr!).Name == bufName)
                    throw UserError(
                        $"'{bufName}' is assigned an f-string that interpolates '{bufName}' "
                        + "itself. Its buffer is rewritten from the start, so the old text is "
                        + "gone before it is read: build the new string under another name.",
                        p.Expr);
                string ctr = "__fscp_" + fsCopyId++;
                var ctrE = new VariableExpr(ctr);
                VisitStatement(new VarDecl(ctr, "uint16", new IntegerLiteral(0)));
                var body = new Block();
                body.Statements.Add(new AssignStmt(new IndexExpr(buf, pos),
                    new IndexExpr(new VariableExpr(((VariableExpr)p.Expr!).Name), ctrE)));
                body.Statements.Add(new AssignStmt(new VariableExpr(lenVar),
                    new BinaryExpr(pos, Frontend.BinaryOp.Add, new IntegerLiteral(1))));
                body.Statements.Add(new AssignStmt(ctrE,
                    new BinaryExpr(ctrE, Frontend.BinaryOp.Add, new IntegerLiteral(1))));
                VisitStatement(new WhileStmt(
                    new BinaryExpr(ctrE, Frontend.BinaryOp.Less, new VariableExpr(rs.LenVar)), body));
                continue;
            }
            if (!string.IsNullOrEmpty(p.FormatSpec))
            {
                if (p.FormatSpec.EndsWith("f", StringComparison.Ordinal))
                {
                    var (w, prec, fpad) = ParseFloatFormatSpec(p.FormatSpec);
                    // float() around the operand: an int arg would marshal raw into the
                    // float parameter (call args carry their own type); the builtin
                    // conversion yields a FLOAT-typed value, or folds a literal.
                    EmitStrfmtCall(strfmtMod, lenVar, "_fs_ffmt", new List<Expression>
                    {
                        buf, pos,
                        new CallExpr(new VariableExpr("float"), new List<Expression> { p.Expr! }),
                        new IntegerLiteral(prec), new IntegerLiteral(w),
                        new IntegerLiteral(fpad == '0' ? 1 : 0),
                    });
                }
                else
                {
                    var (w, radix, padc, upper) = ParseFormatSpec(p.FormatSpec);
                    int flags = (upper ? 0x01 : 0)
                              | (LooksSigned(p.Expr!) ? 0x02 : 0)
                              | (padc == '0' ? 0x04 : 0);
                    EmitStrfmtCall(strfmtMod, lenVar, "_fs_fmt", new List<Expression>
                    {
                        buf, pos, p.Expr!,
                        new IntegerLiteral(radix), new IntegerLiteral(w), new IntegerLiteral(flags),
                    });
                }
            }
            else if (p.Expr is VariableExpr pSeqVe
                     && ResolveArrayVar(pSeqVe.Name) is { } pSeq
                     && literalSequenceArrays.Contains(pSeq.Name))
            {
                EmitSeqReprInto(strfmtMod, bufName, lenVar, pSeq.Name,
                    tupleBoundNames.Contains(pSeq.Name) || IsTupleBound(pSeqVe.Name));
            }
            else if (FStringPartIsFloat(p.Expr!))
            {
                // `s = f"{x}"` on a float used to take the integer writer below and
                // marshal the IEEE-754 bits into it -- `f"{x}"` spelled 0.1 as
                // "1036831949". The buffer-side twin of uart_write_float is _fs_frepr.
                EmitStrfmtCall(strfmtMod, lenVar, "_fs_frepr",
                    new List<Expression> { buf, pos, p.Expr! });
            }
            else
            {
                EmitStrfmtCall(strfmtMod, lenVar,
                    LooksSigned(p.Expr!) ? "_fs_i32" : "_fs_u32",
                    new List<Expression> { buf, pos, p.Expr! });
            }
        }
        FlushLit();
    }

    // The repr of a literal list/tuple in fixed slots, appended into a strfmt buffer
    // at lenVar: the same shape print() streams, but each byte lands in the buffer the
    // way _fs_text writes it. A Str element's text is compile-time; a RuntimeStr
    // element is a byte copy of its live buffer.
    private void EmitSeqReprInto(string strfmtMod, string bufName, string lenVar,
                                 string seqKey, bool isTuple)
    {
        var buf = new VariableExpr(bufName);
        var pos = new VariableExpr(lenVar);
        void Text(string s) =>
            EmitStrfmtCall(strfmtMod, lenVar, "_fs_text",
                new List<Expression> { buf, pos, new StringLiteral(s) });

        int count = arraySizes[seqKey];
        literalSeqElemKinds.TryGetValue(seqKey, out var kinds);
        ctArrayConstElements.TryGetValue(seqKey, out var constElems);
        bool inSram = arraysWithVariableIndex.Contains(seqKey) || moduleSramArrays.Contains(seqKey);
        DataType elemDt = arrayElemTypes.TryGetValue(seqKey, out var et) ? et : DataType.UINT8;

        Text(isTuple ? "(" : "[");
        for (int k = 0; k < count; k++)
        {
            if (k > 0) Text(", ");
            var (kind, arg) = kinds != null && k < kinds.Count
                ? kinds[k] : (LiteralSeqElemKind.Number, (string?)null);
            if (kind == LiteralSeqElemKind.Str) { Text(PyStrReprText(arg!)); continue; }
            if (kind == LiteralSeqElemKind.RuntimeStr
                && TryGetRuntimeStr(arg!, out var rsrc))
            {
                Text("'");
                string ci = "__cpx" + NextTempSerial();
                VisitStatement(new VarDecl(ci, "uint16", new IntegerLiteral(0)));
                var copyBody = new Block();
                copyBody.Statements.Add(new AssignStmt(
                    new IndexExpr(buf, pos),
                    new IndexExpr(new VariableExpr(arg!), new VariableExpr(ci))));
                copyBody.Statements.Add(new AssignStmt(pos,
                    new BinaryExpr(pos, Frontend.BinaryOp.Add, new IntegerLiteral(1))));
                copyBody.Statements.Add(new AssignStmt(new VariableExpr(ci),
                    new BinaryExpr(new VariableExpr(ci), Frontend.BinaryOp.Add, new IntegerLiteral(1))));
                VisitStatement(new WhileStmt(
                    new BinaryExpr(new VariableExpr(ci), Frontend.BinaryOp.Less,
                        new VariableExpr(rsrc.LenVar)), copyBody));
                Text("'");
                continue;
            }
            // Bool/Number: the slot value (or the folded constant when there is no slot).
            // PreEvaluatedExpr carries the Val itself -- a VariableExpr spelling of the
            // qualified `main.v__0` slot name does not survive scoped name resolution.
            Val elemVal;
            if (constElems != null && k < constElems.Count)
                elemVal = new Constant(constElems[k]);
            else if (inSram)
            {
                var tmp = MakeTemp(elemDt);
                Emit(new ArrayLoad(seqKey, new Constant(k), tmp, elemDt, count));
                elemVal = tmp;
            }
            else
            {
                string slot = seqKey + "__" + k;
                elemVal = new Variable(slot,
                    variableTypes.TryGetValue(slot, out var sdt) ? sdt : elemDt);
            }
            Expression elem = new PreEvaluatedExpr(elemVal, null);
            if (kind == LiteralSeqElemKind.Bool)
            {
                if (constElems != null && k < constElems.Count)
                    Text(constElems[k] != 0 ? "True" : "False");
                else
                {
                    // `lenVar = _fs_text(buf, pos, "True"/"False")` under `elem != 0`.
                    var thenB = new Block();
                    thenB.Statements.Add(new AssignStmt(pos,
                        new CallExpr(new MemberAccessExpr(new VariableExpr(strfmtMod), "_fs_text"),
                            new List<Expression> { buf, pos, new StringLiteral("True") })));
                    var elseB = new Block();
                    elseB.Statements.Add(new AssignStmt(pos,
                        new CallExpr(new MemberAccessExpr(new VariableExpr(strfmtMod), "_fs_text"),
                            new List<Expression> { buf, pos, new StringLiteral("False") })));
                    VisitStatement(new IfStmt(
                        new BinaryExpr(elem, Frontend.BinaryOp.NotEqual, new IntegerLiteral(0)),
                        thenB, null, elseB));
                }
                continue;
            }
            EmitStrfmtCall(strfmtMod, lenVar,
                elemDt is DataType.INT8 or DataType.INT16 or DataType.INT32
                    || (constElems != null && k < constElems.Count && constElems[k] < 0)
                    ? "_fs_i32" : "_fs_u32",
                new List<Expression> { buf, pos, elem });
        }
        Text(isTuple && count == 1 ? ",)" : isTuple ? ")" : "]");
    }

    // `str(seq)` / `f"{seq}"`-as-value on a literal sequence: the repr, held in the
    // buffer + length pair print() and len() already read for an f-string value.
    // Returns the bare buffer name; caller-side qualified lookup is runtimeStrVars'.
    private string EmitSeqReprRuntimeStr(string bufName, string seqKey, bool isTuple,
                                         Expression blame)
    {
        string strfmtMod = RequireStrfmtMod(blame);
        VisitStatement(new VarDecl(bufName, "bytearray",
            new CallExpr(new VariableExpr("bytearray"),
                new List<Expression> { new IntegerLiteral(SeqReprBound(seqKey, isTuple)) })));
        string lenVar = "__fslen_" + bufName;
        VisitStatement(new VarDecl(lenVar, "uint16", new IntegerLiteral(0)));
        string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + bufName
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + bufName : bufName);
        ClearStaleConstantText(qualified, bufName);
        runtimeStrVars[qualified] = (lenVar, SeqReprBound(seqKey, isTuple));
        EmitSeqReprInto(strfmtMod, bufName, lenVar, seqKey, isTuple);
        VisitStatement(new AssignStmt(new IndexExpr(new VariableExpr(bufName), new VariableExpr(lenVar)),
            new IntegerLiteral(0)));
        return bufName;
    }

    // `str(x)` on an already-evaluated float: MicroPython's 7-significant-digit
    // repr in a runtime-string buffer. 20 bytes covers the longest spelling
    // _fs_frepr writes plus the NUL cap.
    private string EmitFloatReprRuntimeStr(string bufName, Val fval, Expression blame)
    {
        string strfmtMod = RequireStrfmtMod(blame);
        VisitStatement(new VarDecl(bufName, "bytearray",
            new CallExpr(new VariableExpr("bytearray"),
                new List<Expression> { new IntegerLiteral(20) })));
        string lenVar = "__fslen_" + bufName;
        VisitStatement(new VarDecl(lenVar, "uint16", new IntegerLiteral(0)));
        string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + bufName
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + bufName : bufName);
        ClearStaleConstantText(qualified, bufName);
        runtimeStrVars[qualified] = (lenVar, 20);
        EmitStrfmtCall(strfmtMod, lenVar, "_fs_frepr",
            new List<Expression>
            {
                new VariableExpr(bufName),
                new VariableExpr(lenVar),
                new PreEvaluatedExpr(fval, DataType.FLOAT),
            });
        VisitStatement(new AssignStmt(new IndexExpr(new VariableExpr(bufName), new VariableExpr(lenVar)),
            new IntegerLiteral(0)));
        return bufName;
    }

    // A pessimistic bound on the repr bytes of a fixed-slot sequence: brackets, ", "
    // separators, a 1-tuple comma, then per element -- a number needs at most an i32's
    // spelling, a bool at most "False", a str its already-computed repr text, and a
    // runtime string its buffer capacity plus quotes.
    private int SeqReprBound(string seqKey, bool isTuple)
    {
        int count = arraySizes[seqKey];
        literalSeqElemKinds.TryGetValue(seqKey, out var kinds);
        int bound = 3 + (count > 1 ? 2 * (count - 1) : 0) + (isTuple && count == 1 ? 1 : 0);
        for (int k = 0; k < count; k++)
        {
            var (kind, arg) = kinds != null && k < kinds.Count
                ? kinds[k] : (LiteralSeqElemKind.Number, (string?)null);
            bound += kind switch
            {
                LiteralSeqElemKind.Bool => 5,
                LiteralSeqElemKind.Str => PyStrReprText(arg ?? "").Length,
                LiteralSeqElemKind.RuntimeStr =>
                    TryGetRuntimeStr(arg!, out var rb) ? rb.Capacity + 2 : 2,
                _ => 11,
            };
        }
        return bound;
    }

    // `x = hex(v)` / `bin(v)` / `oct(v)` on a RUN-TIME v: the same digit buffer
    // print(hex(v)) builds, bound to the target name instead of streamed. Without
    // this, the assignment fell to the generic scalar Copy path and took the
    // buffer's first byte as a number -- `s = hex(x + 200); print(s)` printed
    // "255" instead of "0xc8" (#p2avr-1): a silent wrong answer, not a refusal.
    // A compile-time-constant argument still takes this path rather than
    // EmitHexBuiltin's flash-string fast path -- the same tradeoff str(<float
    // literal>) already makes below, simplicity over the last byte of flash.
    private bool TryExpandBaseReprValue(string target, Expression value)
    {
        if (value is not CallExpr
            { Callee: VariableExpr { Name: "hex" or "bin" or "oct" } baseCallee, Args.Count: 1 } baseCall)
            return false;
        // RFC 0014 decision 4: a user's own `def hex`/`def bin`/`def oct` shadows the
        // builtin here too -- this pattern-matches the call shape directly, ahead of (and
        // bypassing) the shadow check VisitCall's builtin ladder makes for every OTHER
        // call to hex()/bin()/oct(). Without this, `def hex(x): ...; s = hex(v)` still
        // called the builtin and bound its digit buffer to s, ignoring the user's function
        // entirely -- silently, no refusal.
        if (IsBuiltinShadowed(baseCallee.Name)) return false;
        if (baseCall.Args[0] is KeywordArgExpr) return false;
        (int radix, string prefix) = baseCallee.Name switch
        {
            "hex" => (16, "0x"),
            "bin" => (2, "0b"),
            _ => (8, "0o"),
        };
        Val bv = RequireIntBaseArg(VisitExpression(baseCall.Args[0]), baseCallee.Name, baseCall.Args[0]);
        ForgetBindingFacts(target);
        EmitIntBaseRuntimeStr(target, bv, baseCall.Args[0], radix, prefix, value);
        return true;
    }

    // `x = str(v)` for a literal sequence v: build the repr into a buffer bound to x,
    // the same runtime-string pair an f-string value would produce.
    private bool TryExpandStrReprValue(string target, Expression value)
    {
        if (value is not CallExpr { Callee: VariableExpr { Name: "str" or "repr" }, Args.Count: 1 } strCall)
            return false;
        // `str(object=v)` spells the argument with a keyword; binding it is the
        // builtin's own job, and evaluating a KeywordArgExpr as a value refuses.
        if (strCall.Args[0] is KeywordArgExpr) return false;
        Expression strArg = strCall.Args[0];
        bool isRepr = strCall.Callee is VariableExpr { Name: "repr" };
        // `x = str(f)`/`x = repr(f)` on a float: MicroPython's 7-significant-digit
        // spelling built into the target's runtime-string pair, like an f-string value.
        if (strArg is FloatLiteral
            || InferExprType(strArg) == DataType.FLOAT
            || (strArg is CallExpr { Callee: VariableExpr frc }
                && functionReturnTypes.TryGetValue(ResolveCallee(frc.Name), out var frt)
                && frt == "float"))
        {
            // `s = str(f)` evaluates the argument against the OLD binding first.
            Val reprArg = VisitExpression(strArg);
            ForgetBindingFacts(target);
            EmitFloatReprRuntimeStr(target, reprArg, value);
            return true;
        }
        if (isRepr) return false;   // non-float repr keeps the builtin refusal
        string seqKey;
        bool seqIsTuple;
        if (strCall.Args[0] is VariableExpr sve)
        {
            if (ResolveArrayVar(sve.Name) is not { } strSeq
                || !literalSequenceArrays.Contains(strSeq.Name))
                return false;
            seqKey = strSeq.Name;
            seqIsTuple = tupleBoundNames.Contains(strSeq.Name) || IsTupleBound(sve.Name);
        }
        else
        {
            // `x = str(f())`: evaluate the call, then build the repr of whatever
            // literal sequence's slots it handed back -- nothing else qualifies.
            Val sv = VisitExpression(strCall.Args[0]);
            if (sv is not Variable svv || !literalSequenceArrays.Contains(svv.Name))
                return false;
            seqKey = svv.Name;
            seqIsTuple = tupleBoundNames.Contains(svv.Name) || IsTupleBound(svv.Name);
        }
        ForgetBindingFacts(target);
        EmitSeqReprRuntimeStr(target, seqKey, seqIsTuple, value);
        return true;
    }

    // CPython's repr() of a str: single quotes, switching to double when the text has
    // a `'` and no `"`; escapes for the quote, the backslash, and control characters.
    private static string PyStrReprText(string text)
    {
        char q = text.Contains('\'') && !text.Contains('"') ? '"' : '\'';
        var sb = new System.Text.StringBuilder();
        sb.Append(q);
        foreach (char ch in text)
        {
            if (ch == '\\' || ch == q) { sb.Append('\\'); sb.Append(ch); }
            else if (ch == '\n') sb.Append("\\n");
            else if (ch == '\r') sb.Append("\\r");
            else if (ch == '\t') sb.Append("\\t");
            else if (ch < 32 || ch == 127)
            { sb.Append("\\x"); sb.Append(((int)ch).ToString("x2")); }
            else sb.Append(ch);
        }
        sb.Append(q);
        return sb.ToString();
    }

    // `sep.join(<genexp or listcomp>)` materialized as a runtime string: the comprehension
    // unrolls at compile time the way the genexp reductions do (GenExpWalk), and each
    // produced element's text is appended to a compiler-managed bytearray through the
    // same pymcu.strfmt helpers an f-string-as-value uses. Returns (bufName, lenVar);
    // bufName is `target` for an assignment or a fresh `__joinN` for a value position.
    // The result is registered in runtimeStrVars, so print()/len()/uart.write_str treat
    // it exactly like an f-string-as-value.
    private (string Buf, string LenVar) EmitJoinRuntimeStr(string bufName, string sep,
                                                         Expression seq, Expression blame)
    {
        GeneratorExpr? gen = seq switch
        {
            GeneratorExpr g => g,
            ListCompExpr lc => new GeneratorExpr(lc.Element, lc.VarName, lc.Iterable,
                lc.Var2Name, lc.Iterable2, lc.Filter) { Line = lc.Line, Column = lc.Column },
            _ => null,
        };
        if (gen == null) throw UserError(JoinSequenceRefusal(seq), seq);

        string strfmtMod = RequireStrfmtMod(blame);

        // The buffer's size is decided before any code runs, so bound the elements under
        // a measuring walk first: only a compile-time STRING binding is installed per
        // iteration (no IR -- the element bound never needs a number), which is enough
        // for `", ".join(w for w in words)` to see each word's length.
        var outer = GenExpIterableElements(gen.Iterable)
            ?? throw UserError(JoinIterableRefusal(gen.Iterable), gen.Iterable);
        var inner = gen.Iterable2 == null ? null
            : GenExpIterableElements(gen.Iterable2)
              ?? throw UserError(JoinIterableRefusal(gen.Iterable2), gen.Iterable2);
        string varKey = QualifyLoopVar(gen.VarName);
        string? var2Key = string.IsNullOrEmpty(gen.Var2Name) ? null : QualifyLoopVar(gen.Var2Name);

        int bound = 1;   // NUL terminator
        int produced = 0;
        void BindMeasure(string key, Expression oe)
        {
            if (TryEvalConstStrElement(oe, out var t)) strConstantVariables[key] = t;
            else strConstantVariables.Remove(key);
        }
        foreach (var oe in outer)
        {
            BindMeasure(varKey, oe);
            if (inner != null)
                foreach (var ie in inner)
                {
                    BindMeasure(var2Key!, ie);
                    bound += JoinElementBound(gen.Element, seq);
                    produced++;
                    strConstantVariables.Remove(var2Key!);
                }
            else
            {
                bound += JoinElementBound(gen.Element, seq);
                produced++;
            }
            strConstantVariables.Remove(varKey);
        }
        bound += Math.Max(0, produced - 1) * sep.Length;

        string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + bufName
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + bufName : bufName);
        string lenVar = "__jnlen_" + bufName;

        // The reusable buffer record belongs to the OLD binding -- read it before
        // the rebind sweep erases it, then put it back for the reuse branch.
        bool hasExisting = runtimeStrVars.TryGetValue(qualified, out var existing);
        ForgetBindingFacts(bufName);
        if (hasExisting)
        {
            if (bound > existing.Capacity)
                throw UserError(
                    $"'{bufName}' is re-assigned a join result needing {bound} bytes but its " +
                    $"buffer was sized {existing.Capacity} by an earlier assignment", blame);
            lenVar = existing.LenVar;
            runtimeStrVars[qualified] = existing;
            VisitStatement(new AssignStmt(new VariableExpr(lenVar), new IntegerLiteral(0)));
        }
        else
        {
            VisitStatement(new VarDecl(bufName, "bytearray",
                new CallExpr(new VariableExpr("bytearray"),
                             new List<Expression> { new IntegerLiteral(bound) })));
            VisitStatement(new VarDecl(lenVar, "uint16", new IntegerLiteral(0)));
            runtimeStrVars[qualified] = (lenVar, bound);
        }

        var bufE = new VariableExpr(bufName);
        var posE = new VariableExpr(lenVar);

        // The separator goes between PRODUCED elements. With no runtime filter that is
        // "not the first iteration" at compile time; behind a runtime filter the count of
        // produced elements is itself runtime, so a `sepWritten` flag seeded before the
        // first guard jump answers it instead (the min()/max() `produced` pattern: a
        // Temporary, so no local-constant folding can answer the read).
        bool first = true;
        Temporary? sepFlag = null;
        GenExpWalk(gen, "str.join", (g, guarded) =>
        {
            if (!first && sep.Length > 0)
            {
                void WriteSep() => EmitStrfmtCall(strfmtMod, lenVar, "_fs_text",
                    new List<Expression> { bufE, posE, new StringLiteral(sep) });
                if (sepFlag != null)
                {
                    string skipSep = MakeLabel();
                    Emit(new JumpIfZero(sepFlag, skipSep));
                    WriteSep();
                    Emit(new Label(skipSep));
                }
                else WriteSep();
            }
            EmitJoinElementInto(strfmtMod, bufName, lenVar, g.Element);
            if (sepFlag != null)
                Emit(new Copy(new Constant(1), sepFlag));
            first = false;
            return true;
        }, beforeFilterJump: () =>
        {
            if (sep.Length > 0 && sepFlag == null)
            {
                sepFlag = MakeTemp();
                Emit(new Copy(new Constant(first ? 0 : 1), sepFlag));
            }
        });

        // NUL terminator (the bound reserves its byte).
        VisitStatement(new AssignStmt(new IndexExpr(bufE, posE), new IntegerLiteral(0)));
        return (bufName, lenVar);
    }

    // Width bound of one produced element, asked while its iteration's binding is live so
    // a name bound to a compile-time string answers its own length.
    private int JoinElementBound(Expression e, Expression seq)
    {
        if (e is FStringExpr fel) return FStringPartsBound(FlattenFStringParts(fel));
        if (StaticStringOf(e) is { } t) return t.Length;
        if (e is CallExpr { Callee: VariableExpr { Name: "chr" }, Args.Count: 1 }) return 1;
        throw UserError(JoinElementRefusal(e), seq);
    }

    // Append one produced element's text to the buffer. The element shapes are the ones
    // CPython's join accepts -- strings -- in the spellings this compiler can build:
    // an f-string, a compile-time string (a literal, a name or field bound to one, a
    // concat of them), or chr(b) writing a single byte.
    private void EmitJoinElementInto(string strfmtMod, string bufName, string lenVar,
                                   Expression e)
    {
        if (e is FStringExpr fel)
        {
            EmitFStringPartsInto(strfmtMod, bufName, lenVar, FlattenFStringParts(fel));
            return;
        }
        if (StaticStringOf(e) is { } constEl)
        {
            EmitStrfmtCall(strfmtMod, lenVar, "_fs_text", new List<Expression>
            {
                new VariableExpr(bufName), new VariableExpr(lenVar), new StringLiteral(constEl),
            });
            return;
        }
        if (e is CallExpr { Callee: VariableExpr { Name: "chr" }, Args.Count: 1 } chrEl)
        {
            VisitStatement(new AssignStmt(
                new IndexExpr(new VariableExpr(bufName), new VariableExpr(lenVar)),
                chrEl.Args[0]));
            VisitStatement(new AssignStmt(new VariableExpr(lenVar),
                new BinaryExpr(new VariableExpr(lenVar), Frontend.BinaryOp.Add,
                               new IntegerLiteral(1))));
            return;
        }
        throw UserError(JoinElementRefusal(e), e);
    }

    private string JoinIterableRefusal(Expression iterable) =>
        "str.join over a generator expression unrolls it when the program is compiled, and "
        + "the iterable's length is not known when the program is compiled. The forms that "
        + "give it one: a list or tuple literal, a parameter bound to one, a fixed-size "
        + "array, a compile-time string, or range() with constant bounds.";

    private string JoinElementRefusal(Expression e) =>
        "str.join takes a sequence of strings, and this element is not a string the "
        + "compiler can build: "
        + (e switch
        {
            VariableExpr v => $"'{v.Name}' is not a compile-time string here",
            CallExpr => "a call result (only chr(b) has a string lowering)",
            _ => "it is only known at run time",
        })
        + ". The element forms supported: an f-string, a compile-time string, or chr(b). "
        + "CPython would also refuse a non-string element (TypeError).";

    // Syntactic signedness of an interpolated expression: a declared-signed variable, a
    // negative literal or a unary minus anywhere in it. Conservative -- unsigned by default
    // (u32 keeps values >= 2^31 correct; a signed-typed variable routes through _fs_i32).
    private bool LooksSigned(Expression e) => e switch
    {
        IntegerLiteral il => il.Value < 0,
        UnaryExpr { Op: Frontend.UnaryOp.Negate } => true,
        UnaryExpr u => LooksSigned(u.Operand),
        BinaryExpr b => LooksSigned(b.Left) || LooksSigned(b.Right),
        VariableExpr v => LookupDeclaredType(v.Name) is DataType.INT8 or DataType.INT16 or DataType.INT32,
        _ => false,
    };

    private DataType? LookupDeclaredType(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)
            && variableTypes.TryGetValue(currentInlinePrefix + name, out var ti)) return ti;
        if (!string.IsNullOrEmpty(currentFunction)
            && variableTypes.TryGetValue(currentFunction + "." + name, out var tf)) return tf;
        return variableTypes.TryGetValue(name, out var t) ? t : null;
    }

    // Invalidate the alias entries a WRITE to `name` (in the current scope) kills.
    // Two parts, deliberately asymmetric:
    //   - The name's OWN value-tracking alias is removed under every qualification it may
    //     have been recorded with (a write creates a new binding; the name always has real
    //     storage to fall back to). Nonlocal write-through aliases are exempt -- there the
    //     alias IS the storage.
    //   - The REVERSE invalidation (aliases whose recorded source is the written name)
    //     applies ONLY to the name this write actually targets in the current scope.
    //     Sweeping all qualifications here destroyed zero-cost @inline param bindings: a
    //     write to the expansion-local `inline1.write_hex.hi` must not kill the caller's
    //     `byte -> main.hi` param alias.
    /// <summary>
    /// Remembers what a function-local now holds, when that is a compile-time value.
    ///
    /// The VISITED value answers for `x = 2`. It does not answer for `ms = total_us // 1000`,
    /// where total_us is itself a local: reads of a local are deliberately not folded, so the
    /// division arrives as a run-time Temporary even though every input is known. The
    /// initializer is therefore folded as WRITTEN, with the locals in scope, which is the same
    /// question the range unroller asks (PyMCU#327).
    ///
    /// A value the declared width would truncate is NOT recorded: the storage would hold one
    /// number and a later call would be handed another.
    ///
    /// A module global is never recorded at all, even though the store reaches here through
    /// the same path a local does. The map is read by every function lowered afterwards, and
    /// a global's last stored constant is a fact about the function that WROTE it, not about
    /// the reader: `pulse_capture_clear` stores `_pulse_armed = 0` while the constructor is
    /// being lowered, and `pulse_isr`, generated later by compile_isr, folded its
    /// `if _pulse_armed == 0:` on that stale 0 -- the arm-branch emitted unconditionally and
    /// the whole delta/store path after it was dropped, so the capture ISR armed once and
    /// never recorded a pulse.
    /// </summary>
    private void RecordLocalConstant(string key, Val value, Expression? init,
                                     string? declaredType, DataType storedType)
    {
        // A FUNCTION-WRITTEN global is refused outright: a `global x` store is a
        // fact about the flow that wrote it, and the map answers for every
        // function lowered afterwards. A name only the MODULE rebinds records
        // like a local -- its stores are ordered, so the entry a module-level
        // read or argument bind sees IS the current value; reads inside other
        // functions pass on it through ForeignFlowRead instead. An init-only
        // global is the simplest case -- its one store IS the module initializer
        // every later reader sees -- so `SSD1306_I2C(display_width, ...)` still
        // hands the callee the constant its buffer sizes are computed from.
        if (functionWrittenGlobals.Contains(key))
        {
            localConstantValues.Remove(key);
            return;
        }

        // A FLOAT name is never recorded here, and the map is never asked about one. This map
        // holds INTEGERS; a float local reaching it answers a read with the integer part, and
        // `x: float = 1.0` then a read of x came back as the integer 1, whose bytes are not
        // 1.0's. Measured: the compat-cp float probes read OCR0A as 0x00 where 1.0's MSB is
        // 0x3F. The float constants live in floatConstantVariables and are asked for there.
        if (storedType == DataType.FLOAT
            || (declaredType != null && declaredType.Contains("float", StringComparison.Ordinal)))
        {
            localConstantValues.Remove(key);
            return;
        }

        string width = !string.IsNullOrEmpty(declaredType) ? declaredType! : storedType switch
        {
            DataType.INT8 => "int8",
            DataType.UINT16 => "uint16",
            DataType.INT16 => "int16",
            DataType.UINT32 => "uint32",
            DataType.INT32 => "int32",
            _ => "uint8",
        };

        if (value is Constant c)
        {
            if (FitsInScalar(c.Value, width)) localConstantValues[key] = c.Value;
            else localConstantValues.Remove(key);
            return;
        }

        if (init != null && TryFoldWithLocals(init, out int folded) && FitsInScalar(folded, width))
        {
            localConstantValues[key] = folded;
            return;
        }

        localConstantValues.Remove(key);
    }

    /// <summary>The value of an expression with the caller's locals in scope, or false.</summary>
    private bool TryFoldWithLocals(Expression e, out int value)
    {
        bool saved = foldLocalConstants;
        foldLocalConstants = true;
        try { return TryFoldThroughConversions(e, out value); }
        finally { foldLocalConstants = saved; }
    }

    /// <summary>Drops every spelling of a name from the locals map: it has just been written.</summary>
    private void ForgetLocalConstant(string bareName)
    {
        foreach (var k in new[]
        {
            string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + bareName,
            string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + bareName,
            bareName,
        })
            if (k != null) localConstantValues.Remove(k);
    }

    /// <summary>
    /// A `for` target is a write like any other: it is about to be rebound by a fresh
    /// loop, so whatever an EARLIER binding of the bare name left behind must not
    /// leak into this one -- `x = Pair()` then `for x in [5]` ends each iteration
    /// bound to a byte while the old class made reads answer as the dead object
    /// (silentfix5). An iteration that binds an instance element re-establishes
    /// the mark. The one rebind sweep covers it.
    /// </summary>
    private void ForgetLoopVariableConstantState(string bareName) => ForgetBindingFacts(bareName);

    /// <summary>
    /// Drops the two buffer-vs-scalar facts a reassignment can make stale, for the bare
    /// name's qualified key: <c>provenScalarElements</c> (NameIsScalarAtThisSite's positive
    /// proof the name is ONE element) and, in the opposite direction, <c>bytearrayParams</c>
    /// (the mark that the name IS a buffer). Called before a rebind decides which of the two
    /// -- if either -- the NEW value earns. Without this, `x = buf[0]` followed by `for x in
    /// (buf,): pass` left `x` marked a proven scalar from the FIRST binding while it held the
    /// buffer itself from the second, and a later `head(x)` was refused as a scalar reaching
    /// a bytearray parameter -- CPython returns the element the buffer's own first byte holds.
    /// </summary>
    private void ForgetBufferVsScalarMarks(string key)
    {
        provenScalarElements.Remove(key);
        bytearrayParams.Remove(key);
    }

    /// <summary>
    /// The one sweep every rebind of a bare name runs -- `x = v`, `x, y = (..)`,
    /// `for x in ..`, `(x := v)`, `with m as x`, `except E as x`: the write retires
    /// the old binding's aliases and the aliases pointing at it (wide, as writes
    /// always did), its folded value facts, and the whole instance identity, the
    /// last two scoped by <see cref="WriteBindingSpellings"/> so a foreign scope's
    /// like-named binding survives. <paramref name="keepInstanceKey"/> exempts the
    /// key this statement's own constructor/open/factory setup just tagged;
    /// <paramref name="keepStrKeys"/> exempts the strConstantVariables entries the
    /// assignment preamble just filed for this same binding (it is the authority
    /// on "what text does this name hold" -- see EmitScalarVarAssign's own note).
    /// Callers re-stamp what the NEW value earns; nothing the old binding was
    /// survives. <paramref name="keepRuntimeStr"/> spares the runtime-string
    /// buffer record: the f-string expansion reads it mid-statement for its
    /// self-reference snapshot before rewriting the binding.
    /// </summary>
    private void ForgetBindingFacts(string name, string? keepInstanceKey = null,
        IReadOnlyCollection<string>? keepStrKeys = null, bool keepRuntimeStr = false,
        bool keepTupleMark = false, IReadOnlyCollection<string>? keepBufferScalarMarks = null)
    {
        foreach (var k in new[]
        {
            string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + name,
            string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + name,
            name,
        })
        {
            if (k == null) continue;
            // Every write to the name, whatever spelling reaches here, clears what it was
            // known to hold. The two assignment sites put it back when the value is constant.
            localConstantValues.Remove(k);
            if (!writeThroughAliases.Contains(k))
                variableAliases.Remove(k);
        }

        // The instance facts get a narrower sweep: they describe the BINDING, so they
        // die only under the spellings this write can actually file under. The bare
        // name is the ENTRY module's global spelling, and a local write in another
        // scope cannot touch it -- `uart_write_str`'s local `b` used to unmark the
        // module-level `b = Pin(...)`, and the next `b.high()` resolved to a callee
        // nobody emits. The value fold facts ride the same scoped list: they describe
        // the old binding's VALUE, and a foreign `b`'s constant is not this write's to
        // lose either.
        foreach (var k in WriteBindingSpellings(name))
        {
            // A fresh construction tagged `k` already, through the setup half of this
            // very statement (`x = Pair()` writes instanceClasses and registers the
            // handle marks before the ctor's value reaches here); the instance sweep
            // exempts it so the mark the statement just made is not taken back down.
            if (k != keepInstanceKey) ForgetInstanceFacts(k);
            // The folded-value record always dies: `x = Pair()` after `x = 5` must not
            // leave the 5 folding reads of the object, and no constructor stamps a
            // scalar constant onto its target. The str entries the preamble filed
            // for THIS binding ride the exemption: they describe the new value.
            ForgetValueFacts(k, keepStrKeys != null && keepStrKeys.Contains(k), keepRuntimeStr,
                keepTupleMark);
            // The buffer-vs-scalar marks die with the binding they described; the
            // walrus/unpack/loop binders re-derive them from the new value. A mark
            // the statement preamble just filed for the NEW binding is exempt -- it
            // answers what the incoming value is, not what the old one was.
            if (keepBufferScalarMarks == null || !keepBufferScalarMarks.Contains(k))
                ForgetBufferVsScalarMarks(k);
        }

        // Aliases pointing AT the binding die too: `y = x` then `x = 5` leaves `y`
        // following a name that no longer means what it did. Every spelling the
        // write can land on is a poisoned target -- the write `main` files under
        // the module key `x` still has to kill `y -> x`, which the single
        // function-spelled key used to miss.
        foreach (var written in WriteBindingSpellings(name))
            InvalidateAliasesPointingAt(written);
    }

    // The same sweep for a caller that already holds the binding's resolved key --
    // a match capture qualified through QualifyBoundName -- where there is no bare
    // name for the spelling walk to rebuild.
    private void ForgetBindingFactsForKey(string key)
    {
        ForgetInstanceFacts(key);
        ForgetValueFacts(key);
        InvalidateAliasesPointingAt(key);
    }

    // The sweep half of a write's bookkeeping, for a target whose key is already resolved:
    // every alias that pointed at `written` is stale the moment the name is stored into --
    // but only value-tracking ones. `y = x` on two scalars records `y -> x` to fold y's
    // reads from x's slot, and a rebind of x ends that record; y keeps the value it copied.
    // Structural aliases are different in kind: `param -> arg`, `self -> obj` and bound-arg
    // names like `display__colon__disp -> display` say the parameter IS the object the
    // argument names -- an identity the callee still needs after the write, because
    // `x = C(...)` builds the very object those aliases were bound to see. Sweeping them
    // under the same rule ate the constructor's own arg bindings on the same statement
    // (adafruit_ht16k33's Seg7x4.__init__ `self._colon = Colon(self)`, whose `disp`
    // parameter a later `enumerate(self.i2c_device)` resolves through).
    private void InvalidateAliasesPointingAt(string written)
    {
        List<string>? stale = null;
        foreach (var kv in variableAliases)
            if (kv.Value == written && valueTrackingAliases.Contains(kv.Key)
                && !writeThroughAliases.Contains(kv.Key))
                (stale ??= new List<string>()).Add(kv.Key);
        if (stale != null)
            foreach (var k in stale)
            {
                variableAliases.Remove(k);
                valueTrackingAliases.Remove(k);
            }
    }

    // Register `name = {...}` (dict or set literal) with the standard qualification.
    private void RegisterDictSetBinding(string name, Expression literal)
    {
        ForgetBindingFacts(name);
        string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : name);
        if (literal is DictExpr de) dictLiteralBindings[qualified] = de;
        else if (literal is SetExpr se) setLiteralBindings[qualified] = se;
    }

    private void VisitVarDecl(VarDecl stmt)
    {
        if (stmt.VarType is "bytearray" or "bytes")
        {
            // Both spellings the array can be filed under; the over-approximation is harmless,
            // the set only chooses the wording of an IndexError.
            foreach (var key in new[] { stmt.Name, (string.IsNullOrEmpty(currentFunction) ? "" : currentFunction + ".") + stmt.Name })
            {
                byteBufferArrays.Add(key);
                if (stmt.VarType == "bytes") bytesKindArrays.Add(key);
            }
        }
        CheckAnnotationNames(stmt.VarType, stmt);

        // RFC 0013 phase 0c ("static by exclusion"): record the binding up
        // front, unconditionally, the same way VisitAssign's bare-VariableExpr
        // branch does at its own entry -- VisitVarDecl has a few dozen
        // branches below (dict/set literals, f-string expansion, a typed
        // instance construction, a declared union, a fixed array, a register
        // alias, the plain scalar fallback...) and each has its own early
        // return, so recording only at ONE of those exit points (as an
        // earlier version of this commit did, at the generic scalar path)
        // missed every other one -- measured: `i: uint16 = 0` inside
        // pymcu.time.delay_ms took the plain scalar path in one build and
        // something else in another, and boundNames must not depend on which.
        // A `self.field` VarDecl (an instance field declared with an
        // annotation) reaches this too and records a key
        // (`currentFunction/prefix + "self." + field`) that no real flattened
        // field name ever matches, so it is inert, never a false automatic.
        {
            // Bookkeeping only: the storage key is asked for where the value is stored.
            string declFrameKey = QualifyBoundNameCore(stmt.Name);
            string declBookKey = KeyDecidedByPass("QualifyBoundName", stmt.Name,
                () => BookkeepingKey(stmt.Name, declFrameKey));
            MarkBound(declFrameKey, declBookKey);
        }

        if (stmt.Init != null && !stmt.VarType.Contains("ptr")
            && !stmt.VarType.Contains("PIORegister"))
            RejectBareRegisterRead(stmt.Init);

        // `d: ... = {...}`: dict/set literal binding, same as the unannotated form.
        if (stmt.Init is DictExpr or SetExpr)
        {
            RegisterDictSetBinding(stmt.Name, stmt.Init);
            return;
        }

        // `s: bytearray = f"..."` (or any annotation) with runtime interpolations: expand
        // into a fixed buffer + strfmt calls, same as the unannotated assignment form.
        if (stmt.Init != null && TryExpandFStringValue(stmt.Name, stmt.Init))
            return;

        // `s: str = hex(v)/bin(v)/oct(v)` or `s: str = str(v)/repr(v)` of a run-time value
        // (or any annotation -- same reasoning as the f-string case just above): these were
        // only wired into the UNANNOTATED assignment form (`s = hex(v)`). The annotated form
        // fell through to the generic scalar Copy path below and took the digit/repr
        // buffer's first byte as a plain number -- `s: str = hex(x + 200); print(s)` printed
        // "255" instead of "0xc8", the same silent wrong answer #p2avr-1 already named and
        // fixed for the unannotated form, just not for this one.
        if (stmt.Init != null && TryExpandBaseReprValue(stmt.Name, stmt.Init))
            return;
        if (stmt.Init != null && TryExpandStrReprValue(stmt.Name, stmt.Init))
            return;

        // `c: ClassName = ClassName(...)` — a type-annotated instance construction (a typed
        // local parses as a VarDecl). The annotation is just the (redundant) declared type;
        // route through the normal assignment path so the instance->class link and constructor
        // lowering are set up exactly like the unannotated `c = ClassName(...)`. Without this,
        // the annotated form fell through to the scalar path and never registered the instance,
        // so a later `c.method()` mangled to an undefined `c_method` and failed at link.
        if (stmt.Init is CallExpr vdCtor && vdCtor.Callee is VariableExpr vdCallee)
        {
            string vdClass = ResolveCallee(vdCallee.Name);
            if (classNames.Contains(vdClass)
                || inlineFunctions.ContainsKey(vdClass + "___init__")
                || overloadedFunctions.Contains(vdClass + "___init__"))
            {
                VisitAssign(new AssignStmt(new VariableExpr(stmt.Name), stmt.Init) { Line = stmt.Line });
                return;
            }
        }

        // `x: <scalar> = None` is a type error: None is the null value, not an
        // integer. (Reference/Callable/class-typed locals defaulting to None are
        // handled where such optionals are bound, not here.) An `Optional[X]`
        // local is the one scalar exception: it holds None through its tag byte.
        if (stmt.Init is NoneLiteral)
        {
            DataType vt = DataTypeExtensions.StringToDataType(stmt.VarType);
            if (stmt.UnionMembers == null
                && vt is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16
                      or DataType.UINT32 or DataType.INT32 or DataType.FLOAT)
                throw new TypeError(
                    $"None is not a value of type {stmt.VarType}; None is only valid for " +
                    "comparisons (is/== None) and optional reference parameters",
                    stmt.Line > 0 ? stmt.Line : lastLine, stmt.Column);
            // The key every other binding of this name writes: a module-level declaration binds
            // the module global of the same name, not a `main.x` that nothing reads.
            string qn = QualifyBoundName(stmt.Name);
            NoteNoneValued(qn);
            if (stmt.UnionMembers != null)
            {
                Variable tagVar = TagStorageFor(qn);
                Emit(new Copy(new Constant(NoneIndex(stmt.UnionMembers)), tagVar));
                optionalTagSlots[qn] = tagVar;
                optionalMembersByName[qn] = stmt.UnionMembers;
                unionNameDeclared.Add(qn);

                // `x: Optional[bytearray] = None` (or bytes): the payload is not a scalar
                // the tag byte can widen to -- it is a POINTER, exactly like a plain
                // bytearray name's storage today (RFC 0009 decision 4 / section 11.2: "a
                // buffer's value is a name, not a register; a runtime-Optional buffer
                // wants tag + aliased storage"). Registering the name in bytearrayParams
                // here is what lets the existing fresh-buffer rebind below (the one a
                // real subroutine's Optional[bytearray] PARAMETER already used) also fire
                // for a plain local -- the two are the same storage shape, and the
                // parameter path already proved it out.
                if (stmt.UnionMembers.Any(m => m is "bytearray" or "bytes"))
                {
                    bytearrayParams.Add(qn);
                    variableTypes[qn] = DataType.UINT16;
                }
            }
            return;
        }

        // A float literal assigned to an integer-typed variable is a mistake — it would
        // otherwise be silently dropped (the store never materializes). Require an explicit
        // cast (e.g. uint8(3.5)) to make the truncation intentional.
        if (stmt.Init is FloatLiteral)
        {
            DataType ft = DataTypeExtensions.StringToDataType(stmt.VarType);
            if (ft is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16
                  or DataType.UINT32 or DataType.INT32)
                throw new TypeError(
                    $"cannot assign a float literal to integer variable '{stmt.Name}' of type " +
                    $"{stmt.VarType}; use {stmt.VarType}(...) to truncate",
                    stmt.Line > 0 ? stmt.Line : lastLine, stmt.Column);
        }

        // A bare `const` (no explicit width) infers its scalar width from the
        // value's magnitude, so a 16/32-bit compile-time constant (e.g. a PWM TOP
        // = clk/freq) is neither rejected by the range check nor truncated to uint8.
        DataType declType = DataTypeExtensions.StringToDataType(stmt.VarType);
        if (stmt.VarType == "const" && stmt.Init != null)
        {
            try
            {
                int cv = EvaluateConstantExpr(stmt.Init);
                if (cv < 0) declType = cv < short.MinValue ? DataType.INT32 : DataType.INT16;
                else if (cv > 0xFFFF) declType = DataType.UINT32;
                else if (cv > 0xFF) declType = DataType.UINT16;
                else declType = DataType.UINT8;
            }
            catch { /* non-constant initializer: keep the default */ }
        }
        // RFC 0009 phase 3: a `Union[...]` local's slot is the widest member -- the
        // tag byte picks which member's width a read takes.
        if (stmt.UnionMembers != null)
            declType = UnionPayloadType(stmt.UnionMembers);

        CheckIntLiteralRange(stmt.Init, declType, stmt.Line);

        // `bytes` is the immutable spelling of the same fixed buffer, and a b"..." literal
        // reaches the IR as a list of byte values. Both used to fall through to the scalar
        // path and die as "Unknown Expression type: ListExpr" -- a phase name and an AST class
        // name, about the way protocol constants are written on an MCU.
        if (stmt.VarType == "bytearray" || stmt.VarType == "bytes")
        {
            int count = 0;
            var initVals = new List<int>();
            // The element EXPRESSIONS of a list form, kept so a run-time element is stored
            // by evaluating it rather than as the zero the constant-only initVals carries.
            List<Expression>? initElems = null;
            bool isInput = false;
            string inputPrompt = "";
            int inputMaxLen = 64;

            // The expression the size was supposed to come from, kept so the refusal below
            // can point at it. Not the `bytearray(...)` call and not the declared name: the
            // message says the size could not be determined FROM THE INITIALIZER, and the
            // initializer's argument is the part that failed to supply one. An argument the
            // compiler never got to look at leaves this null and the caret is withheld,
            // because then there is no such part.
            Expression? sizeSource = null;

            if (stmt.Init != null)
            {
                // A bytes literal carries its own size: b"ab" is two bytes.
                if (stmt.Init is ListExpr bytesLit)
                {
                    sizeSource = bytesLit;
                    count = bytesLit.Elements.Count;
                    initElems = bytesLit.Elements;
                    foreach (var e in bytesLit.Elements)
                        initVals.Add(TryEvalElemConst(e, out int bv) ? bv : 0);
                }
                else if (stmt.Init is CallExpr call && call.Callee is VariableExpr callee)
                {
                    if (callee.Name == "bytearray" && call.Args.Count > 0)
                    {
                        Expression arg0 = call.Args[0];
                        sizeSource = arg0;
                        if (arg0 is ListExpr le)
                        {
                            count = le.Elements.Count;
                            initElems = le.Elements;
                            foreach (var e in le.Elements)
                                initVals.Add(TryEvalElemConst(e, out int v) ? v : 0);
                        }
                        // Integer literal or any compile-time constant (bytearray(WINDOW)).
                        else if (TryEvalElemConst(arg0, out int constN))
                        {
                            count = constN;
                            initVals.AddRange(Enumerable.Repeat(0, count));
                        }
                    }
                    // `bytes([...])` / `bytes(N)`: the immutable spelling of the same
                    // constructor (#365 already reads a `bytes` PARAMETER as this same
                    // buffer). `TryBytesLiteralElements` refuses a run-time N itself, naming
                    // bytearray as the type that takes one.
                    else if (callee.Name == "bytes" && TryBytesLiteralElements(call) is { } bytesElems)
                    {
                        sizeSource = call.Args.Count > 0 ? call.Args[0] : call;
                        count = bytesElems.Count;
                        if (call.Args.Count > 0 && call.Args[0] is ListExpr) initElems = bytesElems;
                        foreach (var e in bytesElems)
                            initVals.Add(TryEvalElemConst(e, out int v) ? v : 0);
                    }
                    else if (callee.Name == "input")
                    {
                        isInput = true;
                        foreach (var arg in call.Args)
                        {
                            if (arg is StringLiteral inputSl)
                                inputPrompt = inputSl.Value;
                            else if (arg is IntegerLiteral inputIl)
                                inputMaxLen = inputIl.Value;
                            else if (arg is KeywordArgExpr kw)
                            {
                                if (kw.Key == "prompt" && kw.Value is StringLiteral ksl) inputPrompt = ksl.Value;
                                else if (kw.Key == "maxlen" && kw.Value is IntegerLiteral kil) inputMaxLen = kil.Value;
                                // Two ways to fall out of those, and they are different
                                // questions. A key input() does not have is the same refusal
                                // every other call gives; a key it DOES have, carrying
                                // something that is not a literal, is about the value. Both
                                // were silently dropped: `maxlenn=8` took the default 64-byte
                                // buffer instead of 8, which is 56 bytes of SRAM nobody asked
                                // for on a part that has two thousand of them.
                                else if (kw.Key is "prompt" or "maxlen")
                                    // The VALUE, not the key. The key is spelled correctly and
                                    // is one input() accepts; what is wrong is what it carries,
                                    // and that is the half the reader has to rewrite. The
                                    // neighbouring refusal seven lines down is about the key
                                    // instead, and marks the call.
                                    throw UserError(
                                        $"input() '{kw.Key}' must be a compile-time "
                                        + (kw.Key == "prompt" ? "string literal" : "integer literal"),
                                        kw.Value);
                                else
                                    RefuseUnknownKeyword("input", kw.Key, InputKeywords, call);
                            }
                            else
                                // The argument that is none of the three accepted shapes. A
                                // call can pass several and only one of them be wrong, so
                                // marking the call would leave the reader to find out which.
                                throw UserError("input(): arguments must be compile-time string literal (prompt) and/or integer (maxlen)",
                                                arg);
                        }
                        count = inputMaxLen;
                        initVals.AddRange(Enumerable.Repeat(0, count));
                    }
                }
            }

            string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
                ? currentInlinePrefix + stmt.Name
                : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + stmt.Name : stmt.Name);

            // Module scope replayed inside the synthesized init: the scan already filed the
            // array under the BARE name, so `main.cfg` is the same storage spelled another
            // way -- and registering it again split the array in two, with writes through a
            // `global` landing on whichever spelling was not the one that was initialised
            // (PyMCU#460). The annotated spelling (`cfg: bytearray = ...`) already falls
            // back this way; the unannotated `cfg = bytearray(N)` arrives here.
            bool replayingModuleLevel = string.IsNullOrEmpty(currentInlinePrefix)
                && (currentFunction == "main"
                    || currentFunction.EndsWith("___module_init", StringComparison.Ordinal));
            if (replayingModuleLevel && !arraySizes.ContainsKey(qualified)
                && (ArrayKey(stmt.Name) != null
                    || (count <= 0 && mutableGlobals.ContainsKey(currentModulePrefix + stmt.Name))))
            {
                // Slice assign (and anything else that starts from TerminalAliasOf)
                // looks up `main.buf`. The storage is the bare module name; without
                // the alias it never reaches arraySizes["buf"] because LocalScopeBinds
                // sees the assignment in boundNames (adafruit_framebuf). The
                // mutableGlobals disjunct is the same collapse for a runtime-sized
                // bytearray(n): the scan put no fixed array under the bare name, but
                // the module binding IS a global, and every read resolves through
                // QualifyBoundName to `buf` -- writing `main.buf` instead split one
                // value into two storages, one written and one read.
                // The scan filed a fixed array under the bare name; only the runtime-sized
                // binding (a mutable global the scan put no array under) is prefixed.
                string gname = ArrayKey(stmt.Name) ?? currentModulePrefix + stmt.Name;
                variableAliases[qualified] = gname;
                qualified = gname;
            }

            // A fresh buffer is a rebinding: whatever the name held before -- None from a
            // parameter an inline call site bound to None, or an alias to the caller's
            // buffer -- no longer answers for it. `if b is None: b = bytearray(8)` in an
            // inlined method laid out the array and then `b[k]` still read the None
            // record and raised TypeError at run time for a program CPython runs.
            //
            // Under a condition decided at run time the rebinding holds on one path only, and a
            // buffer travels as a NAME: after the merge `b` would have to be the caller's buffer
            // (or None) on one path and this one on the other, and there is no run-time handle
            // to choose between them. The merge used to keep whichever binding survived the
            // join, so reads went to the fresh buffer on both paths without a word.
            //
            // A real subroutine's `Optional[bytearray]` parameter is different: it arrives as a
            // pointer plus a member tag, so it CAN name either buffer at run time. The fresh
            // buffer gets storage of its own, and the pointer and the tag are pointed at it --
            // the reads after the merge already dispatch on the tag and load through the pointer.
            if (bytearrayParams.Contains(qualified) && count > 0
                && optionalTagSlots.TryGetValue(qualified, out var rebindTag)
                && optionalMembersByName.TryGetValue(qualified, out var rebindMembers)
                && rebindMembers.FindIndex(m => m is "bytearray" or "bytes") is int bufIdx
                && bufIdx >= 0)
            {
                string storage = stmt.Name + "__rebind" + NextTempSerial();
                VisitVarDecl(new VarDecl(storage, stmt.VarType, stmt.Init) { Line = stmt.Line });
                string storageQ = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + storage
                    : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + storage : storage);
                // The union slot the pointer and facts land on: an inlined
                // parameter bound to a caller's tagged name is an ALIAS to the
                // caller's storage, so `qualified` alone would write a slot
                // nobody reads -- the tag byte was already carried to the
                // caller's own $tag (rebindTag), the payload and the narrowing
                // must reach the same name.
                string unionSlot = qualified;
                for (int ud = 0; ud < 20 && variableAliases.TryGetValue(unionSlot, out var ua); ud++)
                    unionSlot = ua;
                Emit(new Copy(new ArrayBase(storageQ), new Variable(unionSlot, GcPtrWidth())));
                Emit(new Copy(new Constant(bufIdx), rebindTag));
                narrowedOptionals[qualified] = bufIdx;
                if (unionSlot != qualified) narrowedOptionals[unionSlot] = bufIdx;
                noneValuedNames.Remove(qualified);
                if (unionSlot != qualified) noneValuedNames.Remove(unionSlot);
                NoteBufferLen(unionSlot, new Constant(count));
                if (unionSlot != qualified) NoteBufferLen(qualified, new Constant(count));
                return;
            }
            int rebindBaseDepth = inlineStack.Count > 0 ? inlineStack[^1].EntryBranchDepth : 0;
            bool heldOther = noneValuedNames.Contains(qualified)
                || (variableAliases.TryGetValue(qualified, out var priorAlias)
                    && !string.IsNullOrEmpty(priorAlias) && priorAlias != qualified);
            if (heldOther && !replayingModuleLevel && _runtimeBranchDepth > rebindBaseDepth)
                throw UserError(
                    $"'{stmt.Name}' is rebound to a new buffer under a condition decided at run "
                    + "time, so after the branch it would name one buffer on one path and another "
                    + "(or None) on the other; a buffer travels as a name, with no run-time "
                    + "handle to choose between the two. Give the new buffer its own name, or "
                    + "make the condition one the compiler can decide.", stmt);
            noneValuedNames.Remove(qualified);
            if (!replayingModuleLevel) variableAliases.Remove(qualified);
            // A fresh buffer replaces what the name held, an Optional parameter's tag included:
            // when the `if not l_rom:` that guards this rebind folded (the caller passed None),
            // no run-time branch got here, and the name kept answering for a None it no longer
            // is, so the next read raised TypeError.
            if (optionalTagSlots.ContainsKey(qualified) && !bytearrayParams.Contains(qualified))
            {
                optionalTagSlots.Remove(qualified);
                optionalMembersByName.Remove(qualified);
                narrowedOptionals.Remove(qualified);
            }

            if (count <= 0)
            {
                // A compile-time-shaped size that does not fold (`n * len(self.devs)` where
                // `devs` is no sequence): name the operand that stopped the fold rather than
                // the whole initializer -- the same diagnostic the field form gives.
                if (sizeSource != null && UnfoldableLenOperand(sizeSource) is { } badLenOperand)
                    throw UserError(
                        "bytearray size: 'len(" + (DescribeOperand(badLenOperand) ?? "...") +
                        ")' does not fold -- '" + (DescribeOperand(badLenOperand) ?? "the operand") +
                        "' is not a compile-time sequence or a fixed array", badLenOperand);

                // docs/rfcs/0004-arena-allocator.md: a runtime n (not a bytes literal, not a
                // constant that just happened to fold to <= 0) allocates from the arena when
                // the once rule proves the statement runs at most once. Returns false (falls
                // through to the refusal below, unchanged) for every other case.
                if (TryLowerArenaBytearray(sizeSource, qualified, stmt.Name)) return;
                throw UserError("bytearray: could not determine buffer size from initializer.",
                                sizeSource);
            }

            bufferCopiedIntoList.Remove(qualified);
            int grown = KeepGrownArraySize(qualified, count, replayingModuleLevel);
            arrayElemTypes[qualified] = DataType.UINT8;
            variableTypes[qualified] = DataType.UINT8;
            arraysWithVariableIndex.Add(qualified);
            // The name IS the array now -- an `Optional[bytearray]` parameter bound to None
            // still carried bytearrayParams from the bind, and `param[i]` emitted
            // BytearrayLoad(*param): a double dereference of array bytes as a pointer.
            bytearrayParams.Remove(qualified);

            if ((string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix))
                || replayingModuleLevel)
                moduleSramArrays.Add(qualified);

            for (int k = 0; k < count; ++k)
            {
                // An element that is not a compile-time constant is evaluated HERE, at
                // construction, and stored -- `bytearray([reg & 0xFF])` wrote a zero before
                // (initVals carries 0 for a non-constant), silently sending the wrong byte.
                Val initVal = initElems != null && !TryEvalElemConst(initElems[k], out _)
                    ? VisitExpression(initElems[k])
                    : new Constant(initVals[k]);
                Emit(new ArrayStore(qualified, new Constant(k), initVal, DataType.UINT8, grown));
            }

            if (isInput)
            {
                // Emit prompt via print_str (console) or uart_write_str (fallback).
                if (!string.IsNullOrEmpty(inputPrompt))
                {
                    string writeStrFn = ResolveCallee("print_str");
                    if (writeStrFn == "print_str")
                    {
                        writeStrFn = ResolveCallee("uart_write_str");
                        if (writeStrFn == "uart_write_str")
                        {
                            foreach (var fnName in inlineFunctions.Keys)
                            {
                                if (fnName.EndsWith("_print_str") || fnName.EndsWith("_uart_write_str"))
                                { writeStrFn = fnName; break; }
                            }
                        }
                    }
                    VisitCall(new CallExpr(
                        new VariableExpr(writeStrFn),
                        new List<Expression> { new StringLiteral(inputPrompt) }));
                }

                // Emit uart_read_line(buf, maxlen) via VisitCall so that the inline
                // expansion runs, instead of emitting a bare Call IR node.
                string readLineFn = ResolveCallee("uart_read_line");
                if (readLineFn == "uart_read_line")
                {
                    foreach (var fnName in inlineFunctions.Keys)
                    {
                        if (fnName.EndsWith("_uart_read_line")) { readLineFn = fnName; break; }
                    }
                }
                VisitCall(new CallExpr(
                    new VariableExpr(readLineFn),
                    new List<Expression> { new VariableExpr(stmt.Name), new IntegerLiteral(inputMaxLen) }));
            }

            return;
        }

        DataType dt = declType;
        string q2 = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + stmt.Name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + stmt.Name : stmt.Name);
        variableTypes[q2] = dt;
        // The module-level name is also a global slot (the scan sized it from its first literal): a later plain
        // `q = 2` stores through that slot, so it has to be as wide as the declaration, or the store was a byte
        // into a name declared int32 (the verifier's "written at UINT8 but used at INT32").
        if (AtModuleLevelScope && string.IsNullOrEmpty(currentInlinePrefix)
            && mutableGlobals.TryGetValue(currentModulePrefix + stmt.Name, out var scannedSlot)
            && scannedSlot is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16 or DataType.UINT32 or DataType.INT32
            && dt is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16 or DataType.UINT32 or DataType.INT32
            && dt != scannedSlot)
            mutableGlobals[currentModulePrefix + stmt.Name] = dt;
        // A declared union knows its member list before the initializer's copy runs,
        // so the payload store can pick the member's width rather than the slot's.
        if (stmt.UnionMembers != null)
        {
            optionalMembersByName[q2] = stmt.UnionMembers;
            unionNameDeclared.Add(q2);
        }

        if (stmt.Init != null)
        {
            // Callable-typed variable: auto-wrap bare function name as FunctionRef
            if (dt == DataType.FUNCREF && stmt.Init is VariableExpr fnExpr)
            {
                string rhsKey = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + fnExpr.Name
                    : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + fnExpr.Name : fnExpr.Name);
                bool isAlreadyFuncref = variableTypes.TryGetValue(rhsKey, out DataType rhsDt) && rhsDt == DataType.FUNCREF;
                if (!isAlreadyFuncref)
                {
                    string fnName = ResolveCallee(fnExpr.Name);
                    Emit(new Copy(new FunctionRef(fnName), new Variable(q2, DataType.FUNCREF)));
                    // Remember the pointee's return width so an ICALL through q2 doesn't
                    // truncate a uint16/int16 return to the default uint8 result temp.
                    if (functionReturnTypes.TryGetValue(fnName, out var frt) && frt != null)
                        funcrefReturnTypes[q2] = DataTypeExtensions.StringToDataType(frt);
                    return;
                }
            }
            // `v: list = [[..]]`: a nested literal element has no value position of
            // its own -- materialize the whole literal into heap objects the way
            // the unannotated `v = [[..]]` assign does, then let the declared name
            // take the literal's registrations below.
            Val val;
            List<Expression>? vdLitElems = stmt.Init switch
            {
                ListExpr vdle => vdle.Elements,
                TupleExpr vdtup => vdtup.Elements,
                _ => null,
            };
            if (stmt.VarType is "list" or "tuple" && vdLitElems != null
                && vdLitElems.Any(e => e is ListExpr or TupleExpr))
            {
                val = MaterializeSequenceLiteral(vdLitElems, null, stmt.Init);
            }
            else
            {
                val = EvalOptionalCarry(stmt.Init);
            }

            // `v: list = <init>` -- the bare container annotation takes its element
            // type from the value, so the value must be a run-time list: a list
            // variable's registration carries over to the declared name, and a
            // scalar initializer has no element type to give. `v: list = 0` used to
            // keep a GC_REF slot holding 0 and `v[i]` lowered against it. (`tuple`
            // gets the literal refusal in VisitAssign; a `v: tuple = pair()` binds
            // a multi-value return through ResultVars and never reaches here as a
            // sequence question.)
            string? declaredSeqKey = null;
            if (stmt.VarType is "list" or "tuple")
            {
                declaredSeqKey = val switch
                {
                    Variable lv => ResolveListVarQualified(lv.Name) is { Length: > 0 } k ? k : null,
                    Temporary lt => ResolveListVarQualified(lt.Name) is { Length: > 0 } k ? k : null,
                    _ => null,
                };
                // `tuple` keeps the literal check only: `v: tuple = pair()` binds a
                // multi-value return through ResultVars, not a sequence registration.
                bool bareTuple = stmt.VarType == "tuple"
                    && stmt.Init is not (VariableExpr or CallExpr or IndexExpr
                        or MemberAccessExpr or TupleExpr);
                if (declaredSeqKey == null && (stmt.VarType == "list" || bareTuple))
                    throw UserError(
                        $"'{stmt.Name}: {stmt.VarType} = ...' needs a {stmt.VarType} value -- "
                        + "the element type comes from the initializer, and this one has none",
                        stmt);
            }

            // A compile-time float result assigned to an integer variable (e.g.
            // `y: uint8 = 5 // 2.0`) is the same mistake as a bare float literal, but the
            // literal check above only sees a direct FloatLiteral — a folded FloatConstant
            // slipped through and the Copy was silently dropped. Require an explicit cast.
            if (val is FloatConstant
                && dt is DataType.UINT8 or DataType.INT8 or DataType.UINT16 or DataType.INT16
                      or DataType.UINT32 or DataType.INT32)
                throw new TypeError(
                    $"cannot assign a float value to integer variable '{stmt.Name}' of type " +
                    $"{stmt.VarType}; use {stmt.VarType}(...) to truncate",
                    stmt.Line > 0 ? stmt.Line : lastLine, stmt.Column);

            // Declarations bind the name itself -- never a stale value-tracking alias
            // (same invalidation-before-resolve as EmitScalarVarAssign). A str
            // declaration keeps the string records under every spelling it writes:
            // the new binding is string-typed, and the multi-str marks the scan
            // seeded for it are facts of THIS binding's shape, not of the old one.
            ForgetBindingFacts(stmt.Name,
                keepStrKeys: stmt.VarType == "str" ? WriteBindingSpellings(stmt.Name).ToList() : null);
            // The declared string's text is a fact of the NEW binding, so it is
            // stamped past the sweep, and past the initializer's own evaluation:
            // up front it died to ForgetValueFacts below, and `x: str = x + "a"`
            // would have folded the fresh text into the RHS that produced it.
            if (stmt.VarType == "str" && stmt.Init is StringLiteral sl2)
                strConstantVariables[q2] = sl2.Value;
            // A name bound to several string literals keeps its id in a 16-bit slot: resolving
            // it would answer with THIS binding's id, and the copy would have no destination
            // (`copy const 256 -> const 256` is what the declaration used to emit).
            Val? strSlot = stmt.VarType == "str" && stmt.Init is StringLiteral
                ? MultiStrStoreTarget(stmt.Name) : null;
            Val target = strSlot ?? ResolveBinding(stmt.Name);
            if (strSlot == null && target is Variable v) target = v with { Type = dt };
            if (target is Variable uvTgt && stmt.UnionMembers != null)
                target = UnionPayloadStoreTarget(uvTgt, val, stmt.Init);
            // A module-level `K: int = 7` is a compile-time constant: the scan folded it, so the
            // name resolves to its own value and has no storage. Writing the value to itself
            // is not an instruction a backend can encode (ARM: "operand 'Constant' cannot be
            // written yet"), and it is a no-op.
            if (!(target is Constant tc && val is Constant vc && tc.Value == vc.Value))
                Emit(new Copy(val, target));

            // `t: str = f()`: the text the initializer holds (a call's result temp, another
            // str name) is the declared binding's own, as `t: str = "hi"` files it above. The
            // slot only has the interned id, which print(t) streams as a number.
            if (stmt.VarType == "str" && strSlot == null && stmt.Init is not StringLiteral
                && !multiStrVariables.ContainsKey(q2)
                && CompileTimeTextOf(val) is { } declText)
                strConstantVariables[q2] = declText;

            // Positive proof for NameIsScalarAtThisSite (Call.cs), same shape as the
            // unannotated and bare-type-annotated forms (VisitAssign) above: a typed
            // local declaration (`one: uint8 = buf[0]`) is a VarDecl, not an AnnAssign
            // or a plain AssignStmt, and reaches here instead -- missing this one left
            // `one: uint8 = buf[0]` unrecognised as a scalar while `one = buf[0]`
            // (no type) was.
            if (target is Variable provenTgtVd)
            {
                if (stmt.Init != null && ExpressionIsProvenScalarElement(stmt.Init))
                    provenScalarElements.Add(provenTgtVd.Name);
                else provenScalarElements.Remove(provenTgtVd.Name);
            }

            // `v: list = xs`: the declared name takes the value's element
            // registration -- the annotation deferred it to the initializer.
            if (declaredSeqKey != null && target is Variable seqTarget)
            {
                listVarElemTypes[seqTarget.Name] = listVarElemTypes[declaredSeqKey];
                if (listInnerElemTypes.TryGetValue(declaredSeqKey, out var seqInner))
                    listInnerElemTypes[seqTarget.Name] = seqInner;
                PropagateListPair(seqTarget.Name, declaredSeqKey);
                variableTypes[seqTarget.Name] = DataType.GC_REF;
            }

            // RFC 0009: an `Optional[X]` declaration (or a name another write can leave
            // optional) carries the tag write beside its payload.
            if (target is Variable optVt
                && (stmt.UnionMembers != null || IsOptionalCapableName(optVt.Name, stmt.Name)
                    || TagOfVal(val) != null))
            {
                if (stmt.UnionMembers != null)
                {
                    optionalMembersByName[optVt.Name] = stmt.UnionMembers;
                    unionNameDeclared.Add(optVt.Name);
                }
                EmitOptionalTagWrite(optVt, stmt.Init, val);
            }

            if (string.IsNullOrEmpty(currentFunction))
            {
                if (val is Constant c && target is Variable tv && !mutableGlobals.ContainsKey(tv.Name))
                {
                    constantVariables[tv.Name] = c.Value;
                }
            }
            else if (target is Variable ltv)
            {
                // The declared local. Same reasoning as EmitScalarVarAssign: remembered for the
                // call sites that pass it, not folded into every read of it (PyMCU#327).
                RecordLocalConstant(ltv.Name, val, stmt.Init, stmt.VarType, dt);
            }
        }
    }

    // Reserves the per-instance SRAM array behind a member (self._buf) and emits its
    // initialisers. Shared by the spellings that declare one: `self._buf: uint8[N]`,
    // `self.buf: list[uint8] = [...]`, the bare `self.buf = [...]`, and
    // `self.scale = (524288, ...)`.
    private void EmitMemberArrayInit(Expression objExpr, string member, DataType elem,
                                     int count, List<int> init, string targetShown)
    {
        var objVal = VisitExpression(objExpr);
        string? baseName = objVal is Variable v ? v.Name : (objVal is Temporary t ? t.Name : "");
        while (baseName != null && variableAliases.TryGetValue(baseName, out var alias)) baseName = alias;
        if (string.IsNullOrEmpty(baseName))
            throw UserError("Cannot resolve instance for member array '" + targetShown + "'", objExpr);
        string flat = baseName + "_" + member;

        arraySizes[flat] = count;
        bufferLogicalLen[flat] = count;
        arrayElemTypes[flat] = elem;
        variableTypes[flat] = elem;
        arraysWithVariableIndex.Add(flat);

        for (int k = 0; k < count; ++k)
            Emit(new ArrayStore(flat, new Constant(k), new Constant(init[k]), elem, count));
    }

    // The narrowest type that holds every element of an unannotated integer list literal.
    // A list field written without an annotation has no declared element type, and picking
    // uint8 outright would silently truncate `self.levels = [0, 300]`.
    private static DataType WidestElemType(List<int> values)
    {
        bool negative = values.Any(x => x < 0);
        int magnitude = values.Count == 0 ? 0 : values.Max(x => x < 0 ? -x : x);
        if (negative)
            return magnitude <= 0x7F ? DataType.INT8 : magnitude <= 0x7FFF ? DataType.INT16 : DataType.INT32;
        return magnitude <= 0xFF ? DataType.UINT8 : magnitude <= 0xFFFF ? DataType.UINT16 : DataType.UINT32;
    }

    // The storage width a pure compile-time constant sequence's elements need -- the same
    // question WidestElemType answers for an array literal's own elements, asked of a
    // sequence that has no array slot at all (a match/case sequence pattern's subject that
    // ResolveConstSequence, not arraySizes, answers for). Falls back to uint8 the moment any
    // element is not a plain compile-time integer; a match arm's own element comparisons
    // still work against a wider VisitExpression result, so this width is only the capture
    // variables' storage, not a correctness requirement.
    private DataType InferConstSeqElemType(List<Expression> elements)
    {
        var values = new List<int>(elements.Count);
        foreach (var e in elements)
        {
            if (!TryEvalElemConst(e, out int v)) return DataType.UINT8;
            values.Add(v);
        }
        return WidestElemType(values);
    }

    // The flattened storage name a `<obj>.<member>` field is filed under, resolved the same
    // way EmitMemberAssign resolves it: the object's binding, alias-followed, plus "_member".
    // Null when the object does not resolve to a name. Visiting a bare object name only
    // resolves a binding and has no side effects.
    private string? FlattenedMemberName(string objName, string member)
    {
        var objVal = VisitExpression(new VariableExpr(objName));
        string? baseName = objVal is Variable v ? v.Name : (objVal is Temporary t ? t.Name : null);
        if (string.IsNullOrEmpty(baseName)) return null;
        var seen = new HashSet<string>();
        while (variableAliases.TryGetValue(baseName, out var alias)
               && !string.IsNullOrEmpty(alias) && seen.Add(alias))
            baseName = alias;
        return baseName + "_" + member;
    }

    // Resolves a member access (self._buf) to the flattened SRAM array name it
    // was declared under via `self._buf: uint8[N]`, or null if it is not an
    // instance-member array. Visiting the object (self) only resolves an alias
    // and has no side effects.
    private string? ResolveMemberArrayName(MemberAccessExpr mem)
    {
        var objVal = VisitExpression(mem.Object);
        string? baseName = objVal is Variable v ? v.Name : (objVal is Temporary t ? t.Name : "");

        // `import m as q` then `q.L[i] = v`: the module's own array is filed under the real
        // module name, the same resolution the plain read `q.L` applies (VisitMemberAccess).
        if (mem.Object is VariableExpr aliasVe && modules.ContainsKey(aliasVe.Name)
            && (InstanceClassOfName(aliasVe.Name) == null
                ? !LocalScopeBinds(aliasVe.Name)
                : NamesAModuleMember(aliasVe.Name, mem.Member))
            && TryImportedAlias(aliasVe.Name, out var aliasMod) && aliasMod != null)
            baseName = aliasMod.Replace('.', '_');

        // RFC 0001 Model A (factory handle) / RFC 0015: a single-field class whose one
        // field is a buffer collapses `self` to that field's own pointer value -- there is
        // no separate "<name>_<field>" storage to flatten to at all, because the class
        // never materialized a second name for it (the "scalar single field: self IS the
        // value" rule VisitMemberAccess already applies to a plain number). `return
        // self._rom` inside such a class's own method (OneWireAddress.rom, a @property)
        // needs the SAME rule for its buffer field: self's own resolved identity, followed
        // through its alias chain to whatever real, sized storage it ultimately came from
        // (a constructor argument, forwarded transitively from wherever that was built),
        // is the array -- not a flattened name nothing ever wrote. Checked before the
        // "_member" flattening below, which is for a MULTI-field instance's own storage.
        if (baseName != null && factoryHandleInstances.Contains(baseName)
            && instanceClasses.TryGetValue(baseName, out var handleCls) && handleCls != null
            && classFieldLayout.TryGetValue(handleCls, out var handleLay)
            && handleLay.Count == 1 && handleLay[0].Field == mem.Member
            && TryResolveConstArrayKeyThroughAliases(baseName, out var handleArr))
            return handleArr;

        while (baseName != null && variableAliases.TryGetValue(baseName, out var alias)) baseName = alias;
        if (string.IsNullOrEmpty(baseName)) return null;
        string flat = baseName + "_" + mem.Member;
        if (TryResolveArrayStorageKey(flat, out var flatStored)) return flatStored;

        // A field that was HANDED an array (`self._data = data`, the shape every buffer-taking
        // driver has) is another NAME for that storage, not a copy of its address into a scalar
        // field. Follow the alias to the array itself so the indexed load and store find it.
        // The alias can land on the class-canonical name (`Sensor__BUFFER`) while the storage
        // is filed under the module init (`main.Sensor__BUFFER`), so normalize that endpoint
        // too -- without it a `self._BUFFER[i]` store fell through to a bit write on the bare
        // global while enumerate() read the real array.
        string resolved = FollowAliases(flat);
        if (resolved != flat)
        {
            if (TryResolveArrayStorageKey(resolved, out var resStored)) resolved = resStored;
            if (!arraySizes.ContainsKey(resolved)) return null;
            // A compile-time sequence of instances also lives behind such an alias, and it has no
            // SRAM to index: that shape is answered by the element paths, not by an array load.
            return instanceClasses.ContainsKey(resolved + "__0") ? null : resolved;
        }

        // A CLASS attribute (`_BUFFER = bytearray(8)` declared on the class, not the
        // instance) has no per-instance flat name and no field alias -- the attribute is
        // registered under its class-canonical name (`Sensor__BUFFER`) while its array
        // storage is filed under the module init (`main.Sensor__BUFFER`). Without this
        // probe, `self._BUFFER[i]` in a method fell through to a bit op on the bare
        // global while `enumerate(buffer)` read the real array -- the same program
        // reading and writing two different objects.
        if (TryFindClassAttribute(baseName, mem.Member, out _, out var attrName)
            && TryResolveArrayStorageKey(attrName, out var attrStored))
            return attrStored;
        return null;
    }

    // Resolves an array-size annotation token to a constant: a literal ("24"),
    // a compile-time constant identifier ("n", e.g. a folded constructor param),
    // or a product of either ("n*3", "3*n").
    private int ResolveArraySizeExpr(string token)
    {
        int star = token.IndexOf('*');
        if (star >= 0)
            return ResolveArraySizeAtom(token[..star]) * ResolveArraySizeAtom(token[(star + 1)..]);
        return ResolveArraySizeAtom(token);
    }

    private int ResolveArraySizeAtom(string atom)
    {
        atom = atom.Trim();
        if (atom.Length > 0 && atom.All(char.IsDigit)) return int.Parse(atom);
        if (constantVariables.TryGetValue(currentInlinePrefix + atom, out int cv)) return cv;
        if (constantVariables.TryGetValue(atom, out int cv2)) return cv2;
        throw UserError("Array size '" + atom + "' is not a compile-time constant");
    }

    // The tracking key for a boxed (slot) ZCA instance. Normally the function-qualified
    // name -- but a MODULE-LEVEL instance in a top-level script is registered by
    // ScanGlobals as a module global, and every later reference resolves to that module
    // name. Registering the slot under the synthesized-main qualified name ("main.a")
    // while call sites resolve "a" made the slot lookup miss, so outlined methods fell
    // back to passing the flattened field VALUES -- and silently mutated copies.
    private string SlotInstanceKey(string name)
    {
        // A module-level `a = Acc()` executes inside the synthesized/explicit main (as
        // module init), but every later reference resolves the name as a MODULE global.
        // Track the instance under its module key so the slot lookup at method call
        // sites hits instead of falling back to flattened by-value fields.
        if (!string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix)
            && topLevelInstanceTargets.Contains(name))
            return currentModulePrefix + name;
        return !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : name);
    }

    // RFC 0001 Model B (SRAM slot): box a multi-field ZCA. Allocate a fixed SRAM byte slot
    // for the instance and store each field at its byte offset, mapping the field's source
    // __init__ parameter to the corresponding constructor argument. Tracks the instance so
    // its @outline (self-ptr) methods receive the slot base address as `self`.
    private void EmitSlotConstruction(VariableExpr targetVar, string cls, List<Expression> args)
    {
        string qn = SlotInstanceKey(targetVar.Name);
        string slot = qn + "__slot";

        var layout = classFieldLayout[cls];
        int total = layout.Sum(f => SlotFieldFootprint(cls, f.Field, f.Type));

        // The field values evaluate against the OLD binding (`p = Pair(p.x)`
        // reads the instance this statement rebinds), so they are all resolved
        // before the rebind sweep below.
        functionParams.TryGetValue(cls + "___init__", out var initParams);
        var fieldVals = new List<(Expression? argExpr, Val v)>();
        foreach (var (field, type, srcParam) in layout)
        {
            int argIdx = 0;
            if (initParams != null && !string.IsNullOrEmpty(srcParam))
            {
                int pIdx = initParams.IndexOf(srcParam);
                if (pIdx >= 1) argIdx = pIdx - 1; // drop implicit self
            }

            Expression? argExpr = argIdx < args.Count ? args[argIdx] : null;
            // A union field no ctor parameter feeds initialized to None in
            // __init__ (the write that makes it a union); the args[0] fallback
            // would stamp it a live scalar member instead.
            if (string.IsNullOrEmpty(srcParam)
                && IsUnionField(cls, field, out _)
                && fieldNoneWrites.TryGetValue(cls, out var scNoneSet)
                && scNoneSet.Contains(field))
                argExpr = new NoneLiteral();
            fieldVals.Add((argExpr, argExpr != null ? VisitExpression(argExpr) : new Constant(0)));
        }

        ForgetBindingFacts(targetVar.Name);
        arraySizes[slot] = total;
        bufferLogicalLen[slot] = total;
        arrayElemTypes[slot] = DataType.UINT8;
        moduleSramArrays.Add(slot);

        int off = 0, fi = 0;
        foreach (var (field, type, _) in layout)
        {
            var (argExpr, v) = fieldVals[fi++];
            var payTy = SlotFieldPayloadType(cls, field, type);
            if (IsUnionField(cls, field, out _))
                EmitSlotUnionFieldStore(slot, false, off, payTy, off + payTy.SizeOf(),
                    cls, field, argExpr, v, total, byteWise: true);
            else
                EmitSlotFieldStore(slot, false, off, payTy, v, total, byteWise: true);
            off += payTy.SizeOf() + (IsUnionField(cls, field, out _) ? 1 : 0);
        }

        instanceClasses[qn] = cls;
        slotInstances[qn] = slot;
    }

    // RFC 0001 Model B (sret): `s = make(args)` for a multi-field (slot) ZCA factory. Allocate
    // the slot at the call site, pass its base address as the hidden __self pointer (first arg),
    // and track s as a slot instance. The factory stores the fields through __self; we discard
    // its returned pointer since we already hold the slot.
    private void EmitSlotFactoryCall(VariableExpr targetVar, string facFn, string cls,
        List<Expression> args)
    {
        string qn = SlotInstanceKey(targetVar.Name);
        string slot = qn + "__slot";

        var layout = classFieldLayout[cls];
        int total = layout.Sum(f => SlotFieldFootprint(cls, f.Field, f.Type));

        // The arguments evaluate against the OLD binding before the rebind sweep.
        var callArgs = new List<Val> { new ArrayBase(slot) };
        foreach (var a in args) callArgs.Add(VisitExpression(a));
        // RFC 0009: __self is the hidden sret pointer, not a declared parameter --
        // the union-parameter scan lines callArgs[1..] up with functionParams[0..].
        callArgs = WithParamTags(facFn, callArgs, args, argOffset: 1);

        ForgetBindingFacts(targetVar.Name);
        arraySizes[slot] = total;
        bufferLogicalLen[slot] = total;
        arrayElemTypes[slot] = DataType.UINT8;
        moduleSramArrays.Add(slot);

        Emit(new Call(facFn, callArgs, new NoneVal()));

        instanceClasses[qn] = cls;
        slotInstances[qn] = slot;
    }

    // RFC 0001 Model B (Class[N]): construct element `index` of an instance array in place,
    // storing each field at index*stride + fieldOffset (flat byte offsets, since the array is a
    // contiguous UINT8 SRAM block). Constant index folds the offset; a runtime index computes it.
    private void EmitInstanceArrayStore(string arrQ, string cls, Expression indexExpr,
        List<Expression> args)
    {
        var layout = classFieldLayout[cls];
        int stride = instanceArrayStride[arrQ];
        int total = arraySizes[arrQ];
        functionParams.TryGetValue(cls + "___init__", out var init);

        Val idx = VisitExpression(indexExpr);
        var idxConst = idx as Constant;
        int off = 0;
        foreach (var (field, type, srcParam) in layout)
        {
            int argIdx = 0;
            if (init != null && !string.IsNullOrEmpty(srcParam))
            {
                int p = init.IndexOf(srcParam);
                if (p >= 1) argIdx = p - 1;
            }

            Expression? argExprI = argIdx < args.Count ? args[argIdx] : null;
            // A union field no ctor parameter feeds initialized to None in
            // __init__ (the write that makes it a union); the args[0] fallback
            // would stamp it a live scalar member instead.
            if (string.IsNullOrEmpty(srcParam)
                && IsUnionField(cls, field, out _)
                && fieldNoneWrites.TryGetValue(cls, out var arrNoneSet)
                && arrNoneSet.Contains(field))
                argExprI = new NoneLiteral();
            Val v = argExprI != null ? VisitExpression(argExprI) : new Constant(0);
            Val byteOff;
            if (idxConst != null)
            {
                byteOff = new Constant(idxConst.Value * stride + off);
            }
            else
            {
                Temporary scaled = MakeTemp(DataType.UINT16);
                Emit(new Binary(BinaryOp.Mul, idx, new Constant(stride), scaled));
                Temporary addr = MakeTemp(DataType.UINT16);
                Emit(new Binary(BinaryOp.Add, scaled, new Constant(off), addr));
                byteOff = addr;
            }

            // The field's record width in the slot: payload bytes (+ a tag byte
            // for a union field, stored at byteOff + payload size below).
            DataType fdt = SlotFieldPayloadType(cls, field, type);
            DataType storeTy = fdt;
            int tagIdx = -1;
            List<string>? iaMembers = null;
            Val? iaSrcTag = null;
            List<string>? iaSrcMembers = null;
            if (IsUnionField(cls, field, out _))
            {
                iaMembers = ClassUnionMembers(cls, field);
                if (argExprI is NoneLiteral || v is NoneVal)
                {
                    int ni = NoneIndex(iaMembers);
                    tagIdx = ni >= 0 ? ni : 0;   // payload bytes stay unread
                    storeTy = fdt;
                }
                else if (TagOfVal(v) != null && ValNameOf(v) is { } srcNm
                    && optionalMembersByName.TryGetValue(srcNm, out var srcMs))
                {
                    foreach (var m in srcMs)
                        if (!iaMembers.Contains(m)) iaMembers.Add(m);
                    iaSrcTag = TagOfVal(v); iaSrcMembers = srcMs;
                    storeTy = fdt;   // member bytes ride low; copy at payload width
                }
                else
                {
                    var midx = MemberIndexFor(argExprI, v, iaMembers);
                    if (midx == null)
                    {
                        var mn = UnionMemberNameFor(v, argExprI);
                        if (mn == null)
                            throw UserError(
                                $"field '{field}' already holds None -- a tagged union member "
                                + "-- and this value is not a scalar the payload can hold "
                                + "(RFC 0009 decision 4)", argExprI);
                        iaMembers.Add(mn);
                        midx = iaMembers.Count - 1;
                    }
                    tagIdx = midx.Value;
                    storeTy = MemberDataType(iaMembers[tagIdx]);
                }
            }

            // A None write carries no payload bytes -- the tag alone says what the
            // field holds, and whatever the payload region contains stays unread.
            bool iaSkipPayload = argExprI is NoneLiteral || v is NoneVal;

            // Store the field at its declared width, splitting a multi-byte value into
            // consecutive bytes (a uint16/uint32 element field was otherwise truncated to 1 byte).
            int fsz = iaSkipPayload ? 0 : storeTy.SizeOf();
            // Same reinterpretation as the single-instance slot: a float's bytes are its
            // IEEE-754 representation, so they are split as an integer and not shifted as a
            // float. This is the second site of the one rule, and both call one helper.
            var (vBits, vBitsTy) = iaSkipPayload
                ? (new Constant(0), storeTy)
                : AsStorableBits(v, storeTy);
            for (int k = 0; k < fsz; ++k)
            {
                Temporary b = MakeTemp(DataType.UINT8);
                if (k == 0)
                {
                    Emit(new Copy(vBits, b));
                }
                else
                {
                    Temporary sh = MakeTemp(vBitsTy);
                    Emit(new Binary(BinaryOp.RShift, vBits, new Constant(8 * k), sh));
                    Emit(new Copy(sh, b));
                }

                Val offK = byteOff;
                if (k > 0)
                {
                    if (byteOff is Constant bc) offK = new Constant(bc.Value + k);
                    else
                    {
                        Temporary a = MakeTemp(DataType.UINT16);
                        Emit(new Binary(BinaryOp.Add, byteOff, new Constant(k), a));
                        offK = a;
                    }
                }

                Emit(new ArrayStore(arrQ, offK, b, DataType.UINT8, total));
            }

            // The union field's tag byte trails the payload inside the record.
            if (iaMembers != null)
            {
                Val tagOffV;
                int tdelta = fdt.SizeOf();
                if (byteOff is Constant tbc) tagOffV = new Constant(tbc.Value + tdelta);
                else
                {
                    Temporary ta = MakeTemp(DataType.UINT16);
                    Emit(new Binary(BinaryOp.Add, byteOff, new Constant(tdelta), ta));
                    tagOffV = ta;
                }
                if (iaSrcTag != null && iaSrcMembers != null
                    && !ReferenceEquals(iaSrcMembers, iaMembers)
                    && !iaSrcMembers.SequenceEqual(iaMembers))
                {
                    // Source and field order their members differently: remap the
                    // tag by dispatching on it.
                    string tagDone = MakeLabel();
                    for (int mi = 0; mi < iaSrcMembers.Count; ++mi)
                    {
                        string mskip = MakeLabel();
                        Emit(new JumpIfNotEqual(iaSrcTag, new Constant(mi), mskip));
                        int di = iaMembers.IndexOf(iaSrcMembers[mi]);
                        Emit(new ArrayStore(arrQ, tagOffV, new Constant(di >= 0 ? di : 0),
                            DataType.UINT8, total));
                        Emit(new Jump(tagDone));
                        Emit(new Label(mskip));
                    }
                    Emit(new Label(tagDone));
                }
                else
                {
                    Emit(new ArrayStore(arrQ, tagOffV,
                        iaSrcTag ?? (Val)new Constant(tagIdx), DataType.UINT8, total));
                }
            }

            off += fdt.SizeOf() + (iaMembers != null ? 1 : 0);
        }
    }

    /// <summary>
    /// The heads a bracketed annotation may have that are NOT already scalar type names:
    /// `ptr[uint8]`, `list[uint8]`, `tuple[uint8, uint8]`, `Callable[...]`. `tuple` is the
    /// multi-value return form and is the one this list was missing when it was first written:
    /// the corpus said so, with one integration fixture and seven unit tests, rather than with
    /// an argument.
    ///
    /// Asked alongside ScalarTypeNames rather than seeded from it. The two live in different
    /// files of this partial class, and a static field that reads another file's static field
    /// initialised to null here and turned every bracketed annotation into an
    /// InternalCompilerError -- which compiles clean and only appears when a program is run
    /// through it.
    /// </summary>
    private static readonly HashSet<string> BracketedFormHeads =
        new() { "ptr", "list", "tuple", "Callable", "PIORegister" };

    private static bool IsKnownBracketedHead(string head) =>
        IsKnownBareTypeName(head) || BracketedFormHeads.Contains(head);

    // Word for word Parser.cs's UnionAnnotationRefusal and the CPython bridge's copy of it in
    // pymcu_translate.py, which already carry "change one, change both" notes to each other.
    // Change one, change all THREE. Duplicated rather than shared because the parser's copy is
    // private to it, and consolidating them means editing Parser.cs.
    //
    // The two spellings report in different PHASES -- `a | b` at parse, `Union[a, b]` here --
    // so a reader sees SyntaxError for one and CompileError for the other. The sentence they
    // act on is identical.
    private const string UnionAnnotationRefusal =
        "a union type annotation is not supported. PyMCU needs one concrete type, because the " +
        "storage for a value is decided at compile time and two types do not share a size";

    /// The 64-bit integer names this compiler has no lowering for, mapped to the widest name it
    /// does have. `DataType` has no 64-bit member on any backend.
    private static readonly Dictionary<string, string> SixtyFourBitNames = new()
    {
        ["uint64"] = "uint32",
        ["int64"] = "int32",
    };

    /// <summary>
    /// Refuses `uint64` and `int64`, which were accepted and compiled as ONE BYTE.
    ///
    /// Both names are in this compiler's own list of built-in type names, so the annotation was
    /// legal, and `StringToDataType` has no branch for either, so it returned `UNKNOWN` -- whose
    /// `SizeOf()` is 1. Measured across all five annotation positions, both front ends and both
    /// targets: 40 of 40 accepted, exit 0, and the name carried `UNKNOWN` in the IR wherever a
    /// width was observable (#410).
    ///
    /// Removing the two names from the known set instead would produce "unknown type 'uint64'",
    /// which is worse: the name IS a type, it is just one this target has no storage for, and a
    /// reader told it is unknown goes looking for a typo. So the refusal names the widest type
    /// that does exist, which is the edit the reader has to make.
    ///
    /// Judged here rather than in the two readers, for the reason the union refusal above gives:
    /// this is the one site both front ends reach, so they cannot diverge by a comment going
    /// unread. `pymcu.types` exports neither name, so a program using one does not compile under
    /// CPython either -- which is the second reason it cannot be made to work by widening a case
    /// somewhere.
    /// </summary>
    private void RefuseSixtyFourBit(string annotation, ASTNode? at)
    {
        foreach (var (name, widest) in SixtyFourBitNames)
        {
            if (annotation != name && !annotation.Contains(name, StringComparison.Ordinal)) continue;
            // Substring, so `myuint64` and `uint64_t` are somebody else's names, not this one.
            if (annotation != name && !IsWholeTypeName(annotation, name)) continue;
            throw UserError(
                $"'{name}' is not a width PyMCU can store: no target it compiles for has 64-bit "
                + $"integers, and the name was being given ONE byte. The widest integer type is "
                + $"'{widest}'.", at);
        }
    }

    /// True when <paramref name="name"/> appears in <paramref name="annotation"/> as a complete
    /// type name rather than as part of a longer identifier.
    private static bool IsWholeTypeName(string annotation, string name)
    {
        int i = 0;
        while ((i = annotation.IndexOf(name, i, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = i == 0 || !IsNameChar(annotation[i - 1]);
            int end = i + name.Length;
            bool rightOk = end == annotation.Length || !IsNameChar(annotation[end]);
            if (leftOk && rightOk) return true;
            i = end;
        }
        return false;

        static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';
    }

    /// <summary>
    /// Reject an annotation that names no type this compiler knows. An unknown name used to
    /// fall back to uint8 without a word, so `x: unit8 = a * 300` truncated to 8 bits and
    /// printed 96 where the same line without an annotation printed 60000 -- a typo in one
    /// character silently changed the arithmetic. Only bare identifiers are checked: anything
    /// with brackets is a form (`uint8[4]`, `const[uint8]`, `list[uint8]`) whose own handling
    /// reports what it cannot make sense of.
    ///
    /// EVERY POSITION AN ANNOTATION CAN APPEAR IN, which was the bug (#278). This was written
    /// for a local and a module-level global and applied to those two only, so the same typo
    /// in a parameter, a return type or an instance field was accepted in silence. There is
    /// one check and one sentence for all five, deliberately: the reader's mistake is the
    /// same mistake wherever they made it.
    ///
    /// `at` is the node to point at. Without one the error lands on whatever `lastLine` held,
    /// which reported a seven-line file at line 206.
    /// </summary>
    private void CheckAnnotationNames(string annotation, ASTNode? at = null, bool allowUnion = false)
    {
        if (string.IsNullOrEmpty(annotation)) return;

        // A bare name that a discarded optional-import try bound as a type alias --
        // `ColorUnion = Union[int, Tuple[int, int, int]]` -- resolves to the annotation it
        // spelled, and the checks below then run on that text: `def fill(self, color:
        // ColorUnion)` answers the same way `color: Union[...]` written out would.
        for (int hops = 0; facts.TypeAliases.TryGetValue(annotation, out var aliased); hops++)
        {
            if (hops == 8) break;   // `A = B; B = A` -- stop looping and judge `annotation`.
            annotation = aliased;
        }

        // `...` on its own. Both readers now carry it here as text rather than refusing it
        // themselves (#357), so this is the one site that answers for it and the two front ends
        // produce the same sentence by construction rather than by a comment asking for it.
        if (annotation == "...")
            throw UserError("'...' is not a type annotation PyMCU can read. Write one type "
                            + "name, optionally with a size or element type in brackets, "
                            + "e.g. uint8 or uint8[4]", at);

        // A BRACKETED annotation is checked by its HEAD name. This used to return here, on the
        // grounds that a bracketed form's own handling reports what it cannot make sense of.
        // That is true for the forms that mean something and false for every other head, so
        // `Optional[uint8]`, `Tuple[uint8, uint8]`, `List[uint8]`, `Dict[uint8, uint8]` and
        // `Bogus[uint8, bool]` were all accepted in silence -- and those are the spellings a
        // typing-annotated library writes, so the hole was closed for the rare spelling and
        // left open for the common one.
        // A union that is STILL a union after the normaliser has read it: two real types, and
        // no width they share. `X | None` never reaches here, because None-ness is a
        // compile-time property and the annotation means X; what is left is the case the
        // refusal was always about.
        //
        // Judged here rather than in the two readers, which is where it used to be refused
        // twice, word for word. Neither reader can tell `uint8 | None` from `uint8 | bool`
        // without the rule, and a rule kept in two files by a comment is the divergence this
        // one site exists to close.
        if (annotation.Contains('|'))
        {
            if (allowUnion) return;
            throw UserError(UnionAnnotationRefusal, at);
        }

        int lb = annotation.IndexOf('[');
        if (lb >= 0)
        {
            string head = annotation[..lb];
            // `Optional[X]` IS `Union[X, None]`, and `Union[a, b]` IS `a | b`. One idea, so one
            // answer: the sentence the `|` spelling already gets, rather than a true and
            // useless "unknown type 'Union'".
            //
            // `allowUnion`: a parameter of an @inline-expanded function or method (an ordinary
            // constructor included -- every ZCA instance is built at its call site) reads a
            // union as "the type of the argument AT THIS SITE, which must be one of the
            // members" -- exactly how an @inline overload already dispatches on an argument's
            // type, just without a second FunctionDef to pick between. `Optional[X]` was
            // already `X`, by the time this runs, everywhere; only a union of two REAL types
            // reaches here, and only on a parameter is a call site available to resolve it.
            if (head is "Union" or "typing.Union")
            {
                if (allowUnion) return;
                throw UserError(UnionAnnotationRefusal, at);
            }
            if (head is "Optional" or "typing.Optional")
            {
                if (allowUnion) return;
                throw UserError(UnionAnnotationRefusal, at);
            }
            // The 64-bit names before the known-head return, and inside the brackets as well
            // as at the head: `const[uint64]` and `uint64[4]` both put a width this compiler
            // does not have where storage is decided.
            RefuseSixtyFourBit(annotation, at);
            if (head.Length == 0 || IsKnownBracketedHead(head)) return;
            annotation = head;   // fall through and report the head as the unknown type
        }

        RefuseSixtyFourBit(annotation, at);
        if (IsKnownBareTypeName(annotation)) return;
        if (annotation is "ptr" or "object" or "self") return;
        // A bare `list`/`tuple` IS a type here: a run-time sequence whose element
        // types arrive with the bound value -- the argument for a parameter, the
        // initializer for a local, the returned variable for `-> list` /
        // `-> list[list]`. It is the spelling a CircuitPython library writes
        // (`pulses: list`, `-> tuple`); the refusal below belongs to names that
        // name nothing, not to a container whose contents the binding supplies.
        if (annotation is "list" or "tuple") return;
        if (classNames.Contains(annotation) || classFieldLayout.ContainsKey(annotation)) return;

        // `busio.I2C`, the module-qualified spelling of a class (#342). The bare name the
        // dotted one ends in is what every check below is written against, and the two reach
        // the same class: `from busio import I2C` with `p: I2C` compiles today, and the
        // dotted form is what a CircuitPython library writes because a module-level import is
        // what it has.
        //
        // The head must NAME A MODULE, so `Direction.OUTPUT` -- a class attribute, not a type
        // -- keeps the refusal it has rather than being read as the type `OUTPUT`. Only then
        // is the tail retried through the whole check, which is why this is a rewrite of
        // `annotation` and not a `return`: a dotted name ending in a typo must still be
        // reported, by the same sentence, against the name the reader wrote.
        int lastDot = annotation.LastIndexOf('.');
        if (lastDot > 0)
        {
            string head = annotation[..annotation.IndexOf('.')];
            if (modules.ContainsKey(head) || IsImportedAlias(head) || aliasToOriginal.ContainsKey(head))
            {
                string tail = annotation[(lastDot + 1)..];
                if (IsKnownBareTypeName(tail)
                    || classNames.Contains(tail) || classFieldLayout.ContainsKey(tail)
                    || IsImportedAlias(tail) || aliasToOriginal.ContainsKey(tail)
                    || classNames.Any(c => c.EndsWith("." + tail, StringComparison.Ordinal)
                                           || c.EndsWith("_" + tail, StringComparison.Ordinal))
                    || (ResolveCallee(tail) is { } dotted
                        && (classNames.Contains(dotted) || classFieldLayout.ContainsKey(dotted))))
                    return;
            }
        }
        if (IsImportedAlias(annotation) || aliasToOriginal.ContainsKey(annotation)) return;
        if (classNames.Any(c => c.EndsWith("." + annotation, StringComparison.Ordinal)
                                || c.EndsWith("_" + annotation, StringComparison.Ordinal))) return;
        if (ResolveCallee(annotation) is { } resolved
            && (classNames.Contains(resolved) || classFieldLayout.ContainsKey(resolved))) return;

        // #376: an annotation naming an ENUM MEMBER, not the enum type -- `digitalio.Direction
        // .OUTPUT` or the bare `Direction.OUTPUT`. CircuitPython's digitalio exposes
        // Direction.OUTPUT and Pull.UP as the values a property can take, and a driver
        // annotates the property with the value it actually returns, which is unusual Python
        // and legal. `Direction` and `Pull` are compile-time constants in the layer already
        // (ALL-CAPS class attributes, folded exactly like a module-level constant), so a member
        // of one is a value whose type is known: the annotation is read as that value's own
        // type, which is what CheckAnnotationNames answers "" (this target's default numeric
        // width) for everywhere else a folded constant is used without one of its own.
        //
        // Judged on the class the annotation names, not on whether the LAST segment is really
        // one of its members: the busio.I2C block above accepts a dotted class name the same
        // loose way, by the class alone, and a member spelled wrong is still inside a class the
        // compiler knows -- refusing it here would report the class as unknown, which is false.
        if (lastDot > 0 && IsKnownClassPath(annotation[..lastDot])) return;

        // NEVER the name being rejected. The suggestion pool and the known set are different
        // sets, so a name can be in the pool and out of the known set -- `list`, `tuple` and
        // `PIORegister` are, since they are legal only as the HEAD of a bracketed form -- and
        // `x: list` answered "unknown type 'list' (did you mean 'list'?)". A suggestion
        // identical to the input cannot work by construction, and it is worse than none: it
        // tells the reader the compiler cannot see a difference it is acting on.
        //
        // Filtered here rather than by pruning the pool, because the pool is right: `List`
        // SHOULD be told about `list`. It is only the distance-zero case that is nonsense.
        // A name that is legal only as the HEAD of a bracketed form is not a near-miss for
        // anything: the reader has the right word and the wrong shape. `x: list` used to be
        // told "did you mean 'int'?", which is true, unhelpful, and teaches that `int` exists
        // rather than the spelling that works. Same slot, same sentence, a hint that fits the
        // mistake instead of a suggestion that does not.
        // A TYPING-ONLY name (#367): `Type`, `Sequence`, `TracebackType`, a PIL `Image` -- a name
        // that comes from `typing` or from an import the module itself wrote inside a `try`
        // because a board does not have it. It names nothing this target has a representation
        // for, which is exactly why it is not a typo: the library is telling a type checker
        // something, and the value it annotates is usually one the body never touches.
        //
        // Accepted here and REFUSED AT THE FIRST READ, in ResolveBinding, so no computation is
        // deleted and nothing the program touches has an unknown width. The sentence moves to
        // the line that uses the value instead of a signature whose parameters the body ignores.
        if (IsTypingOnlyName(annotation)) return;

        string hint = BracketedFormHeads.Contains(annotation)
            ? $" ('{annotation}' is the head of a bracketed type, not a type on its own: "
              + $"write '{annotation}[...]' with the element type, e.g. {ExampleForm(annotation)})"
            : NearMissHint(annotation);

        throw UserError($"unknown type '{annotation}' in the annotation" + hint
            + ". An unrecognized annotation used to be read as uint8, which changed the "
            + "arithmetic without saying so.", at);
    }

    /// Whether <paramref name="path"/> -- the text of an annotation up to (not including) its
    /// last dot -- names a class this compiler knows, in either spelling CheckAnnotationNames
    /// already accepts for a class annotation: module-qualified (`busio.I2C`) or bare
    /// (`I2C`). Used by #376 to accept `Module.Class.MEMBER` and `Class.MEMBER` annotations
    /// once the class half is confirmed real, independent of whether the class was reached
    /// through one dot or several (a nested class, `alarm.time.TimeAlarm`, has two).
    private bool IsKnownClassPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;

        int dot = path.IndexOf('.');
        if (dot < 0)
            return classNames.Contains(path) || classFieldLayout.ContainsKey(path)
                || classNames.Any(c => c.EndsWith("." + path, StringComparison.Ordinal)
                                       || c.EndsWith("_" + path, StringComparison.Ordinal))
                || (ResolveCallee(path) is { } resolved
                    && (classNames.Contains(resolved) || classFieldLayout.ContainsKey(resolved)));

        string head = path[..dot];
        if (!modules.ContainsKey(head) && !IsImportedAlias(head) && !aliasToOriginal.ContainsKey(head))
            return false;

        string tail = path[(path.LastIndexOf('.') + 1)..];
        return classNames.Contains(tail) || classFieldLayout.ContainsKey(tail)
            || classNames.Any(c => c.EndsWith("." + tail, StringComparison.Ordinal)
                                   || c.EndsWith("_" + tail, StringComparison.Ordinal))
            || (ResolveCallee(tail) is { } dotted
                && (classNames.Contains(dotted) || classFieldLayout.ContainsKey(dotted)));
    }

    /// The `typing` spellings a library writes whether or not it imports them. Kept alongside
    /// the names collected from folded imports rather than instead of them: a module may write
    /// `Type[...]` under `if TYPE_CHECKING:` with no import this compiler ever sees.
    private static readonly HashSet<string> TypingModuleNames = new()
    {
        "Type", "Sequence", "Iterable", "Iterator", "Mapping", "MutableMapping", "MutableSequence",
        "Any", "AnyStr", "Text", "NoReturn", "ClassVar", "Final", "Annotated", "Generic",
        "TypeVar", "Protocol", "Hashable", "Sized", "Container", "Collection", "Reversible",
        "Awaitable", "Coroutine", "AsyncIterable", "AsyncIterator", "ContextManager", "IO",
        "TracebackType", "ModuleType", "FunctionType",
    };

    /// <summary>
    /// Whether an annotation is built from a name that stands for nothing at run time here.
    ///
    /// The HEAD decides, because `Type[type]` and `Sequence[int]` are the shapes these appear
    /// in, and the bracket holds another such name as often as not. A dotted spelling
    /// (`typing.Type`) answers on its tail, the way every other dotted annotation does.
    /// </summary>
    private bool IsTypingOnlyName(string annotation)
    {
        if (string.IsNullOrEmpty(annotation)) return false;
        int lb = annotation.IndexOf('[');
        string head = lb >= 0 ? annotation[..lb] : annotation;
        head = head[(head.LastIndexOf('.') + 1)..];
        if (head.Length == 0) return false;
        return TypingModuleNames.Contains(head)
               || typingOnlyNames.Contains(head)
               // A builtin exception NAME in an annotation position. There is no exception
               // object on this target -- a raise carries only which exception was raised --
               // so `exc_val: BaseException` is a promise about a value that cannot exist,
               // which is the same situation as the two above.
               || PyMCU.Common.BuiltinExceptionNames.Codes.ContainsKey(head)
               || head is "BaseException" or "Exception";
    }

    /// <summary>
    /// Bare <c>Any</c> (or <c>typing.Any</c>): the value is whatever the caller passed.
    /// Distinct from other typing-only names (<c>Type[type]</c>, <c>TracebackType</c>),
    /// which stay refused at the first read even when the argument happens to have a width.
    /// </summary>
    private static bool IsAnyAnnotation(string? annotation)
    {
        if (string.IsNullOrEmpty(annotation)) return false;
        int lb = annotation.IndexOf('[');
        string head = lb >= 0 ? annotation[..lb] : annotation;
        head = head[(head.LastIndexOf('.') + 1)..];
        return head == "Any";
    }

    /// <summary>True when a lowered argument has a width this compiler stores.</summary>
    private static bool ValHasRepresentation(Val v) =>
        v is Constant or FloatConstant or Variable or Temporary or MemoryAddress;

    /// <summary>The closest known type name to <paramref name="annotation"/>, as a parenthesised
    /// hint, or "" when nothing is close. NEVER the name itself: the suggestion pool and the
    /// known set are different sets, so a name can be in the pool and out of the known set, and
    /// a suggestion identical to the input cannot work by construction (#280).</summary>
    private string NearMissHint(string annotation)
    {
        string? near = ScalarTypeNames.Concat(PythonBuiltinNames.RepresentedTypes)
            .Concat(BracketedFormHeads).Concat(classNames)
            .Where(n => n != annotation)
            .Where(n => EditDistance(n, annotation) <= 2)
            .OrderBy(n => EditDistance(n, annotation))
            .FirstOrDefault();
        return near != null ? $" (did you mean '{near}'?)" : "";
    }

    /// <summary>A worked example of the bracketed form, so the hint shows the shape rather than
    /// describing it.</summary>
    private static string ExampleForm(string head) => head switch
    {
        "tuple" => "tuple[uint8, uint8]",
        // Unreachable while `Callable` is also a scalar type name, so a bare one returns as
        // known before it gets here. Kept because the fallback below would be wrong for it,
        // and because that membership is the kind of thing that moves.
        "Callable" => "Callable[[], None]",
        _ => head + "[uint8]",
    };

    /// <summary>
    /// Check the annotations in every function SIGNATURE the program defines.
    ///
    /// Not in VisitFunction, which is where it belongs by shape and does not work: a function
    /// that is force-inlined at its call sites never reaches it. Measured -- for a program
    /// with `def take(v: Bogus)` called once, VisitFunction runs for `main` alone, so a check
    /// there sees no parameter at all. Every DEFINITION passes through here instead.
    ///
    /// Runs after every module is scanned, because the check asks whether a name is a class
    /// and the class tables are not complete until then.
    /// </summary>
    private void CheckSignatureAnnotations(ProgramNode ast)
    {
        void Fn(FunctionDef f, string? methodKey)
        {
            // The FILE the signature is written in, for as long as it is being checked (#347).
            // Every module's functions reach this one sweep, and it used to run with
            // `currentSourcePath` at whatever the last module left it -- empty by the time the
            // sweep runs -- so `LocatedFile` meant "the entry file" while the line came from
            // the definition, in its own module. The pair named a location that does not
            // exist: a union inside adafruit_motor/servo.py was reported as main.py:52, in a
            // main.py fifteen lines long.
            //
            // The scan already recorded the path per definition, which is the same answer the
            // inline-expansion path takes from the same map, so there is one source of truth
            // for where a function was written rather than two.
            string savedPath = currentSourcePath;
            if (functionSourcePath.TryGetValue(f, out var defPath))
            {
                currentSourcePath = defPath;
                currentSourceFile = defPath.Length > 0 ? SourceFileLabel(defPath) : "";
            }

            try
            {
                // A union on a PARAMETER is resolvable at the call site -- the argument's
                // actual type is known there -- only for a function or method that IS expanded
                // at its call site: an @inline decorator, or __init__, which every ZCA instance
                // already builds that way. A real subroutine has one ABI for every caller, and
                // a union parameter there keeps its refusal.
                bool paramUnionAllowed = f.IsInline || f.Name == "__init__";
                if (!paramUnionAllowed && methodKey != null)
                {
                    // An instance method that is never a shared subroutine expands at its
                    // call sites, so each parameter's type is resolved per call -- which is
                    // what `index: Union[int, slice]` on `__setitem__` means. A method that
                    // STAYS outlined, and a no-self `A.f(x)` plain function, have one ABI and
                    // keep the refusal. A method can still be demoted to expansion after this
                    // sweep (fixed-buffer or unrepresented-ZCA return, no-self reader of a
                    // parameter's members) -- those are counted as expandable here.
                    bool staysSubroutine =
                        (outlinedMethods.Contains(methodKey) || classPlainFunctions.Contains(methodKey))
                        && !FunctionReturnsFixedBuffer(f)
                        && !BodyReturnsUnrepresentedZca(f.Body, f.ReturnType ?? "")
                        && !(classPlainFunctions.Contains(methodKey) && FunctionReadsParamMember(f));
                    paramUnionAllowed = !staysSubroutine;
                }
                // RFC 0009 phase 2: a union parameter on a real subroutine is no longer a
                // refusal when every member is a payload the tag can carry (a scalar type,
                // or None) -- the argument run grows a tag byte after the payload, which is
                // the one ABI every caller shares. Whether the tag is actually emitted is
                // ResolveOptionalParams' call: all call sites proving one member keeps the
                // parameter tag-free. Callable members stay refused here -- an indirect-call
                // payload has no ABI today.
                foreach (var prm in f.Params)
                    CheckAnnotationNames(prm.Type ?? "", f,
                        paramUnionAllowed || ParamUnionMembersTaggable(prm));
                // RFC 0009 phase 3: a return position accepts a union member list --
                // the tag carries the member index and the payload is the widest
                // member. What the members can be, and how many, is for the resolve
                // pass to refuse (ValidateUnionMembers).
                CheckAnnotationNames(f.ReturnType ?? "", f, f.ReturnMembers != null);

                // A RETURN annotation is the one position where a tuple's LENGTH is what the
                // compiler needs: the count is what the caller unpacks, and there is no
                // run-time tuple to ask. `-> Tuple[int, ...]` says the length is open, which
                // is the one thing this position cannot read (#357). Everywhere else -- a
                // parameter, a global -- only the element type matters and the `...` costs
                // nothing.
                if (PyMCU.Common.AnnotationText.IsVariadicTuple(f.ReturnType))
                    throw UserError(
                        $"'{f.ReturnType}' does not say how many values '{f.Name}' returns, and "
                        + "a return position needs that number: the caller unpacks it at "
                        + "compile time and there is no run-time tuple to count. Write the "
                        + "elements out (e.g. `-> tuple[uint8, uint8]`).", f);
            }
            finally
            {
                currentSourcePath = savedPath;
            }
        }

        foreach (var f in ast.Functions) Fn(f, null);
        foreach (var st in ast.GlobalStatements)
            if (st is ClassDef { Body: Block cb } cls)
                foreach (var m in cb.Statements)
                    if (m is FunctionDef mf)
                        Fn(mf, currentModulePrefix + cls.Name + "_" + mf.Name);
    }

    /// <summary>
    /// Check the annotation on every MODULE-LEVEL GLOBAL the program declares (#348).
    ///
    /// This was the one annotation position `CheckAnnotationNames` never swept. A local, a
    /// parameter, a return type and an instance field all reached it; `X: Bogus = 1` written at
    /// a module's top level did not, so it took the silent uint8 fallback that #278 exists to
    /// stop -- and the same name one line lower, inside a function, was refused. One position
    /// answering differently from the other four is the mistake being reported inconsistently,
    /// not a different mistake.
    ///
    /// A module-level declaration never reaches `VisitAnnAssign` or `VisitVarDecl`, which is
    /// where the other spellings are checked: ScanGlobals consumes it, and ScanGlobals runs
    /// before the class tables are complete, so the check cannot live there either. It runs
    /// here, beside the signature sweep, for the same reason and at the same moment.
    /// </summary>
    private void CheckGlobalAnnotations(ProgramNode ast)
    {
        int savedStmtLine = currentStmtLine;
        try
        {
            foreach (var st in ast.GlobalStatements)
            {
                // The LINE the declaration is written on. A module-level declaration is never
                // lowered through a statement visitor, so nothing has set `currentStmtLine`
                // when this sweep runs and the refusal fell back to line 1 on a file whose
                // third line held the typo. The C# front end records no column on either node,
                // so the line is what the located overload has to work from.
                currentStmtLine = st.Line;
                switch (st)
                {
                    // `X: Bogus = 1`. The parser splits an annotated binding on one character:
                    // an annotation containing '[' becomes an AnnAssign and anything else a
                    // VarDecl, so both spellings have to be named here or the check depends on
                    // the shape of the type rather than on the name in it.
                    case VarDecl vd:
                        CheckAnnotationNames(vd.VarType ?? "", vd);
                        break;
                    case AnnAssign an:
                        CheckAnnotationNames(an.Annotation, an);
                        break;
                }
            }
        }
        finally
        {
            currentStmtLine = savedStmtLine;
        }
    }

    private void VisitAnnAssign(AnnAssign stmt)
    {
        // `x: Union[A, B, ...]` / `self.f: Union[A, B, ...]` -- a declared union
        // when the normaliser read a member list (UnionMembers != null). The
        // local path below lays the widest member's slot and carries the tag;
        // a `self.` target is a declared union field, lowered by EmitMemberAssign
        // like any other member write.
        CheckAnnotationNames(stmt.Annotation, stmt, stmt.UnionMembers != null);

        // A `const[...]` annotation marks the name immutable; record it so a later
        // assignment to it is rejected (see VisitAssign's reassignment guard).
        if (!stmt.Target.Contains('.') && IsConstType(stmt.Annotation))
            declaredConstants.Add(DeclaredConstKey(stmt.Target));

        // `T: tuple[...] = (a, b, c)` IS `T = (a, b, c)` with the type written down (#357).
        //
        // The two spellings took different paths: the bare one binds the elements against the
        // name, and the annotated one fell through to the expression visitor, which answered
        // "tuples are not supported as runtime values" -- true of a tuple used as a value, and
        // not what this statement does. The annotation adds nothing the binding does not
        // already know, so it is the same statement and takes the same path.
        if (!stmt.Target.Contains('.') && PyMCU.Common.TupleType.IsTupleType(stmt.Annotation)
            && stmt.Value is TupleExpr or ListExpr)
        {
            VisitStatement(new AssignStmt(new VariableExpr(stmt.Target), stmt.Value)
                { Line = stmt.Line, Column = stmt.Column, Length = stmt.Length });
            return;
        }

        // `self.f: Union[A, B, ...] = v` -- a declared union field. The field
        // scans filed the member list (fieldDeclaredUnionMembers) from the same
        // AnnAssign; the write itself is an ordinary member assignment, so it
        // lowers through VisitAssign exactly like the `self.f: T = v` scalar
        // spelling (which the parser hands down as an AssignStmt).
        if (stmt.Target.Contains('.') && stmt.UnionMembers != null)
        {
            if (stmt.Value == null)
                throw UserError(
                    "An annotated instance member needs an initial value, e.g. `self.x: int = 0`",
                    stmt);
            int udot = stmt.Target.IndexOf('.');
            VisitStatement(new AssignStmt(
                new MemberAccessExpr(new VariableExpr(stmt.Target.Substring(0, udot)),
                                     stmt.Target.Substring(udot + 1)),
                stmt.Value)
            { Line = stmt.Line, Column = stmt.Column, Length = stmt.Length });
            return;
        }

        // Instance-member array declaration (self._buf: uint8[N]): reserve a
        // per-instance SRAM framebuffer. The parser encodes the target as a
        // dotted name ("self._buf"); resolve the instance to its flattened
        // storage name (exactly like a normal `self.x = ...` member) and
        // register it as a variable-indexed (SRAM) array so pixels[i] works.
        if (stmt.Target.Contains('.'))
        {
            int dot = stmt.Target.IndexOf('.');
            string objName = stmt.Target.Substring(0, dot);
            string member = stmt.Target.Substring(dot + 1);

            // `self.reg: ptr[uint8] = TCCR1B` -- a REGISTER field with its element width
            // written down. The bracket made the array reader take `uint8` for a size
            // expression and refuse the program with "Array size 'uint8' is not a
            // compile-time constant", which named a construct the source does not contain.
            // The same subscript on a parameter and on a module-level declaration was
            // already accepted, so this was the one position that misrouted it.
            //
            // The write itself is an ordinary member assignment; what the annotation adds is
            // the element width, which is otherwise whatever the value happens to carry (a
            // bare `ptr()` says UINT8) or whatever the class scan guessed. Stating it is the
            // spelling that fixes the width at the field, so the annotation wins over both.
            if (stmt.Annotation.StartsWith("ptr[") && stmt.Annotation.EndsWith("]"))
            {
                if (stmt.Value == null)
                    throw UserError(
                        "An annotated instance member needs an initial value, e.g. "
                        + "`self.reg: ptr[uint8] = TCCR1B`", stmt);
                DataType annElem = DataTypeExtensions.StringToDataType(
                    stmt.Annotation[4..^1]);
                VisitStatement(new AssignStmt(
                    new MemberAccessExpr(new VariableExpr(objName), member), stmt.Value)
                { Line = stmt.Line, Column = stmt.Column, Length = stmt.Length });
                if (FlattenedMemberName(objName, member) is { } annFlat)
                    variableTypes[annFlat] = annElem;
                return;
            }

            int mb = stmt.Annotation.IndexOf('[');
            int mc = stmt.Annotation.LastIndexOf(']');
            // Three conditions shared one message, and it described the arm the author had in
            // mind rather than the one that fired (#240). Split, so each says what it found.
            //
            // ALL THREE ARE NOW UNREACHABLE, and the same commit is what made that true, so
            // read this before assuming a program can get here. An AnnAssign exists only when
            // the annotation contains '[' (Parser.cs, and s_annassign), and both front ends now
            // accept only NAME or NAME[...] as an annotation. A NAME has no bracket, so it is
            // not an AnnAssign; a NAME[...] always ends at its ']'. That leaves no input for
            // any of the three.
            //
            // Kept rather than deleted, and split rather than left as one, because the arms are
            // the invariant written down: if the annotation grammar is ever widened, each says
            // which assumption broke instead of all three blaming the first.
            if (mb == -1)
            {
                // UNREACHABLE, and kept as an invariant rather than deleted. Both front ends
                // build an AnnAssign ONLY when the annotation contains '[' (Parser.cs, and
                // s_annassign in the translator, whose comment says the three shapes are kept
                // exactly), so an AnnAssign whose annotation has no bracket does not exist.
                // If this ever fires, that pairing has been broken somewhere upstream.
                throw UserError("Instance-member annotation must be an array type, e.g. uint8[N]");
            }
            if (mc != stmt.Annotation.Length - 1)
            {
                // The arm that USED to be reachable, and the one this issue was written from:
                // `self.x: uint8[2] | None` arrived here through the CPython bridge, which
                // rendered any expression into an annotation string. The old text told a reader
                // who had written `uint8[2] | None` that the annotation "must be an array
                // type", which it is: what is wrong is what follows the ']'. Both front ends
                // now refuse that annotation while reading it, so this no longer fires.
                string tail = mc == -1
                    ? stmt.Annotation.Substring(mb)
                    : stmt.Annotation.Substring(mc + 1).Trim();
                throw UserError(
                    $"Instance-member annotation must end at the ']', and this one continues "
                    + $"with '{tail}'. Write the array type on its own, e.g. uint8[N]");
            }
            if (mc <= mb + 1)
                throw UserError(
                    "Instance-member annotation needs a size between the brackets, e.g. uint8[4]");
            string memHead = stmt.Annotation.Substring(0, mb);
            string memSz = stmt.Annotation.Substring(mb + 1, mc - mb - 1);
            int memCount;
            DataType memElem;
            if (memHead == "list")
            {
                // `self.buf: list[uint8] = [0, 0, 0]` -- a list FIELD. Under the T[N] reading
                // the bracket looks like a SIZE, and the size resolver reported the ELEMENT
                // TYPE as not being a compile-time constant, for a program with no size
                // expression in it. The field cannot hold the growable heap list a local gets,
                // but the literal states how many elements there are, so the field is the fixed
                // array of that element type: exactly what `self.buf: uint8[3] = [...]` gives,
                // down to the same ROM.
                memElem = DataTypeExtensions.StringToDataType(memSz);
                if (stmt.Value is not ListExpr memLit || memLit.Elements.Count == 0)
                    throw UserError(
                        $"'{stmt.Target}: {stmt.Annotation}' has no size. A list field is a "
                        + $"fixed array, so its length comes from the literal: write "
                        + $"`{stmt.Target}: {stmt.Annotation} = [0, 0, 0]`, or give the length "
                        + $"outright with `{stmt.Target}: {memSz}[N] = [...]`.",
                        stmt.Value);
                memCount = memLit.Elements.Count;
            }
            else
            {
                memCount = ResolveArraySizeExpr(memSz);
                memElem = DataTypeExtensions.StringToDataType(memHead);
            }

            // `self.cells: uint8[W*H] = [[v]*W for _ in range(H)]` -- a grid field
            // with the flat size written down; the comprehension's W*H must
            // equal N. Without this check the value silently initialised all-zero.
            if (stmt.Value is ListCompExpr memGridComp && IsGridComprehension(memGridComp))
            {
                var (mgw, mgh) = GridDimsOf(memGridComp, stmt.Value);
                if (mgw * mgh != memCount)
                    throw UserError(
                        $"the grid comprehension is {mgw}x{mgh} = {mgw * mgh} elements but " +
                        $"'{stmt.Target}' is declared {stmt.Annotation} = {memCount} -- they must agree",
                        stmt.Value);
                EmitMemberGridInit(new MemberAccessExpr(new VariableExpr(objName), member),
                    memGridComp, memElem);
                return;
            }
            if (stmt.Value is ListCompExpr)
                throw UserError(
                    $"the comprehension for '{stmt.Target}' is not a grid shape -- it must be " +
                    "[[v] * W for _ in range(H)] or [bytearray(W) for _ in range(H)]; a list " +
                    "field's other forms need a literal: `self.f: T[N] = [v0, v1, ...]`",
                    stmt.Value);

            // Zero-initialise (a NeoPixel strip starts all-off), or apply a
            // literal list initialiser when one is supplied.
            var memInit = new List<int>(Enumerable.Repeat(0, memCount));
            if (stmt.Value is ListExpr mle)
                for (int k = 0; k < Math.Min(memCount, mle.Elements.Count); k++)
                    if (TryEvalElemConst(mle.Elements[k], out int mv)) memInit[k] = mv;

            EmitMemberArrayInit(new VariableExpr(objName), member, memElem, memCount, memInit, stmt.Target);
            return;
        }

        // const[uint8[N]] annotation → flash (PROGMEM) array.
        if (stmt.Annotation.StartsWith("const[") && stmt.Annotation.EndsWith("]"))
        {
            string constInner = stmt.Annotation.Substring(6, stmt.Annotation.Length - 7);
            int ciB = constInner.IndexOf('[');
            int ciC = constInner.LastIndexOf(']');
            if (ciB != -1 && ciC == constInner.Length - 1 && ciC > ciB + 1)
            {
                string ciNum = constInner.Substring(ciB + 1, ciC - ciB - 1);
                if (!string.IsNullOrEmpty(ciNum) && ciNum.All(char.IsDigit))
                {
                    int count = int.Parse(ciNum);
                    DataType elemDt = DataTypeExtensions.StringToDataType(constInner.Substring(0, ciB));
                    if (elemDt == DataType.UINT8)
                    {
                        string qualified = string.IsNullOrEmpty(currentFunction)
                            ? stmt.Target
                            : currentFunction + "." + stmt.Target;
                        // Synthesized main: fall back to the module-level name registered by ScanGlobals.
                        if (!flashArrays.Contains(qualified)
                            && ArrayKey(stmt.Target) is { } replayFlash && flashArrays.Contains(replayFlash))
                            qualified = replayFlash;
                        arraySizes[qualified] = count;
                        bufferLogicalLen[qualified] = count;
                        arrayElemTypes[qualified] = elemDt;
                        variableTypes[qualified] = elemDt;
                        flashArrays.Add(qualified);

                        var bytes = new List<int>(Enumerable.Repeat(0, count));
                        // Not only a literal list: `[0]*256 + [11,22] + [...]` and
                        // `range(N)` are compile-time sequences too, and leaving them
                        // out emitted a correctly-SIZED table of zeros -- the table
                        // length was right and every read came back 0.
                        var constElems = stmt.Value != null
                            ? TryConstElementSequence(stmt.Value) : null;
                        if (constElems != null)
                        {
                            for (int k = 0; k < Math.Min(count, constElems.Count); k++)
                                if (TryEvalElemConst(constElems[k], out int v)) bytes[k] = v;
                        }
                        Emit(new FlashData(qualified, bytes));
                        return;
                    }
                }
            }
        }

        if (stmt.Annotation == "bytearray")
        {
            int count = 0;
            // The same as the VarDecl path above: the argument that failed to give a size.
            Expression? annSizeSource = null;
            var initVals = new List<int>();
            // The element EXPRESSIONS of a list form, for the same reason as the VarDecl
            // path above: a run-time element is stored by evaluating it, not as a zero.
            List<Expression>? initElems = null;

            if (stmt.Value != null && stmt.Value is CallExpr call && call.Callee is VariableExpr callee &&
                callee.Name == "bytearray" && call.Args.Count > 0)
            {
                var arg0 = call.Args[0];
                annSizeSource = arg0;
                if (arg0 is ListExpr le)
                {
                    count = le.Elements.Count;
                    initElems = le.Elements;
                    foreach (var e in le.Elements) initVals.Add(TryEvalElemConst(e, out int v) ? v : 0);
                }
                // Integer literal or any compile-time constant (bytearray(WINDOW)).
                else if (TryEvalElemConst(arg0, out int constN))
                {
                    count = constN;
                    initVals.AddRange(Enumerable.Repeat(0, count));
                }
            }
            // `x: bytes = bytes([...])` / `bytes(N)`: the annotation already normalizes to
            // "bytearray" (AnnotationText), so this is the same shape one call spelling later.
            else if (stmt.Value is CallExpr bCall && bCall.Callee is VariableExpr bCallee &&
                bCallee.Name == "bytes" && TryBytesLiteralElements(bCall) is { } bElems)
            {
                annSizeSource = bCall.Args.Count > 0 ? bCall.Args[0] : bCall;
                count = bElems.Count;
                if (bCall.Args.Count > 0 && bCall.Args[0] is ListExpr) initElems = bElems;
                foreach (var e in bElems) initVals.Add(TryEvalElemConst(e, out int v) ? v : 0);
            }

            if (count <= 0)
                throw UserError("bytearray: could not determine buffer size from initializer.",
                                annSizeSource);
            string qualified = string.IsNullOrEmpty(currentInlinePrefix)
                ? (string.IsNullOrEmpty(currentFunction)
                    ? stmt.Target
                    : currentFunction + "." + stmt.Target)
                : currentInlinePrefix + stmt.Target;
            // Synthesized main: fall back to the module-level name registered by ScanGlobals.
            // Only where the module level is being REPLAYED, which is the entry point and a
            // module's synthesized __module_init. It used to fire in ANY function, so a
            // function's own local array overwrote a module-level array of the same name under
            // the shared bare key. A local declaration is a NEW binding that shadows; it is not
            // the module-level one being lowered again.
            //
            // What it cost, and the name makes it likely rather than exotic: the AVR UART HAL
            // declares `buf: uint8[32]` inside uart_write_fmt, so a user's module-level
            // `buf: uint8[300]` had its size replaced by 32. A store from a third function then
            // carried count 32, took the narrow 8-bit index path, and every write past index 255
            // wrapped into the low bytes. Measured: writing 99 at index 257 and reading it back
            // printed 0, on a clean build with no diagnostic. Renaming the array to a name the
            // stdlib does not use made it correct, which is what pinned it to the collision.
            bool replayingModuleLevel = (currentFunction == "main"
                || currentFunction.EndsWith("___module_init", StringComparison.Ordinal))
                && string.IsNullOrEmpty(currentInlinePrefix);
            if (replayingModuleLevel
                && !arraySizes.ContainsKey(qualified) && ArrayKey(stmt.Target) is { } replayKey)
                qualified = replayKey;
            // An inlined expansion is never the module-init replay this flag names
            // (the flag above predates the distinction and skips the prefix check);
            // inside one the declaration is a fresh local buffer each expansion.
            int grown = KeepGrownArraySize(qualified, count,
                replayingModuleLevel && string.IsNullOrEmpty(currentInlinePrefix));
            arrayElemTypes[qualified] = DataType.UINT8;
            variableTypes[qualified] = DataType.UINT8;
            arraysWithVariableIndex.Add(qualified);

            for (int k = 0; k < count; ++k)
            {
                Val initVal = initElems != null && !TryEvalElemConst(initElems[k], out _)
                    ? VisitExpression(initElems[k])
                    : new Constant(initVals[k]);
                Emit(new ArrayStore(qualified, new Constant(k), initVal, DataType.UINT8, grown));
            }
            return;
        }

        // list[T] annotation → heap-allocated GC list
        if (stmt.Annotation.StartsWith("list[") && stmt.Annotation.EndsWith("]")) { EmitListAnnAssign(stmt); return; }

        int bracket = stmt.Annotation.IndexOf('[');
        int close = stmt.Annotation.LastIndexOf(']');
        if (bracket != -1 && close != -1 && close == stmt.Annotation.Length - 1 && close > bracket + 1
            && EmitFixedArrayAnnAssign(stmt, bracket, close)) return;

        DataType type = DataType.UINT8;
        bool isPtrAnnotation = stmt.Annotation.StartsWith("ptr[") && stmt.Annotation.EndsWith("]");
        DataType ptrElemType = DataType.UINT8;
        if (isPtrAnnotation)
        {
            string inner = stmt.Annotation.Substring(4, stmt.Annotation.Length - 5);
            ptrElemType = DataTypeExtensions.StringToDataType(inner);
        }

        if (stmt.Annotation.Contains("ptr[uint16]")) type = DataType.UINT16;
        else if (stmt.Annotation.Contains("ptr[uint32]")) type = DataType.UINT16; // ptr var holds a 16-bit address on AVR
        else if (stmt.Annotation.Contains("uint16")) type = DataType.UINT16;
        else if (stmt.Annotation.Contains("uint32")) type = DataType.UINT32;
        else if (stmt.Annotation == "Callable") type = DataType.FUNCREF;
        // `x: float = 0.25` at module level. The chain above has no float arm, so the name kept
        // the uint8 default, the store folded the literal to an integer and the read came back
        // 0.0 (#379). The unannotated spelling is answered by the scanned width below; the
        // annotated one names its width here and was the one nothing read.
        else if (stmt.Annotation is "float" or "const[float]") type = DataType.FLOAT;

        // A bare `const` (no explicit width) infers its width from the value's
        // magnitude, so a 16/32-bit compile-time constant (e.g. a PWM TOP =
        // clk/freq) is not silently truncated to uint8.
        if (stmt.Annotation == "const" && stmt.Value != null)
        {
            try
            {
                int cv = EvaluateConstantExpr(stmt.Value);
                if (cv < 0) type = cv < short.MinValue ? DataType.INT32 : DataType.INT16;
                else if (cv > 0xFFFF) type = DataType.UINT32;
                else if (cv > 0xFF) type = DataType.UINT16;
            }
            catch { /* non-constant initializer: keep the uint8 default */ }
        }

        // RFC 0009 phase 3: a `Union[...]` local's slot is the widest member.
        if (stmt.UnionMembers != null)
            type = UnionPayloadType(stmt.UnionMembers);

        // An unannotated module-level binding reaches here as an AnnAssign with an EMPTY
        // annotation (the module-init pass rewrites the VarDecl that way), and the uint8
        // default above is what truncated it: `b = 5` then `b = 300` stored 44. Take the width
        // the global scan computed from every literal assigned to the name.
        if (string.IsNullOrEmpty(stmt.Annotation)
            && mutableGlobals.TryGetValue(currentModulePrefix + stmt.Target, out var scannedWidth)
            && scannedWidth != DataType.UNKNOWN)
            type = scannedWidth;

        string qualified2 = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + stmt.Target
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + stmt.Target : stmt.Target);
        // When processing a top-level AnnAssign inside a synthesized (or explicit) main() body,
        // the variable may already be registered as a module-level mutable global by ScanGlobals.
        // Use the global name so we emit an initializer for the global rather than creating a
        // shadowing function-local variable.
        if (!string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix))
        {
            string mutableGlobalKey = currentModulePrefix + stmt.Target;
            if (mutableGlobals.ContainsKey(mutableGlobalKey) && !IsUserMainLocal(stmt.Target))
                qualified2 = mutableGlobalKey;
        }
        // A str global another function rebinds keeps its interned id at run time. As a uint8
        // the id (>= 256) was truncated at the store, so the module init wrote a flat zero and
        // the declared text was not anywhere in the firmware.
        if (stmt.Annotation == "str" && stmt.Value is StringLiteral
            && multiStrCandidates.ContainsKey(qualified2))
            type = DataType.UINT16;

        variableTypes[qualified2] = type;
        if (stmt.UnionMembers != null)
        {
            optionalMembersByName[qualified2] = stmt.UnionMembers;
            unionNameDeclared.Add(qualified2);
        }

        if (stmt.Annotation == "str" && stmt.Value is StringLiteral sl2
            && !multiStrVariables.ContainsKey(qualified2))
            strConstantVariables[qualified2] = sl2.Value;

        if (stmt.Value != null)
        {
            // A union-typed declaration reads its initializer as a tag CARRY: `x:
            // Union[int, float] = r` takes r's whole value, tag byte included.
            Val rhs = stmt.UnionMembers != null ? EvalOptionalCarry(stmt.Value) : VisitExpression(stmt.Value);

            // A declaration binds the name afresh, so it drops whichever of the two pointer
            // shapes an earlier binding of the same key left behind. The key repeats: every
            // expansion of one @inline at one depth spells its locals the same, and a stale
            // runtime-pointer mark made `p: ptr[uint8] = ptr(0x0610)` store THROUGH the byte
            // at 0x0610 instead of into it.
            if (isPtrAnnotation)
            {
                constantAddressVariables.Remove(qualified2);
                runtimePtrVars.Remove(qualified2);
            }

            // For ptr[T] = ptr(constant), register the constant address and element type;
            // do not emit a Copy (the "variable" is a compile-time address constant).
            if (isPtrAnnotation && rhs is MemoryAddress ptrAddr)
            {
                constantAddressVariables[qualified2] = ptrAddr.Address;
                variableTypes[qualified2] = ptrElemType;
                return;
            }

            // ptr[T] = <runtime address> (e.g. ptr(BASE + x) with a non-constant offset):
            // the variable holds a runtime address whose width is the chip's native
            // pointer size (16-bit on AVR, 32-bit on Cortex-M / RISC-V). Using UINT16
            // unconditionally truncated 32-bit MMIO addresses on RP2040/RP2350. Record
            // it as a runtime pointer so a later `.value` read/write/aug-assign lowers
            // to Load/StoreIndirect.
            if (isPtrAnnotation)
            {
                DataType ptrAddrType = DataTypeExtensions.PointerWidth >= 4 ? DataType.UINT32 : DataType.UINT16;
                Emit(new Copy(rhs, new Variable(qualified2, ptrAddrType)));
                variableTypes[qualified2] = ptrAddrType;
                runtimePtrVars[qualified2] = ptrElemType;
                return;
            }

            if (rhs is MemoryAddress addr) rhs = addr with { Type = type };
            Variable annTgt = new Variable(qualified2, type);
            if (stmt.UnionMembers != null)
                annTgt = (Variable)UnionPayloadStoreTarget(annTgt, rhs, stmt.Value);
            // `x: Union[..., None] = None` writes no payload -- only the tag.
            if (rhs is not NoneVal)
                Emit(new Copy(rhs, annTgt));
            if (stmt.UnionMembers != null)
                EmitOptionalTagWrite(new Variable(qualified2, type), stmt.Value, rhs);

            // Positive proof for NameIsScalarAtThisSite (Call.cs), same as the plain
            // (unannotated) assignment above: `one: uint8 = buf[0]` is a direct element
            // subscript, or any other shape ExpressionIsProvenScalarElement proves.
            if (ExpressionIsProvenScalarElement(stmt.Value))
                provenScalarElements.Add(qualified2);
            else provenScalarElements.Remove(qualified2);

            // Propagate string constant from rhs to the declared variable so that
            // downstream match/case DCE (e.g. select_port) can fold it.
            // Handles:  pin_name: str = _arduino_pin_name(13)
            if (stmt.Annotation == "str" && !strConstantVariables.ContainsKey(qualified2)
                && !multiStrVariables.ContainsKey(qualified2))
            {
                string? sv = rhs is Temporary tRhs ? ResolveStrConstant(tRhs.Name)
                           : rhs is Variable  vRhs ? ResolveStrConstant(vRhs.Name)
                           : null;
                if (sv == null && rhs is Constant cRhs && stringIdToStr.TryGetValue(cRhs.Value, out var cs))
                    sv = cs;
                if (sv != null) strConstantVariables[qualified2] = sv;
            }
        }
    }

    // list[T] annotation -> a heap-allocated GC list (bounded bump allocator).
    private void EmitListAnnAssign(AnnAssign stmt)
    {
        string elemTypeName = stmt.Annotation.Substring(5, stmt.Annotation.Length - 6);
        DataType elemDt = ListElemDataType(elemTypeName);
        // RFC 0015: the pair stride is fixed here, before any store emits --
        // a `list[bytearray]` element is pointer+len, four bytes, the same
        // answer EmitListAppend and a `-> list[T]` reader reach.
        bool declCarriesPair = ListElemTypeCarriesPair(elemTypeName);
        if (declCarriesPair) elemDt = DataType.UINT16;
        int elemSize = declCarriesPair ? 4 : elemDt.SizeOf();

        // `rows: list[list[T]] = [[0]*W] * H`: the same aliased-row hazard the unannotated
        // `g = [[0]*W] * H` path already refuses, with the same clear diagnostic -- caught
        // here, before the Mul-repeat branch below would otherwise either hand it to
        // TryExpandRepeatedList/TryEmitRuntimeListRepeat (which has no per-element copy to
        // offer a GC_REF element and would have to decline or alias) or, worse, let a failed
        // type inference on the inner literal slip past that decline and reach the generic
        // "a bytes or list literal has no value in this position" refusal instead.
        if (stmt.Value != null && IsAliasedRowRepeat(stmt.Value))
            throw AliasedRowRepeatError(stmt);

        // A growable list is heap-allocated, needing a collector. Said at the declaration,
        // with the program's own words: the phase that used to catch this ran much later
        // and answered in terms of GC_REF and gc_alloc, which mean nothing from the
        // program's side, without naming the variable or the line. A fixed array is the
        // shape that works everywhere else, and it is what the reader wanted here anyway.
        string arch = deviceConfig?.Arch ?? "";
        if (arch != "avr" && arch != "arm" && arch != "riscv" && arch != "")
        {
            int knownSize = stmt.Value is ListExpr initList ? initList.Elements.Count : 0;
            string sizeShown = knownSize > 0 ? knownSize.ToString() : "N";
            throw UserError(
                $"'{stmt.Target}: {stmt.Annotation}' needs a growable list, which is "
                + $"heap-allocated and only implemented on AVR, ARM and RISC-V (this target is "
                + $"{arch}). Use a fixed array instead: "
                + $"`{stmt.Target}: {elemTypeName}[{sizeShown}] = [...]`");
        }

        string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + stmt.Target
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + stmt.Target : stmt.Target);

        // A module-level list is a GLOBAL, and every other path that names it spells it
        // bare (`xs`), the way `seed: uint16` is `seed` and never `main.seed`:
        // ResolveBinding, groot/gunroot, gc_list_fixup, `xs[i]` reads. Filing the
        // declaration under `main.xs` grew a second slot -- the pointer lived there
        // while appends and reads used `xs`, so `xs[i]` always read an empty list.
        // This is the same global-name rule the scalar AnnAssign path applies above.
        // Only for a name this scope declares global (module level declares all of its own):
        // a function's local list that merely shares a module global's name is a local, and
        // filing it under the global made `v = g()` at module level and g's own `v` one slot.
        if (!string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix)
            && (currentFunction == "main" || currentFunctionGlobals.Contains(stmt.Target)))
        {
            string listGlobalKey = currentModulePrefix + stmt.Target;
            if (mutableGlobals.ContainsKey(listGlobalKey))
            {
                qualified = listGlobalKey;
                // The global table sizes the slot from this type: the scan filed
                // `xs` as UNKNOWN (1 byte) under its `list[...]` annotation, so the
                // next global's storage began inside the pointer. Its init store
                // overwrote the pointer's high byte and the next append read a
                // wild address. GC_REF is the only honest size for a heap list.
                mutableGlobals[listGlobalKey] = DataType.GC_REF;
            }
        }

        listVarElemTypes[qualified] = elemDt;
        variableTypes[qualified] = DataType.GC_REF;
        // A declared `list[SomeSingleFieldClass]` tags its elements the way an
        // append of the constructor would -- `xs[i].field` dispatches instead
        // of reading an untagged number.
        if (QualifiedClassKey(elemTypeName) is { } declElemCls
            && classFieldLayout.TryGetValue(declElemCls, out var declElemLay)
            && declElemLay.Count == 1)
            listVarElemClass[qualified] = declElemCls;
        // RFC 0015: a declared buffer element type -- `list[bytearray]`, or a
        // `list[Addr]` whose one field is a buffer -- fixes the element stride
        // at declaration: pointer+len, four bytes. Every append, index store,
        // and a `-> list[T]` call site derives the same width from the same
        // text, so the storage agrees without consulting lowering order.
        if (ListElemTypeCarriesPair(elemTypeName))
            listElemRuntimeBufPair.Add(qualified);
        // list[list[T]]: the elements are pointers to inner lists. Record the
        // INNER element type so `bins[b][0]`, `for kb in bins`, and nested
        // stores can resolve T on the GC_REF a subscript/iteration yields.
        if (elemTypeName.StartsWith("list[") && elemTypeName.EndsWith("]"))
            listInnerElemTypes[qualified] = DataTypeExtensions.StringToDataType(
                elemTypeName.Substring(5, elemTypeName.Length - 6));

        if (stmt.Value != null)
        {
            int capacity = 8;
            List<Val>? initElements = null;
            List<Val?>? initElemLens = null;

            if (stmt.Value is CallExpr listCall && listCall.Callee is VariableExpr calleeV &&
                calleeV.Name == "list")
            {
                if (listCall.Args.Count == 0)
                {
                    // `list()`: an explicit empty list -- keeps the 8-element default
                    // capacity below, same as PyMCU-listrepeat probe 084 already pins.
                }
                else if (listCall.Args.Count == 1 && listCall.Args[0] is IntegerLiteral capLit)
                {
                    capacity = capLit.Value;
                }
                else
                {
                    // `list(other)` / `list(struct.unpack(...))` / `list(range(...))`:
                    // none of these are the capacity constructor -- each already lowers
                    // correctly through the generic expression path (EmitListCopyCtor and
                    // friends). The branch above matched on the callee name alone, so
                    // anything but a literal int argument (or no argument) reached here
                    // with the real argument never evaluated, silently keeping the
                    // 8-element default.
                    Emit(new Copy(VisitExpression(stmt.Value), new Variable(qualified, DataType.GC_REF)));
                    return;
                }
            }
            else if (stmt.Value is ListExpr le)
            {
                initElemLens = new List<Val?>();
                initElements = MaterializeListAnnElements(le.Elements, qualified, stmt.Target, initElemLens);
                if (le.Elements.Count > capacity) capacity = le.Elements.Count;
            }
            else if (stmt.Value is BinaryExpr { Op: Frontend.BinaryOp.Mul } repMul)
            {
                // `[x] * n`: the same compile-time-first / runtime-fallback split the
                // unannotated `xs = [x] * n` assignment already uses (TryExpandRepeatedList,
                // then TryEmitRuntimeListRepeat). Before this, neither ran here at all: the
                // switch above matched nothing, so the repeat was dropped in silence and the
                // declaration kept its 8-element default regardless of what `n` asked for.
                if (TryExpandRepeatedList(repMul, out var repElems))
                {
                    initElements = MaterializeListAnnElements(repElems, qualified, stmt.Target);
                    if (repElems.Count > capacity) capacity = repElems.Count;
                }
                else if (TryEmitRuntimeListRepeat(repMul) is { } repRes)
                {
                    Emit(new Copy(repRes, new Variable(qualified, DataType.GC_REF)));
                    return;
                }
                else
                    throw UserError(
                        $"'{stmt.Target}: {stmt.Annotation}' = <expr> * <count>: only a "
                        + "single-element list repeated a count works ([x] * n); this shape "
                        + "is not that.", stmt.Value);
            }
            else if (stmt.Value is ListCompExpr lcAnn)
            {
                // Same split as the repeat above: a compile-time-constant iterable unrolls
                // into a literal (ExpandCtListComp); a runtime one fills a fresh heap list
                // (TryEmitRuntimeListComp). Previously this case matched nothing either, so
                // the comprehension's elements -- and any side effect they had -- never ran.
                if (ExpandCtListComp(lcAnn) is { } compElemExprs)
                {
                    initElements = MaterializeListAnnElements(compElemExprs, qualified, stmt.Target);
                    if (compElemExprs.Count > capacity) capacity = compElemExprs.Count;
                }
                else if (TryEmitRuntimeListComp(lcAnn) is { } compRes)
                {
                    Emit(new Copy(compRes, new Variable(qualified, DataType.GC_REF)));
                    return;
                }
                else
                    throw UserError(
                        $"'{stmt.Target}: {stmt.Annotation}' comprehension needs either a "
                        + "compile-time-constant iterable to unroll, or a plain `for x in "
                        + "<runtime list>` shape with no filter to build at run time.",
                        stmt.Value);
            }
            else
            {
                // Anything else that can hold a heap list: a plain alias
                // (`xs: list[T] = other`), a function call that returns one
                // (`xs: list[T] = make()`), `a + b` (concat), `a[i:j]` (slice), a
                // list[list[T]] element read (`row: list[T] = grid[i]`), a ternary
                // between two lists -- each already lowers correctly through the
                // generic expression path. None of these shapes matched anything
                // above either, so the RHS was never evaluated at all and the
                // declaration silently kept its 8-element empty default.
                Emit(new Copy(VisitExpression(stmt.Value), new Variable(qualified, DataType.GC_REF)));
                return;
            }

            int allocSize = 2 + capacity * elemSize;
            Temporary tmpPtr = MakeTemp(DataType.GC_REF);
            // A list[list[T]]'s payload is an array of inner-list pointers: the
            // object must carry the ref-bearing flag or the collector neither
            // marks the inner lists nor fixes the slots when they move.
            Emit(new GcAlloc(new Constant(allocSize), tmpPtr, elemDt == DataType.GC_REF));

            // gc_alloc returns 0 on OOM; the header/element stores below write through the
            // pointer unchecked, so a null result would land count/capacity (and, for a
            // non-empty literal, the first elements) at address 0x0000 -- the register
            // file (R0/R1) on AVR, SPH included. Every other GcAlloc call site in this
            // generator already checks this; this one (an annotated `list[T] = [...]`
            // declaration, including list[list[T]]) and the bare `x = []` one above
            // (promotedEmptyLists) did not.
            Val tmpPtrU16Chk = tmpPtr with { Type = DataType.UINT16 };
            Temporary tmpAllocOk = MakeTemp(DataType.UINT8);
            Emit(new Binary(BinaryOp.NotEqual, tmpPtrU16Chk, new Constant(0), tmpAllocOk));
            string tmpAllocOkLabel = MakeLabel();
            Emit(new JumpIfNotZero(tmpAllocOk, tmpAllocOkLabel));
            EmitRuntimeRaise("MemoryError", "list literal out of memory");
            Emit(new Label(tmpAllocOkLabel));

            int initCount = initElements?.Count ?? 0;
            EmitListStore(tmpPtr, 0, new Constant(initCount));
            EmitListStore(tmpPtr, 1, new Constant(capacity));

            if (initElements != null)
            {
                for (int k = 0; k < initElements.Count; k++)
                {
                    Val ev = initElements[k];
                    // The stored element is the pair's pointer half, marshaled
                    // the way EmitListAppend's is: an arena offset becomes the
                    // absolute `_arena + off` address it points at.
                    if (declCarriesPair && BufferPtrOfVal(ev) is { } initPairPtr)
                        ev = MarshalPairPtr(initPairPtr);
                    EmitListStore(tmpPtr, 2 + k * elemSize, ev, elemDt);
                    if (declCarriesPair)
                    {
                        Val? evLen = initElemLens?[k] ?? BufferLenOfVal(ev);
                        if (evLen == null)
                            throw UserError(
                                $"a buffer element of '{stmt.Target}' has no length to " +
                                "store beside its pointer", stmt.Value);
                        Temporary initLenAddr = MakeTemp(DataType.UINT16);
                        Emit(new Binary(BinaryOp.Add, tmpPtr with { Type = DataType.UINT16 },
                            new Constant(2 + k * elemSize + 2), initLenAddr));
                        Emit(new StoreIndirect(evLen, initLenAddr, DataType.UINT16));
                    }
                }
            }

            Emit(new Copy(tmpPtr, new Variable(qualified, DataType.GC_REF)));
        }

        return;
    }

    /// <summary>
    /// Evaluates a heap list declaration's element expressions into stored values, shared by
    /// EmitListAnnAssign's literal, repeat and comprehension forms. A nested literal/tuple
    /// element (`bins: list[list[uint16]] = [[p, 0]]`) has no value position of its own --
    /// materialize it into its own heap object so the outer payload stores a real pointer.
    /// </summary>
    private List<Val> MaterializeListAnnElements(IReadOnlyList<Expression> elements, string qualified,
        string targetName, List<Val?>? lens = null)
    {
        var result = new List<Val>(elements.Count);
        listInnerElemTypes.TryGetValue(qualified, out var declaredInner);
        foreach (var e in elements)
        {
            Val ev = e is ListExpr innerLit
                ? MaterializeSequenceLiteral(innerLit.Elements,
                    declaredInner == DataType.UNKNOWN ? null : declaredInner, e)
                : e is TupleExpr innerTup
                ? MaterializeSequenceLiteral(innerTup.Elements,
                    declaredInner == DataType.UNKNOWN ? null : declaredInner, e)
                : VisitExpression(e);
            RefuseInstanceElementValue(e, $"an element of '{targetName}'", ev);
            result.Add(ev);
            lens?.Add(BufferLenOfExpr(e));
        }
        return result;
    }

    // Fixed-size array annotation `T[N]` (incl. Class[N] slot arrays and Callable[N]):
    // register sizes/types and emit element initializers. Returns true when handled;
    // false to fall through (e.g. a ptr[...] annotation handled by the scalar path).
    // Evaluate a list-literal initializer element to a constant int, handling negatives
    // (`-1` is UnaryExpr(Negate), not an IntegerLiteral) and constant expressions — not just a
    // bare IntegerLiteral. Returns false if it is not a compile-time constant (left as 0).
    private bool TryEvalElemConst(Expression e, out int value)
    {
        try { value = EvaluateConstantExpr(e); return true; }
        catch { value = 0; return false; }
    }

    /// <summary>
    /// `bytes([a, b, ...])` and `bytes(N)` with a compile-time N as a fixed sequence of byte
    /// values -- the same shape `bytearray(...)` already produces, since a `bytes` PARAMETER
    /// is already read as that same buffer (AnnotationText, #365, #431). Returns null for anything
    /// that is not a one-argument `bytes(...)` call, or is `bytes(other_buffer)` copying an
    /// existing buffer (out of scope here; left untouched for whatever the callee does with a
    /// call it does not itself recognise).
    ///
    /// A `bytes(n)` with a run-time `n` is refused HERE rather than returned as null: every
    /// caller of this method has already committed to treating the argument as a fixed-size
    /// buffer, so the one useful answer is which type DOES take a run-time size.
    /// </summary>
    private List<Expression>? TryBytesLiteralElements(Expression arg)
    {
        if (arg is not CallExpr { Callee: VariableExpr { Name: "bytes" } } call || call.Args.Count != 1)
            return null;
        Expression a0 = call.Args[0];
        if (a0 is ListExpr le) return le.Elements;
        if (a0 is VariableExpr copyVe && ResolveBufferKey(copyVe) != null) return null;
        if (TryEvalElemConst(a0, out int n))
        {
            if (n < 0) throw UserError("bytes(n): n must not be negative", a0);
            return Enumerable.Repeat((Expression)new IntegerLiteral(0), n).ToList();
        }
        throw UserError(
            "bytes(n) needs a compile-time size for n: a buffer's size is fixed while "
            + "compiling, and there is no allocator to size one at run time. bytearray(n) "
            + "takes the same run-time n and grows it through the arena allocator.",
            a0);
    }

    /// <summary>
    /// array.array's typecode argument, read as the pymcu.types name of the list[T] element
    /// it decides -- B/b, H/h and I/L/i/l are the widths this compiler already has a storage
    /// class for; f (float), d (double) and q/Q (64-bit) are not, and are refused by name
    /// rather than silently narrowed to something the typecode did not ask for.
    /// </summary>
    private string ArrayTypecodeToTypeName(CallExpr call)
    {
        if (call.Args.Count == 0 || call.Args[0] is not StringLiteral tc)
            throw UserError(
                "array.array(typecode, ...): the typecode must be a string literal ('B', 'H', "
                + "'I', 'b', 'h' or 'i'), decided while compiling -- there is no way to size the "
                + "list's elements from one that is only known at run time.",
                call.Args.Count > 0 ? call.Args[0] : call);
        string typeName = tc.Value switch
        {
            "B" => "uint8",
            "b" => "int8",
            "H" => "uint16",
            "h" => "int16",
            "I" or "L" => "uint32",
            "i" or "l" => "int32",
            "f" or "d" or "q" or "Q" =>
                throw UserError(
                    $"array.array(\"{tc.Value}\", ...): PyMCU has no {(tc.Value is "f" or "d" ? "float" : "64-bit integer")} "
                    + "list element -- list[T] stores uint8/int8/uint16/int16/uint32/int32. "
                    + (tc.Value is "f" or "d"
                        ? "Scale the samples into a fixed-point integer width instead."
                        : "Split the value across two uint32 elements instead."),
                    tc),
            _ => throw UserError(
                $"array.array(\"{tc.Value}\", ...): not a typecode array.array understands "
                + "(B, b, H, h, I, L, i or l)",
                tc),
        };
        return typeName;
    }

    // docs/rfcs/0004-arena-allocator.md: `x = bytearray(n)` / `x: bytearray = bytearray(n)`
    // where n did not fold as a compile-time constant. Called where the static-array path
    // has just given up on `sizeSource`; returns false (do nothing -- the caller keeps its
    // original "could not determine buffer size" refusal, unchanged) when sizeSource is not
    // a real candidate at all: null, a bytes literal (`bytearray([...])`), or a value that
    // DID fold, just to something <= 0 (an explicit `bytearray(0)`). Returns true once the
    // declaration has been lowered to an arena allocation, registered under `qualified`
    // exactly like any other module-level uint16 global -- the caller must return without
    // falling through to the static-array registration that follows it.
    //
    // `qualified` becomes the offset variable itself (not a separate name): nothing else
    // uses this name for anything but holding the arena.alloc() result, so there is no
    // second binding to keep in sync. TryResolveArenaBuffer / arenaBufferLenVar (State.cs)
    // are the read side: indexing, len() and this registration all key off the same string.
    private bool TryLowerArenaBytearray(Expression? sizeSource, string qualified, string boundName)
    {
        if (sizeSource == null || sizeSource is ListExpr) return false;
        if (TryEvalElemConst(sizeSource, out _)) return false;

        // The arena itself is an ordinary module-level byte array plus a bump pointer
        // (lib/src/pymcu/arena.py) -- nothing about its lowering is AVR-specific, only
        // this gate was. ARM (rp2040/rp2350, via pymcu-arm-oraclesweep) implements it the
        // same way AVR does: a plain static array needs no backend-specific runtime.
        if (!string.IsNullOrEmpty(deviceConfig.Arch)
            && deviceConfig.Arch != "avr" && deviceConfig.Arch != "arm" && deviceConfig.Arch != "riscv")
            throw UserError(
                $"a runtime-sized bytearray(n) allocates from PyMCU's arena, which is " +
                $"not implemented on this target (target arch: '{deviceConfig.Arch}'). " +
                "Give it a compile-time size (bytearray(N)) instead.", sizeSource);

        // The once rule (RFC 0004 section 2): loopDepth is nonzero inside ANY loop, unrolled
        // or not, and currentFunction is "main" (or ends "___module_init" for a library
        // module) exactly where a statement is module-level code being replayed by the
        // synthesized entry point -- including inside an `@inline __init__` expanding at a
        // module-level construction site, since inlining never reassigns currentFunction
        // (only currentInlinePrefix changes). Anywhere else is a real (non-inlined) function
        // or method, called an unproven number of times, refused unconditionally rather than
        // attempting a call-site-count proof (see the RFC for why that is in scope, not why
        // it is missing).
        if (loopDepth > 0)
            throw UserError(
                "a runtime-sized bytearray(n) here would allocate a new region every time " +
                "this loop runs, and PyMCU's arena never frees. Either give it a " +
                "compile-time size (bytearray(N)), or move the allocation to a module-level " +
                "statement that runs once.", sizeSource);
        bool onceRoot = currentFunction == "main"
            || currentFunction.EndsWith("___module_init", StringComparison.Ordinal);
        if (!onceRoot)
            throw UserError(
                $"a runtime-sized bytearray(n) inside '{currentFunction}' cannot be proven " +
                "to run at most once (PyMCU's arena never frees). Either give it a " +
                "compile-time size (bytearray(N)), or move the construction to a " +
                "module-level statement (or an @inline __init__ reached only through " +
                "inlining from one).", sizeSource);

        string? arenaMod = null;
        foreach (var kv in importedAliases)
            if (kv.Value == "pymcu.arena") { arenaMod = kv.Key; break; }
        if (arenaMod == null)
        {
            // The driver reads this token off stdout and answers it by injecting the
            // allocator import + shim, then running the frontend again (build.py,
            // _compile_frontend). Emitted before the diagnostic so the token is on
            // the stream even though the compile is about to fail.
            Logger.NeedsArena();
            throw UserError(
                "a runtime-sized bytearray(n) needs the pymcu.arena allocator; `pymcu build` " +
                "injects it automatically -- if invoking the compiler by hand, add " +
                "`import pymcu.arena as _pymcu_arena` to the entry file.", sizeSource);
        }

        // `bytearray(src)` where src names a runtime buffer is the COPY constructor --
        // `self._pre = bytearray(self._post)` in adafruit_pixelbuf. The size is the
        // pair's length half, so `len(src)` is handed to alloc and to the copy loop
        // below. The bare expression must never reach alloc: it evaluates to the
        // source's arena OFFSET, and `alloc(offset)` both sizes the new region wrong
        // and copies nothing (the diagnostic this used to trip on the way in).
        // ElemCarriesBufferPair also catches `bytearray(xs[0])`: a heap-list
        // element stored as a pair reads back its absolute pointer, and
        // len(xs[0]) answers the length half -- the copy constructor works for
        // it exactly as for a named arena buffer. (xs itself must never reach
        // ArenaOffsetSource -- its own value is the LIST pointer, not a
        // buffer's offset.)
        bool isCopy = ArenaOffsetSource(sizeSource) != null
            || ElemCarriesBufferPair(sizeSource);
        Expression allocArg = isCopy
            ? new CallExpr(new VariableExpr("len"),
                new List<Expression> { sizeSource }) { Line = sizeSource.Line }
            : sizeSource;

        Val offVal = VisitExpression(new CallExpr(
            new MemberAccessExpr(new VariableExpr(arenaMod), "alloc"),
            new List<Expression> { allocArg }));
        Val lenVal = VisitExpression(allocArg);

        variableTypes[qualified] = DataType.UINT16;
        Emit(new Copy(offVal, new Variable(qualified,
            BoundNameStorageType(qualified, DataType.UINT16))));

        string lenQualified = qualified + "__arena_len";
        variableTypes[lenQualified] = DataType.UINT16;
        Emit(new Copy(lenVal, new Variable(lenQualified,
            BoundNameStorageType(lenQualified, DataType.UINT16))));

        arenaBufferNames.Add(qualified);
        arenaBufferLenVar[qualified] = lenQualified;
        // The import resolved, so this compile can finish -- but it is running against
        // the SHIPPED pymcu.arena (ARENA_SIZE = 0) unless the driver staged its shim,
        // which it only does once it knows the arena is in play. The token is how it
        // knows: on seeing it the driver injects and recompiles (build.py).
        Logger.ArenaUsed();

        if (isCopy)
        {
            // for __bcpyN in range(len(src)): dst[i] = src[i] -- the bound is a
            // run-time length so the loop runs as a counter, and both subscripts
            // lower to arena read8/write8 through the names just registered. The
            // read is staged into a plain local first: a member-access expression
            // handed straight to write8's argument re-resolves inside that inline
            // expansion and loses _arena (PyMCU#415), so the value crosses the call
            // as a name, the shape the write8 path below already takes for fields.
            string cpIdx = "__bcpy" + (arenaFieldTempId++);
            string cpVal = "__bcpyv" + (arenaFieldTempId++);
            var cpBody = new Block { Line = sizeSource.Line };
            cpBody.Statements.Add(new VarDecl(cpVal, "uint8",
                new IndexExpr(sizeSource, new VariableExpr(cpIdx) { Line = sizeSource.Line }))
            { Line = sizeSource.Line });
            cpBody.Statements.Add(new AssignStmt(
                new IndexExpr(new VariableExpr(boundName) { Line = sizeSource.Line },
                    new VariableExpr(cpIdx) { Line = sizeSource.Line }),
                new VariableExpr(cpVal) { Line = sizeSource.Line })
            { Line = sizeSource.Line });
            VisitStatement(new ForStmt(cpIdx, null, allocArg, null, cpBody)
                { Line = sizeSource.Line });
        }
        return true;
    }

    /// <summary>
    /// The operand of a `len(...)` inside a size expression that cannot fold: its argument
    /// is neither a compile-time sequence nor a runtime sequence, so the call has no answer
    /// at either phase -- it is the piece a `self._n * len(self.devs)` size was waiting on.
    /// Null when the expression carries no such call, so a genuinely run-time size still
    /// reaches the arena rather than being mistaken for a compile-time one that failed.
    /// </summary>
    private Expression? UnfoldableLenOperand(Expression e)
    {
        switch (e)
        {
            case BinaryExpr b:
                return UnfoldableLenOperand(b.Left) ?? UnfoldableLenOperand(b.Right);
            case UnaryExpr u:
                return UnfoldableLenOperand(u.Operand);
            case CallExpr { Callee: VariableExpr { Name: "len" }, Args: { Count: 1 } } lc:
                if (TryConstSeqLength(lc.Args[0], out _)) return null;
                if (IsRuntimeSequenceOperand(lc.Args[0])) return null;
                return lc.Args[0];
            case CallExpr c:
                foreach (var a in c.Args) if (UnfoldableLenOperand(a) is { } f) return f;
                return null;
            case IndexExpr ix:
                return UnfoldableLenOperand(ix.Target)
                       ?? (ix.Index != null ? UnfoldableLenOperand(ix.Index) : null);
            case TernaryExpr t:
                return UnfoldableLenOperand(t.Condition)
                       ?? UnfoldableLenOperand(t.TrueVal) ?? UnfoldableLenOperand(t.FalseVal);
            default:
                return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="e"/> names a sequence with real storage -- a fixed array, an
    /// arena buffer, a runtime string, a dict or a set -- whose len() a run-time evaluation
    /// answers. Those are arena-sizable: not the operand a compile-time size was waiting on.
    /// </summary>
    private bool IsRuntimeSequenceOperand(Expression e) => e switch
    {
        VariableExpr ve => TryResolveArenaBuffer(ve.Name, out _)
                           || arraySizes.ContainsKey(ResolveNameKey(ve.Name))
                           || ResolveStrConstant(ve.Name) != null
                           || TryGetDictBinding(ve.Name, out _) || TryGetSetBinding(ve.Name, out _),
        MemberAccessExpr mem => ResolveMemberArrayName(mem) != null
                                || TryResolveArenaBufferField(mem.Object, mem.Member, out _)
                                || TryGetDictFor(mem, out _) || TryGetSetFor(mem, out _),
        _ => false,
    };

    // Membership test only: does `bareName`, resolved the same way arraySizes/bytearrayParams
    // already are (qualified-with-currentFunction, then bare), name an arena-backed
    // bytearray? Used by Expr.cs (index read), here (index write) and Call.cs (len()) to
    // decide whether to intercept at all -- it does not compute a value. Reading the
    // buffer's offset, once this returns true, is a plain variable read of `qualified`
    // through the ordinary path (the offset IS the variable; see TryLowerArenaBytearray),
    // so callers pass the ORIGINAL VariableExpr back into VisitExpression rather than
    // rebuilding one from the string this returns.
    private bool TryResolveArenaBuffer(string bareName, out string qualified)
    {
        string? q1 = !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix + bareName : null;
        if (q1 != null && arenaBufferNames.Contains(q1)) { qualified = q1; return true; }
        string? q2 = !string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + bareName : null;
        if (q2 != null && arenaBufferNames.Contains(q2)) { qualified = q2; return true; }
        // The bare (module-level) spelling is only reachable when the current
        // scope does not bind bareName itself: inside `fill(buf)` the parameter's
        // own binding shadows the module's `buf`, so `buf` there is the argument,
        // never the module's arena name -- the same precedence ResolveNameKey's
        // candidate ladder gives an inner binding. Inside main / a module init
        // the qualified and bare spellings are the same binding (module-level
        // statements ARE the entry point's locals), so no shadow is possible.
        bool moduleScope = currentFunction == "main"
            || (currentFunction?.EndsWith("___module_init", StringComparison.Ordinal) ?? false);
        bool localShadows = q2 != null && q2 != bareName && !moduleScope
            && (variableTypes.ContainsKey(q2) || bytearrayParams.Contains(q2)
                || arraySizes.ContainsKey(q2) || constantVariables.ContainsKey(q2)
                || variableAliases.ContainsKey(q2));
        if (!localShadows && arenaBufferNames.Contains(bareName)) { qualified = bareName; return true; }
        qualified = bareName;
        return false;
    }

    // PyMCU#418: the FIELD form (`self.buf[i]`, `d.buf[i]`) -- a MemberAccessExpr index
    // target, not a bare VariableExpr. Computes the same "<object>_<member>" flattened
    // name EmitMemberAssign's fallback field-write path stores into (and
    // TryLowerArenaBytearray's field-construction hook registers under), rather than
    // reusing TryResolveArenaBuffer's currentFunction/currentInlinePrefix-qualified
    // candidates, which are for a plain local, not an instance field.
    private bool TryResolveArenaBufferField(Expression target, string member, out string flattened)
    {
        flattened = "";
        if (arenaBufferNames.Count == 0) return false;
        if (target is not (VariableExpr or MemberAccessExpr)) return false;
        // A class receiver -- `cls` inside a @classmethod, or a class name itself --
        // holds class attributes, never an instance's arena field. Skipping it matters:
        // `cls` is not a resolvable name, so VisitExpression would throw before the
        // class-dict path in EmitIndexAssign/VisitIndex gets to handle it.
        if (ClassNameOf(target) != null) return false;
        Val objVal = VisitExpression(target);
        string baseName = objVal is Variable v ? v.Name : objVal is Temporary t ? t.Name : "";
        while (!string.IsNullOrEmpty(baseName) && variableAliases.TryGetValue(baseName, out var alias))
            baseName = alias;
        if (string.IsNullOrEmpty(baseName)) return false;
        string candidate = baseName + "_" + member;
        if (!arenaBufferNames.Contains(candidate)) return false;
        flattened = candidate;
        return true;
    }

    // The arena-buffer name a scalar-producing expression draws its offset from:
    // a buffer field, a buffer local, or a ternary whose arms all deliver one.
    // An arm that is statically None (a field `self._pre = None` that a later
    // `is not None` test guards, IsNoneValued's exact remit) is not an arena
    // source itself but cannot deliver a subscriptable value either, so it does
    // not disqualify the pick. An arm that is anything else -- a plain scalar --
    // disqualifies it: `buf = arr if c else 5` indexed later must stay a refusal,
    // not silently read arena bytes when c is false.
    private string? ArenaOffsetSource(Expression e)
    {
        switch (e)
        {
            case MemberAccessExpr m
                when TryResolveArenaBufferField(m.Object, m.Member, out var fq):
                return fq;
            case VariableExpr v when TryResolveArenaBuffer(v.Name, out var vq):
                return vq;
            case TernaryExpr t:
            {
                string? tk = ArenaOffsetSource(t.TrueVal);
                string? fk = ArenaOffsetSource(t.FalseVal);
                if ((tk != null || IsNoneValued(t.TrueVal))
                    && (fk != null || IsNoneValued(t.FalseVal)))
                    return tk ?? fk;
                return null;
            }
            default:
                return null;
        }
    }

    // `buf[-k]` on an arena buffer is `buf[len(buf) - k]`. The element's offset is the
    // buffer's base plus the index, so a negative constant used as it was read and wrote the
    // bytes in FRONT of the buffer -- the tail of whatever was allocated before it -- with no
    // diagnostic. The length is the run-time one len() already answers.
    private Expression ArenaIndex(Expression target, Expression index)
    {
        if (!TryEvalElemConst(index, out int k) || k >= 0) return index;
        return new BinaryExpr(
            new CallExpr(new VariableExpr("len"), new List<Expression> { target }) { Line = index.Line },
            PyMCU.Frontend.BinaryOp.Add, index) { Line = index.Line };
    }

    // The import alias `pymcu.arena` was given in the entry file (`pymcu build` injects
    // `import pymcu.arena as _pymcu_arena` when a runtime-sized bytearray(n) is detected --
    // same mechanism as pymcu.strfmt for f-string values). Null when the module was never
    // imported, which TryLowerArenaBytearray already refuses at the allocation site; a name
    // reaching TryResolveArenaBuffer successfully can therefore trust this is non-null.
    private string ResolveArenaModuleAlias(ASTNode? at)
    {
        foreach (var kv in importedAliases)
            if (kv.Value == "pymcu.arena") return kv.Key;
        throw UserError(
            "an arena-allocated bytearray is indexed here but pymcu.arena is not imported " +
            "-- this should be unreachable (TryLowerArenaBytearray refuses the allocation " +
            "itself first); please report this as a PyMCU bug.", at);
    }

    /// <summary>
    /// The storage key a fixed-size `name: T[N]` declaration binds. Inside an inline
    /// expansion the array is the CALLEE's local, so it files under the expansion prefix
    /// like every other callee-local binding (`x = bytearray(n)`, `x = []`, scalars) --
    /// filing it under `currentFunction` meant the caller's spelling: every expansion of
    /// the same function shared one cell, a `return buf, ...` then aliased that cell
    /// instead of copying home (a, _ = f(1); b, _ = f(2) read the last call's write
    /// twice), and a caller- or module-level name of the same spelling was rewritten.
    /// </summary>
    private string FixedArrayKey(string name) =>
        !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + name
            : (string.IsNullOrEmpty(currentFunction) ? name : currentFunction + "." + name);

    private bool EmitFixedArrayAnnAssign(AnnAssign stmt, int bracket, int close)
    {
        string inner = stmt.Annotation.Substring(bracket + 1, close - bracket - 1);

        // RFC 0001 Model B (Class[N]): array of boxed ZCA instances. Lay out N contiguous
        // slots (count * stride bytes) as a flat SRAM byte array; record the element class
        // and stride so arr[i] = C(..) constructs into element i and arr[i].method() passes
        // the element address as self.
        string elemAnno = stmt.Annotation.Substring(0, bracket);
        // A Class[N] of a multi-field class is an instance (slot) array. The class qualifies via
        // slotClasses (multi-field with an outlined method) OR simply by having >= 2 fields -- a
        // pure-data struct with no methods is never added to slotClasses, but its Class[N] array
        // still needs the contiguous slot layout, else arr[i] falls back to a value-array and a
        // runtime index / field access fails.
        bool elemIsMultiField = slotClasses.Contains(elemAnno)
            || (classFieldLayout.TryGetValue(elemAnno, out var elemLay) && elemLay.Count >= 2);
        if (!string.IsNullOrEmpty(inner) && inner.All(char.IsDigit) && elemIsMultiField)
        {
            int n = int.Parse(inner);
            var layout = classFieldLayout[elemAnno];
            int stride = layout.Sum(f => SlotFieldFootprint(elemAnno, f.Field, f.Type));
            string arrQ = FixedArrayKey(stmt.Target);
            arraySizes[arrQ] = n * stride;
            bufferLogicalLen[arrQ] = n * stride;
            arrayElemTypes[arrQ] = DataType.UINT8;
            variableTypes[arrQ] = DataType.UINT8;
            arraysWithVariableIndex.Add(arrQ);
            moduleSramArrays.Add(arrQ);
            instanceArrayClass[arrQ] = elemAnno;
            instanceArrayStride[arrQ] = stride;
            return true;
        }

        if (!string.IsNullOrEmpty(inner) && inner.All(char.IsDigit))
        {
            int count = int.Parse(inner);
            DataType elemDt = DataTypeExtensions.StringToDataType(stmt.Annotation.Substring(0, bracket));
            string qualified = FixedArrayKey(stmt.Target);
            // Synthesized main: fall back to the module-level name registered by ScanGlobals.
            // Only where the module level is being REPLAYED, which is the entry point and a
            // module's synthesized __module_init. It used to fire in ANY function, so a
            // function's own local array overwrote a module-level array of the same name under
            // the shared bare key. A local declaration is a NEW binding that shadows; it is not
            // the module-level one being lowered again.
            //
            // What it cost, and the name makes it likely rather than exotic: the AVR UART HAL
            // declares `buf: uint8[32]` inside uart_write_fmt, so a user's module-level
            // `buf: uint8[300]` had its size replaced by 32. A store from a third function then
            // carried count 32, took the narrow 8-bit index path, and every write past index 255
            // wrapped into the low bytes. Measured: writing 99 at index 257 and reading it back
            // printed 0, on a clean build with no diagnostic. Renaming the array to a name the
            // stdlib does not use made it correct, which is what pinned it to the collision.
            //
            // An inline expansion is not a module replay: currentFunction still names the
            // CALLER (often "main" at top level), so without the prefix guard a callee's
            // `buf: uint8[N]` walked this fallback and rewrote the module's `buf`.
            bool replayingModuleLevel = string.IsNullOrEmpty(currentInlinePrefix)
                && (currentFunction == "main"
                    || currentFunction.EndsWith("___module_init", StringComparison.Ordinal));
            if (replayingModuleLevel
                && !arraySizes.ContainsKey(qualified) && ArrayKey(stmt.Target) is { } replayKey)
                qualified = replayKey;
            arraySizes[qualified] = count;
            bufferLogicalLen[qualified] = count;
            arrayElemTypes[qualified] = elemDt;
            variableTypes[qualified] = elemDt;

            // Callable[N]: array of function references stored in SRAM.
            if (elemDt == DataType.FUNCREF)
            {
                bool isSramCallable = arraysWithVariableIndex.Contains(qualified) || moduleSramArrays.Contains(qualified);
                if (stmt.Value is ListExpr callableList)
                {
                    for (int k = 0; k < count; ++k)
                    {
                        Val fnVal;
                        if (k < callableList.Elements.Count)
                        {
                            var elem = callableList.Elements[k];
                            if (elem is VariableExpr fnVe)
                                fnVal = new FunctionRef(fnVe.Name);
                            else if (elem is CallExpr funcrefCall
                                     && funcrefCall.Callee is VariableExpr funcrefCallee
                                     && funcrefCallee.Name == "funcref"
                                     && funcrefCall.Args.Count == 1
                                     && funcrefCall.Args[0] is VariableExpr refVe)
                                fnVal = new FunctionRef(refVe.Name);
                            else
                                fnVal = new Constant(0);
                        }
                        else
                        {
                            fnVal = new Constant(0);
                        }

                        if (isSramCallable)
                            Emit(new ArrayStore(qualified, new Constant(k), fnVal, DataType.FUNCREF, count));
                        else
                        {
                            string elemName = qualified + "__" + k;
                            variableTypes[elemName] = DataType.FUNCREF;
                            Emit(new Copy(fnVal, new Variable(elemName, DataType.FUNCREF)));
                        }
                    }
                }
                return true;
            }

            var initVals = new List<int>(Enumerable.Repeat(0, count));
            var runtimeElems = new Dictionary<int, Expression>();
            if (stmt.Value != null)
            {
                if (stmt.Value is ListCompExpr lc)
                {
                    // `g: uint8[W*H] = [[v]*W for _ in range(H)]`: a 2-D grid with
                    // the flat size written down -- the comprehension's W*H must
                    // equal N.
                    if (IsGridComprehension(lc))
                    {
                        var (gw, gh) = GridDimsOf(lc, stmt.Value);
                        if (gw * gh != count)
                            throw UserError(
                                $"the grid comprehension is {gw}x{gh} = {gw * gh} elements " +
                                $"but '{stmt.Target}' is declared {stmt.Annotation} = {count} " +
                                "-- they must agree", stmt.Value);
                        RegisterGrid(qualified, gw, gh, elemDt);
                        EmitGridFill(qualified, lc, gw, gh, elemDt);
                        return true;
                    }
                    VisitListComp(lc, qualified, count, elemDt);
                    return true;
                }

                if (stmt.Value is IndexExpr idxRhs && idxRhs.Index is SliceExpr sl &&
                    idxRhs.Target is VariableExpr srcVe)
                {
                    string srcQ = string.IsNullOrEmpty(currentFunction)
                        ? srcVe.Name
                        : currentFunction + "." + srcVe.Name;
                    // A frame binding the name owns it: an @inline parameter's own key (which
                    // names no array, so the refusal below answers as it does for a program
                    // without a module global of that name), never `main.<name>` or the bare
                    // module array.
                    string? srcFrame = ShadowingFrameKey(srcVe.Name);
                    if (srcFrame != null) srcQ = srcFrame;
                    else if (!arraySizes.ContainsKey(srcQ) && arraySizes.ContainsKey(srcVe.Name)) srcQ = srcVe.Name;
                    if (arraySizes.TryGetValue(srcQ, out int srcSize))
                    {
                        DataType srcEdt = arrayElemTypes[srcQ];
                        int start = sl.Start != null ? EvaluateConstantExpr(sl.Start) : 0;
                        int stop = sl.Stop != null ? EvaluateConstantExpr(sl.Stop) : srcSize;
                        int step = sl.Step != null ? EvaluateConstantExpr(sl.Step) : 1;
                        // The step expression the user wrote, which is the `0` the message is
                        // about. Non-null whenever this fires: an absent step defaults to 1.
                        if (step == 0) throw UserError("Slice step cannot be zero", sl.Step);
                        if (start < 0) start += srcSize;
                        if (stop < 0) stop += srcSize;
                        start = Math.Max(0, Math.Min(start, srcSize));
                        stop = Math.Max(0, Math.Min(stop, srcSize));
                        bool srcSram = arraysWithVariableIndex.Contains(srcQ) || moduleSramArrays.Contains(srcQ);
                        int k = 0;
                        for (int i = start; (step > 0 ? i < stop : i > stop) && k < count; i += step, ++k)
                        {
                            string dstElem = qualified + "__" + k;
                            variableTypes[dstElem] = elemDt;
                            Val srcVal;
                            if (srcSram)
                            {
                                Temporary tmp = MakeTemp(srcEdt);
                                Emit(new ArrayLoad(srcQ, new Constant(i), tmp, srcEdt, srcSize));
                                srcVal = tmp;
                            }
                            else srcVal = new Variable(srcQ + "__" + i, srcEdt);

                            Emit(new Copy(srcVal, new Variable(dstElem, elemDt)));
                        }

                        for (; k < count; ++k)
                        {
                            string dstElem = qualified + "__" + k;
                            variableTypes[dstElem] = elemDt;
                            Emit(new Copy(new Constant(0), new Variable(dstElem, elemDt)));
                        }

                        return true;
                    }

                    // srcVe, the name on the right, is what the message is about: it is the
                    // thing that had to be a named fixed-size array and is not. Safe by the
                    // three-clause rule -- it is a syntactic child of the statement being
                    // lowered (`stmt.Value`), not a name looked up in a resolution table and
                    // not a caller's node read during argument binding.
                    //
                    // Reached by seven programs, the shortest being a scalar local:
                    //     ys: uint8 = 5
                    //     xs: uint8[2] = ys[0:2]
                    // The branch above requires `idxRhs.Target is VariableExpr`, so a slice of
                    // a call result, a bytes literal or a list literal never arrives here at
                    // all. #177 listed those three as the things to try; the guarding condition
                    // rules out all three, and what reaches it is any NAME that is not a known
                    // fixed-size array.
                    throw UserError("Slice initializer target must be a named fixed-size array", srcVe);
                }

                if (stmt.Value is ListExpr le)
                {
                    for (int k = 0; k < Math.Min(count, le.Elements.Count); ++k)
                        if (TryEvalElemConst(le.Elements[k], out int v)) initVals[k] = v;
                    if (!writtenElementNames.Contains(stmt.Target)) arrayLiteralElements[qualified] = le.Elements;
                    listInitialisedArrays.Add(qualified);

                    // An element the folder cannot reduce still has a value at run time.
                    // Only the constants were being stored, so `data: uint8[2] = [a, b]` with
                    // a and b read from registers filled the array with zeros: data[0] and
                    // data[1] both read 0, and sum(data) added nothing.
                    for (int k = 0; k < Math.Min(count, le.Elements.Count); ++k)
                        if (!TryEvalElemConst(le.Elements[k], out _))
                            runtimeElems[k] = le.Elements[k];
                }

                if (stmt.Value is BinaryExpr be && be.Op == Frontend.BinaryOp.Mul && be.Left is ListExpr leRep &&
                    be.Right is IntegerLiteral repeatLit && repeatLit.Value > 0)
                {
                    for (int k = 0; k < count; ++k)
                    {
                        int srcIdx = k % leRep.Elements.Count;
                        if (srcIdx < leRep.Elements.Count && TryEvalElemConst(leRep.Elements[srcIdx], out int v))
                            initVals[k] = v;
                    }
                }
            }

            Val ElemInit(int k) => runtimeElems.TryGetValue(k, out var e)
                ? VisitExpression(e)
                : new Constant(initVals[k]);

            if (arraysWithVariableIndex.Contains(qualified) || moduleSramArrays.Contains(qualified))
            {
                for (int k = 0; k < count; ++k)
                    Emit(new ArrayStore(qualified, new Constant(k), ElemInit(k), elemDt, count));
            }
            else
            {
                for (int k = 0; k < count; ++k)
                {
                    string elemName = qualified + "__" + k;
                    var elemVar = new Variable(elemName, elemDt);
                    variableTypes[elemName] = elemDt;
                    Emit(new Copy(ElemInit(k), elemVar));
                }

                // The all-constant initialiser doubles as a flash table in waiting: a
                // run-time subscript -- including the one the unroll policy's counter
                // loop emits for a wide array -- materialises it through
                // TryMaterialiseConstTable. initVals only holds the real elements when
                // the initialiser was a literal or a literal repeat; anything else left
                // them at zero and must not pretend otherwise.
                bool allInitConst = runtimeElems.Count == 0
                    && stmt.Value is null or ListExpr
                        or BinaryExpr { Op: Frontend.BinaryOp.Mul, Left: ListExpr };
                if (allInitConst)
                    ctArrayConstElements[qualified] = initVals;
            }

            return true;
        }
        return false;
    }

    private void VisitListComp(ListCompExpr lc, string qualifiedName, int count, DataType elemDt)
    {
        int? EvalConst(Expression e)
        {
            if (e is IntegerLiteral il) return il.Value;
            if (e is BooleanLiteral bl) return bl.Value ? 1 : 0;
            if (e is VariableExpr v &&
                constantVariables.TryGetValue(currentInlinePrefix + v.Name, out int cv)) return cv;
            if (e is BinaryExpr be)
            {
                var lv = EvalConst(be.Left);
                var rv = EvalConst(be.Right);
                if (lv == null || rv == null) return null;
                return be.Op switch
                {
                    Frontend.BinaryOp.Add => lv + rv,
                    Frontend.BinaryOp.Sub => lv - rv,
                    Frontend.BinaryOp.Mul => lv * rv,
                    Frontend.BinaryOp.Div => rv != 0 ? lv / rv : null,
                    Frontend.BinaryOp.FloorDiv => rv != 0 ? lv / rv : null,
                    Frontend.BinaryOp.Mod => rv != 0 ? lv % rv : null,
                    Frontend.BinaryOp.Equal => lv == rv ? 1 : 0,
                    Frontend.BinaryOp.NotEqual => lv != rv ? 1 : 0,
                    Frontend.BinaryOp.Less => lv < rv ? 1 : 0,
                    Frontend.BinaryOp.Greater => lv > rv ? 1 : 0,
                    Frontend.BinaryOp.LessEq => lv <= rv ? 1 : 0,
                    Frontend.BinaryOp.GreaterEq => lv >= rv ? 1 : 0,
                    Frontend.BinaryOp.And => (lv != 0 && rv != 0) ? 1 : 0,
                    Frontend.BinaryOp.Or => (lv != 0 || rv != 0) ? 1 : 0,
                    Frontend.BinaryOp.BitAnd => lv & rv,
                    Frontend.BinaryOp.BitOr => lv | rv,
                    Frontend.BinaryOp.BitXor => lv ^ rv,
                    Frontend.BinaryOp.LShift => lv << rv,
                    Frontend.BinaryOp.RShift => lv >> rv,
                    _ => null
                };
            }

            if (e is UnaryExpr ue)
            {
                var val = EvalConst(ue.Operand);
                if (val == null) return null;
                return ue.Op switch
                {
                    Frontend.UnaryOp.Negate => -val,
                    Frontend.UnaryOp.Not => val == 0 ? 1 : 0,
                    Frontend.UnaryOp.BitNot => ~val,
                    _ => null
                };
            }

            return null;
        }

        List<int> CollectIterable(Expression iterExpr)
        {
            var vals = new List<int>();
            if (iterExpr is CallExpr call && call.Callee is VariableExpr cv && cv.Name == "range")
            {
                int start = 0, stop = 0, step = 1;
                if (call.Args.Count == 1)
                {
                    // `range(len(framebuf.buf))`: len of a field array is the
                    // size already recorded. EvalConst does not fold that call.
                    if (TryRepeatCount(call.Args[0], out int stopN))
                        stop = stopN;
                    else
                    {
                        var sv = EvalConst(call.Args[0]);
                        if (sv == null) throw UserError("List comprehension const err", lc);
                        stop = sv.Value;
                    }
                }
                else if (call.Args.Count >= 2)
                {
                    var sv = EvalConst(call.Args[0]);
                    var ev = EvalConst(call.Args[1]);
                    if (sv == null || ev == null) throw UserError("List comprehension const err", lc);
                    start = sv.Value;
                    stop = ev.Value;
                    // The third argument was never read here, so `range(0, 10, 2)` yielded
                    // every value in [0, 10) (PyMCU#287).
                    if (call.Args.Count >= 3)
                    {
                        var stv = EvalConst(call.Args[2]);
                        if (stv == null) throw UserError("List comprehension const err", lc);
                        if (stv.Value == 0) throw UserError("range() step cannot be zero.", call.Args[2]);
                        step = stv.Value;
                    }
                }

                long trips = IRGenerator.RangeTripCount(start, stop, step);
                for (long k = 0; k < trips; k++) vals.Add((int)(start + k * step));
            }
            else if (iterExpr is ListExpr or TupleExpr)
            {
                var elems = iterExpr is ListExpr le ? le.Elements : ((TupleExpr)iterExpr).Elements;
                foreach (var e in elems)
                {
                    var v = EvalConst(e);
                    if (v == null) throw UserError("List comprehension const err", lc);
                    vals.Add(v.Value);
                }
            }
            else if (iterExpr is VariableExpr iterName && ElementsOfNamedSequence(iterName.Name) is { } bound)
            {
                // `[x * 2 for x in base]` where base is a list this function already built.
                // Without this the iterable produced nothing and the comprehension was
                // reported as generating 0 elements for an array of 4.
                foreach (var e in bound)
                {
                    var v = EvalConst(e);
                    if (v == null) throw UserError("List comprehension const err", lc);
                    vals.Add(v.Value);
                }
            }

            return vals;
        }

        var outerVals = CollectIterable(lc.Iterable);
        string outerKey = currentInlinePrefix + lc.VarName;
        string innerKey = string.IsNullOrEmpty(lc.Var2Name) ? "" : currentInlinePrefix + lc.Var2Name;
        bool hasInner = !string.IsNullOrEmpty(lc.Var2Name) && lc.Iterable2 != null;

        var entries = new List<Val>();
        foreach (int oval in outerVals)
        {
            constantVariables[outerKey] = oval;
            if (hasInner)
            {
                var innerVals = CollectIterable(lc.Iterable2!);
                foreach (int ival in innerVals)
                {
                    constantVariables[innerKey] = ival;
                    if (lc.Filter != null)
                    {
                        var fv = EvalConst(lc.Filter);
                        if (fv == null) throw UserError("filter error", lc);
                        if (fv == 0) continue;
                    }

                    entries.Add(VisitExpression(lc.Element));
                }

                constantVariables.Remove(innerKey);
            }
            else
            {
                if (lc.Filter != null)
                {
                    var fv = EvalConst(lc.Filter);
                    if (fv == null) throw UserError("filter error", lc);
                    if (fv == 0) continue;
                }

                entries.Add(VisitExpression(lc.Element));
            }
        }

        constantVariables.Remove(outerKey);

        if (entries.Count != count)
            throw UserError($"List comprehension generated {entries.Count} but array is {count}", lc);
        bool useSram = arraysWithVariableIndex.Contains(qualifiedName) || moduleSramArrays.Contains(qualifiedName);

        for (int k = 0; k < count; ++k)
        {
            if (useSram) Emit(new ArrayStore(qualifiedName, new Constant(k), entries[k], elemDt, count));
            else
            {
                string elemName = qualifiedName + "__" + k;
                variableTypes[elemName] = elemDt;
                Emit(new Copy(entries[k], new Variable(elemName, elemDt)));
                if (entries[k] is Variable srcVar)
                    PropagateCtState(srcVar.Name, elemName);
            }
        }
    }

    /// <summary>
    /// <c>[x] * N</c> / <c>N * [x]</c> as the list of N copies, when N is known while
    /// compiling. Adafruit writes <c>coeffs = [None] * 18</c> and
    /// <c>self._channels = [None] * len(self)</c>: the None is a slot that a later
    /// store fills, and the repeat is the size. None becomes 0, which is what a
    /// numeric array holds and what <c>if not xs[i]</c> reads as empty.
    /// </summary>
    private bool TryExpandRepeatedList(Expression e, out List<Expression> elems)
    {
        elems = new List<Expression>();
        if (e is not BinaryExpr { Op: Frontend.BinaryOp.Mul } be) return false;
        ListExpr? lit = be.Left as ListExpr;
        Expression countExpr = be.Right;
        if (lit == null)
        {
            lit = be.Right as ListExpr;
            countExpr = be.Left;
        }
        if (lit == null || lit.Elements.Count == 0) return false;
        if (!TryRepeatCount(countExpr, out int n) || n <= 0) return false;
        if (n > 1024)
            throw UserError(
                $"'{n}' copies of a list is larger than a fixed array on this target can be. "
                + "The size has to be known while compiling and stay small enough to lay out.",
                countExpr);

        elems.Capacity = n * lit.Elements.Count;
        for (int i = 0; i < n; i++)
        {
            foreach (var el in lit.Elements)
            {
                elems.Add(el is NoneLiteral
                    ? new IntegerLiteral(0) { Line = el.Line, Column = el.Column, Length = el.Length }
                    : el);
            }
        }
        return true;
    }

    /// <summary>
    /// Evaluate an initializer expression to a constant element list for a fixed
    /// sequence: a literal list or tuple, a `[x] * n` repeat, a `a + b` concat of
    /// constant sequences, or `range(...)`. Returns null for anything that is not
    /// compile-time constant, so callers keep their zero-fill / refusal fallback.
    /// </summary>
    private List<Expression>? TryConstElementSequence(Expression e)
    {
        switch (e)
        {
            case ListExpr le: return le.Elements;
            case TupleExpr te: return te.Elements;
            case BinaryExpr { Op: Frontend.BinaryOp.Add } add:
            {
                var l = TryConstElementSequence(add.Left);
                var r = TryConstElementSequence(add.Right);
                if (l == null || r == null) return null;
                var both = new List<Expression>(l.Count + r.Count);
                both.AddRange(l);
                both.AddRange(r);
                return both;
            }
            case BinaryExpr { Op: Frontend.BinaryOp.Mul }:
                return TryExpandRepeatedList(e, out var rep) ? rep : null;
            default:
                return ConstSequenceFromRange(e);
        }
    }

    private bool TryRepeatCount(Expression e, out int n)
    {
        try
        {
            n = EvaluateConstantExpr(e);
            return n > 0;
        }
        catch
        {
            // `len(self)` is a call. EvaluateConstantExpr does not fold it, and
            // EmitLenBuiltin inlines __len__ into a Temporary even when the body is
            // `return 16`. Read that constant off the method AST instead of emitting.
            if (e is CallExpr { Callee: VariableExpr { Name: "len" }, Args.Count: 1 } lenCall
                && TryFoldLenOf(lenCall.Args[0], out n) && n > 0)
                return true;
            n = 0;
            return false;
        }
    }

    /// <summary>
    /// A list comprehension assigned to a field that already names a fixed
    /// array fills that array. <c>framebuf.buf = [fill for i in
    /// range(len(framebuf.buf))]</c> is GS2HMSBFormat.fill: the length is the
    /// buffer already bound, not a new declaration.
    /// </summary>
    private bool TryEmitMemberListComp(MemberAccessExpr target, ListCompExpr lc)
    {
        if (lc.Filter != null || lc.Iterable2 != null) return false;
        if (ComprehensionElementIsInstance(lc)) return false;
        if (ResolveMemberArrayName(target) is not { } flat) return false;
        if (!arraySizes.TryGetValue(flat, out int count) || count <= 0) return false;
        DataType elemDt = arrayElemTypes.TryGetValue(flat, out var dt) ? dt : DataType.UINT8;
        VisitListComp(lc, flat, count, elemDt);
        return true;
    }

    private bool TryFoldLenOf(Expression container, out int n)
    {
        n = 0;
        switch (container)
        {
            case ListExpr le: n = le.Elements.Count; return n > 0;
            case TupleExpr te: n = te.Elements.Count; return n > 0;
            case VariableExpr ve:
                if (TryResolveArrayStorageKey(
                        string.IsNullOrEmpty(currentFunction) ? ve.Name : currentFunction + "." + ve.Name,
                        out var named)
                    && arraySizes.TryGetValue(named, out n) && n > 0)
                    return true;
                if (ArrayKey(ve.Name) is { } fixedModuleKey && arraySizes.TryGetValue(fixedModuleKey, out n) && n > 0) return true;
                if (InstanceClassOfName(ve.Name) is not { } cls) return false;
                if (DunderConstLen(cls) is not { } len || len <= 0) return false;
                n = len;
                return true;
            case MemberAccessExpr mem:
                if (ResolveMemberArrayName(mem) is not { } flat) return false;
                if (!arraySizes.TryGetValue(flat, out n) || n <= 0) return false;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Store a compile-time list of element expressions into an unrolled array bound to
    /// <paramref name="target"/> (slots name__0..name__N-1). ZCA-instance elements are
    /// constructed directly into their slot so instanceClasses[slot] is registered and
    /// for-in / enumerate over the array resolve the element type. Always handles the list.
    /// A name already in <c>arraysWithVariableIndex</c> is SRAM, so a later runtime
    /// subscript stores into the same slots the initialisers wrote.
    /// </summary>
    private bool TryVisitCtListAssign(VariableExpr target, List<Expression> elemExprs,
                                      List<DataType>? elemTypes = null, bool keepTupleMark = false, bool isBytes = false)
    {
        string qualified = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + target.Name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + target.Name : target.Name);
        if (!arraySizes.ContainsKey(qualified) && arraySizes.ContainsKey(target.Name)) qualified = target.Name;

        int count = elemExprs.Count;
        DataType elemDt = elemTypes is { Count: > 0 } ? elemTypes[0] : DataType.UINT8;   // ZCA slots use a placeholder; class travels in instanceClasses.

        // An all-constant literal carries its own element width, and the widest element is what
        // the whole table has to hold. The type was read from element 0 alone, and a constant
        // answers neither Temporary nor Variable, so it fell to the uint8 default and every wide
        // table was stored on its low byte: `DUTIES = [256, 383, 512, ...]` printed 0, 127, 0
        // with no diagnostic, and a PWM duty cycle is a 16-bit number on any part that has one.
        var constElems = new List<int>(count);
        bool allConst = count > 0 && elemTypes == null && elemExprs.All(e => TryEvalElemConst(e, out _));
        if (allConst)
        {
            foreach (var e in elemExprs) { TryEvalElemConst(e, out int cv); constElems.Add(cv); }
            elemDt = WidestElemType(constElems);
        }

        // Visit every element BEFORE any slot is retyped: `xs = [f(x) for x in xs]` rebinds
        // xs, and each element still reads the OLD slots while the new value is computed.
        var visited = new Val?[count];
        var ctorClasses = new string?[count];
        for (int k = 0; k < count; ++k)
        {
            ctorClasses[k] = elemExprs[k] is CallExpr ce ? ResolveCtorClass(ce) : null;
            // `pins = [pcf.get_pin(i) for i in range(8)]`: the element is not a
            // constructor spelling but a call whose body returns an instance. Resolve
            // the class it hands back the way a plain `x = pcf.get_pin(i)` does, so
            // the element slot carries the instance and `for p in pins` keeps it.
            if (ctorClasses[k] == null && elemExprs[k] is CallExpr fc)
            {
                string fcCls = ResolveAssignedCallClass(fc);
                if (!string.IsNullOrEmpty(fcCls)
                    && (inlineFunctions.ContainsKey(fcCls + "___init__")
                        || overloadedFunctions.Contains(fcCls + "___init__")))
                    ctorClasses[k] = fcCls;
            }
            if (ctorClasses[k] == null) visited[k] = VisitExpression(elemExprs[k]);
        }
        if (!allConst && elemTypes == null && count > 0 && visited[0] is { } firstVal)
            elemDt = firstVal switch { Temporary t => t.Type, Variable vv => vv.Type, _ => DataType.UINT8 };

        // Every element is visited now, so the rebind sweep can run without an
        // element read losing the old binding's facts mid-statement (`xs = [xs, 1]`
        // evaluates `xs` against the binding this statement replaces).
        ForgetBindingFacts(target.Name, keepTupleMark: keepTupleMark);

        bool useSram = arraysWithVariableIndex.Contains(qualified) || moduleSramArrays.Contains(qualified);
        // A list the function writes (an element store, a swap, reverse()) no longer holds its literal's
        // elements: every reader has to read the slots, so the literal is not kept as a constant sequence.
        bool writtenList = currentFunctionWrittenLists.Contains(target.Name);

        arraySizes[qualified] = count;
        bufferLogicalLen[qualified] = count;
        arrayElemTypes[qualified] = elemTypes?[0] ?? elemDt;
        variableTypes[qualified] = elemDt;

        for (int k = 0; k < count; ++k)
        {
            DataType slotDt = elemTypes?[k] ?? elemDt;
            if (useSram)
            {
                Val src = ctorClasses[k] != null ? VisitExpression(elemExprs[k])
                    : visited[k] ?? new Constant(0);
                Emit(new ArrayStore(qualified, new Constant(k), src, slotDt, count));
                continue;
            }

            string elemName = qualified + "__" + k;

            // An element that is the NAME of an instance is that instance, not a copy of its handle: the
            // slot aliases it (as a hoisted `(a, b)` does), so a field read through the element reaches the
            // fields the instance owns. A handle copy left `objs__0_v` unwritten and `for p in objs: p.v`
            // read zero for a field holding a run-time value.
            if (elemExprs[k] is VariableExpr instNameElem && ctorClasses[k] == null
                && !string.IsNullOrEmpty(InstanceClassOfName(instNameElem.Name)))
            {
                VisitStatement(new AssignStmt(new VariableExpr(target.Name + "__" + k), instNameElem) { Line = instNameElem.Line });
                instanceClasses[elemName] = InstanceClassOfName(instNameElem.Name)!;
                continue;
            }

            variableTypes[elemName] = slotDt;

            // ZCA constructor element: build the instance directly into the slot (like a plain
            // `x = Cls(...)` assignment) so instanceClasses[slot] is registered. Constructing via
            // a temporary loses the class -- an `__init__` whose ReturnType is "" still allocates a
            // result temp, so VisitExpression would return that temp, not the instance.
            if (ctorClasses[k] is { } ctorClass)
            {
                instanceClasses[elemName] = ctorClass;
                virtualInstances.Add(elemName);
                pendingConstructorTarget = elemName;
                VisitExpression(elemExprs[k]);
                // A factory element (`pcf.get_pin(i)`) hands the target to the
                // constructor INSIDE the call, not to the call itself; if no
                // construction ran, the pending name must not leak into the next
                // `Cls(...)` this statement happens to contain.
                if (pendingConstructorTarget == elemName) pendingConstructorTarget = "";
                continue;
            }

            Emit(new Copy(visited[k]!, new Variable(elemName, slotDt)));
            if (visited[k] is Variable srcVar) PropagateCtState(srcVar.Name, elemName);
        }

        // The name is rebound from here on: an alias or a compile-time sequence it held
        // (`coeff` naming a returned buffer, then `coeff = list(struct.unpack(...))`) must
        // not outlive the binding that replaced it. An all-constant literal re-binds to its
        // own elements, so `for v in x`, `x in SEQ` and `[e for e in x]` keep resolving it.
        // A SRAM array that a later runtime index writes (the `[None] * n` scratch) is not
        // a compile-time sequence: folding the zeros would hide the stores.
        variableAliases.Remove(qualified);
        if (elemTypes == null && ctorClasses.All(c => c == null))
        {
            literalSequenceArrays.Add(qualified);
            var kinds = new List<(LiteralSeqElemKind Kind, string? Arg)>(count);
            foreach (var el in elemExprs) kinds.Add(LiteralSeqElemKindOf(el));
            literalSeqElemKinds[qualified] = kinds;
        }
        else
        {
            literalSequenceArrays.Remove(qualified);
            literalSeqElemKinds.Remove(qualified);
        }
        if (isBytes) bytesBoundArrays.Add(qualified); else bytesBoundArrays.Remove(qualified);
        constSequenceBindings.Remove(qualified);
        if (allConst && !useSram && !writtenList)
            constSequenceBindings[qualified] =
                constElems.Select(v => (Expression)new IntegerLiteral(v)).ToList();
        // Keep the values: a run-time subscript reaching this array later can turn them into a
        // flash table, which is the storage a lookup table written as a plain list wants.
        // A name rebound to another list denotes the new values from here on, so any layout
        // built from the old ones must not be reused for it.
        materialisedConstTables.Remove(qualified);
        materialisedConstTables.Remove("dictrows:" + qualified);
        materialisedConstTables.Remove("dictkeys:dictrows:" + qualified);
        if (allConst && !useSram && !writtenList) ctArrayConstElements[qualified] = constElems;
        else ctArrayConstElements.Remove(qualified);
        return true;
    }

    // The repr one literal-sequence element gets. The slot stores every element as a
    // number -- a bool as 0/1, a compile-time string as its interned id -- so what the
    // element was WRITTEN as is the only record print() can quote or True/False by.
    private (LiteralSeqElemKind Kind, string? Arg) LiteralSeqElemKindOf(Expression e)
    {
        if (e is BooleanLiteral || IsBoolExpr(e)) return (LiteralSeqElemKind.Bool, null);
        if (TryEvalConstStrElement(e, out var elText)) return (LiteralSeqElemKind.Str, elText);
        if (e is VariableExpr elv && TryGetRuntimeStr(elv.Name, out _)) return (LiteralSeqElemKind.RuntimeStr, elv.Name);
        return (LiteralSeqElemKind.Number, null);
    }

    /// <summary>
    /// If <paramref name="call"/> is a constructor call for a known class (Cls(...) or
    /// module.Cls(...)), return the resolved class prefix; otherwise null. Mirrors the
    /// constructor detection used for a plain `x = Cls(...)` assignment.
    /// </summary>
    private string? ResolveCtorClass(CallExpr call)
    {
        string resolvedClass = "";
        if (call.Callee is VariableExpr calleeVar)
            resolvedClass = ResolveCallee(calleeVar.Name);
        else if (call.Callee is MemberAccessExpr { Object: VariableExpr objVar } calleeMem && modules.ContainsKey(objVar.Name))
            resolvedClass = objVar.Name.Replace('.', '_') + "_" + calleeMem.Member;

        if (!string.IsNullOrEmpty(resolvedClass)
            && (inlineFunctions.ContainsKey(resolvedClass + "___init__")
                || overloadedFunctions.Contains(resolvedClass + "___init__")))
            return resolvedClass;
        return null;
    }

    /// <summary>
    /// Desugar a compile-time list comprehension into the concrete list of element
    /// expressions by substituting the loop variable with each iterable item. Supports the
    /// single-iterable, no-filter form over a tuple/list/range literal -- enough for
    /// CircuitPython idioms like [DigitalInOut(p) for p in (board.D5, board.D6)]. Returns
    /// null for anything it cannot expand so the caller falls back to the normal path.
    /// </summary>
    private List<Expression>? ExpandCtListComp(ListCompExpr lc)
    {
        if (lc.Filter != null) return null;

        // Two `for` clauses: the cross product, outer first, exactly as Python nests them.
        // Annotated, this form already compiled and held the right nine values; unannotated it
        // was reported as a comprehension with a filter it does not have.
        //
        // Each clause's own items are read by recursing into the single-clause case below
        // with an "identity" element -- the clause's OWN loop variable, not a shared dummy
        // name. The single-clause case substitutes the loop variable with each item inside
        // the element expression, so asking for the variable itself back is what turns "the
        // items x ranges over" into the literal values (#394): with a fixed placeholder name
        // instead, the substitution had nothing of that name to find inside it, so outer/inner
        // came back as two unbound copies of the placeholder -- never the real 1/2 or 3/4 --
        // and the real element (`x * 10 + y`) substituted both loop variables with that same
        // unbound placeholder on every one of the four pairs alike.
        if (lc.Iterable2 != null && !string.IsNullOrEmpty(lc.Var2Name))
        {
            var outer = ExpandCtListComp(new ListCompExpr(
                new VariableExpr(lc.VarName), lc.VarName, lc.Iterable));
            var inner = ExpandCtListComp(new ListCompExpr(
                new VariableExpr(lc.Var2Name), lc.Var2Name, lc.Iterable2));
            if (outer == null || inner == null) return null;

            var pairs = new List<Expression>(outer.Count * inner.Count);
            foreach (var o in outer)
                foreach (var i in inner)
                    pairs.Add(SubstituteVar(SubstituteVar(lc.Element, lc.VarName, o), lc.Var2Name, i));
            return pairs;
        }

        if (!string.IsNullOrEmpty(lc.Var2Name) || lc.Iterable2 != null) return null;

        List<Expression> items;
        switch (lc.Iterable)
        {
            case TupleExpr te: items = te.Elements; break;
            case ListExpr le:  items = le.Elements; break;
            // `[x * 2 for x in base]` where base is a name bound to a list. The elements are
            // known -- that is what the binding records -- but only a literal iterable was
            // being read here, so the comprehension fell through to the value path and was
            // rejected for having a filter it does not have.
            case VariableExpr seqName when ResolveConstSequence(seqName.Name) is { } bound:
                items = bound;
                break;
            // `[f(x) for x in arr]` over a fixed-size array: the elements are its slots,
            // so the comprehension folds to f(arr[0]), f(arr[1]), ... -- the same shape the
            // literal iterable above produces. `[float(i) for i in coeff]` over the fields
            // of a struct.unpack result is the form driver libraries write (#361).
            case VariableExpr arrName
                when ResolveNameKey(arrName.Name) is { } arrKey
                     && arraySizes.TryGetValue(arrKey, out int arrCount) && arrCount > 0
                     && !instanceClasses.ContainsKey(arrKey + "__0"):
                items = FixedArrayElementExprs(arrName, arrCount);
                break;
            case CallExpr { Callee: VariableExpr { Name: "range" } } rangeCall:
                int start = 0, stop, step = 1;
                if (rangeCall.Args.Count == 1) stop = EvaluateConstantExpr(rangeCall.Args[0]);
                else if (rangeCall.Args.Count >= 2)
                {
                    start = EvaluateConstantExpr(rangeCall.Args[0]);
                    stop = EvaluateConstantExpr(rangeCall.Args[1]);
                    // The step was dropped here too (PyMCU#287).
                    if (rangeCall.Args.Count >= 3)
                    {
                        step = EvaluateConstantExpr(rangeCall.Args[2]);
                        if (step == 0) throw UserError("range() step cannot be zero.", rangeCall.Args[2]);
                    }
                }
                else return null;
                items = new List<Expression>();
                long rtrips = IRGenerator.RangeTripCount(start, stop, step);
                for (long k = 0; k < rtrips; ++k) items.Add(new IntegerLiteral((int)(start + k * step)));
                break;
            default: return null;
        }

        var result = new List<Expression>(items.Count);
        foreach (var item in items)
            result.Add(SubstituteVar(lc.Element, lc.VarName, item));
        return result;
    }

    /// <summary>
    /// Return a copy of <paramref name="expr"/> with every VariableExpr named
    /// <paramref name="varName"/> replaced by <paramref name="repl"/>. Only the expression
    /// shapes that appear in list-comp elements are rewritten; other nodes are returned as-is.
    /// </summary>
    private static Expression SubstituteVar(Expression expr, string varName, Expression repl)
    {
        Expression S(Expression e) => SubstituteVar(e, varName, repl);
        return expr switch
        {
            VariableExpr v when v.Name == varName => repl,
            CallExpr c => new CallExpr(S(c.Callee), c.Args.Select(S).ToList()),
            MemberAccessExpr m => new MemberAccessExpr(S(m.Object), m.Member),
            BinaryExpr b => new BinaryExpr(S(b.Left), b.Op, S(b.Right)),
            UnaryExpr u => new UnaryExpr(u.Op, S(u.Operand)),
            IndexExpr i => new IndexExpr(S(i.Target), S(i.Index)),
            KeywordArgExpr k => new KeywordArgExpr(k.Key, S(k.Value)),
            TupleExpr t => new TupleExpr(t.Elements.Select(S).ToList()),
            ListExpr l => new ListExpr(l.Elements.Select(S).ToList()),
            _ => expr
        };
    }

    private void VisitAugAssign(AugAssignStmt stmt)
    {
        if (stmt.Target is IndexExpr augSeqTgt) RefuseStoreIntoModuleSequence(augSeqTgt);
        // A const-declared name is immutable; an augmented assignment (`K += 1`) mutates it
        // just like a plain assignment, so reject it with the same located error.
        if (stmt.Target is VariableExpr augConstTgt && IsDeclaredConst(augConstTgt.Name))
            throw UserError($"cannot assign to constant '{augConstTgt.Name}' (declared const)", augConstTgt);

        // `Color.RED += 1` mutates an enum member exactly as a plain assignment does.
        if (EnumMemberAssignTarget(stmt.Target) is { } augEnumTgt)
            throw UserError(EnumMemberAssignMessage(augEnumTgt.Cls, augEnumTgt.Member), augEnumTgt.At);

        // `obj OP= v` where obj is a ZCA instance: Python first tries the in-place dunder
        // (__iadd__ & co.), then falls back to the binary one via `obj = obj OP v`. Without
        // this routing the statement compiled as a scalar RMW on the instance handle --
        // silently mutating nothing.
        if (stmt.Target is VariableExpr zve)
        {
            string zq = string.IsNullOrEmpty(currentInlinePrefix)
                ? (string.IsNullOrEmpty(currentFunction) ? zve.Name : currentFunction + "." + zve.Name)
                : currentInlinePrefix + zve.Name;
            // A module-level instance in a top-level script is tracked under its module
            // key (see SlotInstanceKey), not the function-qualified name.
            if (!instanceClasses.ContainsKey(zq)
                && instanceClasses.ContainsKey(currentModulePrefix + zve.Name))
                zq = currentModulePrefix + zve.Name;
            if (instanceClasses.TryGetValue(zq, out var zcls) && !string.IsNullOrEmpty(zcls))
            {
                string idunder = stmt.Op switch
                {
                    AugOp.Add => "__iadd__",
                    AugOp.Sub => "__isub__",
                    AugOp.Mul => "__imul__",
                    AugOp.Div => "__itruediv__",
                    AugOp.FloorDiv => "__ifloordiv__",
                    AugOp.Mod => "__imod__",
                    AugOp.BitAnd => "__iand__",
                    AugOp.BitOr => "__ior__",
                    AugOp.BitXor => "__ixor__",
                    AugOp.LShift => "__ilshift__",
                    AugOp.RShift => "__irshift__",
                    _ => "",
                };
                if (idunder.Length > 0 && inlineFunctions.ContainsKey(zcls + "_" + idunder))
                {
                    // Route through the regular method-call machinery (identical to a
                    // hand-written stats.add(v)): it binds self correctly for flattened
                    // AND slot instances. ZCA mutation is in place, so the Python rebind
                    // of the returned self is an identity and is dropped.
                    VisitExpression(new CallExpr(
                        new MemberAccessExpr(new VariableExpr(zve.Name), idunder),
                        new List<Expression> { stmt.Value }) { Line = stmt.Line });
                    return;
                }
                string bdunder = idunder.Length > 0 ? "__" + idunder.Substring(3) : "";
                if (bdunder.Length > 0 && inlineFunctions.ContainsKey(zcls + "_" + bdunder))
                {
                    Frontend.BinaryOp bop = stmt.Op switch
                    {
                        AugOp.Add => Frontend.BinaryOp.Add,
                        AugOp.Sub => Frontend.BinaryOp.Sub,
                        AugOp.Mul => Frontend.BinaryOp.Mul,
                        AugOp.Div => Frontend.BinaryOp.Div,
                        AugOp.FloorDiv => Frontend.BinaryOp.FloorDiv,
                        AugOp.Mod => Frontend.BinaryOp.Mod,
                        AugOp.BitAnd => Frontend.BinaryOp.BitAnd,
                        AugOp.BitOr => Frontend.BinaryOp.BitOr,
                        AugOp.BitXor => Frontend.BinaryOp.BitXor,
                        AugOp.LShift => Frontend.BinaryOp.LShift,
                        AugOp.RShift => Frontend.BinaryOp.RShift,
                        // UNREACHABLE, and left standing on purpose. `AugOp` is a closed enum
                        // of eleven members and the eleven arms above name all of them, so no
                        // value of stmt.Op arrives here. That is a proof rather than an
                        // estimate: compare the arms against the declaration in Ast.cs.
                        //
                        // THIS ARM HAS A READER AND IT IS NOT THE USER. It fires the day someone
                        // adds a twelfth member and forgets the row, and what it owes that
                        // person is the name of the member, which it already gives. It is not a
                        // user-facing diagnostic and is counted as none: giving it a caret would
                        // dress an internal invariant up as something a program can provoke.
                        _ => throw UserError($"augmented operator {stmt.Op} has no dunder mapping"),
                    };
                    VisitAssign(new AssignStmt(zve, new BinaryExpr(zve, bop, stmt.Value)) { Line = stmt.Line });
                    return;
                }
                // Rendered in two shapes on purpose. With a known dunder name the reader gets
                // it qualified (`Acc.__iadd__`); without one, naming the class before the
                // prose produced "Acc.an in-place dunder", which is not a sentence and reads
                // as a placeholder that lost its argument (#168).
                throw UserError(
                    $"'{zve.Name}' is a {zcls} instance: augmented assignment needs "
                    + (idunder.Length > 0
                        ? $"{zcls}.{idunder}"
                        : $"an in-place dunder on {zcls}")
                    + " (or the matching binary dunder) defined", zve);
            }
        }

        // `buf[i] OP= v` on an arena-allocated bytearray (RFC 0004). The plain read and store
        // are rewritten to arena.read8/write8 at `offset + i`, but the augmented form had no
        // such hook: its store-back fell through to the register bit path, and a program with
        // no register in it was told "Bit index must be constant for augmented assignment".
        // The element's offset is computed once into a hidden local, the shape the field hooks
        // already use, and the statement becomes write8(off, read8(off) OP v): the subscript,
        // then the element, then the value, CPython's order.
        if (stmt.Target is IndexExpr { Index: not SliceExpr and not TupleExpr } arenaAug
            && arenaAug.Target is VariableExpr or MemberAccessExpr
            && ArenaOffsetSource(arenaAug.Target) != null)
        {
            string augOff = $"__arena_field_off_{arenaFieldTempId++}";
            VisitStatement(new VarDecl(augOff, "uint16",
                new BinaryExpr(arenaAug.Target, PyMCU.Frontend.BinaryOp.Add,
                    ArenaIndex(arenaAug.Target, arenaAug.Index)) { Line = stmt.Line }) { Line = stmt.Line });
            string augMod = ResolveArenaModuleAlias(arenaAug);
            Expression augElem = new CallExpr(new MemberAccessExpr(new VariableExpr(augMod), "read8"),
                new List<Expression> { new VariableExpr(augOff) }) { Line = stmt.Line };
            VisitExpression(new CallExpr(new MemberAccessExpr(new VariableExpr(augMod), "write8"),
                new List<Expression> {
                    new VariableExpr(augOff),
                    new BinaryExpr(augElem, AstBinaryOp(stmt.Op), stmt.Value) { Line = stmt.Line },
                }) { Line = stmt.Line });
            return;
        }

        // `buf += src` on a fixed buffer is the in-place concat CPython gives the
        // spelling: grow the buffer's compile-time size by the source's length and
        // write the source's bytes into the new tail -- the same stores the slice
        // spelling `buf[len(buf):] = src` emits (adafruit_seesaw.write builds its
        // command buffer exactly this way: `full_buffer = bytearray([reg_base,
        // reg])` then `full_buffer += buf`). Without this the statement lowered as
        // a scalar AugAssign on the array's name and the payload never landed.
        if (stmt.Op == AugOp.Add && stmt.Target is VariableExpr bufVe
            && ResolveBufferKey(bufVe) is { } augBufKey)
        {
            // The bump below happens once, when the statement lowers, so it is only
            // correct when every execution of the += is preceded by the buffer's
            // declaration re-running -- the same run-time branch context, recorded
            // against the buffer key when its declaration lowered. `+=` inside a
            // loop on a buffer declared outside it would have to grow per
            // iteration; `+=` under an `if` whose condition is not folded can be
            // skipped while the size stays bumped. Seesaw's `full_buffer += buf`
            // is legal: `write` inlines into the caller's loop, but the
            // `bytearray([reg_base, reg])` declaration sits in that same loop
            // body, and `if buf is not None:` folds per call site.
            var augDeclTokens = bufferDeclBranchTokens.TryGetValue(augBufKey, out var declT)
                ? declT : new List<int>();
            if (!augDeclTokens.SequenceEqual(_runtimeBranchTokens))
                throw UserError(
                    $"{bufVe.Name} += <src> runs in a different context than where "
                    + $"'{bufVe.Name}' was declared -- inside a loop or conditional it "
                    + "would grow the buffer a different number of times than the "
                    + "declaration runs, but a buffer's size is fixed while compiling. "
                    + "Build it at its final size and slice-assign into it, or keep a "
                    + "write index and store at it.", stmt.Value);
            Expression augSrc = UnwrapBytesSliceSource(stmt.Value);
            if (SliceSourceLength(augSrc) is not { } augCount
                || !TrySliceAssignSource(augSrc, augCount, stmt.Value,
                    out List<Expression>? augElems, out VariableExpr? augArr,
                    out List<int>? augArrIdx))
                throw UserError(
                    $"{bufVe.Name} += <src>: the source's byte count decides the buffer's "
                    + $"size, and '{bufVe.Name}'s size is fixed while compiling -- this "
                    + "source's is only known at run time. Declare the buffer at its final "
                    + "size and slice-assign into it instead.", stmt.Value);
            // The tail starts at the LOGICAL length: this expansion's declaration
            // count plus appends already lowered on this path. arraySizes holds the
            // shared storage max -- an earlier sibling expansion's += must not move
            // this one's tail, which is exactly the leak that put a third byte on
            // seesaw's buf=None `write(reg_base, reg)` write.
            int augOldLen = LogicalArrayLen(augBufKey, arraySizes[augBufKey]);
            arraySizes[augBufKey] = Math.Max(arraySizes[augBufKey], augOldLen + augCount);
            bufferLogicalLen[augBufKey] = augOldLen + augCount;
            for (int k = 0; k < augCount; k++)
            {
                Expression augElem = augElems != null
                    ? augElems[k]
                    : new IndexExpr(augArr!, new IntegerLiteral(augArrIdx![k]));
                VisitStatement(new AssignStmt(
                    new IndexExpr(bufVe, new IntegerLiteral(augOldLen + k)), augElem));
            }
            return;
        }

        // `a[i()] += v()`: CPython evaluates the subscript once, loads the element, and only
        // then the value. The read below and the store-back after it each visited the
        // subscript, so a call in it ran twice and the two halves could name different
        // elements; and the value ran first. The subscript is pinned, and when the value can
        // have an effect the element is loaded ahead of it.
        IndexExpr? augIe = stmt.Target as IndexExpr;
        if (augIe is { Index: not SliceExpr and not TupleExpr }
            && (OperandCanHaveAnEffect(augIe.Index) || ReadsARegister(augIe.Index)))
            augIe = new IndexExpr(augIe.Target, PinOnce(augIe.Index))
                { Line = augIe.Line, Column = augIe.Column, Length = augIe.Length };
        Val? augCurrent = augIe != null && OperandCanHaveAnEffect(stmt.Value) ? VisitIndex(augIe) : null;

        Val operand = VisitExpression(stmt.Value);

        if (stmt.Target is VariableExpr ve)
        {
            Val target = ResolveBinding(ve.Name, ve);
            // `x += v` reads `x` before it writes the sum, and the read is the same
            // unsupportable shape as the return sites refuse: a merge that left the
            // name an instance on only some paths gives the load the scalar path's
            // stale byte. Refuse it naming the class rather than emitting an RMW on
            // storage the object path never wrote.
            if (MaybeInstanceClassOfExpr(ve) is { } augMaybeCls)
                throw UserError(
                    $"the augmented assignment target '{ve.Name}' cannot be an "
                    + $"instance of '{ShortClassNameOf(augMaybeCls)}': "
                    + InstanceIsFlattened, ve);
            // An augmented assignment is a WRITE, so whatever the name was known to hold stops
            // being true here. Only the Constant case cleared constantVariables, which is all
            // that was needed while locals were not tracked; `total = 0` followed by
            // `total += v` left the locals map saying 0, and a call after the loop was handed
            // that (PyMCU#327). The same one sweep every rebind runs covers the rest.
            ForgetBindingFacts(ve.Name);
            if (target is Constant c)
            {
                // A compile-time parameter (descriptor `__set__(..., value)` with a literal
                // RHS, or any @inline arg bound as a constant) lives only in
                // constantVariables. Removing that entry without a slot made the next read
                // of the name (`reg |= value` after `value <<= self.lowest_bit` in
                // adafruit_register.RWBits.__set__) report the parameter as never assigned.
                // Copy the folded value into a real local first so the RMW sees it and
                // later reads resolve.
                string q = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + ve.Name
                    : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + ve.Name : ve.Name);
                DataType dt;
                if (variableTypes.TryGetValue(q, out var dt2)) dt = dt2;
                else
                {
                    // An annotated parameter keeps the width it was always given here; a
                    // local, or a parameter written without one, is checked from now on.
                    dt = WidestElemType(new List<int> { c.Value });
                    MaterializedIntType(q, c.Value, out bool declaredParam);
                    if (!declaredParam) dt = InferredSlot(q, dt);
                }
                var slot = new Variable(q, dt);
                variableTypes[q] = dt;
                Emit(new Copy(c, slot));
                target = slot;
                constantVariables.Remove(q);
            }
            else if (target is FloatConstant fct)
            {
                // The float-bound twin of the Constant case above: `value = min(max(value,
                // 0.0), 1.0); value *= x` inside a setter whose param bound to a literal
                // float emitted the AugAssign with the constant itself as the target.
                string qf = !string.IsNullOrEmpty(currentInlinePrefix)
                    ? currentInlinePrefix + ve.Name
                    : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + ve.Name : ve.Name);
                var fslot = new Variable(qf, DataType.FLOAT);
                variableTypes[qf] = DataType.FLOAT;
                Emit(new Copy(fct, fslot));
                target = fslot;
                floatConstantVariables.Remove(qf);
            }

            Emit(new AugAssign(IRGenerator.MapAugOp(stmt.Op), target, operand));
        }
        else if (augIe is { } ie)
        {
            Val current = augCurrent ?? VisitIndex(ie);
            // The read-modify-write result takes the ELEMENT's width, not a blanket
            // uint8: `xs[i] += v` on a list[uint16] or a uint16 array would otherwise
            // truncate the sum before the store-back.
            Temporary result = MakeTemp(GetValType(current));
            Emit(new Binary(IRGenerator.MapAugOp(stmt.Op), current, operand, result));

            // `g[y][x] += v` / `r[x] += v` on a 2-D grid: the store-back is the
            // flat store at g[y*W + x].
            if (ie.Target is IndexExpr augInner
                && augInner.Index is not SliceExpr and not TupleExpr
                && ie.Index is not SliceExpr and not TupleExpr
                && ResolveGridKey(augInner.Target) is { } augGridKey)
            {
                var (aw, ah) = gridDims[augGridKey];
                EmitGridElemStoreVal(augGridKey,
                    EvalGridIndex(augInner.Index, ah, "row"),
                    EvalGridIndex(ie.Index, aw, "column"), result);
                return;
            }

            // `bins[b][1] += v` on a list[list[T]]: the read above already
            // resolved through the two-level index; the store-back is the same
            // indirect store the plain `bins[b][j] = v` path emits. Without it
            // the augmented write fell to BitWrite on the loaded pointer.
            if (ie.Target is IndexExpr augNestedSub
                && augNestedSub.Target is VariableExpr augNestedVe
                && augNestedSub.Index is not SliceExpr and not TupleExpr
                && ie.Index is not SliceExpr and not TupleExpr
                && ResolveListVarQualified(augNestedVe.Name) is { Length: > 0 } augNestedListQ
                && listVarElemTypes[augNestedListQ] == DataType.GC_REF
                && listInnerElemTypes.TryGetValue(augNestedListQ, out var augNestedElemDt))
            {
                Val augOuterPtr = new Variable(augNestedListQ, DataType.GC_REF);
                Val augInnerIdxVal = VisitExpression(augNestedSub.Index);
                Temporary augInnerAddr = EmitElemAddr(augOuterPtr, augInnerIdxVal,
                    DataType.GC_REF.SizeOf());
                Temporary augInnerRef = MakeTemp(DataType.GC_REF);
                Emit(new LoadIndirect(augInnerAddr, augInnerRef, DataType.GC_REF));
                Val augIdxVal = VisitExpression(ie.Index);
                Temporary augElemAddr = EmitElemAddr(augInnerRef, augIdxVal,
                    augNestedElemDt.SizeOf());
                Emit(new StoreIndirect(result, augElemAddr, augNestedElemDt));
                return;
            }

            if (ie.Target is VariableExpr augRowVe
                && ie.Index is not SliceExpr and not TupleExpr
                && ResolveRowRef(augRowVe) is { } augRowRef)
            {
                if (augRowRef.Uses != null && !augRowRef.Uses.Contains(ie))
                    throw RowAliasNotAValue(ie);
                EmitRowElemStore(augRowRef, ie.Index, result);
                return;
            }

            if (ie.Target is VariableExpr ve2)
            {
                string qualified = string.IsNullOrEmpty(currentFunction) ? ve2.Name : currentFunction + "." + ve2.Name;
                if (!arraySizes.ContainsKey(qualified))
                    qualified = ModuleScopeArrayName(qualified);
                // Same alias/inline resolution the plain `x[i] = v` store path runs:
                // without it an augmented store on a parameter bound through an
                // expansion missed every table and fell through to BitWrite.
                if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified)
                    && variableAliases.ContainsKey(qualified)
                    && TryResolveArrayStorageKey(FollowAliases(qualified), out var aliasedAugStore))
                    qualified = aliasedAugStore;
                if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified)
                    && !string.IsNullOrEmpty(currentInlinePrefix))
                {
                    string inlineQ = currentInlinePrefix + ve2.Name;
                    if (variableAliases.TryGetValue(inlineQ, out string? resolvedQ) && resolvedQ != null)
                        qualified = resolvedQ;
                    else if (arraySizes.ContainsKey(inlineQ) || bytearrayParams.Contains(inlineQ))
                        qualified = inlineQ;
                }
                if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified))
                {
                    int lastDot = qualified.LastIndexOf('.');
                    if (lastDot >= 0)
                    {
                        string bare = qualified[(lastDot + 1)..];
                        if (ArrayKeyIn(qualified[..lastDot], bare) is { } augBare)
                            qualified = augBare;
                        else if (bytearrayParams.Contains(bare))
                            qualified = bare;
                    }
                }
                if (!arraySizes.ContainsKey(qualified) && !bytearrayParams.Contains(qualified)
                    && TryResolveArrayStorageKey(qualified, out var augStoreKey))
                    qualified = augStoreKey;

                // Bytearray parameter: the store-back is an indirect store through the
                // pointer, same as `buf[i] = v` -- an augmented assign here used to fall
                // through to BitWrite and write a bit into the pointer itself.
                if (bytearrayParams.Contains(qualified))
                {
                    Val idxVal = VisitExpression(ie.Index);
                    Emit(new BytearrayStore(qualified, idxVal, result));
                    return;
                }

                // list[T] store-back: `xs[i] += v` is read + op + store at heap offset
                // 2 + i*elemSize, mirroring the plain index-assign path.
                {
                    string resolvedList = ResolveNameKey(ve2.Name);
                    string listQ = listVarElemTypes.ContainsKey(resolvedList) ? resolvedList
                                 : listVarElemTypes.ContainsKey(qualified) ? qualified
                                 : listVarElemTypes.ContainsKey(ve2.Name) ? ve2.Name
                                 : "";
                    if (!string.IsNullOrEmpty(listQ))
                    {
                        DataType elemDt = listVarElemTypes[listQ];
                        // A promoted `x = []` learns its element type from the
                        // store the way it does from the first append.
                        if (elemDt == DataType.UNKNOWN)
                        {
                            elemDt = InferListElemType(stmt.Value);
                            if (elemDt is DataType.UNKNOWN or DataType.VOID)
                                throw UserError(
                                    $"cannot infer the element type of '{ve2.Name}' from this store; " +
                                    "declare it like `x: list[uint8] = []`", stmt.Value);
                            listVarElemTypes[listQ] = elemDt;
                            if (elemDt == DataType.GC_REF && promotedEmptyLists.Contains(listQ))
                                EmitRefPayloadFlag(new Variable(listQ, DataType.GC_REF));
                        }
                        Val listPtr = new Variable(listQ, DataType.GC_REF);
                        Val idxVal = VisitExpression(ie.Index);
                        Temporary elemAddr = EmitElemAddr(listPtr, idxVal, elemDt.SizeOf());
                        Emit(new StoreIndirect(result, elemAddr, elemDt));
                        return;
                    }
                }

                if (arraySizes.ContainsKey(qualified))
                {
                    Val idxVal = ConstArrayIndex(qualified, VisitExpression(ie.Index), ie.Index, store: true);
                    if (arraysWithVariableIndex.Contains(qualified) || moduleSramArrays.Contains(qualified))
                    {
                        Emit(new ArrayStore(qualified, idxVal, result, arrayElemTypes[qualified],
                            arraySizes[qualified]));
                    }
                    else
                    {
                        if (idxVal is not Constant il) throw UnrolledArrayIndexError(qualified, ie.Target);
                        string elemName = qualified + "__" + il.Value;
                        Emit(new Copy(result, new Variable(elemName, arrayElemTypes[qualified])));
                    }

                    return;
                }
            }

            // `self._buf[i] OP= v`: the read above resolved the flattened
            // instance-member array through ResolveMemberArrayName, but the
            // store-back only knew VariableExpr targets -- a member target fell
            // through to BitWrite and demanded a constant index
            // (adafruit_ht16k33's `self._buffer[addr + 1] |= mask`).
            if (ie.Target is MemberAccessExpr augMem
                && ResolveMemberArrayName(augMem) is string flatAug)
            {
                Val idxVal = ConstArrayIndex(flatAug, VisitExpression(ie.Index), ie.Index, store: true);
                RemapArrayAccess(flatAug, idxVal, out var augName, out var augIdx,
                    out var augSize, out var augDt);
                Emit(new ArrayStore(augName, augIdx, result, augDt, augSize));
                return;
            }

            var tgtVal = VisitExpression(ie.Target);
            var idxVal2 = VisitExpression(ie.Index);

            Val ResolveTargetAddr2(Val val)
            {
                var name = val is Temporary t ? t.Name : (val is Variable vv ? vv.Name : null);
                if (name == null || !constantAddressVariables.TryGetValue(name, out int addr)) return val;
                var dt = DataType.UINT8;
                if (variableTypes.TryGetValue(name, out var vt)) dt = vt;
                else if (!string.IsNullOrEmpty(currentInlinePrefix) &&
                         variableTypes.TryGetValue(currentInlinePrefix + name, out var vti)) dt = vti;

                return new MemoryAddress(addr, dt);

            }

            tgtVal = ResolveTargetAddr2(tgtVal);

            // Through a runtime pointer: the bit lives at the address (see VisitIndexAssign).
            if (RuntimePtrTargetElem(tgtVal) is DataType augElem)
            {
                EmitRuntimePtrBitStore(tgtVal, augElem, idxVal2, result);
                return;
            }

            int bit = 0;
            if (idxVal2 is Constant c2) bit = c2.Value;
            else
            {
                bool TryConst(string name)
                {
                    if (constantVariables.TryGetValue(name, out int cv))
                    {
                        bit = cv;
                        return true;
                    }

                    return false;
                }

                bool resolved = false;
                if (idxVal2 is Temporary t) resolved = TryConst(t.Name);
                else if (idxVal2 is Variable v) resolved = TryConst(v.Name);
                if (!resolved) throw UserError("Bit index must be constant for augmented assignment");
            }

            Emit(new BitWrite(tgtVal, bit, result));
        }
        else if (stmt.Target is MemberAccessExpr mae && mae.Member == "value")
        {
            // `<ptr>.value OP= operand`: read-modify-write through the pointer. Without this
            // case a member-target augmented assignment was silently dropped.
            Val ptrObj = VisitExpression(mae.Object);
            string? pn = ptrObj switch { Variable pv => pv.Name, Temporary pt => pt.Name, _ => null };

            if (pn != null && runtimePtrVars.TryGetValue(pn, out var rElem))
            {
                // Runtime pointer (ptr(<runtime addr>)): LoadIndirect -> op -> StoreIndirect.
                // Elem rides on the instructions themselves: the optimizer may collapse the
                // typed temporaries into constants, and the access width must survive that.
                Temporary cur = MakeTemp(rElem);
                Emit(new LoadIndirect(ptrObj, cur, rElem));
                Temporary res = MakeTemp(rElem);
                Emit(new Binary(IRGenerator.MapAugOp(stmt.Op), cur, operand, res));
                Emit(new StoreIndirect(res, ptrObj, rElem));
                return;
            }

            // Compile-time address: a ptr[T] const-address variable or a register MemoryAddress.
            DataType elem = DataType.UINT8;
            if (pn != null && constantAddressVariables.TryGetValue(pn, out int caddr))
            {
                if (variableTypes.TryGetValue(pn, out var pet)) elem = pet;
                ptrObj = new MemoryAddress(caddr, elem);
            }
            else if (ptrObj is MemoryAddress mma) elem = mma.Type;

            if (ptrObj is MemoryAddress maddr)
            {
                // Reading a MemoryAddress operand dereferences it (IN/LDS); writing back
                // via Copy stores it (OUT/STS).
                Temporary res = MakeTemp(elem);
                Emit(new Binary(IRGenerator.MapAugOp(stmt.Op), maddr, operand, res));
                Emit(new Copy(res, new MemoryAddress(maddr.Address, elem)));
                return;
            }

            // A collapsed single-field anchor IS its field's scalar: `x.value OP= n` is a
            // read-modify-write on the variable itself at the field's width, not a
            // pointer store. The aug check feeds the operand to the field's seed, so a
            // sum that outgrows the layout widens it on the next run.
            if (ptrObj is Variable augAnchor && IsCollapsedFieldAnchor(mae.Object))
            {
                var aw = CollapsedAnchorWidth(mae.Object, augAnchor, null);
                RegisterAnchorWidth(augAnchor.Name, aw);
                var anchorW = new Variable(augAnchor.Name, aw);
                NoteFieldAugStore(mae, IRGenerator.MapAugOp(stmt.Op), operand);
                Temporary augRes = MakeTemp(aw);
                Emit(new Binary(IRGenerator.MapAugOp(stmt.Op), anchorW, operand, augRes));
                Emit(new Copy(augRes, anchorW));
                return;
            }

            throw UserError("augmented assignment to .value requires a pointer or register target",
                stmt.Target);
        }
        else if (stmt.Target is MemberAccessExpr mfield)
        {
            // `self.f += v` where f holds a class OBJECT: the field's byte is a dispatch
            // tag, not a number -- an augmented write is an assignment that is not a class
            // name, refused like every other non-class write to the field.
            if (ClassObjectFieldClasses(mfield) is { } augCoCands)
                throw UserError(
                    $"field '{mfield.Member}' holds a class object "
                    + $"({string.Join(", ", augCoCands.Select(ShortClassName))}); "
                    + "an augmented write is not a class known at compile time", stmt.Target);

            // `obj.field OP= v` for a ZCA field (slot, scalar, or flattened): read-modify-write.
            // Only `.value` had a case, so an augmented assignment to any other member was
            // silently dropped (e.g. `box.x += 3` left box.x unchanged). Reuse the field read and
            // write paths so the slot-aware load/store is applied for multi-field instances.
            Val cur = VisitMemberAccess(mfield);   // a @property read goes through the getter (A67)
            DataType dt = GetValType(cur);
            if (dt == DataType.UNKNOWN) dt = DataType.UINT8;
            Temporary res = MakeTemp(dt);
            NoteFieldAugStore(mfield, IRGenerator.MapAugOp(stmt.Op), operand);
            Emit(new Binary(IRGenerator.MapAugOp(stmt.Op), cur, operand, res));
            // A @property must write back through its setter, not a phantom data field. The
            // getter read above already produced `cur`; route the new value through the setter.
            // The table guard is the same one the plain-assign call site runs above.
            if ((propertySetters.Count > 0 || propertyGetters.Count > 0)
                && TryExpandPropertySetter(mfield, () => res)) return;
            EmitMemberAssign(new AssignStmt(mfield, mfield) { Line = stmt.Line }, mfield, res);
        }
    }

    // GC_REF values are absolute heap addresses, whose width depends on the target's
    // address space -- 16 bits on AVR (the only width list[T]/array.array's pointer-
    // offset arithmetic originally assumed) but 32 on ARM and RISC-V: RP2040/RP2350 RAM starts at
    // 0x20000000, far outside 16 bits, so reinterpreting a GC_REF as UINT16 before an
    // ADD silently truncates it to garbage and every subsequent read/write through it
    // lands at a wrong, essentially random address. Every "basePtr + offset" computation
    // for a list element/header access goes through this one switch, so a backend added
    // later needs only extend it here, not re-audit each call site.
    internal DataType GcPtrWidth() => deviceConfig?.PointerWidth == 4 ? DataType.UINT32 : DataType.UINT16;

    // The GC object header's size in bytes, i.e. how far BEFORE user_ptr the mark byte
    // sits: 2 on AVR (mark + a 1-byte size field, gc_runtime.S), 4 on ARM (mark + a
    // reserved byte + a 2-byte size field -- Rp2040LlvmCodeGen's EmitGcRuntime -- wider
    // because this target's far larger RAM makes AVR's 255-byte object ceiling the
    // wrong tradeoff, and the extra reserved byte keeps every payload 4-byte aligned).
    // Only EmitRefPayloadFlag reaches backward into the header from IRGenerator's side;
    // every other list field (count, capacity, elements) is addressed FORWARD from
    // user_ptr and is already header-size-agnostic.
    internal int GcHeaderSize() => deviceConfig?.PointerWidth == 4 ? 4 : 2;

    // Stores `value` at `basePtr + offset`. For offset 0, stores directly via basePtr.
    // For offset > 0, emits a Binary ADD to compute the address then StoreIndirect.
    internal void EmitListStore(Val basePtr, int offset, Val value, DataType elemType = DataType.UINT8)
    {
        if (offset == 0)
        {
            Emit(new StoreIndirect(value, basePtr, elemType));
            return;
        }

        DataType ptrWidth = GcPtrWidth();
        Val ptrTyped = basePtr is Temporary t ? t with { Type = ptrWidth }
                     : basePtr is Variable v ? v with { Type = ptrWidth }
                     : basePtr;
        Temporary addrTmp = MakeTemp(ptrWidth);
        Emit(new Binary(BinaryOp.Add, ptrTyped, new Constant(offset), addrTmp));
        Emit(new StoreIndirect(value, addrTmp, elemType));
    }

    // Loads a UINT8 value from `basePtr + offset` into a new Temporary.
    internal Temporary EmitListLoad(Val basePtr, int offset, DataType elemType = DataType.UINT8)
    {
        Temporary dst = MakeTemp(elemType);
        if (offset == 0)
        {
            Emit(new LoadIndirect(basePtr, dst, elemType));
            return dst;
        }

        DataType ptrWidth = GcPtrWidth();
        Val ptrTyped = basePtr is Temporary t ? t with { Type = ptrWidth }
                     : basePtr is Variable v ? v with { Type = ptrWidth }
                     : basePtr;
        Temporary addrTmp = MakeTemp(ptrWidth);
        Emit(new Binary(BinaryOp.Add, ptrTyped, new Constant(offset), addrTmp));
        Emit(new LoadIndirect(addrTmp, dst, elemType));
        return dst;
    }

    private void VisitExprStmt(ExprStmt stmt) => VisitExpression(stmt.Expr);

    private void VisitGlobal(GlobalStmt stmt)
    {
        foreach (var n in stmt.Names)
        {
            currentFunctionGlobals.Add(n);
            globalsDeclaredInFrame.Add(currentFunction + "|" + currentInlinePrefix + "|" + n);
        }
    }

    private void VisitNonlocal(NonlocalStmt stmt)
    {
        if (string.IsNullOrEmpty(currentInlinePrefix)) return;
        foreach (var n in stmt.Names)
        {
            string innerKey = currentInlinePrefix + n;
            string outerName = currentFunction + "." + n;
            variableAliases[innerKey] = outerName;
            // A nonlocal alias is WRITE-THROUGH storage sharing (the inner name IS the outer
            // variable); it must survive writes, unlike the value-tracking aliases.
            writeThroughAliases.Add(innerKey);
        }
    }

    /// <summary>
    /// `self.column, self.row = 0, 0` (#344). An ATTRIBUTE target cannot take the Copy-into-a
    /// -Variable path below -- an instance field is stored through the assignment path, which
    /// knows the layout -- so a tuple unpack with one is rewritten into the statements the
    /// author would otherwise have written: the whole right-hand side into snapshot names
    /// first, because Python evaluates it before any store, then one plain assignment per
    /// target. Both halves go through VisitAssign, so a field keeps exactly the lowering it
    /// has when it is written on its own line.
    ///
    /// Returns false when no target is an attribute, leaving the all-names case untouched.
    /// </summary>
    private bool TryUnpackIntoAttributes(TupleUnpackStmt stmt)
    {
        if (!stmt.Targets.Any(t => t.Contains('.'))) return false;

        if (stmt.StarredIndex >= 0)
            throw UserError("a starred target collects into an array, which an attribute "
                            + "cannot be. Unpack into names and assign the attributes from "
                            + "them", stmt);

        var values = stmt.Value is TupleExpr tup
            ? tup.Elements
            : throw UserError("unpacking into an attribute needs the values written out, "
                              + $"as in `{stmt.Targets[0]}, ... = a, b`", stmt);

        if (values.Count != stmt.Targets.Count)
            throw UserError(
                $"tuple unpacking size mismatch: {stmt.Targets.Count} target"
                + $"{(stmt.Targets.Count == 1 ? "" : "s")} on the left "
                + $"({string.Join(", ", stmt.Targets)}), {values.Count} "
                + $"value{(values.Count == 1 ? "" : "s")} on the right",
                values.Count > stmt.Targets.Count ? values[stmt.Targets.Count] : null);

        // The snapshots, so `self.a, self.b = self.b, self.a` still swaps.
        var snapNames = new List<string>(values.Count);
        for (int k = 0; k < values.Count; ++k)
        {
            string snap = $"__unpack{NextTempSerial()}";
            snapNames.Add(snap);
            VisitAssign(new AssignStmt(new VariableExpr(snap), values[k]) { Line = stmt.Line });
        }

        for (int k = 0; k < stmt.Targets.Count; ++k)
        {
            Expression target;
            string t = stmt.Targets[k];
            int dot = t.IndexOf('.');
            if (dot < 0) target = new VariableExpr(t);
            else
            {
                Expression obj = new VariableExpr(t[..dot]);
                foreach (var member in t[(dot + 1)..].Split('.'))
                    obj = new MemberAccessExpr(obj, member);
                target = obj;
            }
            VisitAssign(new AssignStmt(target, new VariableExpr(snapNames[k])) { Line = stmt.Line });
        }

        return true;
    }

    /// <summary>
    /// Compile-time text of one tuple-unpack source. A StringLiteral carries it on
    /// the Constant; a name already bound as a string keeps that binding. An interned
    /// id is not enough: ids start at 256, which is also a legal integer.
    /// </summary>
    private string? UnpackSourceString(Expression elem, Constant c)
    {
        if (!string.IsNullOrEmpty(c.Text)) return c.Text;
        if (elem is StringLiteral sl) return sl.Value;
        if (elem is VariableExpr ve)
            return ResolveStrConstant(currentInlinePrefix + ve.Name)
                ?? (!string.IsNullOrEmpty(currentFunction)
                    ? ResolveStrConstant(currentFunction + "." + ve.Name) : null)
                ?? ResolveStrConstant(ve.Name);
        return null;
    }

    private void VisitTupleUnpack(TupleUnpackStmt stmt)
    {
        // `p, q = q, p` over instances: an instance is the storage its name owns (`p_v`, `p_f`), so the
        // names cannot be exchanged by rebinding them, and copying only the handles moved nothing.
        if (stmt.Value is TupleExpr instTuple && stmt.StarredIndex < 0 && instTuple.Elements.Count == stmt.Targets.Count
            && instTuple.Elements.Any(e => e is VariableExpr iv && !string.IsNullOrEmpty(InstanceClassOfName(iv.Name)))
            // only a real exchange: a target that is also read at ANOTHER position (`x, y = a, b` just aliases)
            && Enumerable.Range(0, stmt.Targets.Count).Any(k => Enumerable.Range(0, instTuple.Elements.Count)
                .Any(j => j != k && instTuple.Elements[j] is VariableExpr rv && rv.Name == stmt.Targets[k])))
            throw UserError(
                $"'{string.Join(", ", stmt.Targets)} = ...' exchanges instances: an instance is the storage its name "
                + "owns, so the names cannot be swapped and the objects are not moved. Swap the fields one by one, "
                + "or keep the instances in a list and swap the list entries' fields.", stmt);

        // `x, y = key`, where `key` is a NAME standing for a compile-time sequence (#352).
        //
        // This is what a two-index subscript's dunder writes: the pair arrives bound to the
        // parameter, and the body unpacks it. It used to reach the refusal at the bottom of
        // this method, which says the right-hand side has to be a tuple literal or an inline
        // call -- true of the shapes that were handled, and no help to someone whose name IS a
        // tuple literal one binding away.
        //
        // Rewritten into the literal form rather than given a fourth branch, so the size
        // mismatch, the starred target and the evaluate-before-assign snapshot are the same
        // code and cannot drift from it.
        if (stmt.Value is not TupleExpr && stmt.Value is not CallExpr
            && ResolveConstSequenceExpr(stmt.Value) is { } seqElements)
        {
            VisitTupleUnpack(new TupleUnpackStmt(
                stmt.Targets, new TupleExpr(seqElements), stmt.StarredIndex)
                { Line = stmt.Line, Column = stmt.Column, Length = stmt.Length });
            return;
        }

        // `a, b = t` where `t = f()` bound the name to the call's tuple slots: the slots are
        // the elements, read through the name's own `t__k` spellings. Same rewrite as above.
        if (stmt.Value is VariableExpr namedTup && NamedTupleElemsOf(namedTup.Name) is { } namedElems)
        {
            VisitTupleUnpack(new TupleUnpackStmt(
                stmt.Targets, new TupleExpr(namedElems), stmt.StarredIndex)
                { Line = stmt.Line, Column = stmt.Column, Length = stmt.Length });
            return;
        }

        // `a, b = t` where `t` is a fixed-size array or a tuple literal that held run-time values:
        // its length is a compile-time fact, so the unpack reads its elements by constant index
        // (snapshotted first, like any tuple literal). A heap list or a buffer parameter has no
        // length known here and keeps the refusal below.
        if (stmt.Value is VariableExpr arrVe && stmt.StarredIndex < 0
            && ResolveArrayVar(arrVe.Name) is { } arrFixed && arrFixed.Size > 0
            && !bytearrayParams.Contains(arrFixed.Name)
            && !(variableTypes.TryGetValue(arrFixed.Name, out var arrVt) && arrVt == DataType.GC_REF)
            && !listVarElemTypes.ContainsKey(arrFixed.Name))
        {
            var arrElems = Enumerable.Range(0, arrFixed.Size)
                .Select(k => (Expression)new IndexExpr(arrVe, new IntegerLiteral(k)) { Line = arrVe.Line, Column = arrVe.Column })
                .ToList();
            VisitTupleUnpack(new TupleUnpackStmt(
                stmt.Targets, new TupleExpr(arrElems), stmt.StarredIndex)
                { Line = stmt.Line, Column = stmt.Column, Length = stmt.Length });
            return;
        }

        // `w, h = struct.unpack(fmt, buf)` -- including into attributes, as
        // adafruit_framebuf writes `self.font_width, self.font_height =
        // struct.unpack("BB", self._font.read(2))`. unpack is a compile-time sequence
        // of per-field reads; rewriting it to the literal tuple lets BOTH target
        // shapes through the paths below (the attribute walk needs a written-out
        // tuple, the name path snapshots the elements) and lets a romfs read buffer
        // answer them (RFC 0008).
        if (stmt.Value is CallExpr unpackRhs
            && TryStructUnpackSeq(unpackRhs, out var unpackSeqElems, out _))
        {
            VisitTupleUnpack(new TupleUnpackStmt(
                stmt.Targets, new TupleExpr(unpackSeqElems), stmt.StarredIndex)
                { Line = stmt.Line, Column = stmt.Column, Length = stmt.Length });
            return;
        }

        if (TryUnpackIntoAttributes(stmt)) return;

        string QualifyTarget(string name)
        {
            // A target a module global claims must take the global's key: `main` IS the
            // module's top level, so `main.diff` mints a second storage cell the reads
            // (which resolve `diff`) never see -- the write then looks dead and the
            // optimizer deletes it.
            return QualifyBoundName(name);
        }

        // Every target is bound here, whichever shape the right-hand side takes; the
        // undefined-name check reads this and nothing else about tuple targets.
        foreach (var t in stmt.Targets)
        {
            string tFrameKey = QualifyBoundNameCore(t);
            string tBookKey = KeyDecidedByPass("QualifyBoundName", t,
                () => BookkeepingKey(t, tFrameKey));
            MarkBound(tFrameKey, tBookKey);
        }

        if (stmt.Value is TupleExpr tup)
        {
            int nTup = tup.Elements.Count;
            int nTgt = stmt.Targets.Count;

            if (stmt.StarredIndex < 0)
            {
                // "Tuple size mismatch" states that the two sides differ without saying what
                // either side is, so the reader has to count the program back. Print both
                // counts and which side is which.
                if (nTup != nTgt)
                    // With more values than targets the first surplus one is the value with
                    // nowhere to go, and it is a node. With fewer there is no surplus element,
                    // and a TupleExpr carries no position of its own, so that direction stays
                    // caretless rather than marking an innocent element.
                    throw UserError(
                        $"tuple unpacking size mismatch: {nTgt} target{(nTgt == 1 ? "" : "s")} on the "
                        + $"left ({string.Join(", ", stmt.Targets)}), {nTup} "
                        + $"value{(nTup == 1 ? "" : "s")} on the right",
                        nTup > nTgt ? tup.Elements[nTgt] : null);
                // Python evaluates the whole RHS tuple before assigning, so snapshot
                // each runtime value first. Otherwise `a, b = b, a` would assign a = b and
                // then read the already-overwritten a. The snapshot must be a named Variable,
                // not a Temporary: the linear copy-propagation forwards a temp aliasing a
                // variable past that variable's reassignment (it would turn `b = snap` back
                // into `b = a` after `a = ...`), whereas a variable-to-variable copy is left to
                // the CFG-aware pass, whose dataflow correctly kills the alias when the source
                // is redefined. The name is globally unique (tempCounter), so it never collides.
                var snapshots = new List<Val>(nTup);
                var eltVals = new List<Val>(nTup);
                foreach (var el in tup.Elements)
                {
                    Val v = VisitExpression(el);
                    eltVals.Add(v);
                    if (v is Variable or Temporary)
                    {
                        DataType st = GetValType(v);
                        var snap = new Variable($"__unpack{NextTempSerial()}", st);
                        variableTypes[snap.Name] = st;
                        Emit(new Copy(v, snap));
                        snapshots.Add(snap);
                    }
                    else snapshots.Add(v);
                }
                // The elements are read, the targets not yet written -- CPython's
                // order. The rebind sweep lives here and not at the top: run before
                // the snapshot it would have made `a, b = b, a` read the binding
                // `a` had already lost, not the one it still held.
                foreach (var unpacked in stmt.Targets) ForgetBindingFacts(unpacked);
                for (int k = 0; k < nTgt; ++k)
                {
                    string qualified = QualifyTarget(stmt.Targets[k]);
                    // An element that IS an instance -- `x, y = (p, 6)` -- has no
                    // byte a scalar slot can copy. The target becomes another NAME
                    // for the object, the same binding `x = p` writes one
                    // statement away, so `x.a` resolves instead of the byte the
                    // object never wrote landing in the slot (silentfix5).
                    string? eltSrc = eltVals[k] switch
                    {
                        Variable evv => evv.Name,
                        Temporary etv => etv.Name,
                        _ => null,
                    };
                    string? eltAnchor = eltSrc != null
                        && ClassedInstanceAnchor(FollowAliases(eltSrc))
                            ? FollowAliases(eltSrc) : null;
                    if (eltAnchor != null)
                    {
                        variableAliases[qualified] = eltAnchor;
                        if (instanceClasses.TryGetValue(eltAnchor, out var eltCls) && eltCls != null)
                            instanceClasses[qualified] = eltCls;
                        virtualInstances.Add(qualified);
                        continue;
                    }
                    if (eltSrc != null && ProducedInstanceClassOf(eltVals[k]) != null)
                    {
                        // A produced carrier (`x, y = (Pair(1, 2), 6)`): the temp
                        // holds the class and the alias resolves through it.
                        variableAliases[qualified] = eltSrc;
                        virtualInstances.Add(qualified);
                        continue;
                    }
                    // An element an instance may reach on only SOME paths -- the
                    // `x` a merge left half-scalar -- cannot alias (the scalar arm
                    // needs the copy) nor copy (the object arm wrote no byte).
                    // Refuse it like the return sites do.
                    if (MaybeInstanceClassOfExpr(tup.Elements[k]) is { } upMaybeCls)
                        throw UserError(
                            $"tuple unpack target '{stmt.Targets[k]}' cannot be an "
                            + $"instance of '{ShortClassNameOf(upMaybeCls)}': "
                            + InstanceIsFlattened, tup.Elements[k]);
                    DataType dt = variableTypes.TryGetValue(qualified, out var t) ? t
                        : InferredSlot(qualified, GetValType(snapshots[k]));
                    variableTypes[qualified] = dt;
                    Emit(new Copy(snapshots[k], new Variable(qualified, dt)));
                    // A tuple-unpack target rebinds its own name, so whichever of
                    // "proven scalar" / "is a buffer" an EARLIER binding left behind
                    // must go first (PyMCU-review round 5) -- re-established only when
                    // THIS element is itself a name already carrying one of the two,
                    // the same propagation a plain `x = y` copy does.
                    ForgetBufferVsScalarMarks(qualified);
                    if (tup.Elements[k] is VariableExpr unpackSrcVe)
                    {
                        string unpackSrcKey = !string.IsNullOrEmpty(currentInlinePrefix)
                            ? currentInlinePrefix + unpackSrcVe.Name
                            : (!string.IsNullOrEmpty(currentFunction)
                                ? currentFunction + "." + unpackSrcVe.Name
                                : unpackSrcVe.Name);
                        if (bytearrayParams.Contains(unpackSrcKey) || bytearrayParams.Contains(unpackSrcVe.Name))
                            bytearrayParams.Add(qualified);
                    }
                    // Any other shape a tuple element can be written as -- a direct
                    // subscript (`one, ignored = (buf[0], 0)`), a walrus, a ternary, a
                    // call to a function proven to always return one element -- is the
                    // same positive proof every other write site propagates.
                    if (ExpressionIsProvenScalarElement(tup.Elements[k]))
                        provenScalarElements.Add(qualified);
                    if (snapshots[k] is Constant c)
                    {
                        constantVariables[qualified] = c.Value;
                        // Interned ids start at 256, which is also a legal integer
                        // (PWM duties, Mode codes). A string unpack is the AST text
                        // or a name already bound as one -- never stringIdToStr[c.Value].
                        if (UnpackSourceString(tup.Elements[k], c) is { } text)
                            strConstantVariables[qualified] = text;
                        else
                            strConstantVariables.Remove(qualified);
                        floatConstantVariables.Remove(qualified);
                    }
                    else if (snapshots[k] is FloatConstant fc)
                    {
                        floatConstantVariables[qualified] = fc.Value;
                        constantVariables.Remove(qualified);
                        strConstantVariables.Remove(qualified);
                    }
                    else constantVariables.Remove(qualified);
                }
            }
            else
            {
                int nFixed = nTgt - 1;
                // The right-hand side, which is the side that is short. The targets are the
                // count the reader declared and the RHS is what failed to match it.
                if (nTup < nFixed) throw UserError("Not enough values to unpack", stmt.Value);
                int starIdx = stmt.StarredIndex;
                int starCount = nTup - nFixed;

                for (int k = 0; k < starIdx; ++k)
                {
                    Val v = VisitExpression(tup.Elements[k]);
                    // Each target is swept right before its own write, the same
                    // invalidation the unstarred path runs after the snapshot.
                    ForgetBindingFacts(stmt.Targets[k]);
                    string qualified = QualifyTarget(stmt.Targets[k]);
                    DataType fixedT = variableTypes.TryGetValue(qualified, out var ft) ? ft
                        : InferredSlot(qualified, DataType.UINT8);
                    variableTypes[qualified] = fixedT;
                    Emit(new Copy(v, new Variable(qualified, fixedT)));
                    if (v is Constant c) constantVariables[qualified] = c.Value;
                }

                ForgetBindingFacts(stmt.Targets[starIdx]);
                string starName = QualifyTarget(stmt.Targets[starIdx]);
                arraySizes[starName] = starCount;
                bufferLogicalLen[starName] = starCount;
                arrayElemTypes[starName] = DataType.UINT8;
                for (int k = 0; k < starCount; ++k)
                {
                    int srcIdx = starIdx + k;
                    Val v = VisitExpression(tup.Elements[srcIdx]);
                    string elemKey = starName + "__" + k;
                    Emit(new Copy(v, new Variable(elemKey, DataType.UINT8)));
                    if (v is Constant c) constantVariables[elemKey] = c.Value;
                    variableTypes[elemKey] = DataType.UINT8;
                }

                int nAfter = nTgt - starIdx - 1;
                for (int k = 0; k < nAfter; ++k)
                {
                    int srcIdx = starIdx + starCount + k;
                    Val v = VisitExpression(tup.Elements[srcIdx]);
                    ForgetBindingFacts(stmt.Targets[starIdx + 1 + k]);
                    string qualified = QualifyTarget(stmt.Targets[starIdx + 1 + k]);
                    DataType afterT = variableTypes.TryGetValue(qualified, out var at) ? at
                        : InferredSlot(qualified, DataType.UINT8);
                    variableTypes[qualified] = afterT;
                    Emit(new Copy(v, new Variable(qualified, afterT)));
                    if (v is Constant c) constantVariables[qualified] = c.Value;
                }
            }
        }
        else if (stmt.Value is CallExpr or MemberAccessExpr)
        {
            // A call (`a, b = f()`) or a property read (`a, b = self.color_raw` -- a
            // MemberAccessExpr whose getter is expanded inline) both deliver their tuple
            // through lastTupleResults; the expansion binds one result slot per element.
            pendingTupleCount = stmt.Targets.Count;
            if (stmt.StarredIndex >= 0)
                throw UserError("Starred expressions not supported with inline multi-return.",
                    stmt.Value is CallExpr ce ? ce.Callee : stmt.Value);

            // A RHS that never expands a tuple return must not see the list a previous
            // unpack left behind -- its count could coincidentally match the targets.
            lastTupleResults = new List<string>();
            lastTupleResultBuffers = null;
            lastTupleResultLocalBuffers = null;
            Val ignored = VisitExpression(stmt.Value);
            pendingTupleCount = 0;

            var unpackSlots = new List<string>(lastTupleResults);
            var unpackBufs = lastTupleResultBuffers;
            var unpackLocal = lastTupleResultLocalBuffers;
            lastTupleResults.Clear();
            lastTupleResultBuffers = null;
            lastTupleResultLocalBuffers = null;
            if (unpackSlots.Count != stmt.Targets.Count)
                throw UserError($"Expected {stmt.Targets.Count} tuple results, got {unpackSlots.Count}");

            // The call has delivered its tuple; the targets rebind now, so the
            // rebind sweep every other write runs applies here too -- a name that
            // carried a possible instance into this statement (`x, y = f()` after
            // a merge) is a tuple-result binding from here on.
            foreach (var unpacked in stmt.Targets) ForgetBindingFacts(unpacked);

            // `return buf, buf`: two slots answer the SAME object, so a second
            // target resolving to storage a previous slot already materialised
            // binds that first destination -- copying again would make `a is b`
            // false and `a[0] = 9` invisible through `b`.
            var unpackSrcToDst = new Dictionary<string, string>();
            for (int k = 0; k < stmt.Targets.Count; ++k)
            {
                string srcName = unpackSlots[k];
                string dstName = QualifyTarget(stmt.Targets[k]);
                // `rom, diff = f()` where element k of the callee's `return` was its
                // fixed buffer: no scalar ever lived at the slot name -- the Copy
                // below would read the buffer's name as a byte and land nothing --
                // so the target binds to the returned storage the way `rom = f()`
                // does one level up (VisitAssign's ReturnedBuffer path). A buffer
                // born in the callee's frame is one cell every call shares: the
                // target takes the bytes home as its OWN storage, or `a` and `b`
                // off two calls read the last write twice. Storage that outlives
                // the call keeps the alias, which is the object identity CPython
                // gives it -- reads AND writes then reach the buffer it names.
                if (unpackBufs is { }
                    && unpackBufs.TryGetValue(k, out var unpackBuf))
                {
                    string canonBuf = FollowAliases(unpackBuf);
                    if (unpackSrcToDst.TryGetValue(canonBuf, out var firstDst))
                        BindSequenceAlias(dstName, firstDst);
                    else
                    {
                        if (unpackLocal?.Contains(k) == true)
                            EmitSequenceCopy(dstName, canonBuf);
                        else
                            BindSequenceAlias(dstName, canonBuf);
                        unpackSrcToDst[canonBuf] = dstName;
                    }
                    // The target is rebound: a None it held before this statement no longer
                    // describes it, and when the slot carries a presence byte (a return that
                    // answers None on another path) the byte travels to the target, which is
                    // what `if rom:` and the next call's Optional parameter read.
                    foreach (string noneKey in ScopedNameKeys(stmt.Targets[k]).Append(dstName))
                        noneValuedNames.Remove(noneKey);
                    if (optionalTagSlots.TryGetValue(srcName, out var bufSrcTag))
                    {
                        string bufDstTag = dstName + "$tag";
                        variableTypes[bufDstTag] = DataType.UINT8;
                        Emit(new Copy(bufSrcTag, new Variable(bufDstTag, DataType.UINT8)));
                        optionalTagSlots[dstName] = new Variable(bufDstTag, DataType.UINT8);
                        if (optionalMembersByName.TryGetValue(srcName, out var bufSrcMembers))
                            optionalMembersByName[dstName] = bufSrcMembers;
                    }
                    else if (optionalTagSlots.TryGetValue(dstName, out var bufDstOwnTag))
                    {
                        // The call this expansion folded had no path that answers None, so the
                        // buffer is there: a target that already carries a presence byte (it was
                        // None before) says so, or its next `if rom:` reads the old byte.
                        Emit(new Copy(new Constant(0), bufDstOwnTag));
                    }
                    // The next call that passes this target on as an Optional buffer reads its
                    // base from the companion pointer (CarryOptionalTagToParam).
                    // The copy above filed the storage under the target's own key; a module-level
                    // target (`rom` replayed inside main) is aliased to a scoped spelling that has
                    // no array, so the scoped lookup alone answers nothing and the companion
                    // pointer the next call reads was never set.
                    if (optionalTagSlots.ContainsKey(dstName)
                        && (ResolveArrayVar(dstName)
                            ?? (arraySizes.TryGetValue(dstName, out int ownSz)
                                ? (dstName, ownSz) : ((string, int)?)null)) is { } dstArr)
                    {
                        variableTypes[dstName + "$ptr"] = GcPtrWidth();
                        Emit(new Copy(new ArrayBase(dstArr.Name), new Variable(dstName + "$ptr", GcPtrWidth())));
                    }
                    continue;
                }
                // A return element that is itself a compile-time sequence -- `a, t, c =
                // parse(...)` where parse bound a name to (r, g, b) -- has no scalar
                // slot on the callee side. It arrives as a sequence binding on the
                // result slot's name and becomes one on the target's, which is what
                // `t[i]` and `len(t)` read.
                if (constSequenceBindings.TryGetValue(srcName, out var retSeq))
                {
                    constSequenceBindings[dstName] = retSeq;
                    constantVariables.Remove(dstName);
                    continue;
                }
                // An undeclared target inherits the result slot's width, so a callee annotated
                // `-> (uint8, uint16)` does not get its second value truncated to 8 bits. A
                // slot that carries a constant but no declared type sizes to that constant.
                DataType dt = variableTypes.TryGetValue(dstName, out var t) ? t
                    : InferredSlot(dstName, variableTypes.TryGetValue(srcName, out var st) ? st
                        : constantVariables.TryGetValue(srcName, out int scv)
                            ? WidestElemType(new List<int> { scv }) : DataType.UINT8);
                variableTypes[dstName] = dt;
                // The slot is read at the width the callee wrote it. Naming it at the TARGET's
                // width filed one slot under two widths (an `int` the callee wrote at 16 bits,
                // read at the 32 an unannotated local widened to), and the backend homes a name
                // once; the Copy itself widens or truncates into the target.
                DataType slotDt = variableTypes.TryGetValue(srcName, out var declaredSlotDt) ? declaredSlotDt : dt;
                Emit(new Copy(new Variable(srcName, slotDt), new Variable(dstName, dt)));
                if (constantVariables.TryGetValue(srcName, out int cVal)) constantVariables[dstName] = cVal;
                if (strConstantVariables.TryGetValue(srcName, out var slotText)) strConstantVariables[dstName] = slotText;
                // RFC 0015: a buffer element's length crosses the unpack with the
                // pointer -- `rom, diff = f()` where the callee's slot names a
                // bytearray leaves rom answering len() through its own pair fact.
                NoteBufferLen(dstName, BufferLenOfName(srcName));

                // The tuple-return counterpart of a buffer-Optional parameter's tag
                // (ResolveTupleReturnBufferOptionalSlots / Statements.cs's tuple-return
                // writer): the result slot carries a sibling presence byte, and this
                // unpack target's own tag storage was already minted the same way at this
                // expansion's setup (CollectExpansionTupleReturnBufferOptionalTargets) --
                // only the VALUE needs copying here, on every unpack, so a later call
                // passing `dstName` back finds the right byte regardless of which of the
                // callee's own returns actually fired at run time.
                if (optionalTagSlots.TryGetValue(srcName, out var srcTagVal))
                {
                    string dstTagSlot = dstName + "$tag";
                    variableTypes[dstTagSlot] = DataType.UINT8;
                    Emit(new Copy(srcTagVal, new Variable(dstTagSlot, DataType.UINT8)));
                    optionalTagSlots[dstName] = new Variable(dstTagSlot, DataType.UINT8);
                    if (optionalMembersByName.TryGetValue(srcName, out var srcMembers))
                        optionalMembersByName[dstName] = srcMembers;
                    bytearrayParams.Add(dstName);
                }
            }
        }
        else
        {
            // A starred target is the construct that is missing here, and it is on the LEFT.
            // Blaming the right-hand side sent the reader to change a value that was fine
            // (`first, *rest = data`, with data a declared fixed-size array). Name the star.
            if (stmt.StarredIndex >= 0)
            {
                string plain = stmt.Targets.Count > 1
                    ? stmt.Targets[stmt.StarredIndex == 0 ? 1 : 0]
                    : "first";
                throw UserError(
                    $"starred unpacking target '*{stmt.Targets[stmt.StarredIndex]}' is only supported "
                    + "when the right-hand side is a tuple literal, because '*' collects a "
                    + "variable number of values and there is no run-time list to collect them "
                    + $"into. Take the elements you need by index instead (`{plain} = <sequence>[0]`, "
                    + "and so on).",
                    stmt.Value);
            }

            // The RHS in both of the two above: each message says what the right-hand side has
            // to be, so the caret marks the right-hand side that is not it. The target list is
            // legal in every one of these and marking it would send the reader to rewrite the
            // half that is correct.
            throw UserError(
                "Tuple unpacking RHS must be a tuple literal or an inline function call returning "
                + "a tuple; unpacking an array or another sequence by name is not supported. "
                + "Assign each target from its index instead.",
                stmt.Value);
        }
    }

    private void VisitClassDef(ClassDef classNode)
    {
    } // Only scanned


    /// <summary>
    /// The elements behind a name bound to a sequence: an unannotated `base = [1, 2, 3]`
    /// binding, or the literal an annotated `base: uint8[4] = [...]` was built from.
    /// </summary>
    private List<Expression>? ElementsOfNamedSequence(string name)
    {
        if (ResolveConstSequence(name) is { } bound) return bound;

        var keys = new List<string?>
        {
            !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix + name : null,
            !string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : null,
            !string.IsNullOrEmpty(currentModulePrefix) ? currentModulePrefix + name : null,
            name,
        };
        // A module-level literal array of an imported module is filed under its
        // `__module_init` (`mod___module_init.X`), a spelling the scope prefixes above do
        // not produce. Same module-membership restriction as ResolveConstSequence.
        foreach (var mp in OwningModulePrefixes())
            keys.Add(mp + "__module_init." + name);

        foreach (var key in keys)
        {
            if (key != null && arrayLiteralElements.TryGetValue(key, out var elems)) return elems;
        }
        return null;
    }

}