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
using PyMCU.Common.Models;
using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    // Maps AST BinaryOp to IR BinaryOp (only for ops that have IR equivalents)
    private static BinaryOp MapBinaryOp(Frontend.BinaryOp op) => op switch
    {
        Frontend.BinaryOp.Add => BinaryOp.Add,
        Frontend.BinaryOp.Sub => BinaryOp.Sub,
        Frontend.BinaryOp.Mul => BinaryOp.Mul,
        Frontend.BinaryOp.Div => BinaryOp.Div,
        Frontend.BinaryOp.FloorDiv => BinaryOp.FloorDiv,
        Frontend.BinaryOp.Mod => BinaryOp.Mod,
        Frontend.BinaryOp.Pow => BinaryOp.Pow,
        Frontend.BinaryOp.Equal => BinaryOp.Equal,
        Frontend.BinaryOp.NotEqual => BinaryOp.NotEqual,
        Frontend.BinaryOp.Less => BinaryOp.LessThan,
        Frontend.BinaryOp.Greater => BinaryOp.GreaterThan,
        Frontend.BinaryOp.LessEq => BinaryOp.LessEqual,
        Frontend.BinaryOp.GreaterEq => BinaryOp.GreaterEqual,
        Frontend.BinaryOp.BitAnd => BinaryOp.BitAnd,
        Frontend.BinaryOp.BitOr => BinaryOp.BitOr,
        Frontend.BinaryOp.BitXor => BinaryOp.BitXor,
        Frontend.BinaryOp.LShift => BinaryOp.LShift,
        Frontend.BinaryOp.RShift => BinaryOp.RShift,
        _ => throw new Exception($"BinaryOp {op} has no IR equivalent"),
    };

    // Maps AST UnaryOp to IR UnaryOp
    private static UnaryOp MapUnaryOp(Frontend.UnaryOp op) => op switch
    {
        Frontend.UnaryOp.Negate => UnaryOp.Neg,
        Frontend.UnaryOp.Not => UnaryOp.Not,
        Frontend.UnaryOp.BitNot => UnaryOp.BitNot,
        _ => throw new Exception($"UnaryOp {op} has no IR equivalent"),
    };

    // Maps AST AugOp to IR BinaryOp
    private static BinaryOp MapAugOp(AugOp op) => op switch
    {
        AugOp.Add => BinaryOp.Add,
        AugOp.Sub => BinaryOp.Sub,
        AugOp.Mul => BinaryOp.Mul,
        AugOp.Div => BinaryOp.Div,
        AugOp.FloorDiv => BinaryOp.FloorDiv,
        AugOp.Mod => BinaryOp.Mod,
        AugOp.BitAnd => BinaryOp.BitAnd,
        AugOp.BitOr => BinaryOp.BitOr,
        AugOp.BitXor => BinaryOp.BitXor,
        AugOp.LShift => BinaryOp.LShift,
        AugOp.RShift => BinaryOp.RShift,
        _ => throw new Exception($"AugOp {op} has no IR equivalent"),
    };

    // Maps AST AugOp to the AST BinaryOp, for an augmented assignment rewritten as
    // `target = target OP value`.
    private static PyMCU.Frontend.BinaryOp AstBinaryOp(AugOp op) => op switch
    {
        AugOp.Add => PyMCU.Frontend.BinaryOp.Add,
        AugOp.Sub => PyMCU.Frontend.BinaryOp.Sub,
        AugOp.Mul => PyMCU.Frontend.BinaryOp.Mul,
        AugOp.Div => PyMCU.Frontend.BinaryOp.Div,
        AugOp.FloorDiv => PyMCU.Frontend.BinaryOp.FloorDiv,
        AugOp.Mod => PyMCU.Frontend.BinaryOp.Mod,
        AugOp.BitAnd => PyMCU.Frontend.BinaryOp.BitAnd,
        AugOp.BitOr => PyMCU.Frontend.BinaryOp.BitOr,
        AugOp.BitXor => PyMCU.Frontend.BinaryOp.BitXor,
        AugOp.LShift => PyMCU.Frontend.BinaryOp.LShift,
        AugOp.RShift => PyMCU.Frontend.BinaryOp.RShift,
        _ => throw new Exception($"AugOp {op} has no AST equivalent"),
    };

    private bool IsConstType(string type)
    {
        return type == "const" || (type.StartsWith("const[") && type.EndsWith("]"));
    }

    private Temporary MakeTemp(DataType type = DataType.UINT8)
    {
        // Inside an inline expansion the temp keeps the ordinary `tmp_{n}` spelling --
        // the MIR a program emits is the same one it emitted before pooling existed --
        // and the canonical key goes to canonicalTemps instead: the allocator folds
        // "d{depth}_t{k}" slots shared with every other expansion at that depth. The
        // merge is safe because a temp's live range stays inside its own expansion and
        // two same-depth expansions never overlap (a nested expansion is strictly
        // deeper). The adafruit_ht16k33 matrix wing minted ~1800 unpooled tmp_N in
        // main alone and needed 4KB of static data on a 2KB chip.
        // A name that outlives its frame must come from MakeGlobalTemp instead.
        if (inlineStack.Count > 0 && currentInlinePrefix.Length > 0)
        {
            string name = $"tmp_{NextTempSerial()}";
            canonicalTemps[name] = $"d{inlineDepth}_t{inlineStack[^1].TempNext++}";
            return new Temporary(name, type);
        }
        return new Temporary($"tmp_{NextTempSerial()}", type);
    }

    // A temp the caller keeps reading after the expansion's frame is gone (a lazily
    // minted ResultTemp/ResultTagTemp): it must NOT join canonicalTemps, because the
    // allocator folds every entry onto the shared `d{depth}_t{k}` slot -- two
    // expansions whose results are both live would silently share one address.
    private Temporary MakeGlobalTemp(DataType type = DataType.UINT8)
        => new($"tmp_{NextTempSerial()}", type);

    private static string DataTypeToSuffixStr(DataType dt)
    {
        return dt switch
        {
            DataType.UINT8 => "uint8",
            DataType.UINT16 => "uint16",
            DataType.UINT32 => "uint32",
            DataType.INT8 => "int8",
            DataType.INT16 => "int16",
            DataType.INT32 => "int32",
            // Without this a FLOAT argument spelled itself "uint8", so `f(2.5)` could never
            // exact-match `f(x: float)` and every float call fell through to the arity
            // fallback (PyMCU#182).
            DataType.FLOAT => "float",
            _ => "uint8",
        };
    }

    public static string BuildOverloadSuffix(List<Param> parameters)
    {
        string suffix = "";
        bool first = true;
        foreach (var p in parameters)
        {
            if (p.Name == "self") continue;
            if (!first) suffix += "_";
            first = false;
            suffix += string.IsNullOrEmpty(p.Type) ? "uint8" : p.Type;
        }

        return string.IsNullOrEmpty(suffix) ? "void" : suffix;
    }

    private DataType InferExprType(Expression expr)
    {
        switch (expr)
        {
            case FloatLiteral:
                return DataType.FLOAT;
            case BooleanLiteral:
                break;
            case IntegerLiteral il:
                if (il.Unsigned) return DataType.UINT32;
                if (il.Value < short.MinValue) return DataType.INT32;
                if (il.Value < sbyte.MinValue) return DataType.INT16;
                if (il.Value < 0) return DataType.INT8;
                if (il.Value <= byte.MaxValue) break;
                if (il.Value <= ushort.MaxValue) return DataType.UINT16;
                return DataType.UINT32;
            case VariableExpr varExpr:
            {
                // Try the same qualifications the read side uses: the inline prefix, then the
                // enclosing function, then the bare name. Only the first was tried, so a plain
                // function LOCAL was never found -- it is registered as `main.x`, not `x` -- and
                // every such argument silently inferred UINT8. `x: float` then spelled itself
                // "uint8" for overload selection, so `math.floor(x)` could not exact-match
                // `floor(x: float)` and fell through to the arity fallback (PyMCU#182).
                foreach (var start in new[]
                {
                    string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + varExpr.Name,
                    string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + varExpr.Name,
                    varExpr.Name,
                })
                {
                    if (start == null) continue;
                    var key = start;
                    for (var i = 0; i < 20; ++i)
                    {
                        if (variableTypes.TryGetValue(key, out var type)) return type;
                        if (variableAliases.TryGetValue(key, out var alias))
                            key = alias;
                        else
                            break;
                    }
                }

                break;
            }
            case BinaryExpr bin:
            {
                var lt = InferExprType(bin.Left);
                var rt = InferExprType(bin.Right);
                return (DataType)Math.Max((int)lt, (int)rt);
            }
            case IndexExpr ix when ix.Target is VariableExpr ixv:
            {
                // `xs[0]` inside a literal: the element type of the indexed list is
                // the read's type -- `[p[0], 0]` infers uint16, not the uint8 a
                // missed lookup would default to.
                string ixKey = ResolveListVarQualified(ixv.Name);
                if (ixKey.Length > 0 && listVarElemTypes.TryGetValue(ixKey, out var ixElem))
                    return ixElem;
                break;
            }
            // RFC 0015 (buffers carry their length) / RFC 0001 (zero-copy instances): a
            // constructor call (`OneWireAddress(rom)` appended to a `List[OneWireAddress]`)
            // has no case here at all, so it fell to the UINT8 default below -- wrong for a
            // single-field class whose one field is a buffer (needs the pointer's real
            // width, 16 bits on AVR) or any wider scalar. A single-field class collapses to
            // that field's own value (RFC 0001 Model B handle), so the call's width IS the
            // field's declared width; a multi-field class has no scalar width to give here
            // (its elements need a boxed/slot list, not this), so it is left alone, keeping
            // every existing list-of-numbers append exactly as wide as it already was.
            case CallExpr callCtor when ClassNameOf(callCtor.Callee) is { } ctorCls
                && classFieldLayout.TryGetValue(QualifiedClassKey(ctorCls), out var ctorLayout)
                && ctorLayout.Count == 1:
                return DataTypeExtensions.StringToDataType(ctorLayout[0].Type);
        }

        return DataType.UINT8;
    }

    private string MakeLabel()
    {
        return $"L_{NextLabelSerial()}";
    }

    private void Emit(Instruction inst)
    {
        // Value-tracking aliases (a = b for plain scalars) are only valid straight-line:
        // at a control-flow join the aliased copy may not have executed on every path, so
        // following it would read (or index by!) the wrong variable. Clear them at labels,
        // exactly like PropagateCopies clears var-consts. Structural aliases (self, params,
        // nonlocal) are not value-tracking and survive.
        if (inst is Label && valueTrackingAliases.Count > 0)
        {
            foreach (var k in valueTrackingAliases) variableAliases.Remove(k);
            valueTrackingAliases.Clear();
        }
        if (optionalModuleGlobals.Count > 0 && inst is Call or IndirectCall) EndNarrowingAcrossCall(inst);
        NoteInstructionForIndexChecks(inst);
        // RFC 0015: a Copy moves the pointer half of a buffer pair, so the
        // length fact rides with it -- the pair is a VALUE, not a name
        // property. A Copy from a name with no fact clears the target's (the
        // rebind ended its buffer life); a Variable/Constant fact is shared
        // outright while a Temporary one mints the target's own `__len` slot
        // (the scratch it names can be dead by the time the fact is read).
        if (inst is Copy { Dst: Variable or Temporary } cp)
        {
            string copyDst = cp.Dst is Variable cdv ? cdv.Name : ((Temporary)cp.Dst).Name;
            Val? copyFact = BufferLenOfVal(cp.Src);
            // A pointer slot registered as a buffer by declaration -- a buffer-Optional parameter
            // (RFC 0009/0016) or a RegisterPointerBuffer name (a record handle's `__ptrbuf`) --
            // that takes a pointer with no length fact (the loop-carried `rom$ptr` companion, the
            // handle itself) is set to point somewhere; that does not end its life as a buffer.
            bool declaredBufferPtr = copyFact == null && bytearrayParams.Contains(copyDst)
                && (arraySizes.ContainsKey(copyDst)
                    || (optionalMembersByName.TryGetValue(copyDst, out var optMembers)
                        && optMembers.Any(m => m is "bytearray" or "bytes")));
            if (!declaredBufferPtr)
            {
                if (copyFact is Temporary) NoteBufferLen(copyDst, copyFact);
                else ShareBufferLen(copyDst, copyFact);
            }

            // An arena OFFSET scalar moves the same way: `r[0]`'s tuple slot, an
            // iret_ result slot, `x = buf` -- every new holder of the value is a
            // name `buf[i]`/`len(buf)` resolves through arena.read8, exactly the
            // propagation Assign.cs already performs for a VariableExpr source.
            // A copy from a non-arena source ends the dst's buffer life.
            if (cp.Src is Variable arenaCopySrc && arenaBufferNames.Contains(arenaCopySrc.Name))
            {
                arenaBufferNames.Add(copyDst);
                if (arenaBufferLenVar.TryGetValue(arenaCopySrc.Name, out var arenaCopyLen))
                    arenaBufferLenVar[copyDst] = arenaCopyLen;
            }
            else if (arenaBufferNames.Remove(copyDst))
                arenaBufferLenVar.Remove(copyDst);

            // The same move carries the rest of the value's metadata: a heap
            // list's element maps. `x = f()` keeps
            // the call's result temp as an alias target even when the
            // optimizer folds the copy into the call's own dst, so the maps
            // must live on `x` itself -- reads resolve the name, not the
            // temp the fold left unwritten.
            if (cp.Src is Variable or Temporary)
            {
                string copySrc = cp.Src is Variable csvv ? csvv.Name : ((Temporary)cp.Src).Name;
                // A destination that already carries its own element type keeps it:
                // `array.array("H", [0] * n)` files the uint16 type on the name before the
                // copy from the repeat's uint8 scratch list.
                if (listVarElemTypes.TryGetValue(copySrc, out var copyElemDt)
                    && !listVarElemTypes.ContainsKey(copyDst))
                {
                    listVarElemTypes[copyDst] = copyElemDt;
                    if (listVarElemClass.TryGetValue(copySrc, out var copyElemCls))
                        listVarElemClass[copyDst] = copyElemCls;
                    if (listInnerElemTypes.TryGetValue(copySrc, out var copyInnerDt))
                        listInnerElemTypes[copyDst] = copyInnerDt;
                    if (listElemRuntimeBufPair.Contains(copySrc))
                        listElemRuntimeBufPair.Add(copyDst);
                }
            }
        }
        NoteStrIdHolder(inst);
        CheckSlotWrite(inst);
        currentInstructions.Add(inst);
        if (inst is ExnRecordMark { Restore: true } recordMark)
            snapRestorePrefixes.Add(recordMark.Prefix);
    }

    /// <summary>
    /// Keeps <see cref="strIdHolders"/>: a slot is a str id holder from the call of a compiled
    /// function that returns a str, and a copy moves the fact to its destination or ends it.
    /// </summary>
    private void NoteStrIdHolder(Instruction inst)
    {
        static string? NameOf(Val v) => v switch { Variable x => x.Name, Temporary t => t.Name, _ => null };
        if (inst is Call { Dst: var cd } call && NameOf(cd) is { } callDst)
        {
            if (functionReturnTypes.TryGetValue(call.FunctionName, out var rt) && rt == "str"
                && !inlineFunctions.ContainsKey(call.FunctionName))
                strIdHolders.Add(callDst);
            else strIdHolders.Remove(callDst);
        }
        else if (inst is Copy { Dst: var dd } cp && NameOf(dd) is { } copyDst)
        {
            if (NameOf(cp.Src) is { } src && strIdHolders.Contains(src)) strIdHolders.Add(copyDst);
            else strIdHolders.Remove(copyDst);
        }
        else if (strIdHolders.Count > 0)
        {
            // Any other write into the slot ends the fact: it holds a number now.
            Val? written = inst switch
            {
                Unary x => x.Dst, Binary x => x.Dst, Bitcast x => x.Dst, LoadIndirect x => x.Dst,
                IndirectCall x => x.Dst, BitCheck x => x.Dst, AugAssign x => x.Target,
                ArrayLoad x => x.Dst, ArrayLoadFlash x => x.Dst, FlashLoadPtr x => x.Dst,
                BytearrayLoad x => x.Dst, GcAlloc x => x.Dst, _ => null,
            };
            if (written != null && NameOf(written) is { } w) strIdHolders.Remove(w);
        }
    }

    private void PropagateCtState(string src, string dst)
    {
        if (instanceClasses.TryGetValue(src, out var cls))
        {
            instanceClasses[dst] = cls;
            virtualInstances.Add(dst);
        }

        // Copy every descendant key. Nested instance fields are flattened two ways depending
        // on the access path: dotted ("inst._pin") and underscore-joined ("inst__pin", from
        // self._pin field access). Both must follow the instance to its new binding (e.g. a
        // for-in loop variable) or a nested method like self._pin.mode() loses its class and
        // degrades to an undefined CALL.
        void CopyDescendants<T>(Dictionary<string, T> map, string sep)
        {
            string sp = src + sep, dp = dst + sep;
            foreach (var kv in map.Where(kv => kv.Key.StartsWith(sp, StringComparison.Ordinal)).ToList())
                map[dp + kv.Key[sp.Length..]] = kv.Value;
        }

        foreach (var sep in new[] { ".", "_" })
        {
            CopyDescendants(constantVariables, sep);
            CopyDescendants(strConstantVariables, sep);
            CopyDescendants(floatConstantVariables, sep);
            CopyDescendants(constantAddressVariables, sep);
            CopyDescendants(instanceClasses, sep);
            // A field holding a RUN-TIME value has no constant to copy: it is an alias onto
            // the variable that holds it. Leaving those behind bound the loop variable to a
            // field name nothing ever wrote, so `for o in objs: o.g()` read zero.
            CopyDescendants(variableAliases, sep);
        }
    }

    /// <summary>
    /// Bind the unrolled loop variable to the instance at <paramref name="src"/> so a write
    /// through the loop name lands on the SAME object the element named. Copying the fields
    /// into a fresh binding made <c>for pin in (a, b): pin.direction = 1</c> write a copy
    /// that CleanCtState then discarded, leaving the original pins at 0 (inherited-property).
    /// Follow aliases: a hoisted <c>(a, b)</c> files <c>__ctseqN__k</c> as an alias of
    /// <c>a</c>, and the loop variable has to name <c>a</c>, not the hoist slot.
    /// </summary>
    private void BindLoopVarToInstance(string src, string dst)
    {
        // Both directions of the rebind: `for x in (p,)` after `x = 5` must not keep
        // the constant fold while x IS the object, and `for x in (p,)` after
        // `x = Pair()` must not keep the old object's facts either.
        ForgetInstanceFacts(dst);
        ForgetValueFacts(dst);
        string origin = src;
        var seen = new HashSet<string> { origin };
        while (variableAliases.TryGetValue(origin, out var next)
               && !string.IsNullOrEmpty(next) && seen.Add(next))
            origin = next;
        variableAliases[dst] = origin;
        loopVarAliasKeys.Add(dst);
        if (instanceClasses.TryGetValue(origin, out var cls) && cls != null)
            instanceClasses[dst] = cls;
        else if (instanceClasses.TryGetValue(src, out cls) && cls != null)
            instanceClasses[dst] = cls;
    }

    /// <summary>
    /// Bind <paramref name="dst"/> to the instance at <paramref name="src"/> for one unrolled
    /// iteration: carry the compile-time state across, then COPY the fields that live in a
    /// run-time variable. Those have nothing in the compile-time maps to carry, so without the
    /// copies the loop variable named fields that nothing had ever written and every read came
    /// back zero.
    /// </summary>
    private void BindInstanceForIteration(string src, string dst)
    {
        // The loop variable IS the element (a reference, as in Python): a store through it, a mutating
        // method and a read after the loop all reach the element. A field copy made the writes vanish.
        if (instanceClasses.ContainsKey(src))
        {
            BindLoopVarToInstance(src, dst);
            loopInstanceAliases.Add(dst);
            return;
        }
        // The stale marks of the binding dst replaces die first (same rebind rule as
        // BindLoopVarToInstance): an earlier scalar fold or an earlier class on the
        // name must not describe this iteration's instance.
        ForgetInstanceFacts(dst);
        ForgetValueFacts(dst);
        PropagateCtState(src, dst);

        if (!instanceClasses.TryGetValue(src, out var cls) || cls == null) return;
        if (!classFieldLayout.TryGetValue(cls, out var layout)) return;

        foreach (var (field, type, _) in layout)
        {
            string from = src + "_" + field, to = dst + "_" + field;
            if (constantVariables.ContainsKey(to) || variableAliases.ContainsKey(to)) continue;
            if (!classFieldLayout.ContainsKey(type)) // a nested instance is carried, not copied
            {
                DataType dt = DataTypeExtensions.StringToDataType(type);
                variableTypes[to] = dt;
                // An Optional field is a payload plus its `$tag` byte. The copy carries the tag, and the
                // payload only when the tag says there is one: a None field has no payload to read, and
                // reading its slot (never written) was a read-never-written the verifier rightly flags.
                if (EnsureUnionField(from, cls, field, out var fieldMembers))
                {
                    EnsureUnionField(to, cls, field, out _);
                    variableTypes[to + "$tag"] = DataType.UINT8;
                    var fromTag = new Variable(from + "$tag", DataType.UINT8);
                    string noPayload = MakeLabel();
                    if (NoneIndex(fieldMembers) >= 0)
                        Emit(new JumpIfEqual(fromTag, new Constant(NoneIndex(fieldMembers)), noPayload));
                    variableTypes[to] = variableTypes.TryGetValue(from, out var pdt) ? pdt : dt;
                    Emit(new Copy(new Variable(from, variableTypes[to]), new Variable(to, variableTypes[to])));
                    Emit(new Label(noPayload));
                    Emit(new Copy(fromTag, new Variable(to + "$tag", DataType.UINT8)));
                    continue;
                }
                Emit(new Copy(new Variable(from, dt), new Variable(to, dt)));
            }
        }
    }

    /// <summary>
    /// A name about to be bound (or unbound) forgets the facts that made it answer
    /// as -- or maybe as -- an instance: the definite class, the merge's "an arm
    /// left it one" class, a produced-carrier stamp, the scalar-view mask, and the
    /// alias that carried them. Every rebind runs this so the old binding's object
    /// cannot leak into the new value's reads; the instance binders re-establish
    /// what the new value earns.
    /// </summary>
    private void ForgetInstanceFacts(string key)
    {
        instanceClasses.Remove(key);
        maybeInstanceClasses.Remove(key);
        producedInstanceClasses.Remove(key);
        scalarMaskedNames.Remove(key);
        // The anchor marks too: NamesInstanceAnchor answers "is an instance" from
        // virtualInstances/slotInstances/factory handles/romfs alone, so a stale
        // entry here kept a rebound name resolving to the object's storage even
        // after its class was gone.
        virtualInstances.Remove(key);
        factoryHandleInstances.Remove(key);
        slotInstances.Remove(key);
        romfsHandles.Remove(key);
        if (!writeThroughAliases.Contains(key))
            variableAliases.Remove(key);
    }

    /// <summary>
    /// The spellings under which a write to <paramref name="name"/> files its state:
    /// the expansion-local key inside an inline frame, the function-local key in a
    /// plain function, and the module-global key (<c>currentModulePrefix + name</c>,
    /// the bare name in the entry module) only when the write can actually land on
    /// the module binding -- module-init/`main` scope, or a `global name`
    /// declaration. A bare name inside any other scope is a DIFFERENT binding (a
    /// local or param shadows it; non-main functions cannot write a global without
    /// `global`), so instance identity must not be cleared there: a stdlib local
    /// `b` otherwise unmarked the entry module's own `b = Pin(...)`.
    /// </summary>
    private IEnumerable<string> WriteBindingSpellings(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix))
            yield return currentInlinePrefix + name;
        else if (!string.IsNullOrEmpty(currentFunction))
            yield return currentFunction + "." + name;

        string moduleKey = currentModulePrefix + name;
        if ((string.IsNullOrEmpty(currentInlinePrefix)
             && (string.IsNullOrEmpty(currentFunction) || currentFunction == "main"
                 || currentFunction.EndsWith("___module_init", StringComparison.Ordinal)))
            || currentFunctionGlobals.Contains(name))
            yield return moduleKey;
    }

    /// <summary>
    /// The mirror of <see cref="ForgetInstanceFacts"/>: a name being bound to an
    /// INSTANCE drops the scalar value-facts of the binding it replaces, or a read
    /// of the object folds to whatever an earlier `x = 5` left. <paramref name="keepStr"/>
    /// spares the string records (const text and the runtime-decided alternatives)
    /// when the same statement's preamble already filed the NEW binding's text under
    /// this key. <paramref name="keepRuntimeStr"/> spares the runtime-string buffer
    /// record, which the f-string path reads back mid-statement for its self-reference
    /// snapshot before overwriting it.
    /// </summary>
    private void ForgetValueFacts(string key, bool keepStr = false, bool keepRuntimeStr = false,
        bool keepTupleMark = false)
    {
        constantVariables.Remove(key);
        localConstantValues.Remove(key);
        if (!keepStr)
        {
            strConstantVariables.Remove(key);
            multiStrVariables.Remove(key);
            // multiStrCandidates stays: the pre-scan decides once that the name can
            // hold several texts and therefore needs a materialized slot. A rebind
            // can end the multi-str VALUE (multiStrVariables) but not the slot the
            // scan committed to -- nothing re-stamps it after the scan.
        }
        if (!keepRuntimeStr)
        {
            runtimeStrVars.Remove(key);
            arraySizes.Remove(key);
            bufferLogicalLen.Remove(key);
            arrayElemTypes.Remove(key);
        }
        floatConstantVariables.Remove(key);
        constSequenceBindings.Remove(key);
        noneValuedNames.Remove(key);
        dictLiteralBindings.Remove(key);
        setLiteralBindings.Remove(key);
        namedTupleElements.Remove(key);
        arrayLiteralElements.Remove(key);
        // A list an imported module binds is filed once, by the prescan, under that module's
        // key; the module's own binding statement reaches here with the same key, and must not
        // drop what the prescan filed for the functions that read it.
        if (!importedConstListKeys.Contains(key)) moduleConstLists.Remove(key);
        literalSeqElemKinds.Remove(key);
        literalSequenceArrays.Remove(key);
        inferredLiteralLists.Remove(key);
        promotedEmptyLists.Remove(key);
        listLiteralParams.Remove(key);
        listLiteralParamScopes.Remove(key);
        rangeBoundSequences.Remove(key);
        // tupleBoundNames survives a RHS that is itself a tuple literal: the mark is a
        // fact of the NEW binding's shape, already recorded by the sequence preamble
        // (NoteSequenceMutability) before this sweep ran.
        if (!keepTupleMark) tupleBoundNames.Remove(key);
        rowViews.Remove(key);
        romfsViews.Remove(key);
        gridDims.Remove(key);
        gridRowAliases.Remove(key);
        ctArrayConstElements.Remove(key);
        // A REAL element type dies with the binding (`x = [1,2]` then `x = 5`
        // makes `return x` look list-typed to the caller). A pending UNKNOWN
        // stays: the scan seeds it for names it saw bound to `[]` and later
        // appended, and a non-list rebind on the way to that `x = []`
        // (`received = None` ahead of the loop) must not empty the slot the
        // join restores from its snapshot.
        if (listVarElemTypes.TryGetValue(key, out var elemDt) && elemDt != DataType.UNKNOWN)
            listVarElemTypes.Remove(key);
        listInnerElemTypes.Remove(key);
        arrayViewBase.Remove(key);
        arrayViewOffset.Remove(key);
        instanceArrayClass.Remove(key);
        instanceArrayStride.Remove(key);
        loopFunctionAliases.Remove(key);
        lambdaVariableNames.Remove(key);
        // The pointer and flash-string records (constantAddressVariables,
        // runtimePtrVars, flashStrPtrVars) stay: they describe the NAME's declared
        // shape, not the old binding's value. A `p: ptr[u8]` name rebinding its
        // address (`p = ptr(0x620)`) is still the same pointer.
    }

    /// <summary>
    /// Names a compile-time binding was ever live for, noted per frame: a frame's facts are
    /// recorded when the frame is forgotten, so CompileTimeOnlyNames reads a decision made
    /// while the frame was live, not whatever the last expansion happened to leave behind.
    /// </summary>
    private readonly HashSet<string> compileTimeRecorded = new(StringComparer.Ordinal);

    /// <summary>
    /// Notes every name under <paramref name="prefix"/> (all names when null) that a positive
    /// compile-time binding table holds right now. The tables are the ones CompileTimeOnlyNames
    /// treats as bindings; FunctionObject names are program-wide registrations, not frame facts.
    /// </summary>
    private void RecordCompileTimeFacts(string? prefix)
    {
        bool Under(string k) => prefix == null
            || (k.StartsWith(prefix, StringComparison.Ordinal) && k.Length > prefix.Length
                && (k[prefix.Length] == '.' || k[prefix.Length] == '_'));
        void Note(IEnumerable<string> keys)
        {
            foreach (var k in keys) if (Under(k)) compileTimeRecorded.Add(k);
        }
        Note(instanceClasses.Keys); Note(slotInstances.Keys); Note(constSequenceBindings.Keys);
        Note(dictLiteralBindings.Keys); Note(setLiteralBindings.Keys); Note(listLiteralParams.Keys);
        Note(arrayLiteralElements.Keys); Note(namedTupleElements.Keys); Note(instanceArrayClass.Keys);
        // noneValuedNames stays out: a name bound to None has no storage at all, so a read of its slot is a bug
        // the verifier must see, not a placeholder read.
        Note(constantVariables.Keys); Note(constantAddressVariables.Keys);
        Note(floatConstantVariables.Keys); Note(localConstantValues.Keys);
        Note(strConstantVariables.Keys); Note(runtimeStrVars.Keys); Note(bufferLogicalLen.Keys);
        Note(multiStrVariables.Keys); Note(multiStrCandidates.Keys);
    }

    /// <summary>An expansion's prefix is about to be reused: note what its frame knew, then forget it.</summary>
    private void ForgetExpansionFrame(string prefix)
    {
        RecordCompileTimeFacts(prefix);
        CleanCtState(prefix);
    }

    private void CleanCtState(string dst)
    {
        instanceClasses.Remove(dst);
        maybeInstanceClasses.Remove(dst);
        producedInstanceClasses.Remove(dst);
        scalarMaskedNames.Remove(dst);

        void RemoveDescendantsSet(HashSet<string> set, string sep)
        {
            string dp = dst + sep;
            foreach (var k in set.Where(k => UnderDst(k, dp)).ToList())
                set.Remove(k);
        }

        static bool UnderDst(string k, string dp)
        {
            if (!k.StartsWith(dp, StringComparison.Ordinal)) return false;
            // `dst_` names the flattened fields of an instance `dst`, which carry no further
            // dot. A dot after it is a deeper frame: `inline1.f_helper.seq` is a sibling of
            // `inline1.f`, never a field of it.
            if (dp[^1] == '_' && k.AsSpan(dp.Length).Contains('.')) return false;
            // `__ctseqN` is minted from a counter no later expansion
            // re-uses, so its elements can never be stale state: they
            // are either escaped storage (a field aliases them) or
            // unreferenced. Removing them broke `self.segments = [Pin..
            // for ..]` the moment a second __init__ shared the prefix.
            // Two shapes must both be recognized: `scope.__ctseqN` (the
            // text right after dp, or after the last '.') and the
            // underscore-joined super() scheme `inline4___init_____ctseqN`.
            // A dst ending in '_' (the discard name `_` qualifies to it)
            // makes dp end in "__", which ate `__ctseqN__k` one underscore
            // deep under the remainder-only check.
            if (k.AsSpan(dp.Length).StartsWith("__ctseq", StringComparison.Ordinal)
                || IsCtSeqKey(k)) return false;
            return true;
        }

        static bool IsCtSeqKey(string k)
        {
            // `scope.__ctseqN` under the dotted scheme; under the underscore scheme the
            // element is `scope___ctseqN` -- a "__ctseq" segment split out on '_'
            // boundaries would split inside the name itself, so look for the marker
            // right after a '.' or '_' separator instead.
            for (int i = 0; i <= k.Length - 7; ++i)
            {
                if (k[i] != '_' && k[i] != '.') continue;
                if (k.AsSpan(i + 1).StartsWith("__ctseq", StringComparison.Ordinal)) return true;
            }
            return k.StartsWith("__ctseq", StringComparison.Ordinal);
        }

        // Every binding table of BranchState is frame state: the list lives next to the
        // snapshot (ScopedFactMaps, ScopedFactSets), so a table added there is scoped here with it.
        foreach (var sep in new[] { ".", "_" })
        {
            foreach (var map in ScopedFactMaps())
            {
                string dp = dst + sep;
                foreach (var k in map.Keys.Cast<string>().Where(k => UnderDst(k, dp)).ToList())
                    map.Remove(k);
            }
            foreach (var set in ScopedFactSets()) RemoveDescendantsSet(set, sep);
            RemoveDescendantsSet(promotableEmptyLists, sep);
            RemoveDescendantsSet(promotedEmptyLists, sep);
            RemoveDescendantsSet(inferredLiteralLists, sep);
            // A `const[...]` local of the previous expansion: the next one binds the
            // same name afresh, and may bind it as an ordinary variable (a method of
            // another class shares the prefix when the two have the same name).
            RemoveDescendantsSet(declaredConstants, sep);
        }
    }

    // Carry the chip file's declared geometry into the IR, which is the only channel
    // a backend has to it. DeviceConfig spells "not declared" as 0 for historical
    // reasons; DeviceGeometry spells it as null, so a backend that needs a number it
    // was never given fails the build instead of compiling for a chip with no flash.
    private static DeviceGeometry GeometryOf(DeviceConfig config) => new()
    {
        Chip       = !string.IsNullOrEmpty(config.Chip) ? config.Chip : config.TargetChip,
        RamSize    = config.RamSize    > 0 ? config.RamSize    : null,
        FlashSize  = config.FlashSize  > 0 ? config.FlashSize  : null,
        EepromSize = config.EepromSize > 0 ? config.EepromSize : null,
    };

    /// Names the file an error was raised IN when the error did not name one itself.
    ///
    /// `UserError` attaches `File`; the typed classes (`ValueError`, `TypeError`, ...) are
    /// constructed directly and none of them does, so their line and column came from the AST
    /// node, which belongs to whichever module the code is in, while the renderer fell back to
    /// the entry file. Two halves from two files, which is the pair #227 fixed for the
    /// `UserError` path and this one never had. Issue #230.
    ///
    /// Here rather than at each of the 27 sites: `currentSourcePath` is a field, so unwinding
    /// does not restore it, and at this catch it still holds the value it had at the throw. One
    /// place covers every direct throw inside IR generation, including one added later.
    ///
    /// `LocationIsFinal` is the opt-out, and it has to be a property rather than the exception
    /// class: the deliberate site in `VisitRaise` throws `ArchitectureError`, which is also one
    /// of the compiler-generated classes, so nothing about the type distinguishes them.
    ///
    /// Not covered, and not reachable from here: the three in `Optimizer.cs` and the two in
    /// `CanFailAnalyzer.cs`, which run in later phases.
    public ProgramIR Generate(
        ProgramNode mainAst,
        Dictionary<string, ProgramNode> importedModules,
        DeviceConfig config,
        List<string>? sourceLines = null,
        Dictionary<string, List<string>>? moduleSourceLines = null,
        HashSet<string>? projectModules = null,
        Dictionary<string, string>? modulePaths = null)
    {
        try
        {
            WidthSeeds?.BeginRun();
            return GenerateCore(mainAst, importedModules, config, sourceLines,
                                moduleSourceLines, projectModules, modulePaths);
        }
        catch (PyMCU.Common.CompilerError e)
            when (!e.LocationIsFinal && e.File == null && !string.IsNullOrEmpty(currentSourcePath))
        {
            throw new PyMCU.Common.CompilerError(
                e.TypeName, e.Message, e.Line, e.Column, e.Length) { File = currentSourcePath };
        }
    }

    /// <summary>
    /// The keys of <paramref name="importedModules"/>, ordered so every module comes after
    /// every OTHER module it directly imports (that is itself in the map). Insertion order in
    /// the map is BFS-by-discovery, not dependency order, and scanning a module before a base
    /// class it inherits from is scanned leaves that base's field layout and methods
    /// unregistered -- see the call site.
    ///
    /// A depth-first post-order walk: a module is appended only after every import it names
    /// has been visited, so each of its own dependencies is already in the output by the time
    /// it is. An import cycle cannot make this loop (`visiting` catches it and the edge is
    /// just not waited on), and a module absent from the map (the standard library, a package
    /// not part of THIS scan) is not a node here, so its imports are silently skipped rather
    /// than resolved.
    /// </summary>
    private static List<string> TopologicallySortModules(Dictionary<string, ProgramNode> importedModules)
    {
        var order = new List<string>(importedModules.Count);
        var visited = new HashSet<string>();
        var visiting = new HashSet<string>();

        void Visit(string modName)
        {
            if (visited.Contains(modName) || !importedModules.TryGetValue(modName, out var ast)) return;
            if (!visiting.Add(modName)) return; // cycle: this module is already on the stack
            foreach (var imp in ast.Imports)
                Visit(imp.ModuleName);
            visiting.Remove(modName);
            visited.Add(modName);
            order.Add(modName);
        }

        // Original map order as the outer loop, so two modules with no dependency relation
        // to each other keep their prior relative order (stable, not just topological).
        foreach (var modName in importedModules.Keys)
            Visit(modName);

        return order;
    }

    /// Runs a pre-scan transform on one imported module with that module's file attached.
    ///
    /// AsyncTransform and NamedtupleTransform walk a bare <see cref="ProgramNode"/>: AST
    /// nodes carry a line and column but no file, so an error one of them raises keeps the
    /// module's position and falls back to the entry file's name -- `yield` inside a method
    /// of adafruit_irremote.py:226 was reported as main.py:226:5, a line that file does not
    /// have. The module's recorded path is the same answer <c>RecordSourcePaths</c> gives a
    /// function that survives the transform, so stamp it here for every error the transform
    /// did not already locate.
    private void TransformModule(string modName, ProgramNode ast, Action<ProgramNode> transform)
    {
        try
        {
            transform(ast);
        }
        catch (PyMCU.Common.CompilerError e)
            when (!e.LocationIsFinal && e.File == null
                  && PathOfModule(modName) is { Length: > 0 } modPath)
        {
            throw new PyMCU.Common.CompilerError(
                e.TypeName, e.Message, e.Line, e.Column, e.Length) { File = modPath };
        }
    }

    /// The passes that must see the tree as the parser and the frontend left it, run before any
    /// lowering: the whole-program scans that read pre-transform syntax, then the AST-to-AST
    /// transforms. The driver runs this as its own phase (AstTransformPhase); a caller that
    /// hands <see cref="Generate"/> an unprepared tree gets it run there. Either way it runs
    /// exactly once per generator.
    public void PrepareProgram(
        ProgramNode mainAst,
        Dictionary<string, ProgramNode> importedModules,
        DeviceConfig config,
        List<string>? sourceLines = null,
        Dictionary<string, List<string>>? moduleSourceLines = null,
        HashSet<string>? projectModules = null,
        Dictionary<string, string>? modulePaths = null,
        ProgramFacts? facts = null)
    {
        // Assign the PARAMETER, not only the field: inside this method the parameter shadows
        // the field, so every later use of the bare name saw the caller's null.
        projectModules ??= new HashSet<string>();
        this.projectModules = projectModules;
        this.importedModuleAsts = importedModules;
        this.mainProgramAst = mainAst;
        this.referencedNames = null;
        this.deviceConfig = config;
        this.sourceLines = sourceLines ?? new List<string>();
        this.moduleSourceLines = moduleSourceLines ?? new Dictionary<string, List<string>>();
        this.modulePaths = modulePaths ?? new Dictionary<string, string>();
        loopVarReadAfter.Clear();
        ScanLoopVarReadsAfter(mainAst, importedModules.Values);
        CollectWrittenSubscripts(mainAst, importedModules.Values);
        PromoteStoredModuleLists(mainAst, importedModules);
        CollectModuleFunctionAliases(mainAst, importedModules);
        RefuseMixedKindModuleGlobals(mainAst, importedModules);
        ScanModuleConstLists(mainAst, importedModules);

        // Does ANY handler in the program bind a name with `as`? A raise records the address
        // of its message only when one does, so a program without the form compiles to the
        // bytes it always did. The answer is whole-program and has to be settled before the
        // first raise is lowered, which is why it is taken here and not at each raise (#369).
        // It lives in ProgramFacts.ScanSyntax, taken from the same pre-transform tree.
        this.facts = facts ?? ProgramFacts.ScanSyntax(mainAst, importedModules.Values);

        // Desugar `async def` coroutines into ZCA state-machine classes before any
        // scanning, so the rest of the pipeline sees ordinary classes. Imported modules
        // transform first into a SHARED catalog of machine classes: a generator method
        // defined in a library (`Decoder.read` -> class `Decoder_read`) is consumed in
        // the entry file's `for v in d.read()`, which rewrites to `Decoder_read(d)` only
        // if the method-to-machine map and the class names reach the entry transform.
        var genUse = new PyMCU.Frontend.AsyncTransform.GenUse(
            new HashSet<string>(), new Dictionary<string, string>(),
            new HashSet<string>(), new HashSet<string>());
        // RFC 0014 family 7: an `async def` in the program's own files is the coroutine
        // machinery the ATmega software time base serves (asyncio.ticks() reads the same
        // counter). Report it before the transform below erases the syntax -- the driver
        // used to learn this by scanning source text.
        if ((deviceConfig.TargetChip.StartsWith("atmega", StringComparison.OrdinalIgnoreCase)
                || deviceConfig.TargetChip.StartsWith("ch32v003", StringComparison.OrdinalIgnoreCase))
            && (mainAst.Functions.Any(f => f.IsAsync)
                || importedModules.Any(m => projectModules.Contains(m.Key)
                                            && m.Value.Functions.Any(f => f.IsAsync))))
            Logger.NeedsTimebase();

        foreach (var m in importedModules)
        {
            string modPrefix = m.Key.Replace('.', '_') + "_";
            TransformModule(m.Key, m.Value,
                ast => PyMCU.Frontend.AsyncTransform.TransformProgram(ast, genUse, modPrefix));
        }
        PyMCU.Frontend.AsyncTransform.TransformProgram(mainAst, genUse);

        // `Name = namedtuple("Name", ("a", "b"))` is a ZCA class, not a heap type. Rewrite
        // every module before TypeInference / scan see the assignment as a call.
        PyMCU.Frontend.NamedtupleTransform.TransformProgram(mainAst);
        foreach (var m in importedModules)
            TransformModule(m.Key, m.Value, PyMCU.Frontend.NamedtupleTransform.TransformProgram);

        // The scans that read the tree the transforms leave.
        this.facts = this.facts.ScanTransformed(mainAst, importedModules.Values);

        prepared = true;
    }

    private bool prepared;

    private ProgramIR GenerateCore(
        ProgramNode mainAst,
        Dictionary<string, ProgramNode> importedModules,
        DeviceConfig config,
        List<string>? sourceLines = null,
        Dictionary<string, List<string>>? moduleSourceLines = null,
        HashSet<string>? projectModules = null,
        Dictionary<string, string>? modulePaths = null)
    {
        if (!prepared)
            PrepareProgram(mainAst, importedModules, config, sourceLines, moduleSourceLines,
                           projectModules, modulePaths);
        prepared = false;
        // The parameter shadows the field below; PrepareProgram settled the non-null one.
        projectModules = this.projectModules;

        // Join the two maps the caller already provides, so a debug listing can be looked up
        // by the path a compiled function carries rather than by a module name reconstructed
        // from its mangled prefix. The reconstruction could never match a dotted name, and a
        // miss was silent: it fell back to the entry file and printed that file's text against
        // the module's line numbers (issue #179).
        this.sourceLinesByPath = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var kv in this.moduleSourceLines)
            if (this.modulePaths.TryGetValue(kv.Key, out var modPath) && modPath.Length > 0)
                this.sourceLinesByPath[modPath] = kv.Value;
        this.lastLine = -1;
        this.currentSourceFile = "";
        this.currentSourcePath = "";

        var irProgram = new ProgramIR { Device = GeometryOf(config) };

        // The names an absent optional import would have bound, from every module (#366). The
        // frontend recorded them as it folded each `try` to its handler, which is the last
        // moment anything knows: after that the import statement is gone and `I2CDeviceDriver`
        // is indistinguishable from a misspelling. One set for the whole program, because an
        // annotation in one module names what another module's try imported as often as not.
        typingOnlyNames.Clear();
        foreach (var n in mainAst.TypingOnlyNames) typingOnlyNames.Add(n);
        foreach (var modAst0 in importedModules.Values)
            foreach (var n in modAst0.TypingOnlyNames) typingOnlyNames.Add(n);
        typingOnlyValues.Clear();

        globals.Clear();
        mutableGlobals.Clear();
        staticFieldTypes.Clear();
        functionReturnTypes.Clear();
        functionParams.Clear();
        inlineFunctions.Clear();
        modules.Clear();
        functionsToCompile.Clear();
        intrinsicNames.Clear();
        pendingIsrRegistrations.Clear();
        pendingIsrExtraVectors.Clear();
        pendingIsrOrigins.Clear();
        pendingZcaIsrBindings.Clear();
        zcaHandlerAstNodes.Clear();
        pendingZcaSynthFunctions.Clear();
        externFunctionMap.Clear();
        canonicalTemps.Clear();
        pendingFlashData.Clear();
        classAttrInits.Clear();
        enumClassNames.Clear();

        foreach (var t in new[] { "uint8", "uint16", "uint32", "int8", "int16", "int32", "int" })
            intrinsicNames.Add(t);
        intrinsicNames.Add("print");
        intrinsicNames.Add("input");
        intrinsicNames.Add("len");
        intrinsicNames.Add("sum");
        intrinsicNames.Add("any");
        intrinsicNames.Add("all");
        intrinsicNames.Add("hex");
        intrinsicNames.Add("bin");
        intrinsicNames.Add("str");
        intrinsicNames.Add("pow");
        intrinsicNames.Add("zip");
        intrinsicNames.Add("reversed");
        intrinsicNames.Add("divmod");
        intrinsicNames.Add("bitcast");
        intrinsicNames.Add("gc_alloc");

        // RFC 0014 family 6: `__CHIP__`, `__FREQ__`/`F_CPU`, `__TIMEBASE__` are NOT
        // ambient constants. They answer through `from pymcu.chips import ...` in
        // ResolveBindingLadder, where the module that asks is the module whose own
        // import table is consulted.

        // Fill unannotated params/returns of outlined functions from call-site evidence
        // (safe integer-widening join) BEFORE scanning, so an unannotated helper no longer
        // silently defaults to uint8 and truncates wider arguments.
        RecordUnannotatedSignatures(mainAst, importedModules);
        PyMCU.Frontend.TypeInference.InferProgram(mainAst, importedModules.Values);
        // The same for a parameter every call hands a string: it is `str`.
        PyMCU.Frontend.StrParamInference.InferProgram(mainAst, importedModules.Values);
        ApplySignatureSeeds();

        // Shared with the import check, which has to know these resolve with or without an
        // import naming them (PyMCU.Common.BuiltinExceptionNames).
        foreach (var exn in PyMCU.Common.BuiltinExceptionNames.Codes)
            constantVariables[exn.Key] = exn.Value;

        CheckEntryRebindOrder(mainAst);
        foreach (var imp in mainAst.Imports)
        {
            if (imp.ModuleName == "pymcu.types")
            {
                intrinsicNames.Add("ptr");
                intrinsicNames.Add("const");
                intrinsicNames.Add("device_info");
                intrinsicNames.Add("inline");
                intrinsicNames.Add("naked");
                intrinsicNames.Add("interrupt");
                intrinsicNames.Add("asm");
                intrinsicNames.Add("compile_isr");
                intrinsicNames.Add("claim");
                intrinsicNames.Add("_set_irq_zca_arg");
                intrinsicNames.Add("funcref");
            }

            if (imp.WasStarImport)
            {
                CheckIntrospectionBinding("", imp, StarImportExpander.Star);
                starImports.Add((imp.ModuleName, new List<string>(imp.Symbols)));
            }

            if (imp.Symbols.Count == 0)
            {
                string modKey = string.IsNullOrEmpty(imp.ModuleAlias) ? imp.ModuleName : imp.ModuleAlias;
                modules[modKey] = new ModuleScope();
                // Map the used name (alias or real) to the real module so member/method
                // resolution mangles `t.sleep_ms` (import time as t) to time_sleep_ms.
                importedAliases[modKey] = imp.ModuleName;
                RegisterModuleAlias("", modKey, imp.ModuleName, null,
                                    moduleLevel: !imp.InFunctionScope);

                // `import alarm.time` binds `alarm`, not `alarm.time` -- CPython binds the
                // top-level package name in the importing namespace, so `alarm.time.X`
                // reads `alarm` first. Only the unaliased form does this: `import a.b as c`
                // binds `c` to the submodule itself.
                int topDot = imp.ModuleName.IndexOf('.');
                if (topDot > 0 && string.IsNullOrEmpty(imp.ModuleAlias))
                {
                    string top = imp.ModuleName.Substring(0, topDot);
                    if (!modules.ContainsKey(top))
                        modules[top] = new ModuleScope();
                    if (!importedAliases.ContainsKey(top))
                        importedAliases[top] = top;
                    RegisterModuleAlias("", top, top, null, moduleLevel: !imp.InFunctionScope);
                }
            }

            foreach (var sym in imp.Symbols)
            {
                CheckIntrospectionBinding("", imp, sym);
                string key = imp.Aliases.ContainsKey(sym) ? imp.Aliases[sym] : sym;
                // Re-export chase: `from pymcu.hal import Pin` where hal/__init__ itself
                // does `from pymcu.hal.gpio import Pin` must bind Pin to the DEFINING
                // module -- mangling against the facade produced an undefined
                // pymcu_hal_Pin. A module that defines the symbol itself ends the chase.
                importedAliases[key] = ResolveReExport(importedModules, imp.ModuleName, sym);
                // The original symbol is recorded for every `from` binding, not only the
                // `as` ones: a name absent from perModuleAliasToOriginal is a MODULE alias,
                // which is how `import pymcu.chips as c` stays distinct from
                // `from pymcu.chips import c` (RFC 0014 family 6).
                RegisterModuleAlias("", key, importedAliases[key], sym, moduleLevel: !imp.InFunctionScope);
                if (imp.Aliases.ContainsKey(sym))
                    aliasToOriginal[key] = sym;
            }
        }

        foreach (var kvp in importedModules)
        {
            var modName = kvp.Key;
            var modAst = kvp.Value;
            string ownPrefix = modName.Replace('.', '_') + "_";
            foreach (var imp in modAst.Imports)
            {
                if (imp.ModuleName == "pymcu.types")
                {
                    intrinsicNames.Add("ptr");
                    intrinsicNames.Add("const");
                    intrinsicNames.Add("device_info");
                    intrinsicNames.Add("inline");
                    intrinsicNames.Add("naked");
                    intrinsicNames.Add("interrupt");
                    intrinsicNames.Add("asm");
                    intrinsicNames.Add("compile_isr");
                intrinsicNames.Add("claim");
                    intrinsicNames.Add("_set_irq_zca_arg");
                }

                if (imp.WasStarImport)
                    CheckIntrospectionBinding(modName, imp, StarImportExpander.Star);

                foreach (var sym in imp.Symbols)
                {
                    CheckIntrospectionBinding(modName, imp, sym);
                    string key = imp.Aliases.ContainsKey(sym) ? imp.Aliases[sym] : sym;
                    // A sub-module's `from X import S` can name a symbol X only re-exports;
                    // chase it to the defining module the same way the entry file's imports
                    // are chased, or `pulse_delay_us` inside helper.py binds to the facade
                    // `pymcu.hal.pulse` and mangles to a function that was never compiled.
                    string resolvedMod = ResolveReExport(importedModules, imp.ModuleName, sym);
                    // This module's OWN binding, which no other module can take from it.
                    // The symbol is always passed: presence in perModuleAliasToOriginal is
                    // what marks the name as a `from` binding rather than a module alias.
                    RegisterModuleAlias(ownPrefix, key, resolvedMod, sym, moduleLevel: !imp.InFunctionScope);
                    // Don't overwrite aliases established by the main file — sub-module
                    // imports use the same flat dictionary and would otherwise shadow the
                    // user's own `from machine import Pin` with a stdlib-internal
                    // `from pymcu.hal.gpio import Pin` that lives in e.g. hal/__init__.py.
                    if (!importedAliases.ContainsKey(key))
                    {
                        importedAliases[key] = resolvedMod;
                        if (imp.Aliases.ContainsKey(sym))
                            aliasToOriginal[key] = sym;
                    }
                }

                // `import x as y` inside an imported module (no symbols). The entry loop
                // above registers these only for the entry file; a module imported
                // transitively (main imports B, B does `import A as a`) also needs its
                // alias mapped so `a.func()` mangles to A_func, not a_func.
                if (imp.Symbols.Count == 0)
                {
                    string modKey = string.IsNullOrEmpty(imp.ModuleAlias) ? imp.ModuleName : imp.ModuleAlias;
                    RegisterModuleAlias(ownPrefix, modKey, imp.ModuleName, null, moduleLevel: !imp.InFunctionScope);
                    if (!importedAliases.ContainsKey(modKey))
                        importedAliases[modKey] = imp.ModuleName;
                    if (!modules.ContainsKey(modKey))
                        modules[modKey] = modules.TryGetValue(imp.ModuleName, out var realScope)
                            ? realScope : new ModuleScope();

                    // Same top-name binding as the entry branch above: `import a.b` inside
                    // a module binds `a`, so a later `a.b.X` read inside that module finds it.
                    int topDot = imp.ModuleName.IndexOf('.');
                    if (topDot > 0 && string.IsNullOrEmpty(imp.ModuleAlias))
                    {
                        string top = imp.ModuleName.Substring(0, topDot);
                        RegisterModuleAlias(ownPrefix, top, top, null, moduleLevel: !imp.InFunctionScope);
                        if (!importedAliases.ContainsKey(top))
                            importedAliases[top] = top;
                        if (!modules.ContainsKey(top))
                            modules[top] = modules.TryGetValue(top, out var topScope)
                                ? topScope : new ModuleScope();
                    }
                }
            }
        }

        // The modules whose code the program emits -- used to answer "which module's import
        // table owns this name" without mistaking a module that imported nothing for the
        // nearest one that did (RFC 0014 family 6).
        allModulePrefixes.Clear();
        allModulePrefixes.Add("");
        foreach (var mn in importedModules.Keys)
            allModulePrefixes.Add(mn.Replace('.', '_') + "_");

        // Which `Cls.ATTR` the program writes, gathered across EVERY module before any of them
        // is scanned. ScanGlobals decides there and then whether an ALL-CAPS class attribute
        // folds, and it runs on the imported modules first, so a write in the entry file was
        // not yet visible when the class that owns the attribute was scanned (#272).
        // Taken in ProgramFacts.ScanTransformed, off the same tree: nothing between there and
        // here rewrites a statement, only the types the inference fills in.

        // Track which AST objects have already been scanned so that the same
        // physical module file loaded under two different qualified names
        // (e.g. "time" via `import time` AND "pymcu.time" via
        // `from pymcu.time import …`) is only scanned once.  For the alias
        // name we still need all inline functions to be accessible under the
        // alias prefix (e.g. pymcu_time_delay_ms) so we copy them after the
        // canonical scan rather than running ScanFunctions a second time.
        var astToCanonicalPrefix = new Dictionary<ProgramNode, string>(ReferenceEqualityComparer.Instance);

        // Scan every module's OWN imports before the module itself, so a class's base --
        // when the base lives in a module this one imports, rather than the module the base
        // is used FROM -- is already fully scanned (its field layout and its methods
        // registered) by the time the subclass's class body is processed. Insertion order in
        // `importedModules` is BFS-by-discovery, not dependency order: an entry file that
        // imports `sub_mod`, whose own body then imports `base_mod`, adds `sub_mod` to the
        // map first and `base_mod` second -- and without this, `sub_mod` scanned first,
        // found nothing yet registered under `base_mod`'s prefix for `class Sub(Base): pass`
        // to inherit, and treated `Sub` as a class with an empty field layout, exactly as if
        // it truly took none of Base's constructor arguments (#391 again, from a different
        // cause: `MCP3008(spi, cs)`, whose class is defined in a different file from `MCP3xxx`,
        // the base it declares no `__init__` of its own and inherits from).
        var moduleScanOrder = TopologicallySortModules(importedModules);
        RefuseClassSpelledAsModule(mainAst, importedModules);
        RefuseRebindingAnImportedArray(mainAst, importedModules);
        HoistLoopCarriedLocals(mainAst, importedModules);
        RefuseReadBeforeLocalBinding(mainAst, importedModules);

        foreach (var modKey in moduleScanOrder)
        {
            var kvp = new KeyValuePair<string, ProgramNode>(modKey, importedModules[modKey]);
            var modName = kvp.Key;
            var modAst = kvp.Value;
            string modPrefix = modName.Replace('.', '_') + "_";

            if (astToCanonicalPrefix.TryGetValue(modAst, out var canonicalPrefix))
            {
                // Same AST already fully scanned under canonicalPrefix.
                // Share the same scope object so symbol-propagation loops
                // that look up modules[modName] still find the right entries.
                if (modules.TryGetValue(canonicalPrefix.Substring(0, canonicalPrefix.Length - 1), out var sharedScope))
                    modules[modName] = sharedScope;
                else
                    modules[modName] = new ModuleScope();

                // Propagate inline functions from canonical prefix to alias prefix
                // so callee resolution via importedAliases works for both names.
                var inlineAdds = new List<KeyValuePair<string, FunctionDef?>>();
                foreach (var fn in inlineFunctions)
                {
                    if (!fn.Key.StartsWith(canonicalPrefix)) continue;
                    string aliasKey = modPrefix + fn.Key.Substring(canonicalPrefix.Length);
                    if (!inlineFunctions.ContainsKey(aliasKey))
                        inlineAdds.Add(new KeyValuePair<string, FunctionDef?>(aliasKey, fn.Value));
                }
                foreach (var add in inlineAdds)
                {
                    inlineFunctions[add.Key] = add.Value;
                    string srcKey = canonicalPrefix + add.Key.Substring(modPrefix.Length);
                    if (functionParams.TryGetValue(srcKey, out var p)) functionParams.TryAdd(add.Key, p);
                    if (functionReturnTypes.TryGetValue(srcKey, out var rt)) functionReturnTypes.TryAdd(add.Key, rt);
                    if (functionParamTypes.TryGetValue(srcKey, out var pt)) functionParamTypes.TryAdd(add.Key, pt);
                    if (methodInstanceTypes.TryGetValue(srcKey, out var it)) methodInstanceTypes.TryAdd(add.Key, it);
                    // Keep the DEFINING module, the way the re-export copy below does:
                    // expanding `pymcu.time.delay_us` under the alias prefix made its
                    // internal `case "avr": _delay_us_avr(us)` look for a name only the
                    // canonical `time` scan registered -- a non-inline sibling never
                    // gets an alias entry, so the call resolved to nothing.
                    if (functionModulePrefix.TryGetValue(srcKey, out var mp)) functionModulePrefix.TryAdd(add.Key, mp);
                }
                // Propagate globals under the alias prefix too.
                var globAdds = new List<KeyValuePair<string, SymbolInfo>>();
                foreach (var g in globals)
                {
                    if (!g.Key.StartsWith(canonicalPrefix)) continue;
                    string aliasKey = modPrefix + g.Key.Substring(canonicalPrefix.Length);
                    if (!globals.ContainsKey(aliasKey))
                        globAdds.Add(new KeyValuePair<string, SymbolInfo>(aliasKey, g.Value));
                }
                foreach (var add in globAdds)
                    globals[add.Key] = add.Value;

                continue;
            }

            astToCanonicalPrefix[modAst] = modPrefix;
            modules[modName] = new ModuleScope();
            currentModulePrefix = modPrefix;
            int dotPos = modName.LastIndexOf('.');
            currentSourceFile = (dotPos != -1 ? modName.Substring(dotPos + 1) : modName) + ".py";
            currentSourcePath = PathOfModule(modName);
            ScanGlobals(modAst, modules[modName]);
            ScanFunctions(modAst, modules[modName]);
            RefuseCodegenDecoratorsOnExpandedFunctions(modAst);
        }

        foreach (var kvp in importedModules)
        {
            var modName = kvp.Key;
            var modAst = kvp.Value;
            if (!modules.TryGetValue(modName, out var scope))
            {
                // Module was not scanned in the first pass - this can happen if
                // importedModules was modified after the first foreach.
                // Create the scope now to avoid KeyNotFoundException.
                scope = new ModuleScope();
                modules[modName] = scope;
                currentModulePrefix = modName.Replace('.', '_') + "_";
                int dotPos2 = modName.LastIndexOf('.');
                currentSourceFile = (dotPos2 != -1 ? modName.Substring(dotPos2 + 1) : modName) + ".py";
                currentSourcePath = PathOfModule(modName);
                ScanGlobals(modAst, scope);
                ScanFunctions(modAst, scope);
                RefuseCodegenDecoratorsOnExpandedFunctions(modAst);
            }
            foreach (var imp in modAst.Imports)
            {
                if (modules.TryGetValue(imp.ModuleName, out var srcScope))
                {
                    foreach (var sym in imp.Symbols)
                    {
                        if (srcScope.Globals.TryGetValue(sym, out var globalSym))
                        {
                            scope.Globals[sym] = globalSym;
                        }
                        else if (srcScope.MutableGlobals.TryGetValue(sym, out var mutGlobalType))
                        {
                            scope.MutableGlobals[sym] = mutGlobalType;
                        }
                    }
                }
            }
        }

        // Propagate instanceClasses for `from X import Y` imports so that
        // GetValClass can find the ZCA class when user code uses imported
        // singletons via subscript (e.g. `from machine import mem8; mem8[addr]`).
        foreach (var imp in mainAst.Imports)
        {
            string modPrefix = imp.ModuleName.Replace('.', '_') + "_";
            foreach (var sym in imp.Symbols)
            {
                string key = imp.Aliases.ContainsKey(sym) ? imp.Aliases[sym] : sym;
                string importedKey = modPrefix + sym;
                if (instanceClasses.TryGetValue(importedKey, out var importedClass))
                    instanceClasses[key] = importedClass;
            }
        }

        currentModulePrefix = "";
        currentSourceFile = "main.py";
        // The entry file is what diagnostics are reported against by default, so it carries no
        // path of its own: an empty path means "the file the compiler was invoked on".
        currentSourcePath = "";

        // Record entry-file module-level `name = Ctor(...)` targets: their construction
        // is injected into main as module init, but later references resolve them as
        // module globals — the instance tracking must use the module key (SlotInstanceKey).
        foreach (var s in mainAst.GlobalStatements)
            if (s is AssignStmt { Target: VariableExpr tlTv, Value: CallExpr })
                topLevelInstanceTargets.Add(tlTv.Name);

        ScanGlobals(mainAst);
        ResolveStrFieldOtherStores();
        ScanFunctions(mainAst);
        // Whole-program write-count pre-scan for the proven power-of-two modulo rewrite
        // (Expr.cs). Purely structural, over the AST only -- see ProvenDivisors.cs.
        ScanWholeProgramConstantDivisors(mainAst);
        // Whole-program pre-pass: which functions' return value is proven to always be a
        // single scalar element of one of their own buffer parameters (Call.cs's
        // ArgumentIsScalarElement). See ProvenScalarReturn.cs.
        ComputeFunctionsReturnProvenScalar(mainAst);
        RefuseCodegenDecoratorsOnExpandedFunctions(mainAst);

        // The embedded runtime helpers are registered like scanned functions, so
        // they must wait until every module has been scanned -- a helper call
        // from any module's function resolves the same way.
        RegisterRuntimeHelpers();

        // AFTER the entry file's scan, which is the last one: a base class may be defined below
        // its subclass, or in a module scanned later, so this cannot run inside ScanFunctions (#279).
        CheckBaseClassNames();

        // Also after every module is scanned, for the same reason: whether an outlined
        // method's self.<sibling>() call can be forwarded statically depends on the sibling's
        // final outline-safety and on every override in the class tree, neither of which is
        // settled while the containing method is itself being scanned (#373).
        DemoteUnsafeOutlinedSelfCalls();

        // And the same ordering argument again: whether `v = a == b` binds a bool or a
        // dunder's return value is decidable only once every class's methods are in the
        // registry -- CollectBoolNames ran before any of them existed.
        foreach (var modKvp in importedModules)
            DemoteDunderBoundComparisons(modKvp.Value,
                astToCanonicalPrefix.TryGetValue(modKvp.Value, out var dpfx) ? dpfx : "");
        DemoteDunderBoundComparisons(mainAst, "");

        // Synthesize a `main` function from top-level executable statements when the
        // user has not written an explicit `def main():`.  This allows MicroPython-
        // and CircuitPython-style scripts that have no entry-point wrapper.
        // In application mode (!LibraryMode): any entry file with no explicit main gets
        // a synthetic one -- even if its top level contains only pure declarations
        // (imports, function defs, class defs) -- so the CRT's call to `main`
        // always resolves.
        // In library mode (LibraryMode): behave exactly as before -- a synthetic main
        // is emitted only when there are executable top-level statements or when the
        // file is import-only (imports but no functions and no global statements).
        // Before the entry file's module level is turned into main's body: the declarations in it
        // are replayed as stores, and an optional module global's has to carry its member list.
        RegisterOptionalModuleGlobals(mainAst, astToCanonicalPrefix);
        RegisterFunctionDispatchSlots();
        if (optionalModuleGlobals.Count > 0) ComputeTaggedGlobalWriters(mainAst, astToCanonicalPrefix);
        bool hasExplicitMain = mainAst.Functions.Any(f => f.Name == "main");
        if (!hasExplicitMain)
        {
            var executableStmts = mainAst.GlobalStatements
                .Where(s => !IsTopLevelPureDeclaration(s))
                .ToList();

            // A class body runs where it is written, so its attribute initializers go ahead of
            // the module's own statements, and ahead of anything that reads one (#270).
            if (classAttrInits.TryGetValue(mainAst, out var synthClassInit))
                executableStmts.InsertRange(0, synthClassInit);

            bool isImportOnly = mainAst.Imports.Count > 0
                && mainAst.Functions.Count == 0
                && mainAst.GlobalStatements.Count == 0;

            bool shouldEmitSyntheticMain;
            if (LibraryMode)
            {
                // Library mode: original behavior -- emit synthetic main only if there are
                // executable statements or it's an import-only file.
                shouldEmitSyntheticMain = executableStmts.Count > 0 || isImportOnly;
            }
            else
            {
                // Application mode: new behavior -- always emit synthetic main so the CRT
                // entry point always resolves.
                shouldEmitSyntheticMain = true;
            }

            if (shouldEmitSyntheticMain)
            {
                // An entry file with no executable statements still needs the main symbol
                // called by the CRT.
                var syntheticBlock = new Block();
                foreach (var s in executableStmts)
                    syntheticBlock.Statements.Add(s);

                var syntheticMain = new FunctionDef("main", new List<Param>(), "None", syntheticBlock);
                functionsToCompile.Insert(0,
                    new FunctionEntry { Prefix = "", Func = syntheticMain, SourceFile = "main.py", SourcePath = "" });
                functionReturnTypes["main"] = "None";
                functionParams["main"] = new List<string>();
                functionParamTypes["main"] = new List<DataType>();

                // A top-level script is an entry point too. Running an imported module's own
                // module level was wired to the explicit `def main():` branch only, so the
                // MicroPython and CircuitPython shape -- the one with no entry-point wrapper,
                // and the shape #117 was reported in -- still read every module-level value of
                // its imported modules as zero, with nothing to say so.
                EmitImportedModuleInit(syntheticMain, importedModules, astToCanonicalPrefix);
            }
        }
        else
        {
            // Explicit `def main()`. Module-level executable statements run at STARTUP,
            // before main()'s body -- mirroring Python, where the module body executes
            // before the entry point. (Previously they were rejected or silently dropped,
            // so a Pin/UART/sensor constructed at module scope never configured its
            // hardware -- only one constructed *inside* main did.)
            var mainFuncDef = mainAst.Functions.FirstOrDefault(f => f.Name == "main");
            if (mainFuncDef != null)
            {
                // Collect module-level statements with a runtime effect, in source order.
                // Pure declarations (imports, class defs, const/already-folded globals) are
                // skipped. A VarDecl initializer for a mutable global becomes an AnnAssign so
                // the global is actually written -- zero inits included: the AVR backend may
                // give a mutable global a register home, which BSS zeroing never touches, and
                // AVR registers power up undefined (the emulator zeroes them, real silicon
                // does not). Everything else -- AnnAssign SRAM arrays, plain constructions like
                // `led = Pin(...)`, bare calls, control flow -- runs as written.
                var moduleInit = new List<Statement>();

                // A class body runs where it is written, so its attribute initializers go
                // ahead of the module's own statements, and ahead of anything that reads
                // one (#270).
                if (classAttrInits.TryGetValue(mainAst, out var entryClassInit))
                    moduleInit.AddRange(entryClassInit);

                // Module-level statements written AFTER the explicit `main()` call. The call
                // marks where main's body runs, so everything below it runs after that body,
                // exactly as Python orders it -- see the self-call comment below (#301).
                var moduleTail = new List<Statement>();
                CallExpr? selfCall = null;
                int selfCallLine = 0;

                foreach (var s in mainAst.GlobalStatements)
                {
                    if (IsTopLevelPureDeclaration(s)) continue;

                    // `main()` at module level -- written by hand, or left by
                    // `if __name__ == "__main__": main()` once the guard folded away (the entry
                    // file IS __main__). It names the entry point PyMCU calls itself, so it is
                    // not lowered as a call: inserting one into main's own body made the cycle
                    // detector report `main -> main`, a recursion the user never wrote, for the
                    // most universal idiom in Python.
                    //
                    // It is not dropped either. It says WHERE main's body runs, and the
                    // statements below it run after that body. Dropping it ran them first
                    // instead, so `main(); print("END")` printed END before main's own output
                    // and nothing said so (#301).
                    if (IsEntryPointSelfCall(s, out var thisCall))
                    {
                        // Nothing has been lowered yet, so `currentStmtLine` is still 0 and a
                        // node with no column of its own would send the caret to line 1. The
                        // two refusals here are about a statement that is in hand: put its
                        // line where UserError looks for one.
                        int line = thisCall!.Line > 0 ? thisCall.Line : s.Line;
                        if (selfCall != null)
                        {
                            currentStmtLine = line;
                            throw UserError(
                                "main() is the entry point and runs once, so it cannot be "
                                + "called twice at module level. Move the second call's work "
                                + "into main, or rename the function and call it as often as "
                                + "you like.",
                                thisCall);
                        }
                        selfCall = thisCall;
                        selfCallLine = line;
                        continue;
                    }

                    if (s is VarDecl d)
                    {
                        if (d.Init != null
                            && mutableGlobals.ContainsKey(d.Name)
                            && !globals.ContainsKey(d.Name))
                            (selfCall == null ? moduleInit : moduleTail)
                                .Add(DeclarationInit(d, d.Name));
                        continue;
                    }
                    (selfCall == null ? moduleInit : moduleTail).Add(s);
                }

                // main's body is spliced in where the call is, not called, so a `return` in it
                // ends the program and the statements below the call never run. Python runs
                // them. There is no lowering of this shape that is both a splice and correct,
                // so it is refused where the reader can see both halves (#301).
                if (moduleTail.Count > 0 && BodyCanReturnEarly(mainFuncDef.Body))
                {
                    currentStmtLine = selfCallLine;
                    throw UserError(
                        "main() returns, and there is module-level code after the call to it. "
                        + "PyMCU runs main's body where the call is written, so a `return` "
                        + "would skip that code. Move it into main, or drop the `return`.",
                        selfCall);
                }

                // What the body the user wrote binds is main's own scope, not the module's: a
                // name assigned there without `global` is a local for the WHOLE body, even
                // when the module has a global of that name. Recorded before the splice puts
                // the module's statements, which do bind the global, in the same body.
                var userBound = new HashSet<string>();
                CollectAssignedNames(mainFuncDef.Body, userBound, intoNestedDefs: false);
                foreach (var tr in TypeInference.WalkStatements(mainFuncDef.Body).OfType<TryStmt>())
                    for (int h = 0; h < tr.Handlers.Count; h++)
                        if (tr.BoundName(h) is { Length: > 0 } excName) userBound.Add(excName);
                var userGlobalDecls = new HashSet<string>();
                CollectGlobalDeclarations(mainFuncDef.Body, userGlobalDecls);
                userMainLocals = userBound
                    .Where(n => !userGlobalDecls.Contains(n) && mutableGlobals.ContainsKey(n)).ToHashSet();
                // Python raises UnboundLocalError where such a name is read before the body
                // assigns it. Before this rule the read silently reached the module global,
                // so an ISR flag cleared in main (`if flag: flag = 0` with no `global`) worked
                // by accident; now it would read an empty local and never see the ISR. Refused
                // where the read is written. Only the first use in source order is looked at.
                var unbound = FirstReadBeforeLocalBinding(
                    mainFuncDef, mutableGlobals.Keys
                        .Concat(facts.ModuleGlobalNames.TryGetValue(mainAst, out var entryNames)
                                    ? entryNames : Enumerable.Empty<string>()).ToHashSet(),
                    mutableGlobals.Keys.ToHashSet());
                if (unbound is { } unboundFound)
                {
                    var (unboundRead, unboundInLoop) = unboundFound;
                    currentStmtLine = unboundRead.Line;
                    throw UserError(UnboundLocalMessage(unboundRead.Name, "main", unboundInLoop), unboundRead);
                }
                mainBody = mainFuncDef.Body;
                foreach (var s in moduleInit) splicedMainStmts.Add(s);
                foreach (var s in moduleTail) splicedMainStmts.Add(s);

                // Insert AFTER the build's auto-injected `_pymcu_*` preamble (clock_init,
                // millis_init, stdout) so module-level peripheral setup sees the final clocks
                // and stdout, but BEFORE the user's own main body.
                var body = mainFuncDef.Body.Statements;
                int at = 0;
                while (at < body.Count && IsInjectedPreamble(body[at])) at++;
                for (int i = moduleInit.Count - 1; i >= 0; i--)
                    body.Insert(at, moduleInit[i]);
                // A trailing `return` ahead of the spliced tail is Python's main() handing
                // control back to the module level: the tail still runs. Emitted as a Return
                // it would sit mid-body and cut the tail off at run time; as a terminated
                // sequence it would keep the tail from lowering at all. BodyCanReturnEarly
                // above already guaranteed this is the only `return` the spliced body holds.
                if (moduleTail.Count > 0 && body.Count > 0 && body[^1] is ReturnStmt trailing)
                {
                    body.RemoveAt(body.Count - 1);
                    if (trailing.Value != null)
                        body.Add(new ExprStmt(trailing.Value));
                }
                body.AddRange(moduleTail);

                // An import runs before the file that imports it, so this goes in AFTER the
                // entry module's own init and therefore ends up ahead of it.
                EmitImportedModuleInit(mainFuncDef, importedModules, astToCanonicalPrefix);
            }
        }

        foreach (var imp in mainAst.Imports)
        {
            if (modules.TryGetValue(imp.ModuleName, out var srcScope))
            {
                foreach (var sym in imp.Symbols)
                {
                    // A symbol that is already a known compile-time constant (e.g. the
                    // builtin exception codes ValueError=1, …, predefined regardless of
                    // import) must NOT be re-imported as a data global — doing so shadows
                    // the constant with an undefined symbol and breaks `raise ValueError`.
                    if (constantVariables.ContainsKey(sym)) continue;
                    // A pymcu.chips entry is a placeholder, never the value the build's
                    // flags decide -- the ladder's chip-fact arm is its only answer, and
                    // seeding one here would shadow it ahead of that arm. A write the
                    // file itself makes to the name BEFORE the import is a binding the
                    // import replaced (it must not answer either); a later write is the
                    // user's own and stays, like `__FREQ__ = 42` reading back 42.
                    if (imp.ModuleName == "pymcu.chips" && IsAmbientFactName(sym))
                    {
                        if (ModuleBindsBefore(mainAst, sym, imp.Line)) globals.Remove(sym);
                        continue;
                    }

                    // The entry file REBINDS the imported name itself: `from mod import X`
                    // then `X = 42` -- bare at the top level, inside an `if`, or via `global X`
                    // inside a function. CPython's X is 42 from that assignment on, not the
                    // defining module's; seeding `globals[sym]` (or leaving it to resolve
                    // through the defining module's own storage, the MutableGlobals branch
                    // below) unconditionally answered with the DEFINING module's value
                    // instead, on every program that rebinds an imported name. A write ONLY
                    // reachable through a bare top-level statement is already caught by
                    // ScanGlobals(mainAst) above (globals/mutableGlobals already carries
                    // `sym`), but one inside a nested block or a function is not -- that scan
                    // only walks direct top-level statements, so ProgramWritesName's own full
                    // walk (nested blocks, every function and method body) is asked directly
                    // instead of trusting those two tables to already know.
                    //
                    // NOT for a register (IsMemoryAddress): `from chip import PORTB` then
                    // `PORTB = 0x84` is not a rebind to honour, it is the exact mistake
                    // PtrGuardrailTests pins a refusal for ("PORTB.value", not a plain
                    // PORTB). That refusal is decided from the register's own globals entry
                    // once it is seeded; skipping the seed here because the program "writes"
                    // PORTB made the refusal never fire at all -- the register info has to
                    // reach generation for the write-side check to recognise it as one.
                    bool srcIsRegister = srcScope.Globals.TryGetValue(sym, out var regProbe)
                        && regProbe.IsMemoryAddress;
                    var (writeSite, onlyInsideFunction) = srcIsRegister
                        ? (null, false) : ProgramWritesName(mainAst, sym);
                    bool alreadySeeded = globals.ContainsKey(sym) || mutableGlobals.ContainsKey(sym);
                    if (!srcIsRegister && (alreadySeeded || writeSite != null))
                    {
                        // The rebind is reachable ONLY through a write ScanGlobals(mainAst)'s
                        // own top-level-only scan never saw (a `global` write inside a
                        // function, nothing backing it at module level), and the defining
                        // module folded this name as a pure compile-time constant -- no
                        // runtime storage at all, the ALL-CAPS convention. There is no slot
                        // either the module's own value or this rebind could live in without
                        // a cross-module mutability pass this compiler does not run: the
                        // module decides its own folding before this file's rebind is ever
                        // visible to it. Refuse by name, naming both fixes, rather than
                        // silently keep answering with the stale, folded value
                        // (PyMCU#rebindstr). A module-LEVEL write (even nested in an
                        // if/for/try/with) is NOT this shape -- onlyInsideFunction is false
                        // for it, and the existing generation-time resolution already
                        // answers it correctly without a slot seeded here at all.
                        if (onlyInsideFunction
                            && srcScope.Globals.ContainsKey(sym)
                            && !srcScope.MutableGlobals.ContainsKey(sym))
                        {
                            string moduleRef = !string.IsNullOrEmpty(imp.ModuleAlias)
                                ? imp.ModuleAlias : imp.ModuleName;
                            throw UserError(
                                $"'{sym}' is folded as a compile-time constant in the module "
                                + $"that defines it ('{imp.ModuleName}'), because nothing "
                                + $"there ever reassigns it. This file rebinds it only "
                                + $"through `global {sym}` inside a function, which this "
                                + "compiler cannot answer for: the defining module's folding "
                                + "is decided before an importer's rebind is visible to it. "
                                + $"Either give '{sym}' a real top-level assignment in this "
                                + $"file (`{sym} = ...` directly, not only inside a "
                                + $"function), or `import {imp.ModuleName}` and write/read "
                                + $"`{moduleRef}.{sym}` instead of the bare name.",
                                writeSite);
                        }
                        continue;
                    }

                    if (srcScope.Globals.TryGetValue(sym, out var globalSym))
                    {
                        globals[sym] = globalSym;
                    }
                    else if (srcScope.MutableGlobals.ContainsKey(sym))
                    {
                        // Deliberately NOT `mutableGlobals[sym] = type`. The name already has
                        // storage, under the defining module's own key, and giving it a second
                        // one here split the variable in two: the module initializer wrote the
                        // declared value into `<mod>_<sym>` while the module's own functions and
                        // this file both wrote and read the bare name, so the declared value was
                        // in the firmware and nothing could reach it. ResolveBinding resolves
                        // this name through importedAliases to the one slot that exists.
                    }
                }
            }
        }

        foreach (var kvp in importedModules)
        {
            var modName = kvp.Key;
            var modAst = kvp.Value;
            string dstPrefix = modName.Replace('.', '_') + "_";

            foreach (var imp in modAst.Imports)
            {
                if (!modules.ContainsKey(imp.ModuleName)) continue;

                string srcPrefix = imp.ModuleName.Replace('.', '_') + "_";

                foreach (var sym in imp.Symbols)
                {
                    if (imp.Aliases.ContainsKey(sym)) continue;

                    // Re-export a plain @inline function under the facade name. The
                    // class-method loop below only matches "prefix_sym_<method>" keys, so
                    // the exact function key "prefix_sym" (e.g. millis) would otherwise be
                    // left unmapped and its call site would emit an unresolved CALL.
                    string srcExact = srcPrefix + sym;
                    string dstExact = dstPrefix + sym;
                    if (inlineFunctions.TryGetValue(srcExact, out var exactFn)
                        && !inlineFunctions.ContainsKey(dstExact))
                    {
                        inlineFunctions[dstExact] = exactFn;
                        if (functionParams.TryGetValue(srcExact, out var ep)) functionParams[dstExact] = ep;
                        if (functionReturnTypes.TryGetValue(srcExact, out var ert)) functionReturnTypes[dstExact] = ert;
                        if (functionParamTypes.TryGetValue(srcExact, out var ept)) functionParamTypes[dstExact] = ept;
                        if (functionParamDeclared.TryGetValue(srcExact, out var epd)) functionParamDeclared[dstExact] = epd;
                        if (methodInstanceTypes.TryGetValue(srcExact, out var emit)) methodInstanceTypes[dstExact] = emit;
                        // Keep the DEFINING module so inlining the re-exported function
                        // still resolves its internal helper calls in the original module.
                        if (functionModulePrefix.TryGetValue(srcExact, out var emp)) functionModulePrefix[dstExact] = emp;
                    }

                    string srcClassPrefix = srcPrefix + sym + "_";
                    string dstClassPrefix = dstPrefix + sym + "_";

                    var inlineAdds = new List<KeyValuePair<string, FunctionDef>>();
                    foreach (var funcKvp in inlineFunctions)
                    {
                        if (funcKvp.Key.StartsWith(srcClassPrefix))
                        {
                            string suffix = funcKvp.Key.Substring(srcClassPrefix.Length);
                            inlineAdds.Add(
                                new KeyValuePair<string, FunctionDef>(dstClassPrefix + suffix, funcKvp.Value));
                        }
                    }

                    foreach (var add in inlineAdds)
                    {
                        string newKey = add.Key;
                        string srcKey = srcClassPrefix + newKey.Substring(dstClassPrefix.Length);
                        inlineFunctions[newKey] = add.Value;

                        if (functionParams.TryGetValue(srcKey, out var p)) functionParams[newKey] = p;
                        if (functionReturnTypes.TryGetValue(srcKey, out var rt)) functionReturnTypes[newKey] = rt;
                        if (functionParamTypes.TryGetValue(srcKey, out var pt)) functionParamTypes[newKey] = pt;
                        if (functionParamDeclared.TryGetValue(srcKey, out var pd)) functionParamDeclared[newKey] = pd;
                        if (methodInstanceTypes.TryGetValue(srcKey, out var mit)) methodInstanceTypes[newKey] = mit;
                    }

                    // Carry the OVERLOAD REGISTRY across the re-export as well. Once a name is
                    // overloaded its bare key is deliberately vacated in inlineFunctions so that
                    // suffix resolution can work, so copying inlineFunctions alone gives the
                    // facade the suffixed keys and nothing that records the name as overloaded.
                    // Constructor resolution asks exactly that question, so an overloaded
                    // __init__ reached through a facade was found under neither the bare key nor
                    // the overload set, and the call site reported the class as not exported --
                    // naming, as the near miss, the name it had just refused.
                    var ovlAdds = new List<string>();
                    foreach (var ovl in overloadedFunctions)
                    {
                        if (ovl == srcExact)
                            ovlAdds.Add(dstExact);
                        else if (ovl.StartsWith(srcClassPrefix))
                            ovlAdds.Add(dstClassPrefix + ovl.Substring(srcClassPrefix.Length));
                    }
                    foreach (var add in ovlAdds)
                        overloadedFunctions.Add(add);

                    foreach (var globKvp in Enumerable.ToList<KeyValuePair<string, SymbolInfo>>(globals))
                    {
                        if (globKvp.Key.StartsWith(srcClassPrefix))
                        {
                            string suffix = globKvp.Key.Substring(srcClassPrefix.Length);
                            globals[dstClassPrefix + suffix] = globKvp.Value;
                        }
                    }
                }
            }
        }

        // Runs here, not during the scan: it needs the class layouts and the instance-to-class
        // map, and both are only complete once every module has been scanned.
        currentModulePrefix = "";
        CheckSignatureAnnotations(mainAst);
        CheckGlobalAnnotations(mainAst);
        RegisterInstanceFieldArrays(mainAst);
        MarkModuleInstanceFields(mainAst);

        // Every imported module too, under its own prefix. The stdlib is deliberately out of
        // scope here, for the same reason EmitImportedModuleInit leaves it out: its modules are
        // written knowing that only the entry file's top level runs.
        foreach (var modKvp in importedModules)
        {
            if (!astToCanonicalPrefix.TryGetValue(modKvp.Value, out var markPrefix)) continue;
            if (!projectModules.Contains(modKvp.Key)) continue;
            currentModulePrefix = markPrefix;
            // The file the module's own declarations are written in, so a refusal below names
            // it rather than the entry program (#347, and #348 for the globals).
            string savedGlobPath = currentSourcePath, savedGlobFile = currentSourceFile;
            int gDot = modKvp.Key.LastIndexOf('.');
            currentSourceFile = (gDot != -1 ? modKvp.Key[(gDot + 1)..] : modKvp.Key) + ".py";
            currentSourcePath = PathOfModule(modKvp.Key);
            try
            {
                CheckSignatureAnnotations(modKvp.Value);
                CheckGlobalAnnotations(modKvp.Value);
            }
            finally
            {
                currentSourcePath = savedGlobPath;
                currentSourceFile = savedGlobFile;
            }
            RegisterInstanceFieldArrays(modKvp.Value);
            MarkModuleInstanceFields(modKvp.Value);
        }
        currentModulePrefix = "";

        ForceInlineClassReturningFactories();
        ForceInlineTupleReturningFunctions();
        ForceInlineBufferReturningFunctions();
        ForceInlineClassPlainFunctionsThatReadParamMembers();

        // RFC 0009 decision 2: decide which declared/inferred Optional returns can
        // actually produce a run-time None. Only those get `ReturnMembers` on the IR
        // function and the tag byte on the wire; a function whose None is provable at
        // compile time keeps the exact code it had before. Runs after every scan so a
        // call site can ask it while its own function is still being generated.
        ResolveOptionalReturns();

        // RFC 0009 section 10: the same question turned around for parameters -- a
        // union-annotated parameter of a real subroutine carries a tag byte only
        // when the call sites can hand it more than one member. Must run after
        // ResolveOptionalReturns so an argument that is itself a call can ask what
        // its callee returns.
        ResolveOptionalParams(mainAst, importedModules, astToCanonicalPrefix);

        // RFC 0009 section 11, open question 2's tuple-return counterpart: a Tuple-return
        // slot the body sometimes answers None, on a position the declaration types
        // bytearray/bytes. Independent of the two passes above (a plain `Tuple[bytearray,
        // int]` return has no ReturnMembers at all), and must be ready before any body
        // lowers -- a caller's tuple-unpack target is pre-registered from this at its own
        // expansion's setup (Call.cs), before its first (and, at compile time, only) visit
        // to a call site that reads the target's tag back.
        ResolveTupleReturnBufferOptionalSlots(mainAst, importedModules);

        // A parameter that only FORWARDS its buffer onward (never calling len()/for-in on
        // it itself) still needs a run-time length when the callee it forwards to does --
        // a fixpoint over every definition's own body, independent of compile order.
        ResolveTransitiveRuntimeLenParams(mainAst, importedModules);

        // Whether raises record their message for a later read. Two readers: a handler that
        // binds `except X as e` (#369), and the unhandled-exception report, which prints
        // `E:<Type>: <msg>` through __pymcu_exn_tail. The second needs a raise that actually
        // carries a message AND the UART string writer the printer calls already in the
        // image -- which is why this is computed after the module scan filled
        // functionParams/functionReturnTypes, but before the first raise is lowered.
        // A program that raises messages without any writer linked keeps the raise and
        // drops the report, exactly as before.
        bool programRaisesWithMessage = ProgramRaisesWithMessage(mainAst, importedModules.Values);
        programReportsRaiseMessage = programRaisesWithMessage
            && ResolveRuntimeWriteStrFn() != "uart_write_str";
        // A library's exports hand the message to the generated adapter through the same word a
        // handler's `except X as e` reads, so every raise in a library records its message (or
        // clears the word when it has none), and so does the divide-by-zero guard. A library that
        // raises nothing and divides nothing emits none of it: the stores sit at the raise sites.
        programRecordsRaiseMessages = facts.BindsExceptionObject || programReportsRaiseMessage
            || LibraryMode;
        programHasDynamicRaiseMessage = programRecordsRaiseMessages
            && ProgramHasDynamicRaiseMessage(mainAst, importedModules.Values);

        // The exception codes raises in this program can deliver, and where each raise's
        // argument can be classified. `except X` only ever matches a code a raise actually
        // produced, so a TimeoutError that is never raised costs `except OSError` nothing --
        // and e.errno / e.args[0]-as-a-value are meaningful only while every raise a handler
        // can catch put an integer in the arg word. Collected before the first try lowers,
        // the same point the flags above are fixed.
        CollectRaisedExceptions(mainAst, importedModules.Values, astToCanonicalPrefix);
        programRaisesErrnoArg = programRecordsRaiseMessages && raisedSites.Any(s =>
            ExceptionIsOrDescendsFrom(s.Code, BuiltinExceptionNames.Codes["OSError"])
            && RaiseSiteArgIsInt(s));

        // A synthesized `__module_init` is LOWERED before the rest, then put back where it was.
        //
        // Lowering the module level is what BINDS a module-level instance's fields: a Pin's
        // port, direction register and bit are compile-time constants established by the
        // construction. EmitImportedModuleInit appends the init to the end of the list, so a
        // function of that same module was lowered first and read the fields as run-time
        // values instead -- `led = Pin("PB5", Pin.OUT)` at a module's top level still failed
        // from a function of that module, now on the field read rather than on the missing
        // construction.
        //
        // Conditional because lowering order is observable: it advances the shared label,
        // temporary and string-literal counters, so hoisting unconditionally renumbered every
        // program in the corpus (and shifted interned string ids) for a binding only a module
        // with an init needs. A program without one lowers exactly as it always did.
        //
        // Only the ORDER OF LOWERING changes. Emission order is restored below.
        // Name resolution. The last point at which every AST rewrite that BINDS a
        // name has happened (the async and namedtuple transforms, the loop-else desugar and
        // the module-level splice into main) and the first at which nothing has been lowered
        // yet. It decides each name's binding once and compares its key against the ladder's;
        // the sites it decides read it, and PYMCU_RESOLVE_OBSERVE=1 prints where the ladder
        // disagrees with it.
        {
            nameResolution = new NameResolution();
            // The module GLOBALS come from each module's top-level statements, not from
            // functionsToCompile: a module whose top level needs no __module_init has no
            // entry there at all, and its globals would go unseen.
            IReadOnlySet<string> NestedNames(ProgramNode m)
                => facts.NestedModuleBindings.TryGetValue(m, out var l)
                    ? l.Select(b => b.Name).ToHashSet() : new HashSet<string>();
            IEnumerable<string> SlotNames(ProgramNode m)
                => classAttrInits.TryGetValue(m, out var inits)
                    ? inits.OfType<AssignStmt>().Select(a => a.Target).OfType<VariableExpr>()
                        .Select(v => v.Name)
                    : Enumerable.Empty<string>();
            nameResolution.AddModuleLevel("", mainAst, NestedNames(mainAst), SlotNames(mainAst));
            foreach (var modAst in importedModules.Values)
                nameResolution.AddModuleLevel(
                    astToCanonicalPrefix.TryGetValue(modAst, out var p) ? p : "", modAst,
                    NestedNames(modAst), SlotNames(modAst));
            nameResolution.SetForwardedParam(k =>
                variableAliases.TryGetValue(k, out var target) && target != null
                && !valueTrackingAliases.Contains(k));
            if (mainBody != null)
                nameResolution.SetUserMain(mainBody, splicedMainStmts, () => userMainStmt);
            nameResolution.Build(functionsToCompile);
            // The frames of @inline callees: a prefix names its callee by FunctionDef.Name, and
            // the key (module prefix + name) the callee was registered under carries its module.
            nameResolution.BuildInline(inlineFunctions
                .Where(kv => kv.Value != null)
                .Select(kv => new FunctionEntry
                {
                    Func = kv.Value!,
                    Prefix = kv.Key.EndsWith(kv.Value!.Name, StringComparison.Ordinal)
                        ? kv.Key[..^kv.Value!.Name.Length] : "",
                }));
            nameResolution.BuildAllDefs("", mainAst.GlobalStatements);
            foreach (var modAst in importedModules.Values)
                nameResolution.BuildAllDefs(
                    astToCanonicalPrefix.TryGetValue(modAst, out var dp) ? dp : "", modAst.GlobalStatements);
        }

        var lowered = new Function?[functionsToCompile.Count];
        var lowerOrder = new List<int>(functionsToCompile.Count);
        var initFirst = new List<int>();

        // The ENTRY file has no `__module_init` of its own: its module level is injected into
        // main's body, so lowering MAIN is what binds an object built there. Any other function
        // of the entry file was lowered first and read the instance's fields as run-time values,
        // which the backend reported as a bit index through a runtime pointer, at a line the
        // file does not have. Same binding, same remedy, same scope: only a file that builds an
        // instance at its module level moves, so every other program lowers as it always did.
        var mainFirst = new List<int>();
        bool hoistEntryMain = EntryModuleLevelBuildsInstance(mainAst);
        if (hoistEntryMain)
            Logger.Verbose("IRGen", "entry file builds an instance at module level; lowering main first");

        for (int i = 0; i < functionsToCompile.Count; i++)
        {
            if (functionsToCompile[i].Func.Name == "__module_init") initFirst.Add(i);
            else if (hoistEntryMain && string.IsNullOrEmpty(functionsToCompile[i].Prefix)
                     && functionsToCompile[i].Func.Name == "main") mainFirst.Add(i);
            else lowerOrder.Add(i);
        }
        lowerOrder.InsertRange(0, mainFirst);
        lowerOrder.InsertRange(0, initFirst);

        foreach (int i in lowerOrder)
        {
            var entry = functionsToCompile[i];
            currentModulePrefix = entry.Prefix;
            currentSourceFile = entry.SourceFile;
            currentSourcePath = entry.SourcePath;
            if (!entry.Func.IsInline)
            {
                lowered[i] = VisitFunction(entry.Func);
            }
        }

        foreach (var fn in lowered)
            if (fn != null)
                irProgram.Functions.Add(fn);

        if (NameResolution.Enabled) nameResolution?.ReportTotals();

        // The report flags are AST-level: a raise with a message inside an imported but
        // never-called function sets them even though nothing reachable can record one.
        // In that case the messageless-raise clear stores lowered under the flag are
        // dead, and so is the report tail -- strip the clears and skip the synthesis so
        // the image stays byte-identical to one built without the machinery.
        // The flag says a store LOWERED; what matters is a store the program can REACH. A
        // library with many small functions that raise with a message (pymcu.math) would
        // otherwise charge every importer for the report whether it calls them or not.
        if (sawRaiseMessageStore)
            sawRaiseMessageStore = messageStoreFunctions.Overlaps(
                PyMCU.IR.Optimizer.ComputeReachableFunctions(irProgram));

        if (!sawRaiseMessageStore)
        {
            foreach (var fn in irProgram.Functions)
                fn.Body.RemoveAll(i => i is Copy c
                    && c.Dst is Variable { Name: ExceptionMessageVar }
                    && c.Src is Constant { Value: 0 });
            if (raiseMessageSites.Count == 0)
                foreach (var fn in irProgram.Functions)
                    fn.Body.RemoveAll(i => i is Copy c
                        && c.Dst is Variable { Name: ExceptionSiteVar }
                        && c.Src is Constant { Value: 0 });
        }

        if (programHasDynamicRaiseMessage || (programReportsRaiseMessage && sawRaiseMessageStore))
            irProgram.Functions.Add(SynthesizeExceptionMessagePrinter());
        // The args-context printer exists only while an errno raise exists AND some
        // print of `e.args`/`e.args[0]` was lowered to call it -- a program with no
        // integer OSError raise, or no args-context print, keeps one printer. The gate is
        // the precomputed flag the call sites already chose on, so the emitted function
        // and the emitted Call always agree.
        if (sawExceptionArgsPrint && programRaisesErrnoArg)
            irProgram.Functions.Add(SynthesizeExceptionArgsPrinter());
        // The unhandled path in the backend calls __pymcu_exn_tail from raw asm after
        // printing `E:<Type>` -- it appends ": <msg>" + CRLF when a message was recorded
        // and just the CRLF when it was not. Only emitted when a raise can carry a
        // message and the string writer is in the image to print it.
        if (programReportsRaiseMessage && sawRaiseMessageStore)
            irProgram.Functions.Add(SynthesizeExceptionMessageTail());

        // Exception-record snapshots: the field set is complete only now that every
        // raise has lowered. Each marker becomes the copies that save the record to the
        // try's __exh_<id>_* words, or restore it from them for a bound-name print or a
        // re-raise.
        ExpandExceptionRecordMarks(irProgram);
        LowerCalledRuntimeHelpers(irProgram);

        // Inject FlashData instructions (global const[uint8[N]] arrays) into the
        // main function body so the backend emits .byte tables in flash.
        if (pendingFlashData.Count > 0)
        {
            var mainFunc = FlashDataHost(irProgram);
            if (mainFunc != null)
            {
                mainFunc.Body.InsertRange(0, pendingFlashData);
            }
        }

        // Bound-instance outlining: a mutable field a bound subroutine reads gets
        // real storage; when its constructor value only ever lived in the constant
        // tables, this preamble writes it before any call can run.
        if (boundFieldInitPreamble.Count > 0)
        {
            var mainFunc = irProgram.Functions.FirstOrDefault(f => f.Name == "main");
            if (mainFunc != null)
                mainFunc.Body.InsertRange(0, boundFieldInitPreamble);
            boundFieldInitPreamble.Clear();
        }

        foreach (var sf in pendingZcaSynthFunctions)
            irProgram.Functions.Add(sf);
        pendingZcaSynthFunctions.Clear();

        var wrappers = new List<Function>();
        foreach (var kvp in pendingIsrRegistrations)
        {
            string bareName = kvp.Key;
            int vec = kvp.Value;
            bool found = false;
            foreach (var fn in irProgram.Functions)
            {
                if (fn.Name == bareName ||
                    (fn.Name.Length > bareName.Length &&
                     fn.Name[fn.Name.Length - bareName.Length - 1] == '_' &&
                     fn.Name.EndsWith(bareName)))
                {
                    fn.IsInterrupt = true;
                    fn.InterruptVector = vec;
                    if (pendingIsrExtraVectors.TryGetValue(bareName, out var extra))
                        wrappers.AddRange(SplitSharedIsr(fn, extra));
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                pendingIsrOrigins.TryGetValue(bareName, out var origin);
                bool fromModule = !string.IsNullOrEmpty(origin.Module);
                string where = string.IsNullOrEmpty(origin.Function)
                    ? ""
                    : $" inside '{origin.Function}'";
                string at = fromModule && origin.Line > 0
                    ? $" The call is at line {origin.Line} of the module that defines it, not of " +
                      "the file being compiled."
                    : "";
                throw new PyMCU.Common.CompilerError("CompileError",
                    $"compile_isr(){where} could not resolve '{bareName}' to a function. The " +
                    "handler must be a compile-time function reference: either a top-level " +
                    "function in this translation unit, or a parameter that folds to one. A " +
                    "function that calls compile_isr() with a handler parameter must be " +
                    $"@inline -- without it the parameter stays a run-time value and no " +
                    $"function can be resolved.{at}",
                    fromModule || origin.Line <= 0 ? 1 : origin.Line, 1);
            }
        }

        irProgram.Functions.AddRange(wrappers);
        pendingIsrRegistrations.Clear();
        pendingIsrExtraVectors.Clear();
        pendingIsrOrigins.Clear();

        irProgram.UsesRefPayloads = usesRefPayloads;

        foreach (var kvp in mutableGlobals)
        {
            // A name that ended up holding an array (`rom = None`, then `rom, diff = f(rom)`
            // binding it to a buffer) is declared as that array: a scalar of the same name beside
            // it is a second definition of the symbol, which LLVM refuses.
            if (arraySizes.ContainsKey(kvp.Key)) continue;
            irProgram.Globals.Add(new Variable(kvp.Key, kvp.Value));
        }

        // RFC 0013 phase 0: every module-instance field name this pass ever
        // recognised, independent of whether it also earned the (narrower)
        // mutableGlobals promotion above. A backend needs this to zero-initialise
        // the object's home at boot regardless of what dead-store elimination did
        // to any one write to it.
        foreach (var kvp in staticFieldTypes)
            irProgram.StaticFields[kvp.Key] = kvp.Value;

        // RFC 0013 phase 0c ("static by exclusion", team-lead directive
        // 2026-09-30): the exact set of names this pass ever bound as a
        // parameter, a plain local (`x = ...`, `x: T = ...`, a for/comprehension
        // loop variable, a tuple-unpack target) or a compiler temporary --
        // already tracked throughout IRGenerator as `boundNames` for name-
        // resolution and shadow-detection, qualified with the inline-expansion
        // prefix (`inline{d}.func.x`) or the enclosing function's own name
        // exactly the way every OTHER lowering decision reads it. A backend
        // needs this to decide the complement directly: ANY other name that
        // ends up needing a home (an SRAM slot or a pool register) is not a
        // function's own parameter/local/temporary, so it is of static
        // duration and must read zero at boot, with no need to trace the
        // object graph back to a module-level root or to recognise a
        // compiler-minted token by its spelling.
        foreach (var name in automaticLocalNames)
        {
            irProgram.AutomaticLocals.Add(name);
            // boundNames qualifies a binding made directly in the synthesized
            // top-level "main" with a "main." prefix (VisitAssign's bindKey,
            // matching every other currentFunction-qualified binding), but a
            // top-level local's own STORAGE name -- what StackAllocator and
            // the backend actually see in Copy/Binary/etc. operands -- is the
            // bare name, not "main."-prefixed (main is the synthesized entry
            // point, not an ordinary named function other locals must be kept
            // apart from). Record both spellings so the exclusion decision
            // matches the name a home is actually filed under; recording an
            // extra spelling nothing ever uses as a storage key is harmless.
            if (name.StartsWith("main.", StringComparison.Ordinal))
                irProgram.AutomaticLocals.Add(name["main.".Length..]);
        }

        // Module-level SRAM arrays must be allocated as globals so the overlay
        // algorithm never aliases them with function-local arrays across sibling calls.
        foreach (var name in moduleSramArrays)
        {
            int count = arraySizes.TryGetValue(name, out int c) ? c : 1;
            DataType elemType = arrayElemTypes.TryGetValue(name, out DataType dt) ? dt : DataType.UINT8;
            irProgram.GlobalArrays[name] = count * elemType.SizeOf();
        }

        // Every array this pass ever named, module-level or function-local (see
        // ArrayByteSizes' own doc comment for why function-locals need this at all).
        foreach (var kvp in arraySizes)
        {
            DataType elemType = arrayElemTypes.TryGetValue(kvp.Key, out DataType dt) ? dt : DataType.UINT8;
            irProgram.ArrayByteSizes[kvp.Key] = kvp.Value * elemType.SizeOf();
        }

        var seenExtern = new HashSet<string>();
        foreach (var kvp in externFunctionMap)
        {
            if (seenExtern.Add(kvp.Value))
            {
                irProgram.ExternSymbols.Add(kvp.Value);
                // Carry the DECLARED widths across to the backend: an @extern function has no
                // body, so it never reaches irProgram.Functions, and without this the call site
                // sizes each argument by the width of the value instead of the parameter --
                // f(5) to a uint16_t loaded one byte and left the high one undefined.
                irProgram.ExternSignatures.Add(new ExternSignature
                {
                    Symbol = kvp.Value,
                    ParamTypes = functionParamTypes.TryGetValue(kvp.Key, out var extParamTypes)
                        ? new List<DataType>(extParamTypes)
                        : new List<DataType>(),
                    ReturnType = functionReturnTypes.TryGetValue(kvp.Key, out var extRet)
                        ? DataTypeExtensions.StringToDataType(extRet ?? "void")
                        : DataType.VOID,
                });
            }
        }

        foreach (var sym in exnExterns)
            if (seenExtern.Add(sym))
                irProgram.ExternSymbols.Add(sym);

        // If any try/raise was emitted, allocate the global 2-byte active-jmpbuf pointer.
        if (exnExterns.Count > 0)
        {
            irProgram.Globals.Add(new Variable("__pymcu_active_jmpbuf", DataType.UINT16));
        }

        loopStack.Clear();
        externFunctionMap.Clear();
        exnExterns.Clear();

        if (_pendingFlashData.Count > 0)
        {
            var mainFunc = FlashDataHost(irProgram);
            if (mainFunc != null) mainFunc.Body.InsertRange(0, _pendingFlashData);
            _pendingFlashData.Clear();
        }

        // Two functions compiled under the same name (e.g. `def f()` twice without an
        // overload-distinguishing signature) would otherwise crash a downstream
        // ToDictionary(f => f.Name) with a raw "An item with the same key has already been
        // added" reported as an InternalCompilerError. Report it as a clean diagnostic.
        var dupFn = irProgram.Functions
            .GroupBy(f => f.Name)
            .FirstOrDefault(g => g.Count() > 1);
        if (dupFn != null)
            throw new PyMCU.Common.CompilerError("CompileError",
                $"duplicate function definition: '{dupFn.Key}' is defined more than once " +
                "(give the overloads different parameter types, or rename one)", 1, 1);

        // Propagate class hierarchy so the Optimizer devirt pass and AvrCodeGen
        // can work without access to IRGenerator-internal state.
        irProgram.ClassChildren = new Dictionary<string, HashSet<string>>(
            classChildren.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value)));
        irProgram.ClassDirectMethods = new Dictionary<string, HashSet<string>>(
            classDirectMethods.ToDictionary(kv => kv.Key, kv => new HashSet<string>(kv.Value)));

        // An outlined body reachable from two contexts that can interrupt each other is not
        // reentrant, and its statics are shared between them. Checked on the finished IR so an
        // @inline body, already expanded into its callers, cannot be flagged.
        CheckReentrancy(irProgram);

        // Names emitted for values that exist only at compile time -- object
        // instances, bound functions, comprehension items, literal containers.
        // Each leaves a placeholder Variable where a read needs a Val and no
        // instruction ever writes the byte; the verifier exempts exactly these
        // from read-never-written, the one check that cannot tell them from a
        // genuinely unwritten slot.
        irProgram.CompileTimeNames = CompileTimeOnlyNames(irProgram);
        irProgram.CanonicalTemps = new Dictionary<string, string>(canonicalTemps);

        // A class the program constructs and that defines __del__: the method is emitted
        // nowhere, so say it once, now that construction is known.
        WarnAboutUnrunnableDestructors();

        // RFC 0014 family 7: [NEEDS_EXNMSG] reports a raise that can actually deliver
        // a message, not every raise that was lowered. Every non-inline def in a
        // scanned module is queued for compilation, so an uncalled helper still
        // reaches the lowering point and its name lands in raiseMessageFunctions;
        // only a name that survives reachability gets the token. This is the same
        // rule the Optimizer applies when it decides whether __pymcu_exn_tail earns
        // a root (an unused `import board` must not pay for busio.I2C's raises).
        if (raiseMessageFunctions.Count > 0
            && raiseMessageFunctions.Overlaps(
                PyMCU.IR.Optimizer.ComputeReachableFunctions(irProgram)))
            Logger.NeedsExnmsg();

        // RFC 0014 family 7: generation is done -- every call the program will ever
        // resolve has resolved. On RP2350 the SDK runtime would have run clock_init()
        // for a program that does not; report it so the driver injects the preamble
        // instead of discovering the omission by scanning the source.
        if (deviceConfig.TargetChip.Equals("rp2350", StringComparison.OrdinalIgnoreCase)
            && !sawClockInitCall)
            Logger.NeedsClocks();

        // Between-passes verifier (PYMCU_VERIFY_IR): the raw generator output is the
        // stage every later pass trusts, so it is the first thing worth checking. Not on
        // a run that already found a slot needing a wider seed (WidthSeeds.Grew): its IR
        // is about to be discarded for a rerun with that slot correctly seeded from the
        // start, and the inconsistency only THIS run's narrower-then-wider write pair
        // produced is not a defect the rerun will still have -- printed here, it survived
        // as a stale warning with no rerun to retract it (PyMCU-review round 5: a
        // for-loop-variable rebind to a wider value than an earlier binding of the same
        // name needed a seed, same as any other unannotated slot that outgrows its first
        // store, but its own run's "generate" check fired before the seed could apply).
        if (WidthSeeds == null || !WidthSeeds.Grew)
            Verifier.Check(irProgram, "generate");

        PatchGrownIndexChecks(irProgram);
        VerifyIndexFailTailsDefined(irProgram);

        // A measuring aid, not a diagnostic: how many run-time index checks this program carries and how
        // many were dropped as proven. Printed only when asked for, so a build's output is unchanged.
        if (Environment.GetEnvironmentVariable("PYMCU_INDEX_CHECK_STATS") == "1")
            Console.Error.WriteLine($"[index-check] emitted={indexChecksEmitted} elided={indexChecksElided} reused={indexChecksReused}");

        return irProgram;
    }

    /// <summary>
    /// The class key a constructor's symbol names, filed as constructed.
    ///
    /// The symbol is `&lt;classKey&gt;___init__`, with an overload suffix appended after a further
    /// `__` when the constructor is overloaded, which is why the suffix is cut at the FIRST
    /// occurrence rather than the last.
    /// </summary>
    private void NoteConstructedClass(string callee)
    {
        int at = callee.IndexOf("___init__", StringComparison.Ordinal);
        if (at > 0) constructedClasses.Add(callee[..at]);
    }

    /// <summary>
    /// `__del__` is never called on this target, and a program that defines one is entitled to
    /// hear so. Storage is static: an instance holds its slot for the whole run, nothing
    /// collects it, and `del` is refused for the same reason, so there is no moment a
    /// destructor could run at. Reported for the classes the program CONSTRUCTS, because a
    /// compatibility layer faithfully mirroring an upstream `__del__` (machine.Timer) would
    /// otherwise report against every program that merely imports the module (#491).
    /// </summary>
    private void WarnAboutUnrunnableDestructors()
    {
        foreach (string clsKey in constructedClasses)
        {
            string owner = ResolveMROMethod(clsKey, "__del__");
            if (!destructorSites.TryGetValue(owner, out var site)) continue;
            PyMCU.Common.Diagnostic.Warning(line: site.Line, code: "destructor-never-runs", text:
                $"line {site.Line}: '{site.Name}.__del__' is defined but never "
                + "called -- PyMCU lays every instance out in static storage and never collects "
                + "one, and `del` is refused, so there is no moment at which a destructor could "
                + "run. Release what the object holds from a method you call by name (deinit(), "
                + "close()) or from a `with` block's __exit__.");
        }
    }

    /// <summary>
    /// Every Variable/Temporary name in the finished IR that stands for a
    /// compile-time value rather than a run-time slot. A name counts when a
    /// positive compile-time binding map knows it (instanceClasses and
    /// friends -- an object's placeholder byte still acquires a scalar entry
    /// from the synthesized assign that built it, so those maps win over the
    /// scalar test), or when it owns no scalar slot of its own but is the
    /// parent under which real slots were flattened, or it names a function
    /// being used as a value. A name that fails both sides -- no slot, no
    /// compile-time binding -- stays out, so the verifier still treats it as
    /// a genuine unwritten read.
    /// </summary>
    private List<string> CompileTimeOnlyNames(ProgramIR irProgram)
    {
        // Strict prefixes of every emitted name: an object whose fields
        // flatten to "obj_field" leaves the parent "obj" naming nothing but
        // the instance itself. Every emitted name contributes, not only the
        // scalar maps' -- a field slot the maps never registered still makes
        // its parent a compound object. A real scalar that shares a prefix
        // with a compound child is still kept out by HasScalarSlot below.
        var scalarParents = new HashSet<string>(StringComparer.Ordinal);
        void AddParents(string key)
        {
            for (int i = 1; i < key.Length; i++)
                if (key[i] == '_' || key[i] == '.')
                    scalarParents.Add(key[..i]);
        }
        foreach (var fn0 in irProgram.Functions)
            foreach (var ins0 in fn0.Body)
                foreach (var n0 in Verifier.ScalarNames(ins0))
                    AddParents(n0);

        // The str-var maps stay out: a string variable's scalar byte is a
        // vestigial handle -- the data lives in the str machinery's own
        // buffers -- so the name joins the compile-time side below instead.
        // runtimePtrVars stays scalar: a pointer variable's slot really is
        // the storage.
        bool HasScalarSlot(string n) =>
            variableTypes.ContainsKey(n)
            || mutableGlobals.ContainsKey(n)
            || globals.ContainsKey(n)
            || runtimePtrVars.ContainsKey(n)
            || arrayElemTypes.ContainsKey(n)
            || arraySizes.ContainsKey(n)
            || moduleSramArrays.Contains(n)
            || arraysWithVariableIndex.Contains(n)
            || bytearrayParams.Contains(n)
            || tempRanges.ContainsKey(n);

        // A function or bound method passed as a value leaves a name whose
        // byte is the funcref placeholder. The IR spells the module-level
        // ones "main.f" -- the registration tables know them bare.
        bool FunctionObject(string n)
        {
            if (functionParams.ContainsKey(n) || functionReturnTypes.ContainsKey(n)
                || inlineFunctions.ContainsKey(n) || methodAstByName.ContainsKey(n)
                || externFunctionMap.ContainsKey(n) || loopFunctionAliases.ContainsKey(n)
                || lambdaVariableNames.ContainsKey(n))
                return true;
            int dot = n.IndexOf('.');
            return dot > 0
                && (functionParams.ContainsKey(n[(dot + 1)..])
                    || functionReturnTypes.ContainsKey(n[(dot + 1)..])
                    || inlineFunctions.ContainsKey(n[(dot + 1)..])
                    || methodAstByName.ContainsKey(n[(dot + 1)..]));
        }

        // Positive compile-time bindings only; scalarParents and boundNames
        // stay out because they also hold real scalars (a name that shares a
        // prefix with another, and every assigned name respectively) -- they
        // join the test below only behind the no-scalar-slot gate. The
        // constant tables count as compile-time bindings -- a Variable read
        // of a name whose value the generator already knows is a placeholder
        // read, never a demand for runtime storage.
        // The binding tables are read through the record below, not directly: a frame's
        // facts are noted when the frame is forgotten (ForgetExpansionFrame) and once more
        // here, for whatever the program's last frames still hold.
        // A name that some instruction stores a run-time value to owns storage, whatever
        // fact a frame held about it: the frames that bound it to a constant and the ones
        // that wrote it at run time are all in the IR, so the decision does not depend on
        // which expansion came last.
        RecordCompileTimeFacts(null);
        var runtimeWritten = new HashSet<string>(StringComparer.Ordinal);
        foreach (var fnW in irProgram.Functions)
            foreach (var insW in fnW.Body)
                Verifier.CollectRuntimeWrites(insW, runtimeWritten);
        foreach (var w in runtimeWritten.ToList())
            if (w.StartsWith("main.")) runtimeWritten.Add(w[5..]);
        bool IsCompileTimeOnly(string n) =>
            (compileTimeRecorded.Contains(n) && !runtimeWritten.Contains(n)) || FunctionObject(n);

        // A name spelled "main.x" is the module global "x" -- the twin rule
        // one-storage-key already encodes. Bindings file under either spelling
        // (module-level `with m as v:` binds the bare name while reads spell
        // the qualified one), so both sides of the test ask both spellings.
        bool AnyKey(Func<string, bool> test, string n)
        {
            if (test(n)) return true;
            if (n.StartsWith("main.")) return test(n[5..]);
            int dot = n.IndexOf('.');
            if (dot > 0 && n[..dot].EndsWith("___module_init"))
                return test(n[..dot][..^"___module_init".Length] + "_"
                            + n[(dot + 1)..]);
            return false;
        }

        // A flattened field of a compile-time object: "main.s__offset" is the
        // field alias of the slot instance "main.s". The module head itself
        // ("main", "mod___module_init") is not an object, so the walk skips
        // the first separator.
        bool ChildOfCtParent(string n)
        {
            bool first = true;
            for (int i = 1; i < n.Length; i++)
            {
                if (n[i] != '_' && n[i] != '.') continue;
                if (first) { first = false; continue; }
                if (IsCompileTimeOnly(n[..i])) return true;
            }
            return false;
        }

        // Names the compiler mints itself -- anonymous constructor targets
        // ("__c" + id), const-sequence elements ("__ctseq"), comprehension
        // temporaries ("__ctcomp"), const tables ("__cttab"). They never name
        // user storage; IsNameKnownSomewhere applies the same "__c" test for
        // the undefined-name check.
        bool MintedName(string n)
        {
            int dot = n.LastIndexOf('.');
            string seg = dot >= 0 ? n[(dot + 1)..] : n;
            return seg.StartsWith("__c");
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var fn in irProgram.Functions)
        {
            var paramSet = new HashSet<string>(fn.Params);
            foreach (var ins in fn.Body)
                foreach (var n in Verifier.ScalarNames(ins))
                {
                    if (Temporary.IsScratchName(n) || paramSet.Contains(n)) continue;
                    bool scalar = AnyKey(HasScalarSlot, n);
                    // A positive compile-time map wins over the scalar gate:
                    // an object's placeholder byte still acquires a
                    // variableTypes entry from the synthesized assign that
                    // built it. The compound/child/bound fallbacks only apply
                    // to a name that owns NO scalar slot -- a real scalar can
                    // share a prefix with an unrelated flattened child, and a
                    // real field of an instance is ordinary storage. For a
                    // slotless name, boundNames means bound-to-a-compile-time
                    // value: a run-time binding would have emitted the write
                    // the verifier looks for first.
                    if (AnyKey(IsCompileTimeOnly, n) || MintedName(n)
                        || (!scalar && (scalarParents.Contains(n)
                                        || ChildOfCtParent(n)
                                        || boundNames.Contains(n))))
                        names.Add(n);
                }
        }
        return new List<string>(names);
    }

    /// <summary>
    /// The tail of the "not defined" message when a star import is in scope. "never imported"
    /// reads as a contradiction of the import the reader can see, so name the star and what it
    /// did bring in. A leading underscore is the usual reason a name is missing: it is private
    /// by convention and a star never binds one, in CPython either.
    /// </summary>
    private string StarImportHint(string name)
    {
        if (starImports.Count == 0) return "";

        var parts = new List<string>();
        foreach (var (module, names) in starImports)
        {
            string brought = names.Count == 0
                ? "nothing: it exports no public top-level name"
                : string.Join(", ", names.Take(8)) + (names.Count > 8 ? ", ..." : "");
            parts.Add($"'from {module} import *' brings in {brought}");
        }

        string why = name.StartsWith('_')
            ? $". A name starting with '_' is private and no star import binds it, here or in "
              + $"CPython; write `from <its module> import {name}` if that is what you meant"
            : "";

        return $". {string.Join("; ", parts)}{why}";
    }

    private bool InlineScopeShadows(string name)
    {
        if (string.IsNullOrEmpty(currentInlinePrefix)) return false;
        string k = currentInlinePrefix + name;
        return constantVariables.ContainsKey(k) || strConstantVariables.ContainsKey(k)
            || floatConstantVariables.ContainsKey(k) || variableAliases.ContainsKey(k)
            || constantAddressVariables.ContainsKey(k) || variableTypes.ContainsKey(k);
    }

    /// <summary>
    /// Whether <paramref name="name"/> is bound in the scope being lowered right now -- the
    /// @inline expansion's prefix, or the current function's `name.` key -- in ANY binding
    /// table. A local binding shadows a module-level global of the same name for every
    /// name-keyed lookup: without this a `data = bytearray(2)` at module level answered the
    /// "is this a sequence" question asked about `data` inside `uart_rx_read`, whose own
    /// `data` is a uint8 local (#458).
    ///
    /// `global`/`nonlocal` declarations deliberately do not count: they record the bare name
    /// in <c>currentFunctionGlobals</c>, which is the opposite of a local binding.
    ///
    /// Inside an expansion the `currentFunction` candidate is the CALLER's scope, so the
    /// module-level spellings of it must not count either: `main.buf` (or
    /// `mod___module_init.buf`) is the module's own binding spelled qualified -- the replay
    /// alias `main.buf -> buf` names the same object -- and a callee name a `global`
    /// declaration claims means the module's, whatever the caller's qualified tables held.
    /// Without the exclusions a `return buf` inside an inlined `f` that declares
    /// `global buf` (or never binds `buf` at all, while the module does) resolved to the
    /// phantom `inline.f.buf` the sequence-copy helper aliases when the resolution misses.
    /// </summary>
    private bool LocalScopeBinds(string name)
    {
        bool enclosing = !string.IsNullOrEmpty(currentInlinePrefix);
        foreach (var k in new[]
        {
            enclosing ? currentInlinePrefix + name : null,
            string.IsNullOrEmpty(currentFunction)
                || (enclosing
                    && (currentFunction == "main"
                        || currentFunction.EndsWith("___module_init", StringComparison.Ordinal)
                        || currentFunctionGlobals.Contains(name)))
                    ? null
                    : currentFunction + "." + name,
        })
        {
            if (k == null) continue;
            if (FrameKeyBinds(k)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when the module being lowered binds <paramref name="name"/> at its top level to a
    /// sequence (bytes, list, tuple, bytearray). Those live in the sequence tables under the
    /// module-qualified key, not in the module scope's Globals, so a lookup that asks only
    /// the scopes cannot tell the owner's name from a same-spelled global of another module.
    /// </summary>
    private bool CurrentModuleBindsSequence(string name, string otherPrefix)
    {
        if (string.IsNullOrEmpty(currentModulePrefix)) return false;
        foreach (var m in modules.Keys)
        {
            string own = m.Replace('.', '_') + "_";
            // A method's prefix is the module's plus the class's (`mb_Dev_`).
            if (own == otherPrefix || !currentModulePrefix.StartsWith(own, StringComparison.Ordinal))
                continue;
            // Filed under the module's init function, where its top level runs.
            foreach (string key in new[] { own + name, own + "__module_init." + name })
                if (constSequenceBindings.ContainsKey(key) || arraySizes.ContainsKey(key)
                    || variableAliases.ContainsKey(key))
                    return true;
        }
        return false;
    }

    private bool FrameKeyBinds(string k) =>
        variableTypes.ContainsKey(k) || constantVariables.ContainsKey(k)
        || constantAddressVariables.ContainsKey(k) || strConstantVariables.ContainsKey(k)
        || floatConstantVariables.ContainsKey(k) || variableAliases.ContainsKey(k)
        || listLiteralParams.ContainsKey(k) || dictLiteralBindings.ContainsKey(k)
        || setLiteralBindings.ContainsKey(k) || runtimeStrVars.ContainsKey(k)
        || funcrefReturnTypes.ContainsKey(k) || loopFunctionAliases.ContainsKey(k)
        || noneValuedNames.Contains(k) || bytearrayParams.Contains(k)
        || boundNames.Contains(k);

    /// <summary>
    /// The key <paramref name="name"/> is bound under in the innermost frame that binds it
    /// -- the @inline expansion being lowered, then the real function around it -- or null
    /// when neither does and the name means the module's. A frame that binds the name owns
    /// it: every spelling further out (`main.buf`, the bare `buf`) is a different object,
    /// however many tables it is registered in. The lookups that walk those spellings in a
    /// fixed order found the module global first whenever the program had one of the
    /// parameter's name: `buf = bytearray(2); fill(rb, v)` wrote the global, because the
    /// module-level expansion's enclosing spelling `main.buf` IS that global.
    ///
    /// Module-level code (`main`, an imported module's `___module_init`) has no frame of
    /// its own: there the qualified spelling and the global are one binding.
    /// </summary>
    private string? ShadowingFrameKey(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix))
        {
            string k = currentInlinePrefix + name;
            if (FrameKeyBinds(k) || arraySizes.ContainsKey(k)) return k;
        }
        if (!string.IsNullOrEmpty(currentFunction) && currentFunction != "main"
            && !currentFunction.EndsWith("___module_init", StringComparison.Ordinal)
            && !currentFunctionGlobals.Contains(name))
        {
            string k = currentFunction + "." + name;
            if (FrameKeyBinds(k) || arraySizes.ContainsKey(k)) return k;
        }
        return null;
    }

    /// <summary>
    /// The array storage the innermost frame's binding of <paramref name="name"/> reaches
    /// (see <see cref="ShadowingFrameKey"/>), following the alias a bound parameter
    /// carries. The result is an <c>arraySizes</c> key or a <c>bytearrayParams</c> one (a
    /// real function's buffer parameter, reached by pointer). <c>found</c> is false when no
    /// frame binds the name, and the caller's module-scope lookups apply; true with a null
    /// result when a frame binds it to something that is not array storage -- a scalar, a
    /// list -- which the module's array of the same name must not stand in for.
    /// </summary>
    private string? FrameArrayStorage(string name, out bool found)
    {
        found = false;
        if (ShadowingFrameKey(name) is not { } fk) return null;
        found = true;
        string end = FollowAliases(fk);
        if (arraySizes.ContainsKey(end) || bytearrayParams.Contains(end)) return end;
        // The storage-key normalization strips a function-qualified spelling to the bare
        // module name; a key some frame binds (the parameter itself, or the caller's own
        // parameter the alias ends at) is not a spelling of the module's array.
        int dot = end.LastIndexOf('.');
        bool frameLocal = dot > 0 && end[..dot] != "main"
            && !end[..dot].EndsWith("___module_init", StringComparison.Ordinal)
            && FrameKeyBinds(end);
        if (!frameLocal && TryResolveArrayStorageKey(end, out var stored)) return stored;
        return null;
    }


    /// <summary>
    /// A module-level `main()` with no arguments: the call the runtime already makes. Written
    /// by hand or left by the `if __name__ == "__main__":` guard, it means the same thing.
    /// </summary>
    private static bool IsEntryPointSelfCall(Statement s, out CallExpr? call)
    {
        if (s is ExprStmt { Expr: CallExpr { Callee: VariableExpr { Name: "main" } } c }
            && c.Args.Count == 0)
        {
            call = c;
            return true;
        }
        call = null;
        return false;
    }

    /// <summary>
    /// True when lowering this body can reach a `return` before its last statement runs.
    ///
    /// Only asked of the entry point's body, and only to decide whether splicing it in place of
    /// an explicit `main()` call would swallow the module-level statements written below that
    /// call. A `return` as the very last statement of the body is not one of those: nothing in
    /// the body follows it, so the splice puts the module tail exactly where Python does.
    /// </summary>
    private static bool BodyCanReturnEarly(Block body)
    {
        for (int i = 0; i < body.Statements.Count; i++)
        {
            var s = body.Statements[i];
            if (s is ReturnStmt) return i != body.Statements.Count - 1;
            if (ContainsReturn(s)) return true;
        }
        return false;
    }

    /// A `return` anywhere inside a statement's nested blocks, which is always an early one:
    /// control reaches it only under a condition, so the statements after it can still run.
    private static bool ContainsReturn(Statement? s) => s switch
    {
        null => false,
        ReturnStmt => true,
        Block b => b.Statements.Any(ContainsReturn),
        IfStmt ifs => ContainsReturn(ifs.ThenBranch)
                      || ContainsReturn(ifs.ElseBranch)
                      || ifs.ElifBranches.Any(e => ContainsReturn(e.Body)),
        WhileStmt w => ContainsReturn(w.Body),
        ForStmt f => ContainsReturn(f.Body),
        TryStmt t => t.Body.Any(ContainsReturn)
                     || t.Handlers.Any(h => h.Handler.Any(ContainsReturn))
                     || (t.ElseBody?.Any(ContainsReturn) ?? false)
                     || (t.Finally?.Any(ContainsReturn) ?? false),
        MatchStmt m => m.Branches.Any(c => ContainsReturn(c.Body)),
        WithStmt wi => ContainsReturn(wi.Body),
        _ => false
    };

    /// <summary>
    /// The diagnostic for indexing an unrolled array with a run-time value. The subscript is
    /// not the problem -- the same subscript on a declared array compiles -- so a message about
    /// the subscript sends the reader off trying to make the INDEX constant, which defeats the
    /// buffer. Name the array and the annotation that makes it indexable.
    /// </summary>
    /// <param name="at">
    /// The ARRAY the message names, not the whole subscript and not the index. `xs[i]` has
    /// three candidates and the message is about `xs`: it asks the reader to declare a type
    /// for the array, so a caret under `i` would send them to make the index constant, which
    /// is the reading the message was written to prevent.
    /// </param>
    private Exception UnrolledArrayIndexError(string qualified, ASTNode? at = null)
    {
        int dot = qualified.LastIndexOf('.');
        string shown = dot >= 0 ? qualified[(dot + 1)..] : qualified;
        string elem = arrayElemTypes.TryGetValue(qualified, out var et) && et != DataType.UNKNOWN
            ? et.ToString().ToLowerInvariant()
            : "uint8";
        int size = arraySizes.TryGetValue(qualified, out var sz) ? sz : 0;
        string example = size > 0 ? $"{shown}: {elem}[{size}] = [...]" : $"{shown}: {elem}[N] = [...]";
        // The old text said the array "has no declared array type". That is true for a bare
        // `b = [1, 2, 3]` and FALSE for the other way in: an array declared `uint8[64]` and
        // passed to an @inline whose call the scan could not follow arrives here with its
        // declaration intact and its addressability lost (#246). Telling that reader to declare
        // a type sends them to add an annotation they already wrote.
        //
        // So the message names the PROPERTY that is missing -- addressable storage -- and then
        // gives both ways to get it, rather than asserting a cause that is right half the time.
        return UserError(
            $"'{shown}' is not addressable at run time here: it lives as separate variables, so "
            + "it can only be indexed with a constant. An array gets real storage when it is "
            + "declared with a type and the compiler can see it indexed at run time. Either "
            + $"declare it, e.g. `{example}`, or -- if it is already declared and is being "
            + "passed into an @inline -- hold it as a field of the class instead, which always "
            + "has storage.", at);
    }

    /// <summary>
    /// A compile-time subscript of the fixed array <paramref name="key"/>, as the element it
    /// names: `a[-1]` is `a[len - 1]`, and an index outside the array is Python's IndexError.
    /// A run-time index is returned unchanged. The named-array READ normalized its constant
    /// index, but the stores and every `self.buf[...]` access handed a negative constant to
    /// the backend as it was: the load read the bytes in front of the array, silently, and
    /// the store failed in the assembler on a negative displacement.
    /// </summary>
    private Val ConstArrayIndex(string key, Val idx, ASTNode at, bool store = false)
    {
        if (idx is not Constant && arraySizes.TryGetValue(key, out int rtSize))
            return IndexCheckAppliesTo(key) ? CheckRuntimeIndex(idx, LogicalArrayLen(key, rtSize), IndexErrorText(key, store),
                                     at as Expression, key) : idx;
        if (idx is not Constant c || !arraySizes.TryGetValue(key, out int size)) return idx;
        int len = LogicalArrayLen(key, size);
        int k = c.Value < 0 ? c.Value + len : c.Value;
        if (k < 0 || k >= len)
            throw new IndexError($"array index {c.Value} out of range for size {len}",
                at.Line > 0 ? at.Line : lastLine, at.Column);
        return k == c.Value ? idx : new Constant(k);
    }

    /// <param name="at">
    /// The expression node the name was read from, when the caller has it. Only used to locate
    /// the "not defined" diagnostic: a name is a token, so it has a column, and the caret
    /// belongs under the name rather than under the first character of the statement. Callers
    /// that hold no node pass none and get a statement-level location with no caret.
    /// </param>
    private Val ResolveBinding(string name, PyMCU.Frontend.ASTNode? at = null)
    {
        // THE FIRST READ of a value whose annotation names something with no representation
        // here (#367). The annotation was accepted on the parameter, because a parameter the
        // body never reads costs nothing and refusing it stopped eight Adafruit libraries on
        // the three arguments of a context manager's `__exit__`. Reading it is the other half:
        // the value has no width, so it is refused at the line that asks for it, and #278's
        // guarantee holds where it matters -- nothing the program touches has an unknown width.
        //
        // Not in ProbeBinding, which asks rather than lowers.
        foreach (string key in TypingOnlyCandidateKeys(name))
            if (typingOnlyValues.TryGetValue(key, out var ann))
                throw UserError(
                    $"'{name}' is annotated '{ann}', which names nothing this target has a "
                    + "representation for, so it has no width to be read at. The annotation is "
                    + "accepted on a value the program does not touch; this line touches it. "
                    + "Give it a concrete type, or do not read it.", at);

        return ResolveBindingCore(name, at, probe: false)!;
    }

    /// The spellings a parameter may have been recorded under, for the typing-only check.
    private IEnumerable<string> TypingOnlyCandidateKeys(string name)
    {
        if (typingOnlyValues.Count == 0) yield break;
        if (!string.IsNullOrEmpty(currentInlinePrefix)) yield return currentInlinePrefix + name;
        if (!string.IsNullOrEmpty(currentFunction)) yield return currentFunction + "." + name;
    }

    /// Resolves <paramref name="name"/> for a caller that is ASKING rather than lowering, and
    /// answers null instead of throwing when the name is simply not defined.
    ///
    /// The distinction that matters is between "I do not know this name" and "this name is
    /// refused". A module-level `raise CompileError(...)` guard that folded away -- the HAL
    /// saying this part has no hardware UART, say -- is a definite answer with a written reason,
    /// and it keeps throwing even here: swallowing it would replace one good sentence with the
    /// generic "call to undefined function 'uart_init'". Only the plain never-defined case is
    /// downgraded to null, because that is the one where the asker has a better message of its
    /// own to reach.
    private Val? ProbeBinding(string name) => ResolveBindingCore(name, null, probe: true);

    /// <summary>
    /// The storage key a statement BINDING <paramref name="bareName"/> writes: the same
    /// spelling every read of that name resolves to, so that the write is visible.
    ///
    /// An expansion owns its locals, so its prefix comes first. Below that, a binding at
    /// module level binds the module GLOBAL of the same name when one exists, because
    /// "main" IS the module's top level and that is where every read of the name lands;
    /// minting `main.x` beside a global `x` splits one source name into two keys, and the
    /// write then goes to a slot nobody reads. A name no global claims stays
    /// function-scoped, where the reads resolve the qualified spelling.
    /// </summary>
    private string QualifyBoundName(string bareName)
    {
        // Every binding is lowered inside a function (main holds the module level): with no
        // frame at all the ladder has no spelling, and the pass answers or the compiler stops.
        return KeyDecidedByPass("QualifyBoundName", bareName,
            () => string.IsNullOrEmpty(currentInlinePrefix) && string.IsNullOrEmpty(currentFunction)
                ? null : QualifyBoundNameCore(bareName));
    }

    /// <summary>
    /// The module's top level: `main` (which holds the entry file's) or a module's init.
    /// Every other function binds a name as its own local unless it declares it `global`.
    /// </summary>
    private bool AtModuleLevelScope => currentFunction == "main"
        || currentFunction.EndsWith("___module_init", StringComparison.Ordinal);

    /// <summary>
    /// True while a statement the user wrote in the body of the entry file's explicit
    /// `def main()` is being lowered and <paramref name="name"/> is one that body binds
    /// without `global`: main's own local, whatever module global shares the spelling.
    /// </summary>
    private bool IsUserMainLocal(string name) =>
        userMainStmt && currentFunction == "main" && string.IsNullOrEmpty(currentInlinePrefix)
        && userMainLocals.Contains(name);

    /// <summary>
    /// The key the "this name is bound" bookkeeping files a binding under: the binding's own
    /// key, so a module global, a constant of an imported module and a name a function
    /// declares `global` are filed under the module-global spelling every read of them uses,
    /// not under `fn.x` or `inlineN.f.x`, which name no storage. This is not a storage key.
    /// <paramref name="frameKey"/> is the function- or expansion-qualified spelling.
    /// </summary>
    private string? BookkeepingKey(string bareName, string frameKey)
    {
        // `global x` in a method names the MODULE's x: the prefix a method carries holds its class.
        if (globalsDeclaredInFrame.Contains(currentFunction + "|" + currentInlinePrefix + "|" + bareName))
            return OwnModulePrefix() + bareName;
        if (!string.IsNullOrEmpty(currentInlinePrefix) || string.IsNullOrEmpty(currentFunction))
            return frameKey;
        // The top level of a module: its init function, the synthesized main of a script, or the
        // statements spliced into an explicit main (the user's own statements are main's scope).
        // A name it binds is the module's only when the module's facts say so, and the pass
        // reads the same facts: it answers every such name, so reaching here is a desync.
        bool topLevel = currentFunction.EndsWith("___module_init", StringComparison.Ordinal)
            || (currentFunction == "main" && (mainBody == null || !userMainStmt));
        if (topLevel && moduleGlobalNamesByPrefix.TryGetValue(currentModulePrefix ?? "", out var mod)
            && mod.Contains(bareName))
            return null;
        return frameKey;
    }

    // Every name binding lands here. boundNames is the undefined-name check's set, filed under
    // BookkeepingKey; automaticLocalNames keeps the frame-qualified spelling the backend's
    // "static by exclusion" rule (program.AutomaticLocals) was always fed, which must not
    // gain a global's own key.
    private void MarkBound(string frameKey, string? bookKey = null)
    {
        automaticLocalNames.Add(frameKey);
        boundNames.Add(bookKey ?? frameKey);
    }

    private string QualifyBoundNameCore(string bareName)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix))
            return currentInlinePrefix + bareName;
        if (!string.IsNullOrEmpty(currentFunction))
        {
            if ((currentFunction == "main"
                    || currentFunction.EndsWith("___module_init", StringComparison.Ordinal))
                && mutableGlobals.ContainsKey(currentModulePrefix + bareName)
                && !IsUserMainLocal(bareName))
                return currentModulePrefix + bareName;
            return currentFunction + "." + bareName;
        }
        return bareName;
    }

    /// <summary>
    /// The width a bound name is stored at. When the name IS a module global its slot width
    /// lives in mutableGlobals: a wider incoming type must widen the slot (the same rule a
    /// `x = &lt;wide&gt;` rebind follows), a narrower one widens on store into the existing slot.
    /// </summary>
    private DataType BoundNameStorageType(string key, DataType dt)
    {
        if (!mutableGlobals.TryGetValue(key, out var gdt)) return dt;
        if (gdt.SizeOf() >= dt.SizeOf()) return gdt;
        widenableGlobals.Remove(key);
        mutableGlobals[key] = dt;
        return dt;
    }

    /// <summary>
    /// The key a key-only site uses: the name-resolution pass's answer when it gives one, the
    /// ladder's when it declines. With the observer on, the ladder is also run and compared, so
    /// a disagreement is still printed.
    /// </summary>
    private string KeyDecidedByPass(string site, string bare, Func<string?> ladder)
    {
        // A ladder answers null where it has no spelling for the name: the pass declined and
        // nothing else knows the name either, which is a gap in the pass.
        string NoSpelling() => throw new InvalidOperationException(
            $"the name-resolution pass declined '{bare}' in '{currentFunction}' "
            + $"(expansion '{currentInlinePrefix}') and the ladder has no spelling for it ({site})");
        if (nameResolution == null) return ladder() ?? NoSpelling();
        string? decided = nameResolution.Resolve(currentModulePrefix ?? "", currentFunction,
            currentInlinePrefix, bare);
        if (!NameResolution.Enabled) return decided ?? ladder() ?? NoSpelling();
        string? ladderKey = ladder();
        if (ladderKey != null) ObserveResolution(site, bare, ladderKey, decided);
        return decided ?? ladderKey ?? NoSpelling();
    }

    /// <summary>
    /// Hands one ladder decision to the observer, with the ambient scope it was taken in.
    /// A no-op unless PYMCU_RESOLVE_OBSERVE=1.
    /// </summary>
    private void ObserveResolution(string site, string bare, string ladderKey, string? decided = null)
    {
        if (nameResolution == null || !NameResolution.Enabled) return;
        // A read the ladder forwards through a value-tracking alias (`v = a.base`, then `v`
        // reads `a_base`) lands on the copy's source: the binding is the one the pass names.
        decided ??= nameResolution.Resolve(currentModulePrefix ?? "", currentFunction,
                                           currentInlinePrefix, bare);
        if (decided != null && decided != ladderKey && valueTrackingAliases.Contains(decided)
            && FollowAliases(decided) == ladderKey)
            ladderKey = decided;
        nameResolution.Observe(site, currentModulePrefix ?? "", currentFunction,
                               currentInlinePrefix, bare, ladderKey,
                               currentSourceFile, currentStmtLine);
    }

    // True while a STORE asks the read path whether the target is a write-through alias. The
    // answer is kept only when it is the expansion's own slot or such an alias, so a read-path
    // key that differs from the store's is not a disagreement about where the store lands.
    private bool storeTargetProbe;

    private Val? ResolveBindingCore(string name, PyMCU.Frontend.ASTNode? at, bool probe)
    {
        // Step one: the binding the name-resolution pass chose. Step two: what that binding
        // holds. A store's probe of the read path, and a name the pass or the value tables do
        // not settle, go to the ladder.
        if (nameResolution != null && !storeTargetProbe
            && nameResolution.Resolve(currentModulePrefix ?? "", currentFunction,
                                      currentInlinePrefix, name) is { } key)
        {
            var held = BindingValue(key, name, out string? why);
            if (held != null)
            {
                nameResolution.Tally("decided.ResolveBinding");
                if (NameResolution.Enabled)
                {
                    // A ladder that refuses the name is a disagreement too: the pass answered it.
                    Val? ladder; string? ladderThrew = null;
                    try { ladder = ResolveBindingLadder(name, at, probe); }
                    catch (Exception e) when (e is not OutOfMemoryException) { ladder = null; ladderThrew = e.GetType().Name; }
                    if (ladder is Variable lv) ObserveResolution("ResolveBinding", name, lv.Name);
                    if (ladderThrew != null || !held.Equals(ladder))
                    {
                        string line = $"[rb-value] {currentSourceFile}:{currentStmtLine}: '{name}' key={key} ladder={ladderThrew ?? ladder?.ToString()} held={held}"
                            + $" scope=fn:{currentFunction} mod:{currentModulePrefix} inline:{currentInlinePrefix}";
                        Logger.Tool("resolve-observe", line);
                        if (Environment.GetEnvironmentVariable("PYMCU_RESOLVE_OBSERVE_FILE") is { Length: > 0 } sink)
                            File.AppendAllText(sink, line + "\n");
                    }
                }
                return held;
            }
            nameResolution.Tally("ladder.ResolveBinding." + why);
        }
        // The observer watches the READ path too: whichever Variable the ladder answers with
        // is the key this read will load from.
        if (nameResolution != null && NameResolution.Enabled && !storeTargetProbe)
        {
            var observed = ResolveBindingLadder(name, at, probe);
            if (observed is Variable ov) ObserveResolution("ResolveBinding", name, ov.Name);
            return observed;
        }
        return ResolveBindingLadder(name, at, probe);
    }

    /// <summary>
    /// Step two of resolving a name: what the binding the name-resolution pass chose
    /// (<paramref name="key"/>) currently holds, read from the value tables under that one key.
    /// Null, with the reason, when the ladder holds a table under another spelling of the name
    /// that it consults first or instead; those are left to the ladder.
    /// </summary>
    private Val? BindingValue(string key, string name, out string? declined)
    {
        declined = null;
        bool inline = !string.IsNullOrEmpty(currentInlinePrefix);
        if (IsAmbientFactName(name)) { declined = "chip-fact"; return null; }
        if (loopFunctionAliases.ContainsKey(name)) { declined = "loop-function-alias"; return null; }
        if (globals.ContainsKey(name) && key != name) { declined = "symbol-under-bare-spelling"; return null; }
        if (mutableGlobals.ContainsKey(key) && (InlineScopeShadows(name) || ShadowingFrameKey(name) != null)) { declined = "inline-scope-shadows"; return null; }
        if (IsUserMainLocal(name)) { declined = "user-main-local"; return null; }
        // A constant filed under the bare or the module-qualified spelling beats the frame's
        // own slot in the ladder, and the pass's key names neither.
        if (key != name && !mutableGlobals.ContainsKey(key)
            && !(OwnModulePrefix().Length > 0 && key == OwnModulePrefix() + name && constantVariables.ContainsKey(key))
            && (constantVariables.ContainsKey(name)
                || constantVariables.ContainsKey((currentModulePrefix ?? "") + name)))
        {
            string ownFrameKey = currentFunction + "." + name;
            bool ownFrame = !inline && key == ownFrameKey;
            string modPrefix = currentModulePrefix ?? "";
            if (ownFrame && mutableGlobals.ContainsKey(name) && !InlineScopeShadows(name) && !IsUserMainLocal(name)
                && !(ShadowingFrameKey(name) is { } sfk && bytearrayParams.Contains(sfk))
                && !currentFunctionGlobals.Contains(name) && !constantVariables.ContainsKey(ownFrameKey)
                && currentFunction != "main" && variableTypes.ContainsKey(ownFrameKey))
            {
                // A parameter or local of a plain function shadows the module global of its name
                // (the ladder's mutable-global rung): the frame's own slot answers, constants
                // filed under the global's spelling belong to the global.
            }
            else if (ownFrame && (currentFunction == "main" || currentFunction.EndsWith("___module_init", StringComparison.Ordinal))
                     && !mutableGlobals.ContainsKey(name) && !mutableGlobals.ContainsKey(modPrefix + name))
            {
                // A module level has no frame of its own: a constant it binds is filed under the
                // module's spelling of the name (the entry file's is the bare one).
                if (constantVariables.TryGetValue(modPrefix + name, out int ownConst)) return new Constant(ownConst);
                if (modPrefix.Length == 0 && constantVariables.TryGetValue(name, out int bareConst)) return new Constant(bareConst);
                declined = "constant-under-other-spelling"; return null;
            }
            else { declined = "constant-under-other-spelling"; return null; }
        }
        if (inline && key != currentInlinePrefix + name
            && (constantVariables.ContainsKey(currentInlinePrefix + name)
                || variableTypes.ContainsKey(currentInlinePrefix + name)))
        { declined = "inline-slot-under-other-key"; return null; }

        if (floatConstantVariables.TryGetValue(key, out double f)) return new FloatConstant(f);
        // A module-level const[float] is held in its own table, under the pass's key too.
        if (floatModuleConstants.TryGetValue(key, out double moduleFloat)) return new FloatConstant(moduleFloat);
        if (globals.TryGetValue(key, out var sym))
            return sym.IsMemoryAddress ? new MemoryAddress(sym.Value, sym.Type) : new Constant(sym.Value);
        if (mutableGlobals.TryGetValue(key, out var gt)) return new Variable(key, gt);
        if (constantVariables.TryGetValue(key, out int c)) return new Constant(c, ResolveStrConstant(key));
        if (inline && constantAddressVariables.TryGetValue(key, out int a))
            return new MemoryAddress(a, variableTypes.TryGetValue(key, out var adt) ? adt : DataType.UINT8);
        if (ResolveStrConstant(key) is { } text)
        {
            if (!stringLiteralIds.TryGetValue(text, out int id))
            {
                id = nextStringId++;
                stringLiteralIds[text] = id;
                stringIdToStr[id] = text;
            }
            return new Constant(id, text);
        }
        if (variableAliases.ContainsKey(key))
        {
            // A read forwarded through a value-tracking alias lands on the copy's source, the
            // way the ladder walks the chain for a frame-qualified key.
            string frameKey = inline ? currentInlinePrefix + name : currentFunction + "." + name;
            if (key != frameKey) { declined = "value-tracking-alias"; return null; }
            string resolved = key;
            for (int depth = 0; key.Count(ch => ch == '.') >= 2 && depth < 20; depth++)
            {
                if (!variableAliases.TryGetValue(resolved, out string? next)) break;
                if (Temporary.IsScratchName(next))
                {
                    if (constantVariables.TryGetValue(next, out int tv)) return new Constant(tv);
                    if (constantAddressVariables.TryGetValue(next, out int ta))
                        return new MemoryAddress(ta, variableTypes.TryGetValue(next, out var tdt) ? tdt : DataType.UINT16);
                    break;
                }
                resolved = next;
            }
            if (resolved != key)
            {
                if (constantVariables.TryGetValue(resolved, out int lv)) return new Constant(lv);
                if (constantAddressVariables.TryGetValue(resolved, out int la))
                    return new MemoryAddress(la, variableTypes.TryGetValue(resolved, out var ldt) ? ldt : DataType.UINT16);
                return new Variable(resolved, variableTypes.TryGetValue(resolved, out var rt) ? rt
                    : mutableGlobals.TryGetValue(resolved, out var rg) ? rg : DataType.UINT8);
            }
        }
        if (variableTypes.TryGetValue(key, out var vt)) return new Variable(key, vt);
        // A binding the generator holds in a table of its own (an instance, a literal
        // sequence, a dict or set, a value-tracking alias) has no scalar type filed under its
        // key, and the ladder's last rung answers the key itself as an eight-bit variable.
        // A name nothing files is a typo or a probe, and its diagnostic is the ladder's.
        string slotKey = inline ? currentInlinePrefix + name : currentFunction + "." + name;
        if (name != "self" && IsNameKnownSomewhere(key, name, builtinsCount: false))
        {
            bool atModuleLevel = !inline
                && (currentFunction == "main" || currentFunction.EndsWith("___module_init", StringComparison.Ordinal));
            if (key == slotKey && !(atModuleLevel && ArrayKey(name) != null))
                return new Variable(key, DataType.UINT8);
            if (!LocalScopeBinds(name) && ModuleGlobalKey(name) == key)
                return new Variable(key, DataType.UINT8);
        }
        declined = "key-unfiled";
        return null;
    }

    private Val? ResolveBindingLadder(string name, PyMCU.Frontend.ASTNode? at, bool probe)
    {
        // Code of an imported module reads ITS global before any bare-keyed table. The entry
        // file's globals are filed under the bare name, so they answered first everywhere:
        // `LIM: uint32 = 10` with `def get(): return LIM` in cfg.py returned the entry file's
        // own `LIM`, and two modules with a global of the same name shared one slot (602 where
        // CPython prints 311). A name the frame binds is not this, unless it declares it
        // `global`; the module's own top level (its __module_init) has no frame, and a name
        // it binds IS the global.
        bool moduleLevel = currentFunction.EndsWith("___module_init", StringComparison.Ordinal);
        // The entry file's bare-keyed binding of this name is not this module's (EntryBareHidden).
        bool entryHidden = EntryBareHidden(name);
        if (!(moduleLevel ? InlineScopeShadows(name) : LocalScopeBinds(name))
            && ImportedModuleValue(name) is { } importedValue)
            return importedValue;

        // A module-level `const[float]` is the float wherever no frame binds the name: from
        // the defining module's own code, and through `from mod import NAME [as ALIAS]`.
        if (floatModuleConstants.Count > 0
            && !(moduleLevel ? InlineScopeShadows(name) : LocalScopeBinds(name)))
        {
            foreach (var floatKey in ModuleKeysOf(name))
                if (!string.IsNullOrEmpty(currentModulePrefix)
                    && floatModuleConstants.TryGetValue(floatKey, out double ownFloat))
                    return new FloatConstant(ownFloat);
            if (TryImportedAlias(name, out var floatAliasMod) && floatAliasMod != null
                && floatModuleConstants.TryGetValue(
                    floatAliasMod.Replace('.', '_') + "_" + AliasOriginal(name), out double aliasFloat))
                return new FloatConstant(aliasFloat);
            if (!entryHidden && floatModuleConstants.TryGetValue(name, out double bareFloat))
                return new FloatConstant(bareFloat);
        }

        if (!string.IsNullOrEmpty(currentModulePrefix)
            && (currentFunctionGlobals.Contains(name)
                || !(moduleLevel ? InlineScopeShadows(name) : LocalScopeBinds(name))))
        {
            foreach (var own in ModuleKeysOf(name))
            {
                if (globals.TryGetValue(own, out var ownSym))
                    return ownSym.IsMemoryAddress
                        ? new MemoryAddress(ownSym.Value, ownSym.Type)
                        : new Constant(ownSym.Value);
                if (mutableGlobals.TryGetValue(own, out var ownType))
                    return new Variable(own, ownType);
            }
        }

        // A chip fact the module bound through its own `from pymcu.chips import` is read from
        // that binding. The entry file's rebinding of the same spelling (`__FREQ__ = 42`) is
        // filed under the bare name and is the user's own: it must not answer for a library,
        // whose `__FREQ__ // 2` came out as 21 on a 16 MHz part.
        if (!string.IsNullOrEmpty(currentModulePrefix) && IsAmbientFactName(name)
            && !(moduleLevel ? InlineScopeShadows(name) : LocalScopeBinds(name))
            && ChipFactBinding(name) is { } ownFact)
            return ChipFactValue(ownFact, at);

        // A module-level compile-time symbol (a `ptr(...)` register, a constant) is the
        // name's meaning only where no frame binds it: a `buf: ptr[uint8]` parameter read
        // the module's `buf = ptr(0x4A)` instead of the register it was handed.
        if (!entryHidden && globals.TryGetValue(name, out var symInfo) && ShadowingFrameKey(name) == null)
        {
            if (symInfo.IsMemoryAddress)
                return new MemoryAddress(symInfo.Value, symInfo.Type);
            return new Constant(symInfo.Value);
        }

        // Loop variable bound to a function reference (zip() over a function list).
        if (loopFunctionAliases.TryGetValue(name, out string? fnAliasName))
            return new FunctionRef(fnAliasName);

        // Inside an @inline expansion a bound parameter or local shadows any module
        // global of the same name: `uart.write('hello')` inlines write(data=...) and a
        // user-level `data = 5` global must not hijack the body's reads of `data`
        // (the const[str] binding then went unseen and the call hard-errored).
        //
        // A real function's buffer parameter is the same case: it lives in bytearrayParams,
        // not variableTypes, so the parameter check below never saw it and `hlp(buf)` inside
        // `def f(buf: bytearray)` handed hlp the module's `buf`.
        if (mutableGlobals.ContainsKey(name) && !InlineScopeShadows(name) && !IsUserMainLocal(name)
            && !(ShadowingFrameKey(name) is { } fk && bytearrayParams.Contains(fk)))
        {
            if (!string.IsNullOrEmpty(currentFunction))
            {
                if (currentFunctionGlobals.Contains(name) && !entryHidden)
                {
                    return new Variable(name, mutableGlobals[name]);
                }

                string localName = currentFunction + "." + name;
                if (constantVariables.TryGetValue(localName, out int localVal))
                {
                    return new Constant(localVal);
                }

                // A PARAMETER of a plain (non-@inline) function shadows a module global
                // of the same name -- Python scoping. Without this, a user-level
                // `start_low_ms = 250` hijacked every read of dht_read's start_low_ms
                // parameter and the driver held its start pulse for 250 ms. Only
                // parameters can collide here: assigning a global-named local inside a
                // non-main function is already a NameError, and `main` IS the module's
                // top level, where the qualified name and the global are one binding.
                if (currentFunction != "main"
                    && variableTypes.TryGetValue(localName, out var localDt))
                {
                    return new Variable(localName, localDt);
                }
            }

            foreach (var moduleGlobal in ModuleKeysOf(name))
            {
                if (mutableGlobals.TryGetValue(moduleGlobal, out var modType))
                    return new Variable(moduleGlobal, modType);
                if (constantVariables.TryGetValue(moduleGlobal, out int modVal))
                    return new Constant(modVal, ResolveStrConstant(moduleGlobal));
            }

            if (!entryHidden && mutableGlobals.TryGetValue(name, out var bareType))
            {
                return new Variable(name, bareType);
            }

            if (!entryHidden && constantVariables.TryGetValue(name, out int bareVal))
            {
                return new Constant(bareVal);
            }
        }

        if (!string.IsNullOrEmpty(currentInlinePrefix))
        {
            string inlineName = currentInlinePrefix + name;
            if (constantVariables.TryGetValue(inlineName, out int inlineVal))
            {
                // Same note as the read below: a name in both maps (a compile-time
                // string bound through an inline parameter) must carry its text, or
                // the value arrives downstream as a bare interned id.
                return new Constant(inlineVal, ResolveStrConstant(inlineName));
            }

            if (constantAddressVariables.TryGetValue(inlineName, out int inlineAddr))
            {
                DataType inlineDt = DataType.UINT8;
                if (variableTypes.TryGetValue(inlineName, out var inlineType))
                    inlineDt = inlineType;
                else if (variableTypes.TryGetValue(name, out var globalType))
                    inlineDt = globalType;
                return new MemoryAddress(inlineAddr, inlineDt);
            }
        }

        if (!string.IsNullOrEmpty(currentFunction) && string.IsNullOrEmpty(currentInlinePrefix))
        {
            string localName = currentFunction + "." + name;
            if (constantVariables.TryGetValue(localName, out int localVal))
            {
                // Same note as the inline-prefix and finalLocalName reads: a name in both
                // maps (a compile-time string bound as a function-scope constant, e.g. a
                // loop variable over a literal) must carry its text, or the value arrives
                // downstream as a bare character code / interned id and `ch.lower()`
                // answers "an integer" (adafruit_ht16k33's _put, reached through _push).
                return new Constant(localVal, ResolveStrConstant(localName));
            }
        }

        foreach (var mg in ModuleKeysOf(name))
            if (constantVariables.TryGetValue(mg, out int mgVal))
                return new Constant(mgVal, ResolveStrConstant(mg));
        if (!entryHidden && constantVariables.TryGetValue(name, out int nameVal))
            return new Constant(nameVal);

        // Resolve bare names that refer to mutable globals in the current module
        // (e.g. `_num_tasks` inside rtos.py functions, where the IR key is `rtos__num_tasks`).
        if (!string.IsNullOrEmpty(currentModulePrefix))
        {
            string localFnKey = string.IsNullOrEmpty(currentFunction) ? "" : currentFunction + "." + name;
            bool hasLocalDecl = !string.IsNullOrEmpty(localFnKey) &&
                                (variableTypes.ContainsKey(localFnKey) || constantVariables.ContainsKey(localFnKey));
            if (!hasLocalDecl)
                foreach (var modKey2 in ModuleKeysOf(name))
                    if (mutableGlobals.TryGetValue(modKey2, out var modType2))
                        return new Variable(modKey2, modType2);
        }

        // RFC 0014 family 6: `__CHIP__`, `__FREQ__`/`F_CPU`, `__TIMEBASE__` are chip facts,
        // not ambient constants -- a module reads one only through the `from pymcu.chips
        // import` binding it wrote. A bound name answers the fact its symbol names; a bare
        // spelling never imported refuses with the import the program needs. This runs ahead
        // of the imported-member and module-scope chases below: `pymcu.chips` is a real
        // module whose declared `__TIMEBASE__: int = 0` is a PLACEHOLDER for the value the
        // flags decide, so answering it as a member would silently fold the stub. A binding
        // the frame or the owning module itself wrote has already returned above, as it
        // should.
        if (ChipFactBinding(name) is { } factSymbol)
            return ChipFactValue(factSymbol, at);
        if (IsAmbientFactName(name))
            throw UserError(
                $"name '{name}' is a chip fact -- it binds only through " +
                $"`from pymcu.chips import {(name == "__FREQUENCY__" ? "__FREQ__" : name)}`", at);

        // `from module import sym` where sym is a mutable global (e.g. `from machine import mem8`)
        // or a compile-time constant (`from pymcu.hal.i2c import I2C_OK as _I2C_OK`). The
        // alias ladder above this point always looked the ALIAS up by its own spelling
        // ("_I2C_OK"), never by AliasOriginal's answer ("I2C_OK") -- fine for a mutable
        // global, which this rung already re-keys through the defining module's prefix, but
        // a plain `X = 0` at module level never gets that prefix (Assign.cs stores it under
        // its own bare name), so a RENAMED import of one found neither key and fell through
        // to "unresolved name inside this function", which is the one shape this whole
        // ladder treats as "a real local nobody initialized" (PyMCU#.i2c_check_rc_ignored):
        // an `alloca` with no store, read as `undef`, which let the optimizer treat the
        // whole comparison as dead and drop the branch -- not a register bit, not an ARM
        // backend bug, a name that resolved to nothing because it was renamed.
        if (TryImportedAlias(name, out var importedAliasMod) && importedAliasMod != null)
        {
            var origName = AliasOriginal(name);
            string importedPrefix = importedAliasMod.Replace('.', '_') + "_";
            string importedKey = importedPrefix + origName;
            if (mutableGlobals.TryGetValue(importedKey, out var importedAliasType))
                return new Variable(importedKey, importedAliasType);

            // The four rungs below answer from the DEFINING module's own storage under
            // ITS bare/prefixed spelling of the name -- correct ONLY for a genuine `as`
            // rename (`from pymcu.hal.i2c import I2C_OK as _I2C_OK`). Without an alias,
            // AliasOriginal(name) answers `name` itself, and the existing ladder (and the
            // generation-time machinery above it) already resolves that case correctly --
            // `from errno import EPERM` then `EPERM = 42` inside an `if` (probe 875,
            // PyMCU#rebindstr) must take that untouched path, not this one, or these
            // rungs read errno's OWN 1 straight past the rebind.
            //
            // A rebound ALIAS (`from errno import EPERM as _E` then `_E = 42`) needs the
            // same deference, checked the same way rebindstr (e1f8216a/d09d6cf7) checks
            // the unaliased case: ProgramWritesName over the WHOLE program, not just a
            // table lookup -- the rebind can be reachable only through a nested block or
            // a function's `global` declaration, which no single table reliably reflects
            // at the point this rung runs.
            if (origName != name && ProgramWritesName(mainProgramAst, name).Site == null)
            {
                if (globals.TryGetValue(importedKey, out var importedSym))
                    return importedSym.IsMemoryAddress
                        ? new MemoryAddress(importedSym.Value, importedSym.Type)
                        : new Constant(importedSym.Value);
                if (globals.TryGetValue(origName, out var importedBareSym))
                    return importedBareSym.IsMemoryAddress
                        ? new MemoryAddress(importedBareSym.Value, importedBareSym.Type)
                        : new Constant(importedBareSym.Value);
                if (constantVariables.TryGetValue(importedKey, out int importedConst))
                    return new Constant(importedConst, ResolveStrConstant(importedKey));
                if (constantVariables.TryGetValue(origName, out int importedBareConst))
                    return new Constant(importedBareConst, ResolveStrConstant(origName));
            }
        }

        // A name the frame binds is its local, never another module's global: `lim = x + 300`
        // in a function of the entry file read back cfg.py's `lim`, a module it never
        // imported the name from, and the store was dropped as dead.
        foreach (var mod in LocalScopeBinds(name) ? Enumerable.Empty<KeyValuePair<string, ModuleScope>>() : modules)
        {
            // `mod_member` mangling collides with ordinary user names: a program that
            // imports `time` and declares `time_alarm` makes `alarm` resolve to that
            // variable's slot here, exactly as `time.alarm` would if the module had
            // one. Membership has to come from the module's own scope -- the flat
            // tables cannot tell a module member from a user global of the same
            // spelling.
            if (!mod.Value.Globals.ContainsKey(name) && !mod.Value.MutableGlobals.ContainsKey(name))
                continue;
            string mangledMod = mod.Key.Replace('.', '_');
            // `modules` lists every module any file imported: the code of an imported module
            // sees only the ones it imported itself (and its own).
            if (!ModuleVisibleToOwner(mangledMod, name)) continue;
            // A module-level sequence (`_K = b"\x55"`) is in neither scope table, so the
            // module that owns one saw another module's `_K = const(0x55)` answer for it.
            if (CurrentModuleBindsSequence(name, mangledMod + "_"))
                continue;
            string modKey = mangledMod + "_" + name;
            if (globals.TryGetValue(modKey, out var modSym))
            {
                if (modSym.IsMemoryAddress)
                    return new MemoryAddress(modSym.Value, modSym.Type);
                return new Constant(modSym.Value);
            }

            if (mutableGlobals.TryGetValue(modKey, out var modMutType))
            {
                return new Variable(modKey, modMutType);
            }
        }

        string finalLocalName = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + name
            : currentFunction + "." + name;

        // A name bound to a compile-time FLOAT answers with the float, the way a name bound to
        // a compile-time integer answers with the integer one line below (#374). It did not, so
        // the read fell through to a run-time slot nothing writes and `self._timeout = timeout`
        // stored 0.0 for a parameter whose default says 0.1. Asked BEFORE the integer map,
        // which never holds a float.
        if (floatConstantVariables.TryGetValue(finalLocalName, out double finFloat))
            return new FloatConstant(finFloat);

        if (constantVariables.TryGetValue(finalLocalName, out int finVal))
        {
            // A name bound to a one-character string is in BOTH maps: the numeric one holds its
            // character code and the string one holds its text. The numeric lookup wins here, so
            // without carrying the text the read arrives downstream as a bare number.
            return new Constant(finVal, ResolveStrConstant(finalLocalName));
        }

        // WHAT THE LOCAL HOLDS (#331) -- REVERTED, and the reason is written down so the next
        // attempt starts from it rather than from the measurement alone.
        //
        // Answering reads from `localConstantValues` is worth 6 894 bytes over the corpus (84
        // fixtures smaller, none bigger) and it is not sound as the map stands. The map records
        // what a name held along the LINE that was just lowered; a read is only entitled to it
        // when that value holds on EVERY PATH THAT REACHES THE READ, and three shapes break
        // that and were measured breaking it:
        //
        //   * a FLOAT local, whose value is not an integer at all: the map is integer-only, so
        //     `x: float = 1.0` answered a read with the integer 1 and the float probes read
        //     OCR0A as 0x00 where 1.0's MSB is 0x3F;
        //   * a MIXED SIGNED/UNSIGNED comparison, which came out {1, 0} where the program
        //     computes {1, 1};
        //   * fixtures/compat-cp-keypad, which stops reaching its second BREAK. Its region
        //     between the two is straight-line with no call and no backward jump, so the
        //     escape is not in the code the fold emitted and is not yet understood.
        //
        // Two OTHER shapes it broke are fixed and stay fixed, because they were defects of
        // their own that nothing had reached: the run-time list and string loops never
        // invalidated what their body writes, an unrolled body with `continue`/`break` has
        // paths the linear lowering does not walk, and a dict miss the program catches must
        // raise rather than refuse.
        //
        // PyMCU#331 and #370 carry this. The precondition to implement is the one stated
        // above, and it needs the map to know the paths, which today it does not.

        string? strVal = ResolveStrConstant(finalLocalName);
        if (strVal != null)
        {
            // The text rides along with the id. It matters most for a ONE-character string,
            // whose id here is an interned number while the same literal in expression position
            // is its character code -- two encodings of one string, which a comparison by value
            // reads as unequal.
            if (stringLiteralIds.TryGetValue(strVal, out int strId))
            {
                return new Constant(strId, strVal);
            }

            int newId = nextStringId++;
            stringLiteralIds[strVal] = newId;
            stringIdToStr[newId] = strVal;
            return new Constant(newId, strVal);
        }

        DataType type = DataType.UINT8;
        if (variableTypes.TryGetValue(finalLocalName, out var dt))
            type = dt;

        int dotCount = finalLocalName.Count(c => c == '.');
        if (dotCount >= 2)
        {
            // A name that already carries a caller's scope (`rainbow_cycle.iret_1_0`,
            // a tuple-result slot passed on as a sequence element) is not a local of
            // this expansion -- the qualified spelling IS the binding. Source text
            // cannot spell a dotted name, so only compiler-built references reach this.
            if (name.Contains('.') && variableTypes.TryGetValue(name, out var fqSlotDt))
                return new Variable(name, fqSlotDt);

            string resolved = finalLocalName;
            string lastNonTemp = finalLocalName;
            for (int depth = 0; depth < 20; depth++)
            {
                if (!variableAliases.TryGetValue(resolved, out string next)) break;
                if (Temporary.IsScratchName(next))
                {
                    if (constantVariables.TryGetValue(next, out int tmpVal)) return new Constant(tmpVal);
                    if (constantAddressVariables.TryGetValue(next, out int tmpAddr))
                        return new MemoryAddress(tmpAddr,
                            variableTypes.TryGetValue(next, out var tmpDt) ? tmpDt : DataType.UINT16);
                    break;
                }

                resolved = next;
                lastNonTemp = resolved;
            }

            if (lastNonTemp != finalLocalName)
            {
                if (constantVariables.TryGetValue(lastNonTemp, out int lstVal)) return new Constant(lstVal);
                if (constantAddressVariables.TryGetValue(lastNonTemp, out int lstAddr))
                    return new MemoryAddress(lstAddr,
                        variableTypes.TryGetValue(lastNonTemp, out var lstDt) ? lstDt : DataType.UINT16);
                DataType resolvedType = DataType.UINT8;
                if (variableTypes.TryGetValue(lastNonTemp, out var lastDt)) resolvedType = lastDt;
                else if (mutableGlobals.TryGetValue(lastNonTemp, out var lastGlobalDt)) resolvedType = lastGlobalDt;
                return new Variable(lastNonTemp, resolvedType);
            }
        }

        // Closure capture: a nested @inline function may read a variable from the ENCLOSING
        // function (e.g. `return x + base`, where base is a local of the caller). Such a free
        // variable is not bound under this inline prefix, and the earlier enclosing-scope lookup
        // only runs when no inline prefix is active — so without this it fell through to an
        // unbound (zero) local, silently dropping the capture. Resolve it to the enclosing
        // function's binding when the inline-qualified name is genuinely unknown.
        if (!string.IsNullOrEmpty(currentInlinePrefix) && !variableTypes.ContainsKey(finalLocalName))
        {
            // Candidate enclosing scopes, innermost first: each enclosing inline expansion's
            // prefix (so a capture from an enclosing @inline like `outer` resolves), then the
            // enclosing plain function. The topmost stack entry is THIS expansion — skip it.
            for (int si = inlineStack.Count - 2; si >= 0; --si)
            {
                string p = inlineStack[si].Prefix;
                if (string.IsNullOrEmpty(p)) continue;
                string enc = p + name;
                if (enc == finalLocalName) continue;
                if (constantVariables.TryGetValue(enc, out int ec)) return new Constant(ec);
                if (constantAddressVariables.TryGetValue(enc, out int ea2))
                    return new MemoryAddress(ea2, variableTypes.TryGetValue(enc, out var ead) ? ead : DataType.UINT16);
                if (variableTypes.TryGetValue(enc, out var et)) return new Variable(enc, et);
            }

            if (!string.IsNullOrEmpty(currentFunction))
            {
                string enclosing = currentFunction + "." + name;
                if (enclosing != finalLocalName)
                {
                    if (constantVariables.TryGetValue(enclosing, out int encConst)) return new Constant(encConst);
                    if (constantAddressVariables.TryGetValue(enclosing, out int encAddr))
                        return new MemoryAddress(encAddr,
                            variableTypes.TryGetValue(enclosing, out var encAddrDt) ? encAddrDt : DataType.UINT16);
                    if (variableTypes.TryGetValue(enclosing, out var encType)) return new Variable(enclosing, encType);
                }
            }
        }

        // Nothing above resolved the name, and two very different situations reach this line.
        // One is a binding this generator holds under some other key: an inline handler's
        // parameter, a type-annotated instance, a tuple result slot, a runtime-bounded slice.
        // The other is a name the program never defines -- a typo, which used to become a read
        // of a slot nobody ever wrote, so the firmware shipped with whatever the RAM held and
        // no diagnostic said a word. Invent the local only for the first.
        // A plain FUNCTION named as a VALUE -- an interrupt handler handed to an @inline
        // helper that lives in another module. Functions are registered under the prefix of
        // the module that DEFINES them, and only the bare name was looked for, so the handler
        // was reported undefined in the very file that defines it, forty lines below the
        // definition (#321). Any HAL module that owns an interrupt has to put it on a pin, and
        // the pin table lives in the GPIO module, so this is the shape that reaches it.
        if (!string.IsNullOrEmpty(currentModulePrefix)
            && !IsNameKnownSomewhere(finalLocalName, name)
            && (functionParams.ContainsKey(currentModulePrefix + name)
                || inlineFunctions.ContainsKey(currentModulePrefix + name)))
            return new Variable(currentModulePrefix + name, DataType.UINT16);

        // A builtin NAMED rather than called: `print(len)`, `f = abs`. CPython hands over the
        // function (or type) object; there is none here, and the read used to fall through to
        // a slot nobody writes and print 0. A program that binds the name itself (`sum = 0`,
        // `def max(...)`) is found by the tables and never reaches this.
        if (PythonBuiltins.Contains(name) && !IsNameKnownSomewhere(finalLocalName, name, builtinsCount: false))
        {
            if (probe) return null;
            bool isType = PyMCU.Common.PythonBuiltinNames.IsRepresentedType(name)
                          || name is "list" or "tuple" or "dict" or "set" or "frozenset" or "complex"
                              or "type" or "object" or "range" or "slice" or "property"
                              or "classmethod" or "staticmethod" or "super" or "enumerate"
                              or "zip" or "map" or "filter" or "reversed";
            if (name is "copyright" or "credits" or "license")
                throw UserError(
                    $"'{name}' is the interactive session's text object, and there is no "
                    + "interpreter or session on the target to show it.", at);
            throw UserError(isType
                ? $"'{name}' is a builtin type, named here as a value. Types are resolved when "
                  + "the program is compiled and no type object exists at run time, so it cannot "
                  + $"be printed, stored or passed on. Call it (`{name}(...)`) or use it in an "
                  + "annotation"
                : $"'{name}' is a builtin function, named here without being called. A function "
                  + "is not a value on this target -- there are no function objects at run "
                  + $"time -- so it cannot be printed, stored or passed on. Call it: `{name}(...)`",
                at);
        }

        if (!IsNameKnownSomewhere(finalLocalName, name))
        {
            // The name may be missing because its defining module REFUSED this target: a
            // module-level `raise CompileError(...)` guard whose enclosing if/match folded
            // away, so none of the module's symbols exist. The call path has reported that
            // properly for a while (see EmitRegularFunctionCall); a plain name read did not,
            // and answered "name 'uart_init' is not defined" for an internal helper the user
            // never wrote, on a chip whose HAL had said in one sentence why it cannot be built.
            foreach (var g in moduleGuardErrors.OrderByDescending(kv => kv.Key.Length))
                if (finalLocalName.StartsWith(g.Key, StringComparison.Ordinal)
                    || currentModulePrefix.StartsWith(g.Key, StringComparison.Ordinal))
                    // THE CARET GOES ON THE GUARD, and the sentence names where it was reached
                    // from. That reverses what this site did until #241, because the old
                    // arrangement was right about user code and wrong about the library.
                    //
                    // It reported at the READ that failed, on the reasoning that the caret
                    // belongs in the program in front of the reader. That holds when the read is
                    // in their file. It fails here: for `AnalogPin("A0")` on an ATtiny 4313 the
                    // failing read is inside the HAL's own class, so the reader was sent to
                    // adc/__init__.py:36, a CORRECT line, in a file they had never opened, for a
                    // decision taken fourteen lines earlier.
                    //
                    // The guard is the one line in these modules a user is meant to read, and
                    // its text IS the explanation. That the old message had to name it in prose
                    // was the tell: a diagnostic spelling out a location in its sentence is one
                    // that had the position and did not use it.
                    throw ModuleGuardError(g.Value, at);

            // A probing caller gets null and reaches its own, more specific diagnostic. Note
            // this sits AFTER the module-guard check above, which throws for everyone.
            if (probe) return null;

            // A name bound by `except ... as` IS defined, by the handler it is read inside, so
            // the sentence below would be false about it and would send the reader looking for
            // a missing assignment. What is missing is not the binding, it is a meaning for
            // this use of it: the object is bounded, and naming the four things it supports is
            // what ends the search (#369).
            if (TryGetExceptionBinding(name, out var exnBinding))
            {
                // `except (A, B) as e` and a bare `except: as`-less clause leave no single type
                // to name, so the example is written with the one the handler declared only
                // when there is exactly one.
                string oneType = exnBinding.ExnType.Contains(',') || exnBinding.ExnType.Length == 0
                    ? "" : $", and isinstance({name}, {exnBinding.ExnType})";
                throw UserError(
                    $"'{name}' is the exception this handler caught, and the only things it "
                    + $"carries are its message and its type: print({name}), str({name}), "
                    + $"{name}.args[0], print({name}.args), len({name}.args){oneType}. "
                    + "There is no exception object to store, pass on, or keep past "
                    + "the handler.", at);
            }

            // A read inside a loop of a name the same function assigns further down the body:
            // the assignment IS written, so "never assigned" would be false. The local is made
            // where its first assignment is lowered, which is below this read.
            if (loopStack.Count > 0 && DefOfCurrentFunction() is { } readerFn
                && AssignedInBody(readerFn).Contains(name))
                throw UserError(UnboundLocalMessage(name, readerFn.Name, inLoop: true), at);

            throw UserError(
                $"name '{name}' is not defined -- it is read here but never assigned, " +
                "imported, or received as a parameter" + StarImportHint(name), at);
        }

        // A bound-instance subroutine's `self` is a structural alias for its
        // instance's global storage, filed under the function-qualified name --
        // `_bound_o_m.self` -> `o`. That key carries ONE dot, so the two-dot
        // alias walk above never reaches it, and paths that hand the read back
        // as a value (the single-field collapse, where `self.f` IS self) would
        // mint a variable nobody writes. Chase the alias here; everywhere else
        // (inline prefixes, module statements) the tables answer before this
        // line or the earlier walk does.
        if (name == "self" && string.IsNullOrEmpty(currentInlinePrefix)
            && variableAliases.ContainsKey(finalLocalName))
        {
            string chased = FollowAliases(finalLocalName);
            if (constantVariables.TryGetValue(chased, out int chaseConst))
                return new Constant(chaseConst);
            if (constantAddressVariables.TryGetValue(chased, out int chaseAddr))
                return new MemoryAddress(chaseAddr,
                    variableTypes.TryGetValue(chased, out var chaseAddrDt)
                        ? chaseAddrDt : DataType.UINT16);
            if (mutableGlobals.TryGetValue(chased, out var chaseGt))
                return new Variable(chased, chaseGt);
            if (variableTypes.TryGetValue(chased, out var chaseDt))
                return new Variable(chased, chaseDt);
            return new Variable(chased, type);
        }

        // A module global the frame does not bind (an array, a buffer, a literal sequence or
        // set the module holds) has its storage under the module's own key. The
        // frame-qualified spelling below names nothing: no instruction is written against it,
        // and the name-resolution pass spells the global.
        // The module level (`main`, a module's init) has no frame of its own: the buffer it
        // binds IS the global, whatever the frame-qualified spelling says.
        bool atModuleLevel = string.IsNullOrEmpty(currentInlinePrefix)
            && (currentFunction == "main"
                || currentFunction.EndsWith("___module_init", StringComparison.Ordinal))
            && !IsUserMainLocal(name);
        if (atModuleLevel && ArrayKey(name) is { } moduleArrayKey)
            return new Variable(moduleArrayKey, type);
        if (!LocalScopeBinds(name) && !variableTypes.ContainsKey(finalLocalName)
            && ModuleGlobalKey(name) is { } globalKey)
            return new Variable(globalKey, type);

        return new Variable(finalLocalName, type);
    }

    /// <summary>
    /// The key of the global of the module being lowered that <paramref name="name"/> names
    /// without a scalar slot of its own: an array or buffer, wherever it was filed (a module's
    /// arrays are kept under the bare name), or any other name the module's top level binds.
    /// </summary>
    private string? ArrayKey(string name)
    {
        string prefix = currentModulePrefix ?? "";
        if (arraySizes.ContainsKey(prefix + name)) return prefix + name;
        string own = OwnModulePrefix();
        if (own.Length > 0 && arraySizes.ContainsKey(own + name)) return own + name;
        // `from ma import _buf` names the array ma filed under its own key.
        if (TryImportedAlias(name, out var imported) && imported != null)
        {
            string viaImport = imported.Replace('.', '_') + "_" + AliasOriginal(name);
            if (arraySizes.ContainsKey(viaImport)) return viaImport;
        }
        return !EntryBareHidden(name) && arraySizes.ContainsKey(name) ? name : null;
    }

    /// <summary>The storage `pymcu.arena` keeps its bytes in: that module's own `_arena`.</summary>
    private string ArenaArrayKey => arraySizes.ContainsKey("pymcu_arena__arena") ? "pymcu_arena__arena" : "_arena";

    /// <summary>
    /// The prefix of the module whose code is being lowered, without the class a method adds
    /// (<c>ma_Dev_</c> is a method of <c>ma</c>); the entry file's is empty. A module's arrays
    /// are filed under it, as its scalars are.
    /// </summary>
    private string OwnModulePrefix() => ModulePrefixOfKey(currentModulePrefix ?? "");

    /// <summary>
    /// The spellings a module-level name a frame reads is filed under, most specific first. A
    /// method's prefix carries its class (`ma_Dev_`), but its free names are the MODULE's
    /// (`ma_`): the class-qualified spelling is only how a class body sees its own attributes,
    /// and the entry file's bare spelling of the same name is another binding altogether.
    /// </summary>
    private IEnumerable<string> ModuleKeysOf(string name)
    {
        string cur = currentModulePrefix ?? "";
        string own = ModulePrefixOfKey(cur);
        // Only an imported module's methods have a class segment to leave: the entry file's
        // own spelling and a plain function's (cur == own) stay the way they were.
        if (!(InFrameBody && own.Length > 0 && own != cur)) yield return cur + name;
        if (own != cur && own.Length > 0) yield return own + name;
    }

    /// <summary>
    /// True when the code being lowered belongs to an imported module and the entry file binds
    /// <paramref name="name"/> too. The entry file's globals are filed under the bare spelling,
    /// and a module can never see them: the bare tables are not consulted for it. Chip facts
    /// are ambient; a name the module imported is answered through its import first.
    /// </summary>
    private bool EntryBareHidden(string name)
        => OwnModulePrefix().Length > 0 && !IsAmbientFactName(name)
           && moduleGlobalNamesByPrefix.TryGetValue("", out var entry) && entry.Contains(name);

    /// <summary>
    /// What a name the owning module imported with `from x import name [as alias]` holds, read
    /// from the exporting module's own key. Null for the entry file, a name the module did not
    /// import itself, and a name nothing is filed for under the exporter's key.
    /// </summary>
    private Val? ImportedModuleValue(string name)
    {
        // `pymcu.chips` declares placeholders for the facts the flags decide: ChipFactBinding
        // answers those, never the stub's own value.
        if (OwnModulePrefix().Length == 0 || IsAmbientFactName(name)) return null;
        if (!perModuleImportedAliases.TryGetValue(OwningModulePrefix(), out var own)
            || !own.TryGetValue(name, out var fromModule) || fromModule == "pymcu.chips"
            || ImportedGlobalKey(name) is not { } key) return null;
        if (floatModuleConstants.TryGetValue(key, out double f)) return new FloatConstant(f);
        if (globals.TryGetValue(key, out var sym))
            return sym.IsMemoryAddress ? new MemoryAddress(sym.Value, sym.Type) : new Constant(sym.Value);
        if (mutableGlobals.TryGetValue(key, out var t)) return new Variable(key, t);
        if (constantVariables.TryGetValue(key, out int c)) return new Constant(c, ResolveStrConstant(key));
        return null;
    }

    /// True while a function or an expansion is being lowered, as opposed to a module's top
    /// level or a class body.
    private bool InFrameBody => !string.IsNullOrEmpty(currentInlinePrefix)
        || (currentFunction != "main" && !currentFunction.EndsWith("___module_init", StringComparison.Ordinal));

    /// The enclosing function's own spelling of <paramref name="name"/>, or null when the code
    /// being lowered is an expansion of a callee that belongs to another module: the CALLER's
    /// frame (`main.TAB`) is not visible to it, and the module's own binding is the one to find.
    private string? CallerFrameKey(string name)
        => string.IsNullOrEmpty(currentFunction) ? null
            : !string.IsNullOrEmpty(currentInlinePrefix) && OwnModulePrefix().Length > 0 ? null
            : currentFunction + "." + name;

    /// The module-level spelling of <paramref name="name"/> for the code being lowered: in a
    /// function body the module's own, never the class a method adds to the prefix.
    private string ModuleQualified(string name)
        => (InFrameBody && OwnModulePrefix().Length > 0 ? OwnModulePrefix() : currentModulePrefix ?? "") + name;

    /// <summary>
    /// The module prefix a frame spelling (<c>ma_put</c>, <c>ma_Dev_</c>) starts with: the
    /// longest registered module's, or empty for the entry file.
    /// </summary>
    private string ModulePrefixOfKey(string cur)
    {
        string best = "";
        foreach (var m in modules.Keys)
        {
            string mp = m.Replace('.', '_') + "_";
            if (mp.Length > best.Length && cur.StartsWith(mp, StringComparison.Ordinal)) best = mp;
        }
        return best;
    }

    /// <summary>
    /// The array a bare name written in <paramref name="frame"/> (a function-qualified spelling
    /// such as <c>ma_put</c>) names: the frame's module's own, else the frame being lowered's.
    /// </summary>
    private string? ArrayKeyIn(string frame, string bare)
    {
        string own = ModulePrefixOfKey(frame);
        if (own.Length > 0 && arraySizes.ContainsKey(own + bare)) return own + bare;
        // `main` is the entry file's frame: its array is the bare one, whoever lowers it now
        // (an entry file's buffer handed to an expansion of a module's @inline function).
        if (frame == "main" && arraySizes.ContainsKey(bare)) return bare;
        return ArrayKey(bare);
    }

    private string? ModuleGlobalKey(string name)
    {
        string prefix = currentModulePrefix ?? "";
        if (ArrayKey(name) is { } arrayKey) return arrayKey;
        return moduleGlobalNamesByPrefix.TryGetValue(prefix, out var bound) && bound.Contains(name)
            ? prefix + name : null;
    }

    /// <summary>
    /// True when some table in this generator knows <paramref name="qualified"/> or the bare
    /// <paramref name="name"/>, under any of the prefixes a binding can be filed by. Used at the
    /// end of <see cref="ResolveBinding"/> to tell "bound through another path" apart from
    /// "never defined": the question is deliberately asked of every table rather than of
    /// variableTypes alone, because the paths that legitimately reach the fallback file their
    /// bindings elsewhere (aliases, instance classes, arrays, literal params).
    /// </summary>
    /// The def of the function being lowered, or null for a method, an expansion or module level.
    private FunctionDef? DefOfCurrentFunction()
    {
        if (string.IsNullOrEmpty(currentFunction) || !string.IsNullOrEmpty(currentInlinePrefix)) return null;
        var found = mainProgramAst.Functions.Where(f => f.Name == currentFunction).ToList();
        foreach (var (key, ast) in importedModuleAsts)
            found.AddRange(ast.Functions.Where(f => key.Replace('.', '_') + "_" + f.Name == currentFunction));
        return found.Count == 1 ? found[0] : null;
    }

    private static HashSet<string> AssignedInBody(FunctionDef fn)
    {
        var bound = new HashSet<string>();
        CollectAssignedNames(fn.Body, bound, intoNestedDefs: false);
        var declared = new HashSet<string>();
        CollectGlobalDeclarations(fn.Body, declared);
        bound.ExceptWith(declared);
        return bound;
    }

    private bool IsNameKnownSomewhere(string qualified, string name, bool builtinsCount = true)
    {
        // Compiler-generated names (temporaries, anonymous constructor targets, inline result
        // slots) are never user-written, so they can never be a typo.
        if (Temporary.IsScratchName(name) || name.StartsWith("__c") || name.StartsWith("__slc")
            || name.StartsWith("__unpack") || name.StartsWith("_irq_synth_"))
            return true;

        // `self` is bound by the expansion machinery, not by any statement in the source.
        if (name == "self") return true;

        // A Python builtin: whatever is wrong with the call, the diagnostic that names the
        // builtin (VisitCall, via UnsupportedBuiltins) is better than "not defined" -- a builtin
        // is in scope everywhere, so it was never going to be assigned or imported. The full
        // builtins namespace is used, not a hand-kept subset, so `sorted` and `oct` reach the
        // same diagnostic `round` and `isinstance` do.
        if (builtinsCount && PythonBuiltins.Contains(name)) return true;

        var keys = new List<string> { qualified, name };
        if (!string.IsNullOrEmpty(currentFunction)) keys.Add(currentFunction + "." + name);
        if (!string.IsNullOrEmpty(currentModulePrefix)) keys.Add(currentModulePrefix + name);
        if (!string.IsNullOrEmpty(currentInlinePrefix)) keys.Add(currentInlinePrefix + name);
        foreach (var frame in inlineStack)
            if (!string.IsNullOrEmpty(frame.Prefix)) keys.Add(frame.Prefix + name);

        foreach (var key in keys)
        {
            if (variableTypes.ContainsKey(key)) return true;
            if (constantVariables.ContainsKey(key)) return true;
            if (constantAddressVariables.ContainsKey(key)) return true;
            if (strConstantVariables.ContainsKey(key)) return true;
            // A name bound ONLY as a float constant is bound (#374). Every other binding table
            // is asked here and this one was not, so a parameter whose float default the call
            // omitted was reported as never received -- inside the function that declares it.
            if (floatConstantVariables.ContainsKey(key)) return true;
            if (mutableGlobals.ContainsKey(key)) return true;
            if (globals.ContainsKey(key)) return true;
            if (variableAliases.ContainsKey(key)) return true;
            if (instanceClasses.ContainsKey(key)) return true;
            if (listLiteralParams.ContainsKey(key)) return true;
            if (dictLiteralBindings.ContainsKey(key)) return true;
            if (setLiteralBindings.ContainsKey(key)) return true;
            if (runtimeStrVars.ContainsKey(key)) return true;
            if (funcrefReturnTypes.ContainsKey(key)) return true;
            if (loopFunctionAliases.ContainsKey(key)) return true;
            if (noneValuedNames.Contains(key)) return true;
            if (declaredConstants.Contains(key)) return true;
            if (bytearrayParams.Contains(key)) return true;
            if (arraysWithVariableIndex.Contains(key)) return true;
            if (moduleSramArrays.Contains(key)) return true;
            if (boundNames.Contains(key)) return true;
        }

        // A name that denotes something other than a variable: a class, a function, an import.
        // Imported classes are filed under the mangled key (adafruit_ina219_INA219) in
        // classDirectMethods / classFieldLayout, while classNames holds the bare spelling.
        // A synthesized `type(inst)` that still carries the key must count as defined.
        if (classNames.Contains(name) || TryImportedAlias(name, out _)
            || aliasToOriginal.ContainsKey(name) || inlineFunctions.ContainsKey(name)
            || functionParams.ContainsKey(name) || functionReturnTypes.ContainsKey(name)
            || externFunctionMap.ContainsKey(name)
            || classDirectMethods.ContainsKey(name) || classFieldLayout.ContainsKey(name)
            || classDirectMethods.ContainsKey(qualified) || classFieldLayout.ContainsKey(qualified))
            return true;

        // Filed under a module prefix by whichever module declared it.
        foreach (var mod in modules)
        {
            if (!ModuleVisibleToOwner(mod.Key.Replace('.', '_'), name)) continue;
            string modKey = mod.Key.Replace('.', '_') + "_" + name;
            if (globals.ContainsKey(modKey) || mutableGlobals.ContainsKey(modKey)
                || variableTypes.ContainsKey(modKey) || constantVariables.ContainsKey(modKey))
                return true;
        }

        return false;
    }

    // Resolve a variable name used as an asm() constraint operand.
    // Unlike ResolveBinding, this always returns a Variable (never a Constant)
    // so that the backend can load and then store back the modified value.
    private Val ResolveAsmOperand(string name)
    {
        // The assembly may write it, and nothing here can say whether it does.
        ForgetLocalConstant(name);

        string localName = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : name);

        // A name no frame binds is the module global, and that is the slot the assembly has
        // to load and store back: at module level `main.x` is a different variable from the
        // global `x`, and `asm("inc %0", x)` incremented it while `print(x)` read the global.
        string moduleKey = currentModulePrefix + name;
        if (ShadowingFrameKey(name) == null && mutableGlobals.TryGetValue(moduleKey, out var globalDt))
        {
            localConstantValues.Remove(moduleKey);
            return new Variable(moduleKey, globalDt);
        }

        DataType type = DataType.UINT8;
        if (variableTypes.TryGetValue(localName, out var dt))
            type = dt;
        else if (variableTypes.TryGetValue(name, out var dt2))
            type = dt2;

        return new Variable(localName, type);
    }

    /// <summary>The compile-time text a value stands for: a str constant's own, or the text a
    /// name or result temporary holds. Null for anything else.</summary>
    private string? CompileTimeTextOf(Val v) => v switch
    {
        Constant { Text: { } ct } => ct,
        Temporary t => ResolveStrConstant(t.Name),
        Variable vr => ResolveStrConstant(vr.Name),
        _ => null,
    };

    private string? ResolveStrConstant(string name)
    {
        string bare = name.Contains('.') ? name[(name.LastIndexOf('.') + 1)..] : name;

        // A parameter or local of the scope being compiled shadows a same-named
        // module-level string, exactly as Python scoping works (#438). A bare probe has
        // to ask this BEFORE the walk below: `b` would otherwise hit the global's own
        // entry on the first step, so `def f(b: uint8)` read next to a module-level
        // `b = "world"` answered with the text. A scoped binding that IS a string
        // answers with its own text -- the local wins over the global there too.
        if (name == bare && ScopedStrBinding(bare, out string? scopedText))
            return scopedText;

        var key = name;
        for (var depth = 0; depth < 20; depth++)
        {
            if (key != null && strConstantVariables.TryGetValue(key, out var val)) return val;
            if (key != null && variableAliases.TryGetValue(key, out var alias)) key = alias;
            else break;
        }

        // The same shadow one level out: the alias walk settled on (or the probe itself
        // was) a name bound to something that is not a compile-time string -- a typed
        // variable, a buffer, an instance. A parameter inlined to "f.b" through
        // variableAliases lands here. The fallbacks below must not read a same-named
        // global's text for it (#438).
        //
        // One exception: a module-level string carries TWO bindings that disagree about
        // whether it is "non-string". The bare name is the run-time slot (the interned
        // id, a uint8 in mutableGlobals), while the text is filed under the entry
        // function's scope spelling `main.S` -- module-level statements lower inside
        // `main`, and Assign files the text as `currentFunction + "." + name`. A probe
        // that settles on that bare name -- written bare at module level, or reached
        // through an inline parameter's alias (`pixel_order` -> `ORDER`) -- IS the
        // global itself, not a scope shadowing it, so the `main.S` probe runs before
        // BindsNonString can rule the name non-string on the strength of its own
        // storage slot. An owning module's same-named global keeps precedence: inside
        // `helper`'s code a bare `S` means `helper_S`, which the ordinary fallbacks
        // below already find.
        if (key != null && !key.Contains('.') && !Temporary.IsScratchName(key)
            && (mutableGlobals.ContainsKey(key) || globals.ContainsKey(key))
            && !OwningModulePrefixes().Any(mp =>
                mutableGlobals.ContainsKey(mp + key) || globals.ContainsKey(mp + key)
                || strConstantVariables.ContainsKey(mp + key))
            && strConstantVariables.TryGetValue("main." + key, out var ownText))
            return ownText;

        if (key != null && BindsNonString(key)) return null;

        // Fall back to the module-global / bare-name forms, mirroring how integer globals
        // resolve (ResolveBinding): a qualified `localName` like "main.S" should still find a
        // module-level string `S` registered by ScanGlobals as `currentModulePrefix + "S"`.
        if (strConstantVariables.TryGetValue(currentModulePrefix + bare, out var mv)) return mv;
        if (ModuleQualified(bare) is var ownKey && strConstantVariables.TryGetValue(ownKey, out var ownv)) return ownv;
        if (!EntryBareHidden(bare) && strConstantVariables.TryGetValue(bare, out var bv)) return bv;

        // `from m import banner`: the text is filed under the DEFINING module's key, which is
        // the only storage the name has (see the import loop in Generate). Reading it under
        // the bare name alone answered with no text at all, and print wrote an empty line.
        if (ImportedGlobalKey(bare) is { } importedKey
            && strConstantVariables.TryGetValue(importedKey, out var iv)) return iv;

        return null;
    }

    /// <summary>
    /// The compile-time string the scope being compiled binds <paramref name="bare"/> to
    /// (#438). True with <paramref name="text"/> set when a scoped binding is a string; true
    /// with <paramref name="text"/> null when a scoped binding is anything else -- a
    /// parameter, a typed local, a buffer -- because the local shadows any same-named global,
    /// exactly as Python scoping works. False when no scope binds the name at all.
    /// </summary>
    private bool ScopedStrBinding(string bare, out string? text)
    {
        text = null;
        foreach (var scoped in LocalScopeKeys(bare))
        {
            var k = scoped;
            var aliased = false;
            for (var depth = 0; depth < 20; depth++)
            {
                if (strConstantVariables.TryGetValue(k, out var s)) { text = s; return true; }
                if (variableAliases.TryGetValue(k, out var a) && a != null) { k = a; aliased = true; continue; }
                break;
            }
            // An alias that ends nowhere still IS the scope's binding of the name.
            if (aliased || BindsNonString(k)) return true;
        }
        return false;
    }

    /// <summary>
    /// Every qualified key <paramref name="bare"/> could be bound under in the scope being
    /// compiled, most local first -- the same order <see cref="MultiStrKeys"/> enumerates for
    /// the same question.
    /// </summary>
    private IEnumerable<string> LocalScopeKeys(string bare)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)) yield return currentInlinePrefix + bare;
        // `main` is the module's top level: `main.b` and `b` spell one binding, not a
        // scope over it, so the function key would only shadow the module's own table.
        if (!string.IsNullOrEmpty(currentFunction) && currentFunction != "main")
            yield return currentFunction + "." + bare;
        if (!string.IsNullOrEmpty(currentModulePrefix)) yield return currentModulePrefix + bare;
    }

    /// <summary>
    /// Whether <paramref name="key"/> is bound at all to something that is not a compile-time
    /// string: a typed variable, a constant, a buffer, an instance, a runtime or multi string.
    /// Callers ask this only after the string tables have already missed, so a hit means the
    /// name stands for a value a bare-name fallback must never read a global's text for
    /// (#438). Mirrors the binding tables <see cref="IsDefined"/> consults, minus the string
    /// ones.
    /// </summary>
    private bool BindsNonString(string key) =>
        variableTypes.ContainsKey(key)
        || constantVariables.ContainsKey(key)
        || floatConstantVariables.ContainsKey(key)
        || constantAddressVariables.ContainsKey(key)
        || mutableGlobals.ContainsKey(key)
        || globals.ContainsKey(key)
        || boundNames.Contains(key)
        || noneValuedNames.Contains(key)
        || declaredConstants.Contains(key)
        || instanceClasses.ContainsKey(key)
        || bytearrayParams.Contains(key)
        || listLiteralParams.ContainsKey(key)
        || dictLiteralBindings.ContainsKey(key)
        || setLiteralBindings.ContainsKey(key)
        || runtimeStrVars.ContainsKey(key)
        || multiStrVariables.ContainsKey(key)
        || funcrefReturnTypes.ContainsKey(key)
        || loopFunctionAliases.ContainsKey(key)
        || arraysWithVariableIndex.Contains(key)
        || moduleSramArrays.Contains(key);

    /// <summary>
    /// The defining module's key for a name this file imported with `from m import name`, or
    /// null when the name was not imported that way. The name has no storage of its own: it
    /// stands for the variable that lives in `m`.
    /// </summary>
    private string? ImportedGlobalKey(string name)
    {
        if (!TryImportedAlias(name, out var mod) || mod == null) return null;
        string original = AliasOriginal(name);
        return mod.Replace('.', '_') + "_" + original;
    }

    // --- Import aliases, scoped to the module that wrote them (#320, #324) ---------------
    //
    // `from x import C as _C` binds _C in ONE file. The flat importedAliases table is shared
    // by every module, so a second file writing `from y import D as _C` either lost its own
    // binding or stole the first one's, and the call that named _C was lowered against the
    // wrong class: a constructor that appeared to call itself, or a keyword argument whose
    // callee no longer had that parameter, so it silently took the default.
    //
    // The per-module tables hold each file's own imports. A name the file imports itself
    // resolves there; anything else falls back to the flat table, which is what the rest of
    // the pipeline (star imports, re-export chases, inline-body imports) still populates.

    private string _owningPrefixCacheKey = "";
    private string _owningPrefixCacheValue = "";

    /// <summary>
    /// The mangled prefix of the module whose import table governs the code being lowered.
    /// `currentModulePrefix` can carry a class segment inside a method, so the longest
    /// registered module prefix it starts with is the owner; the entry file is "".
    /// </summary>
    private string OwningModulePrefix()
    {
        if (_owningPrefixCacheKey == currentModulePrefix) return _owningPrefixCacheValue;
        string best = "";
        foreach (var p in perModuleImportedAliases.Keys)
            if (p.Length > best.Length && currentModulePrefix.StartsWith(p, StringComparison.Ordinal))
                best = p;
        _owningPrefixCacheKey = currentModulePrefix;
        _owningPrefixCacheValue = best;
        return best;
    }

    /// <summary>The module an imported name refers to, preferring the current module's own import.</summary>
    private bool TryImportedAlias(string name, out string? mod)
    {
        if (perModuleImportedAliases.TryGetValue(OwningModulePrefix(), out var own)
            && own.TryGetValue(name, out mod))
            return true;
        // The entry file binds what it imports itself, and a star import hands it what the
        // star's module defines or imports (the expander puts those in its own table). A name
        // only another file imported is a NameError there, as in CPython: the flat table held
        // it for that file, not for the entry.
        if (OwnModulePrefix().Length == 0 && OwningModulePrefix().Length == 0 && OtherModuleImports(name)
            && importedAliases.TryGetValue(name, out var otherFlat)
            // shortcut: a name the library (pymcu.*) defines stays on the flat table, because the
            // library's facade bodies are lowered here with no module prefix and no source path,
            // so the entry file cannot be told apart from them; lift it when they carry both.
            && otherFlat != null && !otherFlat.StartsWith("pymcu.", StringComparison.Ordinal))
        {
            mod = null;
            return false;
        }
        // The flat table also holds the entry file's imports, which no other module sees
        // (the same rule as EntryBareHidden): a module that never imported the name has no
        // binding for it, whatever the entry file imported under that spelling.
        if (OwningModulePrefix().Length > 0
            && perModuleImportedAliases.TryGetValue("", out var entryImports)
            && entryImports.TryGetValue(name, out var entryMod)
            // Names the lowering itself asks for from inside any module (print and raise writers,
            // the driver-injected allocator alias): the entry file's import is the program's.
            && !(entryMod != null && (entryMod == "pymcu.arena"
                 || (entryMod.StartsWith("pymcu.", StringComparison.Ordinal) && CompilerNamedCallees.Contains(name))))
            && !OtherModuleImports(name))
        {
            mod = null;
            return false;
        }
        // The flat table is the union of every file's imports: a module that did not import the
        // name has no binding for it, whatever another module imported under that spelling.
        string owner = LexicalModulePrefix();
        if (owner.Length > 0 && importedAliases.TryGetValue(name, out var flat)
            && !(perModuleImportedAliases.TryGetValue(owner, out var ownerTable) && ownerTable.ContainsKey(name))
            && !(flat != null && (flat == "pymcu.arena"
                 || (flat.StartsWith("pymcu.", StringComparison.Ordinal) && CompilerNamedCallees.Contains(name)))))
        {
            mod = null;
            return false;
        }
        return importedAliases.TryGetValue(name, out mod);
    }

    private Dictionary<string, List<string>>? _prefixesBySourcePath;

    /// <summary>
    /// The prefix of the module whose FILE the code being lowered was written in. An inherited
    /// method expands under the subclass's prefix but is the base module's code, and it sees the
    /// base module's imports. The code's own module stands in when the file is not known (the
    /// modules carry no paths) or when several modules answer to the same path.
    /// </summary>
    private string LexicalModulePrefix()
    {
        string own = OwnModulePrefix();
        if (string.IsNullOrEmpty(currentSourcePath)) return own;
        _prefixesBySourcePath ??= importedModuleAsts.Keys
            .Select(m => (Path: PathOfModule(m), Prefix: m.Replace('.', '_') + "_"))
            .Where(t => t.Path.Length > 0).GroupBy(t => t.Path)
            .ToDictionary(g => g.Key, g => g.Select(t => t.Prefix).ToList());
        return _prefixesBySourcePath.TryGetValue(currentSourcePath, out var cands)
               && !cands.Contains(own) && cands.Count == 1 ? cands[0] : own;
    }

    /// <summary>
    /// Whether the bare <paramref name="name"/> is a member of the module with this mangled name as
    /// far as the code being lowered is concerned: the module is the code's own, or the file wrote
    /// `from m import name`. `import m` binds only `m`, and another file's imports bind nothing here.
    /// The entry file is no exception.
    /// </summary>
    private bool ModuleVisibleToOwner(string mangledMod, string name)
    {
        // The module's own prefix, not OwningModulePrefix: a module that imports nothing has no
        // import table, and a package's __init__ table would stand in for its submodules.
        string owner = OwnModulePrefix();
        if (owner == mangledMod + "_") return true;
        if (!perModuleImportedAliases.TryGetValue(owner, out var own)
            || !own.TryGetValue(name, out var m) || m == null) return false;
        return m.Replace('.', '_') == mangledMod
            && perModuleAliasToOriginal.TryGetValue(owner, out var orig) && orig.ContainsKey(name);
    }

    private static readonly HashSet<string> CompilerNamedCallees = new()
    {
        "print_str", "uart_read_line", "uart_write", "uart_write_byte_repr", "uart_write_float",
        "uart_write_float_fmt", "uart_write_fmt", "uart_write_hex", "uart_write_str",
    };

    /// <summary>Whether a file other than the entry file imported this name.</summary>
    private bool OtherModuleImports(string name)
    {
        foreach (var (prefix, tbl) in perModuleImportedAliases)
            if (prefix.Length > 0 && tbl.ContainsKey(name)) return true;
        return false;
    }

    /// <summary>Whether any module in the program imported this name.</summary>
    private bool IsImportedAlias(string name) => TryImportedAlias(name, out _) || importedAliases.ContainsKey(name);

    /// <summary>
    /// The name as the defining module spells it. When the current module imports the name
    /// WITHOUT renaming it, another module's `as` mapping must not rename it here.
    /// </summary>
    private string AliasOriginal(string name)
    {
        if (perModuleImportedAliases.TryGetValue(OwningModulePrefix(), out var own)
            && own.ContainsKey(name))
        {
            if (perModuleAliasToOriginal.TryGetValue(OwningModulePrefix(), out var ownOrig)
                && ownOrig.TryGetValue(name, out var scoped) && scoped != null)
                return scoped;
            return name;
        }
        return aliasToOriginal.TryGetValue(name, out var orig) && orig != null ? orig : name;
    }

    /// <summary>Whether the current module (or, failing that, any module) renamed this name.</summary>
    private bool HasAliasOriginal(string name)
    {
        if (perModuleImportedAliases.TryGetValue(OwningModulePrefix(), out var own)
            && own.ContainsKey(name))
            return perModuleAliasToOriginal.TryGetValue(OwningModulePrefix(), out var ownOrig)
                   && ownOrig.ContainsKey(name);
        return aliasToOriginal.ContainsKey(name);
    }

    // --- RFC 0014 family 6: chip facts bind through `pymcu.chips` ----------------------

    /// <summary>
    /// The mangled prefix of the module whose code is being lowered, for the chip-fact
    /// check. A module that imported nothing is still its own owner, so the walk goes
    /// over every loaded module's prefix rather than only those with import tables --
    /// otherwise a bare `__FREQ__` in a no-import module could borrow the entry file's
    /// binding.
    /// </summary>
    private string ChipFactOwnerPrefix()
    {
        var best = "";
        foreach (var p in allModulePrefixes)
            if (p.Length > best.Length
                && currentModulePrefix.StartsWith(p, StringComparison.Ordinal))
                best = p;
        return best;
    }

    /// <summary>
    /// The symbol <paramref name="name"/> binds when the owning module wrote
    /// `from pymcu.chips import &lt;symbol&gt; [as name]`; null when it did not. A module
    /// alias (`import pymcu.chips as c`) has no perModuleAliasToOriginal entry, which is
    /// exactly what keeps it out of this path -- `c` names the module, not a fact.
    /// </summary>
    private string? ChipFactBinding(string name)
    {
        string owner = ChipFactOwnerPrefix();
        if (!perModuleScopeBindings.TryGetValue(owner, out var bound) || !bound.Contains(name))
            return null;
        if (!perModuleImportedAliases.TryGetValue(owner, out var own)
            || !own.TryGetValue(name, out var mod) || mod != "pymcu.chips")
            return null;
        if (!perModuleAliasToOriginal.TryGetValue(owner, out var orig)
            || !orig.TryGetValue(name, out var sym) || sym == null)
            return null;
        return sym;
    }

    /// <summary>`name` spells a chip fact -- bound or unbound, the error names the import.</summary>
    private static bool IsAmbientFactName(string name) => name is
        "__CHIP__" or "__FREQ__" or "F_CPU" or "__TIMEBASE__" or "__FREQUENCY__";

    /// <summary>
    /// The bound chip fact as a value. `__CHIP__` answers the chip name, the same string
    /// CompileTimeEvaluator resolves it to for `__CHIP__ == "x"`. A `pymcu.chips` symbol
    /// that names no fact is refused -- the module defines four and that is the whole list.
    /// </summary>
    private Val ChipFactValue(string symbol, PyMCU.Frontend.ASTNode? at) => symbol switch
    {
        "__FREQ__" or "F_CPU" => new Constant((int)deviceConfig.Frequency),
        "__TIMEBASE__" => new Constant(deviceConfig.Timebase ? 1 : 0),
        "__CHIP__" => InternedStringConstant(string.IsNullOrEmpty(deviceConfig.Chip)
            ? deviceConfig.TargetChip : deviceConfig.Chip),
        _ => throw UserError(
            $"'{symbol}' is not a name pymcu.chips defines -- the module's facts are " +
            "__CHIP__, __FREQ__, F_CPU and __TIMEBASE__", at),
    };

    /// <summary>
    /// `from sys import platform` (and the star form that brings it in) can only bind the
    /// compat shim's module global -- the placeholder every chip shares ("rp2" on a chip
    /// that answers "atmega328p"). The compile-time value is substituted at the
    /// `sys.platform` member access, a spelling this import never makes, so the bound name
    /// would answer the wrong platform for the whole program. Refuse it; `import sys`
    /// then `sys.platform` substitutes the real value. `from sys import implementation` is
    /// allowed: the object the shim binds carries only `name`, which is the honest answer.
    ///
    /// The layer's own `usys`/`uos` files are exempt: upstream defines them literally as
    /// `from sys import *` / `from os import *`, so their re-export of `platform` is the
    /// mechanism the member folds sit in front of, not a leak.
    /// </summary>
    private void CheckIntrospectionBinding(string importingModule, ImportStmt imp, string sym)
    {
        string tail = importingModule.Contains('.')
            ? importingModule[(importingModule.LastIndexOf('.') + 1)..]
            : importingModule;
        if (tail is "usys" or "uos" or "sys" or "os") return;
        if (imp.ModuleName is not ("sys" or "usys")) return;
        if (!IntrospectionTable.IsKnownStdlib(deviceConfig.Stdlib)) return;
        if (sym is not ("platform" or "*")) return;
        throw UserError(
            $"'from {imp.ModuleName} import {(sym == "*" ? "*" : sym)}' would bind the compat " +
            "shim's placeholder -- a bound name can only carry the module global, which is " +
            $"'rp2' for every chip. Write 'import {imp.ModuleName}' and read " +
            $"{imp.ModuleName}.platform -- the compiler substitutes the real value there.", imp);
    }

    /// <summary>
    /// `x = 1` then `from m import x` binds m's `x` in Python (the later binding wins), and
    /// `from m import f` then `def f` binds the entry file's. The entry file's globals are keyed
    /// by bare name, one binding per spelling, and the lowering keeps the entry file's
    /// assignment in the first case and m's function in the second: both read the other
    /// binding's value. The later binding is not tracked, so the two orders refuse.
    /// </summary>
    private void CheckEntryRebindOrder(ProgramNode ast)
    {
        foreach (var imp in ast.Imports)
        {
            if (imp.InFunctionScope || imp.IsOptional || imp.Line <= 0) continue;
            foreach (var sym in imp.Symbols)
            {
                string bound = imp.Aliases.TryGetValue(sym, out var al) ? al : sym;
                foreach (var st in ast.GlobalStatements)
                {
                    if (st.Line <= 0) continue;
                    string? assigned = st is VarDecl vd ? vd.Name
                        : st is AssignStmt { Target: VariableExpr tv } ? tv.Name
                        : st is ClassDef cd ? cd.Name : null;
                    if (assigned == bound && st.Line < imp.Line)
                        throw UserError($"name '{bound}' is bound at line {st.Line} and then bound again by "
                            + $"`from {imp.ModuleName} import {sym}`: the entry file's globals are kept by bare "
                            + "name, so only one of the two bindings can be kept. Rename one of them", imp);
                }
                foreach (var fn in ast.Functions)
                    if (fn.Name == bound && fn.Line > imp.Line)
                        throw UserError($"function '{bound}' is defined at line {fn.Line} after "
                            + $"`from {imp.ModuleName} import {sym}` bound the same name: the entry file's "
                            + "globals are kept by bare name, so only one of the two bindings can be kept. "
                            + "Rename one of them", imp);
            }
        }
    }

    /// <summary>
    /// Record `name -> module` (and its original spelling) in one module's own table.
    /// <paramref name="moduleLevel"/> is whether the import statement was written at
    /// module scope -- the name goes on the module's scope list only then, which is what
    /// keeps a function-local `from pymcu.chips import __CHIP__` from licensing a
    /// module-level read of the fact.
    /// </summary>
    private void RegisterModuleAlias(string modulePrefix, string name, string? module, string? original,
                                     bool moduleLevel = false)
    {
        if (!perModuleImportedAliases.TryGetValue(modulePrefix, out var tbl))
            perModuleImportedAliases[modulePrefix] = tbl = new Dictionary<string, string?>();
        tbl[name] = module;
        _owningPrefixCacheKey = "";
        if (moduleLevel)
        {
            if (!perModuleScopeBindings.TryGetValue(modulePrefix, out var bound))
                perModuleScopeBindings[modulePrefix] = bound = new HashSet<string>();
            bound.Add(name);
        }
        if (original == null) return;
        if (!perModuleAliasToOriginal.TryGetValue(modulePrefix, out var otbl))
            perModuleAliasToOriginal[modulePrefix] = otbl = new Dictionary<string, string?>();
        otbl[name] = original;
    }

    /// <summary>Whether the owning file bound `name` with an import at module scope.</summary>
    private bool BoundAtModuleScope(string name) =>
        perModuleScopeBindings.TryGetValue(ChipFactOwnerPrefix(), out var bound)
        && bound.Contains(name);

    /// <summary>
    /// The mangled name `&lt;module&gt;.&lt;member&gt;` resolves to when the module merely RE-EXPORTS
    /// the member instead of defining it: the compat shims' `from .sys import maxsize` inside
    /// usys.py, and a package `__init__.py` doing `from pkg.mod import f`. The name binds to the
    /// DEFINING module in the re-exporting module's own import table, so no `usys_maxsize` /
    /// `pkg_f` global or function is ever emitted and the defining module's spelling is the only
    /// name there is. False when the module does not re-export that name.
    /// </summary>
    private bool TryResolveModuleReExport(string moduleBase, string member, out string mangled)
    {
        mangled = "";
        if (!perModuleImportedAliases.TryGetValue(moduleBase + "_", out var reExports)
            || !reExports.TryGetValue(member, out var reExportedMod) || reExportedMod == null)
            return false;

        // The member can BE a submodule (`alarm.time` where the package's `from . import time`
        // binds `time` to module `alarm.time`): its spelling is the module's own mangled name --
        // appending the member again produced `alarm_time_time`.
        bool memberIsSubmodule = modules.ContainsKey(reExportedMod)
            && reExportedMod.EndsWith("." + member, StringComparison.Ordinal);
        mangled = memberIsSubmodule
            ? reExportedMod.Replace('.', '_')
            : reExportedMod.Replace('.', '_') + "_" + member;
        return true;
    }

    // --- Strings whose value is decided at run time (issue #145) -------------------------
    //
    // A str is a compile-time value in PyMCU: there is no string type, only an interned id
    // that the writers turn back into flash bytes. When two paths bind the SAME name to
    // different texts, no single text is right at a later read -- and folding one of them is
    // how `s = "idle"; if x: s = "running"; print(s)` printed "idle" on every path.
    //
    // What lives at run time is the id, in a 16-bit variable. It is stored at each binding
    // site (only for the names CollectMultiStrNames flagged: one binding still folds), and a
    // read that needs the TEXT dispatches over the ids the name can hold.

    /// <summary>The storage key a str binding of <paramref name="name"/> is filed under.</summary>
    private string StrBindingKey(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)) return currentInlinePrefix + name;
        if (!string.IsNullOrEmpty(currentFunction))
        {
            if (currentFunctionGlobals.Contains(name) && mutableGlobals.ContainsKey(currentModulePrefix + name))
                return currentModulePrefix + name;
            if (multiStrCandidates.ContainsKey(currentFunction + "." + name))
                return currentFunction + "." + name;
            // A parameter or local of a plain function named like a module global is its own
            // binding, not the global's str slot (`def f(state: uint8)` next to `state = ""`).
            if (mutableGlobals.ContainsKey(currentModulePrefix + name)
                && (AtModuleLevelScope || !variableTypes.ContainsKey(currentFunction + "." + name))) return currentModulePrefix + name;
            return currentFunction + "." + name;
        }
        return currentModulePrefix + name;
    }

    /// <summary>
    /// Whether an operand names a string decided at run time. Its compile-time text, when
    /// any table still holds one, is whatever the last branch lowered happened to leave, so
    /// a comparison against it has to be the run-time id test rather than a fold.
    /// </summary>
    private bool IsMultiStrOperand(Expression e) =>
        e is VariableExpr ve && TryGetMultiStr(ve.Name, out _, out _, out _);

    /// <summary>
    /// The candidate texts of a name whose string value is decided at run time, if it is one.
    /// <paramref name="materialized"/> says whether the id is actually stored at every binding
    /// site: only then can a read dispatch on it -- otherwise the slot holds whatever the RAM
    /// held, and the read has to be refused instead.
    /// </summary>
    private bool TryGetMultiStr(string name, out string key, out List<string> values, out bool materialized)
    {
        foreach (var k in MultiStrKeys(name))
        {
            // An unconditional rebind (`s = "third"` outside any branch) gives the name a
            // single value again, and that value is the right one to fold from there on.
            if (strConstantVariables.ContainsKey(k)) break;

            if (multiStrVariables.TryGetValue(k, out var vals))
            {
                key = k;
                values = vals;
                materialized = multiStrCandidates.ContainsKey(k);
                return true;
            }

            // A parameter or local bound to a non-string shadows any same-named global the
            // remaining keys would find, exactly as Python scoping works (#438) -- the same
            // guard ResolveStrConstant's bare-name fallback asks. `main` is the module's own
            // top level, though: `main.<n>` there is not a scope over the global, so its entry
            // in boundNames only records the assignment that filed `<n>` as a global and must
            // not hide the mark the global key carries (`s = d[k]` at module level).
            if (BindsNonString(k) && !(currentFunction == "main"
                                       && k == currentFunction + "." + name
                                       && mutableGlobals.ContainsKey(currentModulePrefix + name)))
                break;
        }

        key = "";
        values = new List<string>();
        materialized = false;
        return false;
    }

    /// <summary>Every key a str binding of <paramref name="name"/> could be filed under.</summary>
    private IEnumerable<string> MultiStrKeys(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)) yield return currentInlinePrefix + name;
        if (!string.IsNullOrEmpty(currentFunction)) yield return currentFunction + "." + name;
        if (!string.IsNullOrEmpty(currentModulePrefix)) yield return currentModulePrefix + name;
        yield return name;
        // `from m import state`: the slot belongs to m, and so does what is recorded about it.
        if (ImportedGlobalKey(name) is { } importedKey) yield return importedKey;
    }

    /// <summary>
    /// Records that <paramref name="key"/> holds one of <paramref name="values"/> at run time,
    /// and stops it being a compile-time string. Marking is one-way: once two paths disagree,
    /// no later single value makes the earlier read right again.
    /// </summary>
    private void MarkMultiStr(string key, IEnumerable<string?> values)
    {
        if (!multiStrVariables.TryGetValue(key, out var known))
            multiStrVariables[key] = known = new List<string>();
        foreach (var v in values)
            if (v != null && !known.Contains(v)) known.Add(v);
        strConstantVariables.Remove(key);
        if (known.Count > 0) variableTypes[key] = DataType.UINT16;
        if (mutableGlobals.ContainsKey(key)) mutableGlobals[key] = DataType.UINT16;
    }

    /// <summary>
    /// The 16-bit slot a str binding must be stored into, or null when the name is bound to
    /// one text only (then the fold is always right and nothing is stored). Emitting the store
    /// does not commit to reading it: while the name still has a single compile-time value
    /// every read folds and the store is dead, which the optimizer removes.
    /// </summary>
    private Val? MultiStrStoreTarget(string name)
    {
        string key = StrBindingKey(name);
        if (!multiStrCandidates.ContainsKey(key)) return null;
        variableTypes[key] = DataType.UINT16;
        if (mutableGlobals.ContainsKey(key)) mutableGlobals[key] = DataType.UINT16;
        return new Variable(key, DataType.UINT16);
    }

    /// <summary>
    /// The refusal for a use of a run-time-decided string that PyMCU cannot lower. It names the
    /// texts the name can hold, because the whole difficulty is that the reader of the source
    /// sees several and the compiler used to pick one of them in silence.
    /// </summary>
    /// <param name="at">
    /// The READ the compiler could not lower, which is the position the reader has to change.
    /// The assignments that gave the name its several texts are elsewhere and are already
    /// named in the message by their texts.
    /// </param>
    private Exception MultiStrUseError(string name, List<string> values, ASTNode? at = null)
    {
        string shown = values.Count switch
        {
            0 => "",
            1 => $"\"{values[0]}\"",
            _ => string.Join(" or ", values.Select(v => $"\"{v}\"")),
        };
        return UserError(
            $"'{name}' has no single compile-time value here: it is {shown} depending on the "
            + "path taken. A PyMCU string is a compile-time value, so a name that holds "
            + "different texts on different paths can only be printed (print / write_str / "
            + "println) or compared with a literal (== / !=).", at);
    }

    /// <summary>The interned id a string literal is lowered to (see VisitExpression).</summary>

    /// Whether any `except ... as` appears anywhere in the program, the entry module and every
    /// import alike. A handler in a library the program never calls still counts: the decision
    /// is taken before dead code is eliminated, so it errs towards emitting the store rather
    /// than towards a read of a word nothing ever wrote.
    internal static (bool CatchAll, HashSet<string> Types) BoundHandlerTypes(
        PyMCU.Frontend.ProgramNode main,
        IEnumerable<PyMCU.Frontend.ProgramNode> imported)
    {
        bool all = false;
        var types = new HashSet<string>();

        void Walk(PyMCU.Frontend.Statement? s)
        {
            foreach (var st in TypeInference.WalkStatements(s))
            {
                switch (st)
                {
                    case PyMCU.Frontend.TryStmt t:
                        for (int i = 0; i < t.Handlers.Count; i++)
                        {
                            if (t.BoundName(i) == null) continue;
                            var alts = t.Handlers[i].ExnType
                                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            if (alts.Length == 0 || alts.Any(a => a is "Exception" or "BaseException"))
                                all = true;
                            else
                                foreach (var a in alts) types.Add(a);
                        }
                        break;
                    case PyMCU.Frontend.FunctionDef fd: Walk(fd.Body); break;
                    case PyMCU.Frontend.ClassDef cd: Walk(cd.Body); break;
                }
            }
        }

        void WalkProgram(PyMCU.Frontend.ProgramNode p)
        {
            foreach (var st in p.GlobalStatements) Walk(st);
            foreach (var fn in p.Functions) Walk(fn.Body);
        }

        WalkProgram(main);
        foreach (var m in imported) WalkProgram(m);
        return (all, types);
    }

    internal static bool ProgramBindsExceptionObject(
        PyMCU.Frontend.ProgramNode main,
        IEnumerable<PyMCU.Frontend.ProgramNode> imported)
    {
        bool found = false;

        void Walk(PyMCU.Frontend.Statement? s)
        {
            // The shared walk does not descend into defs/classes; the old recursion
            // did, and it did not descend into `with` bodies at all.
            foreach (var st in TypeInference.WalkStatements(s))
            {
                if (found) return;
                switch (st)
                {
                    case PyMCU.Frontend.TryStmt t:
                        if (t.HandlerNames.Any(n => n != null)) { found = true; return; }
                        break;
                    case PyMCU.Frontend.FunctionDef fd: Walk(fd.Body); break;
                    case PyMCU.Frontend.ClassDef cd: Walk(cd.Body); break;
                }
            }
        }

        void WalkProgram(PyMCU.Frontend.ProgramNode p)
        {
            foreach (var st in p.GlobalStatements) Walk(st);
            foreach (var fn in p.Functions) Walk(fn.Body);
        }

        WalkProgram(main);
        foreach (var m in imported) WalkProgram(m);
        return found;
    }

    /// Every exception code a `raise` in the program can deliver, plus the scope each
    /// raise's argument names resolve under (raisedExnCodes / raisedSites). A bare `raise`
    /// and `raise e` on the bound name re-signal the caught code, so they add nothing --
    /// the raise that built the exception is already in the list.
    private void CollectRaisedExceptions(
        PyMCU.Frontend.ProgramNode main,
        IEnumerable<PyMCU.Frontend.ProgramNode> imported,
        IReadOnlyDictionary<PyMCU.Frontend.ProgramNode, string> astToCanonicalPrefix)
    {
        void Walk(PyMCU.Frontend.Statement? s, string modulePrefix, string classPrefix,
                  string? fnFullName, PyMCU.Frontend.FunctionDef? fnDef)
        {
            foreach (var st in TypeInference.WalkStatements(s))
            {
                switch (st)
                {
                    case PyMCU.Frontend.RaiseStmt r:
                        if (TryRaisedTypeCode(r.ErrorType, modulePrefix, out int code))
                        {
                            raisedExnCodes.Add(code);
                            raisedSites.Add(new RaisedSite
                            {
                                Code = code,
                                Stmt = r,
                                ModulePrefix = modulePrefix,
                                FnFullName = fnFullName,
                                FnDef = fnDef,
                            });
                        }
                        break;
                    case PyMCU.Frontend.FunctionDef fd:
                        Walk(fd.Body, modulePrefix, classPrefix,
                             modulePrefix + classPrefix + fd.Name, fd);
                        break;
                    case PyMCU.Frontend.ClassDef cd:
                        Walk(cd.Body, modulePrefix, classPrefix + cd.Name + "_",
                             fnFullName, fnDef);
                        break;
                }
            }
        }

        void WalkProgram(PyMCU.Frontend.ProgramNode p, string modulePrefix)
        {
            foreach (var st in p.GlobalStatements) Walk(st, modulePrefix, "", null, null);
            foreach (var fn in p.Functions) Walk(fn.Body, modulePrefix, "", modulePrefix + fn.Name, fn);
        }

        WalkProgram(main, "");
        foreach (var m in imported)
            WalkProgram(m, astToCanonicalPrefix.TryGetValue(m, out var pfx) ? pfx : "");
    }

    /// The exception code a `raise`'s type name resolves to, or false when it names no
    /// exception type the program defined -- the same resolution the dispatcher's
    /// <see cref="ResolveExceptionCode"/> performs, written without a throw so a
    /// bound-name re-raise (`raise e`) simply reports no code.
    private bool TryRaisedTypeCode(string errorType, string modulePrefix, out int code)
    {
        code = 0;
        if (errorType.Length == 0 || errorType == "CompileError") return false;
        if (errorType.Contains('.'))
        {
            string head = errorType.Split('.')[0];
            string qualified = TryImportedAlias(head, out var realMod) && realMod != null
                ? realMod + errorType.Substring(head.Length)
                : errorType;
            string mangled = qualified.Replace('.', '_');
            return constantVariables.TryGetValue(mangled, out code)
                || constantVariables.TryGetValue(modulePrefix + mangled, out code);
        }
        return constantVariables.TryGetValue(modulePrefix + errorType, out code)
            || constantVariables.TryGetValue(errorType, out code);
    }

    /// Whether any raise carries a non-literal message. The printer has to exist before
    /// the first <c>print(e)</c> is lowered, which may be in a function compiled before
    /// the raise itself (#435).
    private static bool ProgramHasDynamicRaiseMessage(
        PyMCU.Frontend.ProgramNode main,
        IEnumerable<PyMCU.Frontend.ProgramNode> imported)
    {
        bool found = false;

        void Walk(PyMCU.Frontend.Statement? s)
        {
            foreach (var st in TypeInference.WalkStatements(s))
            {
                if (found) return;
                switch (st)
                {
                    case PyMCU.Frontend.RaiseStmt r:
                        if (r.MessageExpr != null || !string.IsNullOrEmpty(r.MessageName))
                        { found = true; return; }
                        break;
                    case PyMCU.Frontend.FunctionDef fd: Walk(fd.Body); break;
                    case PyMCU.Frontend.ClassDef cd: Walk(cd.Body); break;
                }
            }
        }

        void WalkProgram(PyMCU.Frontend.ProgramNode p)
        {
            foreach (var st in p.GlobalStatements) Walk(st);
            foreach (var fn in p.Functions) Walk(fn.Body);
        }

        WalkProgram(main);
        foreach (var m in imported) WalkProgram(m);
        return found;
    }

    /// Whether any raise in the program carries a message at all -- a literal
    /// (`raise ValueError("x")`), a named constant, or a deferred-print expression.
    /// The unhandled-exception report only pays for the tail when one exists.
    private static bool ProgramRaisesWithMessage(
        PyMCU.Frontend.ProgramNode main,
        IEnumerable<PyMCU.Frontend.ProgramNode> imported)
    {
        bool found = false;

        void Walk(PyMCU.Frontend.Statement? s)
        {
            foreach (var st in TypeInference.WalkStatements(s))
            {
                if (found) return;
                switch (st)
                {
                    case PyMCU.Frontend.RaiseStmt r:
                        if (!string.IsNullOrEmpty(r.Message) || r.MessageExpr != null
                            || !string.IsNullOrEmpty(r.MessageName))
                        { found = true; return; }
                        break;
                    case PyMCU.Frontend.FunctionDef fd: Walk(fd.Body); break;
                    case PyMCU.Frontend.ClassDef cd: Walk(cd.Body); break;
                }
            }
        }

        void WalkProgram(PyMCU.Frontend.ProgramNode p)
        {
            foreach (var st in p.GlobalStatements) Walk(st);
            foreach (var fn in p.Functions) Walk(fn.Body);
        }

        WalkProgram(main);
        foreach (var m in imported) WalkProgram(m);
        return found;
    }

    private int StringIdOf(string text)
    {
        if (text.Length == 1) return text[0];
        if (stringLiteralIds.TryGetValue(text, out int id)) return id;
        id = nextStringId++;
        stringLiteralIds[text] = id;
        stringIdToStr[id] = text;
        return id;
    }

    // Interns a compile-time string value as a null-terminated FlashData entry,
    // returning the flash array name.  Reuses an existing entry if the same string
    // was interned before.  Registers the entry in flashArrays / arraySizes /
    // arrayElemTypes so that ArrayLoadFlash works for runtime-indexed access.
    private int _flashStrCounter;
    private readonly Dictionary<string, string> _flashStrCache = new();
    private readonly List<FlashData> _pendingFlashData = new();

    // The function whose body carries the FlashData records (the backend collects them from
    // every body, so any function that is emitted will do). `main` is the usual host; a
    // library has none, and its tables -- a raise's message string among them -- were
    // dropped, leaving the code referring to a symbol nothing defined.
    private Function? FlashDataHost(ProgramIR program)
        => program.Functions.FirstOrDefault(f => f.Name == "main")
           ?? (LibraryMode ? program.Functions.FirstOrDefault(f => !f.IsExtern) : null);

    private string InternStringAsFlash(string value)
    {
        if (_flashStrCache.TryGetValue(value, out var existing))
            return existing;

        var name = $"__cstr_{_flashStrCounter++}";
        var bytes = System.Text.Encoding.ASCII.GetBytes(value)
            .Select(b => (int)b)
            .Append(0) // null terminator
            .ToList();

        _pendingFlashData.Add(new FlashData(name, bytes));
        flashArrays.Add(name);
        arraySizes[name] = bytes.Count;
        bufferLogicalLen[name] = bytes.Count;
        arrayElemTypes[name] = DataType.UINT8;

        _flashStrCache[value] = name;
        return name;
    }

    // A field's recorded class may be a HAL dispatch facade key (e.g. "pymcu_hal_gpio_Pin")
    // that re-exports the concrete chip class ("pymcu_hal_<chip>_gpio_Pin"). Return the concrete
    // classFieldLayout key: the facade itself if it has a layout, else the UNIQUE layout key that
    // matches the facade with a chip segment inserted (same "pymcu_hal_" prefix + same tail).
    // Null when unknown or ambiguous, so the caller leaves resolution untouched.
    private string? ResolveConcreteClass(string cls)
    {
        if (string.IsNullOrEmpty(cls)) return null;
        if (classFieldLayout.ContainsKey(cls)) return cls;
        const string halPfx = "pymcu_hal_";
        if (cls.StartsWith(halPfx))
        {
            // HAL facade "..._gpio_Pin" -> the unique concrete "..._<chip>_gpio_Pin".
            string tail = "_" + cls.Substring(halPfx.Length);
            string? f = UniqueClassEndingWith(cls, tail, halPfx);
            if (f != null) return f;
        }
        // Generic facade re-export (e.g. `from facade import Foo` where facade re-exported
        // it from concrete): the class isn't itself defined, so resolve to the UNIQUE
        // concrete class sharing its final symbol (the part after the last '_').
        int us = cls.LastIndexOf('_');
        if (us <= 0) return null;
        return UniqueClassEndingWith(cls, cls.Substring(us), null);
    }

    private string? UniqueClassEndingWith(string exclude, string suffix, string? requirePrefix)
    {
        string? found = null;
        foreach (var k in classFieldLayout.Keys)
            if (k != exclude && k.EndsWith(suffix) && (requirePrefix == null || k.StartsWith(requirePrefix)))
            {
                if (found != null) return null;   // ambiguous -> give up
                found = k;
            }
        return found;
    }

    /// <summary>
    /// True when the entry file builds a CLASS INSTANCE at its module level (`led = Pin(...)`,
    /// annotated or not). Only those files need main lowered before their other functions, and
    /// asking the question this narrowly is what keeps every other program on its exact current
    /// path: lowering order advances the shared label, temporary and string-literal counters,
    /// so a hoist nobody needs renumbers a program for nothing.
    /// </summary>
    private bool EntryModuleLevelBuildsInstance(ProgramNode mainAst)
    {
        foreach (var stmt in mainAst.GlobalStatements)
        {
            Expression? value = stmt switch
            {
                AssignStmt { Target: VariableExpr } a => a.Value,
                VarDecl vd => vd.Init,
                AnnAssign an => an.Value,
                _ => null,
            };

            if (value is not CallExpr call) continue;
            string cls = call.Callee switch
            {
                VariableExpr cv => ResolveCallee(cv.Name),
                MemberAccessExpr { Object: VariableExpr mo } ma when modules.ContainsKey(mo.Name)
                    => (TryImportedAlias(mo.Name, out var real) && real != null ? real : mo.Name)
                       .Replace('.', '_') + "_" + ma.Member,
                _ => "",
            };

            if (string.IsNullOrEmpty(cls)) continue;
            if (inlineFunctions.ContainsKey(cls + "___init__")
                || overloadedFunctions.Contains(cls + "___init__")) return true;
        }

        return false;
    }

    private string ResolveCallee(string name)
    {
        int dotPos = name.IndexOf('.');
        if (dotPos != -1)
        {
            string mod = name.Substring(0, dotPos);
            string func = name.Substring(dotPos + 1);
            // `import pymcu.hal.console as c` then `c.print(1)`: print is a builtin this
            // compiler lowers itself, and the module qualifier only says where the name came
            // from. Without this the call went looking for `c_print`, a symbol nothing emits.
            int lastDot = name.LastIndexOf('.');
            string qualifier = name[..lastDot];
            string member = name[(lastDot + 1)..];
            if (intrinsicNames.Contains(member)
                && (IsImportedAlias(qualifier) || modules.ContainsKey(qualifier)))
                return member;
            // `import adafruit_framebuf as framebuf` then `class C(framebuf.FrameBuffer)`:
            // the qualifier is the import alias, not the defining module. Mangling
            // `framebuf_FrameBuffer` finds no methods, so super().__init__ fell through
            // to the builtin-super refusal (adafruit_ssd1306).
            if (TryImportedAlias(qualifier, out var realMod) && realMod != null)
                return realMod.Replace('.', '_') + "_" + member;
            return mod + "_" + func;
        }

        if (intrinsicNames.Contains(name)) return name;

        // A class defined in the module being lowered shadows an import of the same
        // name that belongs to a different module. TryImportedAlias falls back to the
        // entry file's table, so `from digitalio import DigitalInOut` in main made
        // `return DigitalInOut(pin, self)` inside adafruit_74hc595.get_pin the
        // 1-argument constructor. Functions stay alias-first: a facade that re-exports
        // `i2c_write_bytes` still has to resolve `_twi_wait` through the defining
        // module's import table, and walking prefixes first returned a class key
        // that is not a function.
        if (ResolvePrefixedClass(name) is { } localClass)
            return localClass;

        // A name the CURRENT module imported resolves through ITS table first: inside
        // `I2C.write_to` (defined in the package __init__) `i2c_write_to` is that module's
        // own `from ...avr import i2c_write_to`, and the prefix walk would otherwise land
        // on the same function re-registered under the package prefix -- whose
        // functionModulePrefix is the package, so helpers in the defining module
        // (`_twi_wait` in avr.py) no longer resolve.
        if (perModuleImportedAliases.TryGetValue(OwningModulePrefix(), out var ownImports)
            && ownImports.TryGetValue(name, out var ownMod))
        {
            var mangledOwn = ownMod?.Replace('.', '_');
            var ownOriginal = AliasOriginal(name);
            if (intrinsicNames.Contains(ownOriginal)) return ownOriginal;
            return mangledOwn + "_" + ownOriginal;
        }

        // A name the enclosing module DEFINES (a class or function filed under its prefix)
        // shadows the flat import-alias table: that table is shared by every module, so a
        // `from digitalio import DigitalInOut` written in one file leaked into another that
        // only defines its own `class DigitalInOut` -- the call resolved to the imported
        // constructor instead of the local one (adafruit_74hc595).
        var prefixTry = currentModulePrefix;
        while (!string.IsNullOrEmpty(prefixTry))
        {
            var candidate = prefixTry + name;
            // Classes are looked up here too, not just functions: a class defined in an
            // imported module is registered under that module's prefix, and without this
            // `C(5)` resolved to the bare `C`, found no `C___init__`, and was reported as a
            // class with no __init__ on a file that defines one -- from the importing file AND
            // from a plain function inside the module that defines the class.
            //
            // A class prefix is not a scope for bare names, though: `decode_bits(...)`
            // inside GenericDecode_decode_bits names the MODULE function, never the
            // sibling method (Python spells sibling methods `self.decode_bits`). Without
            // this, a compat wrapper calling the module function it wraps was reported
            // as recursive.
            bool prefixIsClass = prefixTry.Length > 1
                && (classFieldLayout.ContainsKey(prefixTry[..^1])
                    || classDirectMethods.ContainsKey(prefixTry[..^1]));
            if (!prefixIsClass
                && (inlineFunctions.ContainsKey(candidate) || functionParams.ContainsKey(candidate)
                    || classFieldLayout.ContainsKey(candidate) || classDirectMethods.ContainsKey(candidate)))
            {
                return candidate;
            }

            if (prefixTry.Length < 2) break;
            int lastSep = prefixTry.LastIndexOf('_', prefixTry.Length - 2);
            if (lastSep == -1) break;
            prefixTry = prefixTry.Substring(0, lastSep + 1);
        }

        // The walk above only tries prefixed spellings, so a name the ENTRY file
        // defines (module prefix "") is invisible to it: `class Pin`/`def Pin` in
        // main.py registers under the bare key, and a `Pin(8)` inside another
        // class's method fell through to the flat import-alias table, where a
        // stdlib package __init__'s `from pymcu.hal.gpio import Pin` had already
        // claimed the name. An entry-file definition shadows an import of the
        // same spelling.
        if (inlineFunctions.ContainsKey(name) || functionParams.ContainsKey(name)
            || classFieldLayout.ContainsKey(name) || classDirectMethods.ContainsKey(name))
        {
            return name;
        }

        if (TryImportedAlias(name, out var modName))
        {
            var mangledMod = modName?.Replace('.', '_');
            var original = AliasOriginal(name);
            // `from pymcu.hal.console import print as p`: the alias renames a builtin, so the
            // call must reach the builtin. Mangling it to `pymcu_hal_console_print` named a
            // function that is never emitted, and the error blamed the module rather than
            // saying the alias had been dropped.
            if (intrinsicNames.Contains(original)) return original;
            return mangledMod + "_" + original;
        }

        return name;
    }

    /// The exporter's own key of a class the code being lowered (an imported module's) imported
    /// with `from x import Name`, when that class is filed; null otherwise. The bare spelling of
    /// the same name may be the entry file's class.
    private string? ImportedClassKey(string name)
    {
        if (OwnModulePrefix().Length == 0
            || !perModuleImportedAliases.TryGetValue(OwningModulePrefix(), out var own) || !own.ContainsKey(name)
            || ImportedGlobalKey(name) is not { } key) return null;
        return classNames.Contains(key) || classFieldLayout.ContainsKey(key) || classDirectMethods.ContainsKey(key)
            ? key : null;
    }

    private string? ResolvePrefixedClass(string name)
    {
        var prefixTry = currentModulePrefix;
        while (!string.IsNullOrEmpty(prefixTry))
        {
            var candidate = prefixTry + name;
            if (classFieldLayout.ContainsKey(candidate) || classDirectMethods.ContainsKey(candidate))
                return candidate;
            if (prefixTry.Length < 2) break;
            int lastSep = prefixTry.LastIndexOf('_', prefixTry.Length - 2);
            if (lastSep == -1) break;
            prefixTry = prefixTry.Substring(0, lastSep + 1);
        }
        // Bare spelling last: the entry file's class. A name the module imported is the
        // exporter's.
        if (ImportedClassKey(name) is { } importedClass) return importedClass;
        if (classFieldLayout.ContainsKey(name) || classDirectMethods.ContainsKey(name))
            return name;
        return null;
    }

    // Returns true for top-level statements that are purely declarative and have no
    // runtime effect when visited inside a function body.  Such statements are either
    // already handled at scan time (globals, constants, class / function definitions)
    // or are no-ops at the IR level (imports, class definitions).
    //
    // Used by the synthesized-main logic to decide which GlobalStatements to include
    // in the generated `main` body.
    // Follows a re-export chain to the module that actually DEFINES `symbol`. A module
    // defines it when it contains a class, function or module-level assignment of that
    // name; otherwise, if the module re-imports the symbol, the chase continues there.
    // Bounded to keep import cycles from looping.
    private static string ResolveReExport(Dictionary<string, ProgramNode> importedModules,
        string moduleName, string symbol, int depth = 0)
    {
        if (depth > 8 || !importedModules.TryGetValue(moduleName, out var mAst))
            return moduleName;

        bool definedHere =
            mAst.Functions.Any(f => f.Name == symbol)
            || mAst.GlobalStatements.Any(s =>
                s is ClassDef cd && cd.Name == symbol
                || s is AssignStmt { Target: VariableExpr tv } && tv.Name == symbol
                || s is AnnAssign aa && aa.Target == symbol
                || s is VarDecl vd && vd.Name == symbol);
        if (definedHere) return moduleName;

        // `from Y import S` re-exports S; `from Y import S as T` re-exports T, not S.
        foreach (var mi in mAst.Imports)
            if (mi.Symbols.Contains(symbol) && !mi.Aliases.ContainsKey(symbol))
                return ResolveReExport(importedModules, mi.ModuleName, symbol, depth + 1);

        // The name can BE a submodule the package binds: both `from . import sub` and
        // `from pkg import sub` inside pkg/__init__.py arrive here as `import pkg.sub as sub`,
        // which no symbol list mentions. Without this the chase stopped at the package and
        // `sub.f()` mangled to pkg_f, a function nothing emits.
        foreach (var mi in mAst.Imports)
            if (mi.Symbols.Count == 0 && mi.ModuleAlias == symbol
                && mi.ModuleName.EndsWith("." + symbol, StringComparison.Ordinal))
                return mi.ModuleName;

        return moduleName;
    }

    /// <summary>
    /// A module-level `x: T = v` replayed as the store that initialises its global. An optional
    /// module global keeps its member list, so the replay writes the tag as well as the payload;
    /// any other declaration lowers exactly as it always did.
    /// </summary>
    private AnnAssign DeclarationInit(VarDecl d, string key, int line = 0, int column = 0)
    {
        var init = new AnnAssign(d.Name, d.VarType, d.Init) { Line = line, Column = column };
        if (d.UnionMembers != null && IsTaggedGlobalKey(key)) init.UnionMembers = d.UnionMembers;
        return init;
    }

    private bool IsTopLevelPureDeclaration(Statement s)
    {
        // Imports and class definitions are scanned before IR generation and have no
        // runtime representation in a function body.
        if (s is ImportStmt || s is ClassDef) return true;

        // device_info() is the chip file's declaration of the target, and the prescan
        // consumes it before IR generation starts. A user chip file under the project
        // root is a project module, so its module level becomes a __module_init like
        // any other -- and without this the annotation compiled as a call to a function
        // that does not exist ('device_info' is not exported by pymcu.types).
        if (s is ExprStmt { Expr: CallExpr { Callee: VariableExpr { Name: "device_info" } } }) return true;

        // Dict/set literal bindings are compile-time lookup tables (registered during
        // the scan) -- no runtime initialization exists.
        if (s is AssignStmt { Value: DictExpr or SetExpr, Target: VariableExpr }) return true;
        if (s is VarDecl { Init: DictExpr or SetExpr }) return true;

        if (s is AnnAssign ann)
        {
            // const[T[N]] flash arrays are already injected via pendingFlashData —
            // including them again would emit a duplicate FlashData instruction.
            if (ann.Annotation.StartsWith("const[") && ann.Annotation.EndsWith("]"))
            {
                string inner = ann.Annotation.Substring(6, ann.Annotation.Length - 7);
                if (inner.Contains('[')) return true; // const[uint8[N]] — flash array
            }

            // If ScanGlobals resolved this name as a compile-time constant (e.g.
            // `MY_VAL: const[uint8] = 42` or an all-caps assignment), there is no
            // runtime initializer to emit.
            if (globals.ContainsKey(ann.Target)) return true;

            return false;
        }

        return false;
    }

    // Returns true for the build's auto-injected startup preamble statements -- the
    // `_pymcu_*` calls (clock_init / millis_init / stdout) and the print_str `pass`.
    // Module-level init is inserted AFTER this run so peripheral setup at module scope
    // sees the final clocks and stdout, but before the user's own main body.
    private static bool IsInjectedPreamble(Statement s) =>
        s is PassStmt
        || (s is ExprStmt es && es.Expr is CallExpr ce
            && ce.Callee is VariableExpr ve && ve.Name.StartsWith("_pymcu_"));
    /// <summary>
    /// Run the module-level statements of every IMPORTED module before main's own body.
    ///
    /// Only the entry file's module level was executed, so an imported module's state started
    /// at zero however it was written: `n: uint16 = 5` in cfg.py, or `c = C(5)` at module
    /// level, both arrived as zero. The storage and the writes were real -- a counter in an
    /// imported module counted 0, 1, 2 instead of 5, 6, 7 -- only the initial value was lost,
    /// which is why it compiles, runs, and is wrong by a constant.
    ///
    /// Each module's statements become a synthesized `__module_init` compiled under that
    /// module's own prefix, so its names resolve exactly as the rest of that module does, and
    /// main calls them in import order before anything else the user wrote.
    /// </summary>
    private void EmitImportedModuleInit(FunctionDef? mainFuncDef,
                                        Dictionary<string, ProgramNode> importedModules,
                                        Dictionary<ProgramNode, string> astToCanonicalPrefix)
    {
        if (mainFuncDef == null || importedModules.Count == 0) return;

        var calls = new List<Statement>();
        foreach (var kvp in importedModules)
        {
            var modAst = kvp.Value;
            if (!astToCanonicalPrefix.TryGetValue(modAst, out var prefix)) continue;

            // Only the USER's own modules. An installed distribution (the pymcu stdlib, and
            // the compat layers that provide `machine`, `board` and `busio`) is written knowing
            // that only the entry file's module level runs: several guard their top level on
            // the target chip, and running that as a function reaches code the import machinery
            // never intended to compile. Measured, not assumed: doing it for all of them turns
            // 129 tests red, `machine`'s own `mem8 = _Mem8()` first. Extending it to the
            // installed layers is a separate question with its own measurements.
            if (!projectModules.Contains(kvp.Key))
            {
                if (InstalledModuleInitializers(kvp.Key, modAst, prefix) is { Statements.Count: > 0 } seeded)
                    AddModuleInit(kvp.Key, prefix, seeded, calls);
                continue;
            }

            var body = new Block();

            // Same as the entry module: a class body's attribute initializers run first. This
            // goes in ahead of the emptiness check below, so a module that is nothing but a
            // class still gets one.
            if (classAttrInits.TryGetValue(modAst, out var modClassInit))
                foreach (var st in modClassInit) body.Statements.Add(st);

            foreach (var st in modAst.GlobalStatements)
            {
                if (IsTopLevelPureDeclaration(st)) continue;
                if (st is VarDecl d)
                {
                    // A declaration with an initializer is the whole point here: without the
                    // rewrite the value never reaches the global it declares.
                    if (d.Init != null && mutableGlobals.ContainsKey(prefix + d.Name)
                        && !globals.ContainsKey(prefix + d.Name))
                        body.Statements.Add(DeclarationInit(d, prefix + d.Name));
                    continue;
                }
                body.Statements.Add(st);
            }

            if (body.Statements.Count == 0) continue;
            AddModuleInit(kvp.Key, prefix, body, calls);
        }

        if (calls.Count == 0) return;

        // After the build's auto-injected preamble, before the entry module's own init and
        // before the user's body: an import runs before the file that imports it.
        var mainBody = mainFuncDef.Body.Statements;
        int at = 0;
        while (at < mainBody.Count && IsInjectedPreamble(mainBody[at])) at++;
        for (int i = calls.Count - 1; i >= 0; i--) mainBody.Insert(at, calls[i]);
    }

    /// <summary>
    /// The part of an INSTALLED module's level that has to run anyway: the bindings that give a
    /// module global with storage its value. The rest of its level stays out (EmitImportedModuleInit
    /// says why), but a global with storage was declared, allocated, and then never written:
    /// `maxsize = 2147483647` in the compat layers' sys.py read 0, `pymcu.random`'s
    /// `_state: uint32 = 1` started its sequence from 0, and `microcontroller.watchdog`, built
    /// by `watchdog = WatchDogTimer()`, reported a 0.0 s timeout because its constructor never
    /// ran. Only the ALL-CAPS spelling of a literal folds to a constant, so every other spelling
    /// lost its value.
    ///
    /// Taken: a top-level binding, in the order written, of a name that has storage in this
    /// module -- a mutable global, or an instance whose constructor sets fields. The binding
    /// is lowered exactly as Python would run it on import, calls included, because the value
    /// is what the global holds. What is not a binding (a bare call, a loop, a print) is not
    /// taken: that is the part of an installed level written knowing it does not run.
    ///
    /// Left out, because there is nothing to write: compile-time text and tables (a str, a
    /// dict or set literal, a constant), a buffer (its storage is zeroed and sized by the
    /// scan), a name only ever bound to a literal zero (storage starts at zero), and a global
    /// nothing in the program reads. Measured over the pymcu-avr fixtures, the layer examples
    /// and the Adafruit simpletests: 529 of 556 programs come out byte-identical.
    /// </summary>
    private Block? InstalledModuleInitializers(string moduleName, ProgramNode modAst, string prefix)
    {
        // A module whose level is a folded-away chip guard has nothing to run: its init would be
        // a use of the module, and the guard reports on use.
        if (moduleGuardErrors.ContainsKey(prefix)) return null;

        static (string? Name, string? Type, Expression? Init) BindingOf(Statement st) => st switch
        {
            VarDecl vd => (vd.Name, vd.VarType, vd.Init),
            AnnAssign aa => (aa.Target, aa.Annotation, aa.Value),
            AssignStmt { Target: VariableExpr tv } asg => (tv.Name, null, asg.Value),
            _ => (null, null, null),
        };

        // A name bound only to a literal zero needs no write; one bound to anything else needs
        // every one of its bindings, zeros included, in order.
        var needsWrite = new HashSet<string>();
        foreach (var st in modAst.GlobalStatements)
        {
            var (name, _, init) = BindingOf(st);
            // An optional module global needs its tag written even when the payload is a literal zero:
            // an AVR register home is not zeroed at power-up, and the tag's zero is the number member.
            if (name != null && init != null && (!IsLiteralZero(init) || IsTaggedGlobalKey(prefix + name)))
                needsWrite.Add(name);
        }

        var body = new Block();
        // A class-body buffer (`_a = bytearray(4)` under `class K:`) is registered by lowering its
        // initializer, so an installed class that owns one runs just that: without it `self._a[i]`
        // has no array behind it.
        if (classAttrInits.TryGetValue(modAst, out var classInit))
            foreach (var st in classInit)
                if (st is AssignStmt { Value: CallExpr { Callee: VariableExpr { Name: "bytearray" } } })
                    body.Statements.Add(st);
        foreach (var st in modAst.GlobalStatements)
        {
            var (name, type, init) = BindingOf(st);
            if (name == null || init == null || !needsWrite.Contains(name)) continue;
            if (IsTopLevelPureDeclaration(st)) continue;
            if (IsCompileTimeOrBufferInit(type, init)) continue;
            string key = prefix + name;
            if (globals.ContainsKey(key) || moduleSramArrays.Contains(key)) continue;
            // An instance holds state only through the fields its constructor sets: one whose
            // __init__ sets none (`machine.mem8`, `__CHIP__`, whose attributes are class-level
            // compile-time facts) has nothing to write, and constructing it anyway added a call
            // to every program that imports the module.
            bool hasStorage = instanceClasses.TryGetValue(key, out var instCls)
                ? ConstructorSetsFields(instCls)
                : mutableGlobals.ContainsKey(key);
            if (!hasStorage) continue;
            // A global nothing in the program reads holds a value no one sees: seeding it
            // only costs flash. `import sys` for `sys.implementation` must not pay for
            // `maxsize`.
            if (!ReferencedNames().Contains(name)) continue;
            body.Statements.Add(string.IsNullOrEmpty(type) || st is not VarDecl declared
                ? st
                : DeclarationInit(declared, key, st.Line, st.Column));
        }
        // A binding inside a block of that level (a try, an `if` the compiler could not fold)
        // is not lowered here: which branch would have run on import is not this pass's to
        // decide. If its name holds state, the global would silently hold the wrong value, so
        // refuse.
        var direct = new HashSet<Statement>(modAst.GlobalStatements);
        foreach (var st in TypeInference.WalkStatements(modAst.GlobalStatements))
        {
            if (direct.Contains(st)) continue;
            var (name, type, init) = BindingOf(st);
            if (name == null || init == null || IsCompileTimeOrBufferInit(type, init)) continue;
            string key = prefix + name;
            if (globals.ContainsKey(key) || moduleSramArrays.Contains(key)) continue;
            bool holdsState = instanceClasses.TryGetValue(key, out var nestedCls)
                ? ConstructorSetsFields(nestedCls)
                : mutableGlobals.ContainsKey(key);
            if (!holdsState) continue;
            throw new PyMCU.Common.CompilerError("CompileError",
                $"'{name}' is a module global of the installed module '{moduleName}' and this " +
                "binding sits inside a block of the module level. An installed module's level " +
                "runs only its top-level bindings, so the global would not hold the value " +
                "Python gives it on import. Bind it at the top level of the module.",
                st.Line, st.Column > 0 ? st.Column : 1, 1) { File = PathOfModule(moduleName) };
        }
        return body;
    }

    /// <summary>
    /// A value with nothing to write at run time: compile-time text or a lookup table, or a
    /// buffer, whose storage the scan sizes and startup zeroes.
    /// </summary>
    private static bool IsCompileTimeOrBufferInit(string? type, Expression init) =>
        init is StringLiteral or DictExpr or SetExpr or ListExpr or TupleExpr
        || init is CallExpr { Callee: VariableExpr { Name: "bytearray" or "bytes" or "memoryview" or "array" } }
        || (type != null && type.StartsWith("bytearray"));

    private HashSet<string>? referencedNames;

    /// <summary>
    /// Every name anything in the program could read a module global through: a bare name,
    /// an attribute, a `from m import name`, and -- for getattr -- any string literal. The
    /// plain target of an assignment is a write and is not counted. Deliberately generous:
    /// an extra name costs a seeded global, a missing one a silently wrong value.
    /// </summary>
    private HashSet<string> ReferencedNames()
    {
        if (referencedNames != null) return referencedNames;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prog in importedModuleAsts.Values.Prepend(mainProgramAst))
        {
            if (prog == null) continue;
            foreach (var imp in prog.Imports) foreach (var sym in imp.Symbols) names.Add(sym);
            var writeTargets = new HashSet<ASTNode>(ReferenceEqualityComparer.Instance);
            var nodes = AstNodes(prog, descendIntoFunctions: true).ToList();
            foreach (var n in nodes)
                if (n is AssignStmt { Target: VariableExpr wt }) writeTargets.Add(wt);
            foreach (var n in nodes)
            {
                switch (n)
                {
                    case VariableExpr ve when !writeTargets.Contains(ve): names.Add(ve.Name); break;
                    case MemberAccessExpr ma: names.Add(ma.Member); break;
                    case StringLiteral sl: names.Add(sl.Value); break;
                    case ImportStmt imp: foreach (var sym in imp.Symbols) names.Add(sym); break;
                    case GlobalStmt g: foreach (var gn in g.Names) names.Add(gn); break;
                }
            }
        }
        return referencedNames = names;
    }

    /// <summary>Whether the class's own or inherited __init__ assigns any `self.&lt;field&gt;`.</summary>
    private bool ConstructorSetsFields(string classKey)
    {
        if (!methodAstByName.TryGetValue(classKey + "___init__", out var init)) return false;
        foreach (var st in TypeInference.WalkStatements(init.Body))
        {
            Expression? target = st switch
            {
                AssignStmt a => a.Target,
                AugAssignStmt au => au.Target,
                _ => null,
            };
            // A str field is compile-time text (`self.name = "micropython"`): nothing to write.
            if (target is MemberAccessExpr { Object: VariableExpr { Name: "self" } }
                && st is not AssignStmt { Value: StringLiteral }) return true;
            // `super().__init__(...)`: the base's constructor may set the fields.
            if (st is ExprStmt { Expr: CallExpr { Callee: MemberAccessExpr { Member: "__init__" } } }) return true;
        }
        return false;
    }

    private static bool IsLiteralZero(Expression e) => e switch
    {
        IntegerLiteral { Value: 0 } or BooleanLiteral { Value: false } => true,
        FloatLiteral f => f.Value == 0.0,
        _ => false,
    };

    /// <summary>
    /// Compile one module's init statements as its synthesized `__module_init`, under the
    /// module's own prefix, and queue the call main makes to it.
    /// </summary>
    private void AddModuleInit(string moduleName, string prefix, Block body, List<Statement> calls)
    {
        // The synthesized function IS the module level, so every name it assigns is a
        // module global by definition. Without saying so it hits the ordinary rule and
        // reports "'c' is a module-level global; to assign it inside
        // 'counter___module_init' add a 'global c'" -- naming a function nobody wrote.
        var globalNames = new List<string>();
        // Top-level-only was wrong: `if cond: x = 1` at module level still assigns
        // the module global, and without the declaration the synthesized function
        // demanded a `global x` in a function nobody wrote.
        foreach (var st in TypeInference.WalkStatements(body.Statements))
        {
            var targets = st switch
            {
                AnnAssign aa => new[] { aa.Target },
                AssignStmt { Target: VariableExpr tv } => new[] { tv.Name },
                AugAssignStmt { Target: VariableExpr av } => new[] { av.Name },
                ForStmt f => new[] { f.VarName, f.Var2Name },
                TupleUnpackStmt tu => tu.Targets.ToArray(),
                _ => Array.Empty<string?>(),
            };
            foreach (var target in targets)
                if (!string.IsNullOrEmpty(target) && !target.Contains('.')
                    && !globalNames.Contains(target))
                    globalNames.Add(target);
        }
        if (globalNames.Count > 0)
            body.Statements.Insert(0, new GlobalStmt(globalNames));

        string initName = prefix + "__module_init";
        var initFn = new FunctionDef("__module_init", new List<Param>(), "None", body);
        functionsToCompile.Add(new FunctionEntry
            { Prefix = prefix, Func = initFn, SourceFile = moduleName + ".py", SourcePath = PathOfModule(moduleName) });
        functionReturnTypes[initName] = "None";
        calls.Add(new ExprStmt(new CallExpr(new VariableExpr(initName), new List<Expression>())));
    }


    /// <summary>
    /// A function whose declared return type is a CLASS with no representable handle has no
    /// standalone form, so it must be expanded at its call sites.
    ///
    /// A single-field class travels back in a register (RFC 0001 Model B) and a slot class
    /// travels as a pointer to its SRAM slot. Everything else, which is every multi-field HAL
    /// class, has neither: the call returned a scalar, the name it was assigned to never
    /// learned its class, and the next method call on it became a call to a symbol nobody
    /// defines. `def create_out(i) -> Pin` followed by `led.value(1)` reported
    /// "call to undefined function 'led_value'", naming a function the program never wrote.
    ///
    /// The declared type is not the only place the returned class shows up. An unannotated
    /// factory spells it only in the body's `return` -- `def I2C(): return
    /// _board_i2c(SCL, SDA)`, the CircuitPython board layer -- and a shared subroutine
    /// lowers the construction's field stores against the callee's frame, where they are
    /// dropped: the hardware init inside `__init__` still ran (the bus got its TWBR), but
    /// the caller's `i2c._bus._mode` read a name nothing ever wrote and every method's
    /// `self._mode == "c"` gate answered false, so the program emitted not one I2C
    /// transaction. A ZCA instance is compile-time per binding, so the only correct form
    /// is the same @inline expansion a declared-but-unrepresentable class gets.
    ///
    /// Registered in inlineFunctions and REMOVED from functionsToCompile, the same shape
    /// force-inlining already takes for a single-field mutator that also returns a value.
    ///
    /// This runs after every module has been scanned rather than at registration time, because
    /// whether a class is a slot class or a factory class is decided while scanning classes,
    /// in the same pass that registers functions: at registration the answer is not known yet.
    /// </summary>
    private void ForceInlineClassReturningFactories()
    {
        var moved = new List<FunctionEntry>();
        foreach (var entry in functionsToCompile)
        {
            string fullName = (entry.Prefix ?? "") + entry.Func.Name;
            // An outlined method's entry carries the SYNTHESIZED FunctionDef (self
            // rewritten to field parameters, or a slot pointer). Moving it to
            // inlineFunctions would expand a frame whose `self` is not bound. The
            // un-rewritten AST is reached through methodAstByName in the pass below.
            if (outlinedMethods.Contains(fullName)) continue;

            var rt = entry.Func.ReturnType;
            string? classKey = null;
            if (!string.IsNullOrEmpty(rt) && rt != "None")
                classKey = ResolveClassKey(rt, entry.Prefix ?? "");

            bool needs = classKey != null
                && !slotClasses.Contains(classKey) && !zcaFactoryClasses.ContainsKey(classKey);

            // The body-scan half: the class shows up in a `return`, not the annotation.
            // main and __module_init are called by the runtime/injected calls, never
            // from a site this could expand at, and @naked/@interrupt must stay real
            // subroutines whatever their body returns.
            if (!needs && entry.Func.Name is not ("main" or "__module_init")
                && !entry.Func.IsNaked && !entry.Func.IsInterrupt)
            {
                string savedPrefix = currentModulePrefix;
                currentModulePrefix = entry.Prefix ?? "";
                try
                {
                    needs = BodyReturnsUnrepresentedZca(entry.Func.Body, rt ?? "");
                }
                finally
                {
                    currentModulePrefix = savedPrefix;
                }
            }

            if (!needs) continue;
            if (inlineFunctions.ContainsKey(fullName)) continue;
            inlineFunctions[fullName] = entry.Func;
            moved.Add(entry);
        }
        foreach (var m in moved) functionsToCompile.Remove(m);

        // The same shape through a method: `def get_pin(self): return Pin(5)` declares
        // no class and does not pass `self` on, so IsOutlineSafe's annotation check did
        // not see it and it was outlined -- its return dropped the fields the same way.
        // Move the ORIGINAL AST (methodAstByName), never the synth skipped above.
        var demoted = new List<string>();
        foreach (var name in outlinedMethods)
        {
            if (!methodAstByName.TryGetValue(name, out var mfunc)) continue;
            if (inlineFunctions.ContainsKey(name)) continue;
            string savedPrefix = currentModulePrefix;
            currentModulePrefix = functionModulePrefix.TryGetValue(name, out var mpfx) ? mpfx : "";
            try
            {
                if (!BodyReturnsUnrepresentedZca(mfunc.Body, mfunc.ReturnType ?? "")) continue;
            }
            finally
            {
                currentModulePrefix = savedPrefix;
            }
            inlineFunctions[name] = mfunc;
            demoted.Add(name);
        }
        foreach (var d in demoted)
        {
            outlinedMethods.Remove(d);
            functionsToCompile.RemoveAll(fe => (fe.Prefix ?? "") + fe.Func.Name == d);
        }
    }

    /// <summary>
    /// True when the body `return`s a ZCA construction the subroutine ABI cannot carry:
    /// `return C(...)` directly, a name the body bound to one (`x = C(...); return x`),
    /// or a call to a function that itself returns one. The one shape excepted is the
    /// one VisitReturn already lowers: `return C(...)` when the declared type, AS
    /// WRITTEN, is that class AND the class has a runtime return form -- the
    /// register-packed handle for a single-field class (always), the slot pointer for
    /// a slot class (only on that direct spelling). Every other spelling -- an
    /// unannotated `def`, a declared type that does not match, a bound name -- lowers
    /// the construction against the callee's frame and the fields never reach the
    /// caller.
    /// </summary>
    private bool BodyReturnsUnrepresentedZca(Block body, string rawRt)
    {
        var bound = new Dictionary<string, string>();
        return StmtReturnsUnrepresentedZca(body, bound, rawRt, new HashSet<string>());
    }

    private bool StmtReturnsUnrepresentedZca(Statement? st, Dictionary<string, string> bound,
        string rawRt, HashSet<string> visiting)
    {
        // The shared walk yields statements in source order, so `bound` is updated
        // in the same sequence the old recursion built it -- including across arms.
        foreach (var s in TypeInference.WalkStatements(st))
        {
            switch (s)
            {
                case AssignStmt { Target: VariableExpr tv } a:
                    if (ClassReturnedByExpr(a.Value, bound, visiting) is { } ac) bound[tv.Name] = ac;
                    break;
                case AnnAssign an:
                    if (ClassReturnedByExpr(an.Value, bound, visiting) is { } nc) bound[an.Target] = nc;
                    break;
                case VarDecl vd:
                    if (ClassReturnedByExpr(vd.Init, bound, visiting) is { } vc) bound[vd.Name] = vc;
                    break;
                case ReturnStmt r:
                    foreach (var (key, direct) in ReturnedZcaClasses(r.Value, bound, visiting))
                    {
                        if (key == rawRt
                            && (zcaFactoryClasses.ContainsKey(key)
                                || (direct && slotClasses.Contains(key))))
                            continue;
                        return true;
                    }
                    break;
            }
        }
        return false;
    }

    /// <summary>
    /// The (classKey, directCtor) pairs a returned expression hands back. `direct` is
    /// true only for the bare `return C(...)` spelling -- the one VisitReturn's
    /// register-handle and sret paths recognize; a construction nested in a ternary
    /// arm or a tuple element, or returned through a bound name, is not it.
    /// </summary>
    private IEnumerable<(string Key, bool Direct)> ReturnedZcaClasses(Expression? e,
        Dictionary<string, string> bound, HashSet<string> visiting)
    {
        switch (e)
        {
            case CallExpr c:
                if (ConstructedClassKey(c) is { } ck) yield return (ck, true);
                else if (FactoryReturnClass(c, visiting) is { } fk) yield return (fk, false);
                yield break;
            case VariableExpr v when bound.TryGetValue(v.Name, out var bk):
                yield return (bk, false);
                yield break;
            case TernaryExpr t:
                foreach (var h in ReturnedZcaClasses(t.TrueVal, bound, visiting)) yield return (h.Key, false);
                foreach (var h in ReturnedZcaClasses(t.FalseVal, bound, visiting)) yield return (h.Key, false);
                yield break;
            case TupleExpr tp:
                foreach (var el in tp.Elements)
                    foreach (var h in ReturnedZcaClasses(el, bound, visiting)) yield return (h.Key, false);
                yield break;
            case ListExpr l:
                foreach (var el in l.Elements)
                    foreach (var h in ReturnedZcaClasses(el, bound, visiting)) yield return (h.Key, false);
                yield break;
        }
    }

    /// <summary>
    /// The class a `= <expr>` binding hands the name, for the scan's purposes: a
    /// constructor call's class, or what a called factory returns. Null for any
    /// other expression.
    /// </summary>
    private string? ClassReturnedByExpr(Expression? e, Dictionary<string, string> bound,
        HashSet<string> visiting) => e switch
    {
        CallExpr c => (string?)ConstructedClassKey(c) ?? FactoryReturnClass(c, visiting),
        _ => null,
    };

    /// <summary>
    /// The class key a call constructs, resolving the callee under the module prefix
    /// the body was written in (already installed by the caller). Null when the call
    /// constructs no class this compiler tracks.
    /// </summary>
    private string? ConstructedClassKey(CallExpr call)
    {
        string? resolved = call.Callee switch
        {
            VariableExpr v => ResolveCallee(v.Name),
            MemberAccessExpr { Object: VariableExpr mv } ma when modules.ContainsKey(mv.Name)
                => (TryImportedAlias(mv.Name, out var rm) && rm != null ? rm : mv.Name)
                       .Replace('.', '_') + "_" + ma.Member,
            _ => null,
        };
        return resolved != null
            && (classFieldLayout.ContainsKey(resolved) || classDirectMethods.ContainsKey(resolved))
            ? resolved : null;
    }

    /// <summary>
    /// `return f(...)` / `x = f(...)` where f is not a constructor but a function
    /// whose own returns are constructions: the returned class is whatever f's body
    /// hands back -- by its declared return type when there is one, else by scanning
    /// the callee's body the same way (`def I2C(): return busI2C(...)` re-exported by
    /// `def board_i2c(): return I2C()`). Bounded by `visiting` so mutually
    /// re-exporting factories cannot loop.
    /// </summary>
    private string? FactoryReturnClass(CallExpr call, HashSet<string> visiting)
    {
        string? fn = call.Callee switch
        {
            VariableExpr v => ResolveCallee(v.Name),
            MemberAccessExpr { Object: VariableExpr mv } ma when modules.ContainsKey(mv.Name)
                => (TryImportedAlias(mv.Name, out var rm) && rm != null ? rm : mv.Name)
                       .Replace('.', '_') + "_" + ma.Member,
            _ => null,
        };
        if (fn == null || !visiting.Add(fn)) return null;

        if (functionReturnTypes.TryGetValue(fn, out var frt)
            && !string.IsNullOrEmpty(frt) && frt != "None" && frt != "void")
        {
            string fpfx = functionModulePrefix.TryGetValue(fn, out var fp) ? fp : "";
            if (ResolveClassKey(frt, fpfx) is { } declaredKey) return declaredKey;
        }

        FunctionDef? fd = null;
        if (inlineFunctions.TryGetValue(fn, out var f1)) fd = f1;
        else if (methodAstByName.TryGetValue(fn, out var f2)) fd = f2;
        else foreach (var fe in functionsToCompile)
            if ((fe.Prefix ?? "") + fe.Func.Name == fn) { fd = fe.Func; break; }
        if (fd == null) return null;

        string savedPrefix = currentModulePrefix;
        currentModulePrefix = functionModulePrefix.TryGetValue(fn, out var mp) ? mp : "";
        try
        {
            var bound = new Dictionary<string, string>();
            return FirstReturnedZcaClass(fd.Body, bound, visiting);
        }
        finally
        {
            currentModulePrefix = savedPrefix;
        }
    }

    /// The first class key any return in the body hands back, for transitive
    /// resolution -- directness does not matter at this depth: a construction that
    /// crosses TWO boundaries is never the register/sret spelling either way.
    private string? FirstReturnedZcaClass(Statement? st, Dictionary<string, string> bound,
        HashSet<string> visiting)
    {
        // Source order keeps `bound` updates in the same sequence the old recursion
        // built them, and the first ReturnStmt it yields is the first return it saw.
        foreach (var s in TypeInference.WalkStatements(st))
        {
            switch (s)
            {
                case AssignStmt { Target: VariableExpr tv } a:
                    if (ClassReturnedByExpr(a.Value, bound, visiting) is { } ac) bound[tv.Name] = ac;
                    break;
                case AnnAssign an:
                    if (ClassReturnedByExpr(an.Value, bound, visiting) is { } nc) bound[an.Target] = nc;
                    break;
                case VarDecl vd:
                    if (ClassReturnedByExpr(vd.Init, bound, visiting) is { } vc) bound[vd.Name] = vc;
                    break;
                case ReturnStmt r:
                    foreach (var (key, _) in ReturnedZcaClasses(r.Value, bound, visiting))
                        return key;
                    return null;
            }
        }
        return null;
    }

    /// <summary>
    /// A function that returns several values has no subroutine lowering: the AVR ABI hands
    /// back one register, so `return (a, b)` can only reach the caller through the @inline
    /// expansion path, where the unpack targets (or a `f()[k]` site's sentinel) become the
    /// result slots. Rather than refuse `def f(): ... return (a, b)` for want of the
    /// decorator, register it in inlineFunctions and let it expand wherever it is called --
    /// the same shape ForceInlineClassReturningFactories takes. This is what
    /// adafruit_tcs34725's `color_rgb_bytes` property needs: it is an ordinary method with
    /// `return (red, green, blue)`.
    /// </summary>
    private void ForceInlineTupleReturningFunctions()
    {
        var moved = new List<FunctionEntry>();
        foreach (var entry in functionsToCompile)
        {
            if (!TupleType.IsTupleType(entry.Func.ReturnType)
                && TupleReturnArity(entry.Func) == 0
                && !BodyReturnsStructUnpack(entry.Func)
                && !BodyReturnsConditionalTuple(entry.Func)) continue;

            string fullName = (entry.Prefix ?? "") + entry.Func.Name;
            if (inlineFunctions.ContainsKey(fullName)) continue;
            inlineFunctions[fullName] = entry.Func;
            moved.Add(entry);
        }
        foreach (var m in moved) functionsToCompile.Remove(m);
    }

    /// <summary>
    /// True when a body has `return struct.unpack(fmt, buf)` / `return struct.unpack_from(...)`.
    /// The element count lives in the format text -- possibly a field that only binds inside
    /// __init__ -- so TupleReturnArity cannot count it, but the return still delivers a tuple,
    /// which an outlined body cannot carry. Registering the function for expansion lets
    /// VisitReturn mint the result slots at the return, where the format resolves.
    /// AST-only like the arity scan: nothing is lowered, so a format the compiler would later
    /// refuse is still reported there and not here.
    /// </summary>
    private bool BodyReturnsStructUnpack(FunctionDef func)
    {
        bool found = false;
        foreach (var s in TypeInference.WalkStatements(func.Body))
        {
            if (s is not ReturnStmt { Value: { } rv }) continue;
            Expression inner = rv;
            if (inner is CallExpr { Callee: VariableExpr { Name: "list" or "tuple" } } wrap
                && wrap.Args.Count == 1)
                inner = wrap.Args[0];
            if (inner is CallExpr uc
                && (IsStructCall(uc, "unpack") || IsStructCall(uc, "unpack_from")))
                found = true;
        }
        return found;
    }

    /// <summary>
    /// True when a body has `return (a, b) if cond else (a, b, c)` -- a tuple that
    /// lives in a conditional expression's arm. TupleReturnArity cannot count it
    /// (the arms can differ, and which one runs is the condition's answer), but the
    /// return still delivers a tuple an outlined body cannot carry; VisitReturn
    /// folds the condition and mints the taken arm's slots. AST-only like the arity
    /// scan: nothing is lowered here.
    /// </summary>
    private static bool BodyReturnsConditionalTuple(FunctionDef func)
    {
        foreach (var s in TypeInference.WalkStatements(func.Body))
            if (s is ReturnStmt { Value: TernaryExpr t }
                && (t.TrueVal is TupleExpr || t.FalseVal is TupleExpr))
                return true;
        return false;
    }

    /// <summary>
    /// The same move for a function that returns a buffer it built locally:
    /// `return result` on a `bytearray(length)` the body just filled. There is no
    /// handle to hand back through the ABI, but the @inline expansion path already
    /// gives the caller an alias onto the callee's element storage -- which is how
    /// adafruit_bmp280's `_read_register` reaches `for b in self._read_register(n)`
    /// and `self._read_register(r, 1)[0]` unmodified (PyMCU#464).
    /// </summary>
    private void ForceInlineBufferReturningFunctions()
    {
        var moved = new List<FunctionEntry>();
        foreach (var entry in functionsToCompile)
        {
            if (entry.Func.Name is "main" or "__module_init") continue;
            if (!FunctionReturnsFixedBuffer(entry.Func)) continue;
            string fullName = (entry.Prefix ?? "") + entry.Func.Name;
            if (!inlineFunctions.ContainsKey(fullName))
                inlineFunctions[fullName] = entry.Func;
            outlinedMethods.Remove(fullName);
            moved.Add(entry);
        }
        foreach (var m in moved) functionsToCompile.Remove(m);

        foreach (var name in outlinedMethods.ToList())
        {
            if (!methodAstByName.TryGetValue(name, out var func)) continue;
            if (!FunctionReturnsFixedBuffer(func)) continue;
            inlineFunctions[name] = func;
            outlinedMethods.Remove(name);
        }
    }

    /// <summary>
    /// A class-body function with no <c>self</c> is compiled as an ordinary
    /// subroutine (#201). That body cannot see the argument's class: the
    /// call site binds it, the outlined form does not. <c>framebuf.stride</c>
    /// inside <c>MVLSBFormat.set_pixel</c> then refused the member as a
    /// numeric value (or mangled it as the import alias). Expand those that
    /// actually read a parameter field, or that pass the parameter to a
    /// sibling that does (<c>GS2HMSBFormat.rect</c> -> <c>set_pixel</c>),
    /// the same move as a tuple-returning function. A no-self method that
    /// only does arithmetic stays a subroutine, which is what <c>A.f(x)</c>
    /// in #201 pins.
    /// </summary>
    private void ForceInlineClassPlainFunctionsThatReadParamMembers()
    {
        var moved = new List<FunctionEntry>();
        foreach (var entry in functionsToCompile)
        {
            string fullName = (entry.Prefix ?? "") + entry.Func.Name;
            if (!classPlainFunctions.Contains(fullName)) continue;
            if (!FunctionReadsParamMember(entry.Func)) continue;
            if (inlineFunctions.ContainsKey(fullName)) continue;
            inlineFunctions[fullName] = entry.Func;
            moved.Add(entry);
        }
        foreach (var m in moved) functionsToCompile.Remove(m);
    }

    private static bool FunctionReadsParamMember(FunctionDef func)
    {
        if (func.Params.Count == 0) return false;
        var names = new HashSet<string>(func.Params.Select(p => p.Name));
        return StatementReadsParamMember(func.Body, names);
    }

    private static bool StatementReadsParamMember(Statement? st, HashSet<string> names)
    {
        // The shared walk yields the container itself and its children, so the
        // parent's own expressions (condition, iterable, target, patterns, guard,
        // context expression) are checked here and the children arrive separately.
        foreach (var s in TypeInference.WalkStatements(st))
        {
            switch (s)
            {
                case AssignStmt a:
                    if (ExprReadsParamMember(a.Target, names) || ExprReadsParamMember(a.Value, names))
                        return true;
                    break;
                case AugAssignStmt aug:
                    if (ExprReadsParamMember(aug.Target, names) || ExprReadsParamMember(aug.Value, names))
                        return true;
                    break;
                case AnnAssign an:
                    if (ExprReadsParamMember(an.Value, names)) return true;
                    break;
                case VarDecl vd:
                    if (ExprReadsParamMember(vd.Init, names)) return true;
                    break;
                case TupleUnpackStmt tu:
                    if (ExprReadsParamMember(tu.Value, names)) return true;
                    break;
                case ExprStmt es:
                    if (ExprReadsParamMember(es.Expr, names)) return true;
                    break;
                case ReturnStmt r:
                    if (ExprReadsParamMember(r.Value, names)) return true;
                    break;
                case ForStmt f:
                    if (ExprReadsParamMember(f.Iterable, names)) return true;
                    break;
                case WhileStmt w:
                    if (ExprReadsParamMember(w.Condition, names)) return true;
                    break;
                case IfStmt i:
                    if (ExprReadsParamMember(i.Condition, names)) return true;
                    foreach (var (cond, _) in i.ElifBranches)
                        if (ExprReadsParamMember(cond, names)) return true;
                    break;
                case WithStmt wi:
                    if (ExprReadsParamMember(wi.ContextExpr, names)) return true;
                    break;
                case MatchStmt m:
                    if (ExprReadsParamMember(m.Target, names)) return true;
                    foreach (var br in m.Branches)
                    {
                        if (ExprReadsParamMember(br.Pattern, names)) return true;
                        if (br.Guard != null && ExprReadsParamMember(br.Guard, names)) return true;
                    }
                    break;
            }
        }
        return false;
    }

    private static bool ExprReadsParamMember(Expression? e, HashSet<string> names)
    {
        switch (e)
        {
            case null: return false;
            case MemberAccessExpr { Object: VariableExpr ve }:
                return names.Contains(ve.Name);
            case MemberAccessExpr m: return ExprReadsParamMember(m.Object, names);
            case CallExpr c:
                if (ExprReadsParamMember(c.Callee, names)) return true;
                foreach (var a in c.Args)
                {
                    // A parameter handed to another call is that call's
                    // receiver: GS2HMSBFormat.rect does
                    // GS2HMSBFormat.set_pixel(framebuf, ...) and the callee
                    // reads framebuf.stride. Without this, rect stayed an
                    // outlined subroutine, was compiled unused, and
                    // set_pixel saw a numeric framebuf.
                    if (a is VariableExpr ve && names.Contains(ve.Name)) return true;
                    if (ExprReadsParamMember(a, names)) return true;
                }
                return false;
            case ListCompExpr lc:
                return ExprReadsParamMember(lc.Element, names)
                    || ExprReadsParamMember(lc.Iterable, names)
                    || ExprReadsParamMember(lc.Iterable2, names)
                    || ExprReadsParamMember(lc.Filter, names);
            case GeneratorExpr gx:
                return ExprReadsParamMember(gx.Element, names)
                    || ExprReadsParamMember(gx.Iterable, names)
                    || ExprReadsParamMember(gx.Iterable2, names)
                    || ExprReadsParamMember(gx.Filter, names);
            case BinaryExpr b:
                return ExprReadsParamMember(b.Left, names) || ExprReadsParamMember(b.Right, names);
            case UnaryExpr u: return ExprReadsParamMember(u.Operand, names);
            case IndexExpr ix:
                return ExprReadsParamMember(ix.Target, names) || ExprReadsParamMember(ix.Index, names);
            case TernaryExpr t:
                return ExprReadsParamMember(t.Condition, names)
                    || ExprReadsParamMember(t.TrueVal, names)
                    || ExprReadsParamMember(t.FalseVal, names);
            case ListExpr l:
                foreach (var x in l.Elements)
                    if (ExprReadsParamMember(x, names)) return true;
                return false;
            case TupleExpr tp:
                foreach (var x in tp.Elements)
                    if (ExprReadsParamMember(x, names)) return true;
                return false;
            case KeywordArgExpr k: return ExprReadsParamMember(k.Value, names);
            default: return false;
        }
    }

    private static bool IsBufferTypeName(string? rt) =>
        rt is "bytearray" or "bytes" or "memoryview" or "WriteableBuffer" or "ReadableBuffer";

    private static bool IsBufferCtor(Expression? e) =>
        e is CallExpr { Callee: VariableExpr { Name: "bytearray" or "bytes" } };

    private static bool FunctionReturnsFixedBuffer(FunctionDef func)
    {
        if (IsBufferTypeName(func.ReturnType)) return true;
        var bufLocals = new HashSet<string>();
        return StatementReturnsFixedBuffer(func.Body, bufLocals);
    }

    private static bool StatementReturnsFixedBuffer(Statement? stmt, HashSet<string> bufLocals)
    {
        // Source order keeps `bufLocals` updates in the same sequence the old
        // recursion built them.
        foreach (var s in TypeInference.WalkStatements(stmt))
        {
            switch (s)
            {
                case VarDecl v when IsBufferTypeName(v.VarType) || IsBufferCtor(v.Init):
                    bufLocals.Add(v.Name);
                    break;
                case AnnAssign a when IsBufferTypeName(a.Annotation) || IsBufferCtor(a.Value):
                    bufLocals.Add(a.Target);
                    break;
                case AssignStmt { Target: VariableExpr t } a when IsBufferCtor(a.Value):
                    bufLocals.Add(t.Name);
                    break;
                case ReturnStmt { Value: VariableExpr rv } when bufLocals.Contains(rv.Name):
                    return true;
                case ReturnStmt { Value: ListExpr }:
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The class a declared type name refers to, or null when it names no class. Tries the name
    /// as written, then under the defining module's prefix, then any known class whose key ends
    /// in it: a return type is spelled the way the user imported it, not the way it is mangled.
    /// </summary>
    private string? ResolveClassKey(string typeName, string prefix)
    {
        if (classFieldLayout.ContainsKey(typeName) || classDirectMethods.ContainsKey(typeName))
            return typeName;

        string prefixed = prefix + typeName;
        if (classFieldLayout.ContainsKey(prefixed) || classDirectMethods.ContainsKey(prefixed))
            return prefixed;

        string suffix = "_" + typeName;
        foreach (var k in classDirectMethods.Keys)
            if (k.EndsWith(suffix, StringComparison.Ordinal)) return k;
        foreach (var k in classFieldLayout.Keys)
            if (k.EndsWith(suffix, StringComparison.Ordinal)) return k;
        return null;
    }

}
