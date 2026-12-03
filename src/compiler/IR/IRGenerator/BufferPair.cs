/*
 * -----------------------------------------------------------------------------
 * PyMCU Compiler (pymcuc)
 * Copyright (C) 2026 Ivan Montiel Cardona and the PyMCU Project Authors
 *
 * SPDX-License-Identifier: MIT
 * -----------------------------------------------------------------------------
 */

using PyMCU.Frontend;

namespace PyMCU.IR.IRGenerator;

// RFC 0015 phase 1 -- a buffer value carries its length.
//
// A bytearray/bytes VALUE is a pair (pointer, length) even when only the pointer
// half occupies a register:
//
//   * length known at compile time -> the pair collapses to the pointer; the
//     length is a compile-time fact recorded here and no byte is emitted for it.
//   * length known only at run time -> a uint16 slot holds it and moves with the
//     pointer through every place a value can land: a local binding, a call
//     parameter (the hidden trailing argument), a function return, a tuple
//     element, an object field, a heap-list element.
//
// This file is the query half of the pair: every name (a local, a parameter, a
// flattened field, a tuple slot, a temp that received a buffer read) asks for
// the length OF THE VALUE it holds, instead of asking which declaration gave it
// storage. That is what lets `len(buf)` answer the same way whether `buf` was
// bound from a literal, a parameter, `self._address.rom`, or `scan()[0]`.
//
// Heap-list elements are the one place the pair is ALWAYS physical: the element
// length is a property of each stored value, not of the list's type, and an
// append inside a function that has not been lowered yet cannot report its
// element facts to a call site being lowered now. So a `list[T]` whose T can
// hold a buffer (bytearray/bytes, or a single-field class whose field is one)
// stores pointer+uint16 per element -- the call site derives the same stride
// from the declared `-> list[T]` text alone.
public partial class IRGenerator
{
    /// <summary>
    /// Resolved name -> the length half of the buffer pair the name holds.
    ///
    /// Keyed by the same qualified names MIR variables use (`func.local`,
    /// `inline3.buf`, `ds18__rom`, `tmp_42`, tuple `iret_1_0`). An entry means the
    /// name holds a buffer POINTER; a name that IS the storage (a fixed array
    /// `arraySizes` entry) never appears here -- the pair for it collapses at the
    /// type level and `len()` already answers from `arraySizes`.
    ///
    /// `Constant(n)`: the pair collapses -- length n is a compile-time fact of
    ///   the value; nothing is emitted, only the fact travels.
    /// `Variable(name)`: the length lives in the named uint16 slot and moves with
    ///   the pointer -- a hidden length parameter (`bufferLengthParams`), a
    ///   `__len` slot minted by NoteBufferLen, or a field's own length word.
    /// `Temporary`: a run-time length that has not landed in a stable slot yet;
    ///   NoteBufferLen materializes it into one when it binds to a name.
    /// </summary>
    private readonly Dictionary<string, Val> bufferPairLen = new();

    /// <summary>
    /// Heap-list keys whose elements store the buffer pair PHYSICALLY: the
    /// pointer at byte offset 0 and the uint16 length at offset 2, four bytes
    /// per element. The decision is made from the element TYPE -- an appended
    /// single-field class whose field is a buffer, a `list[bytearray]`
    /// declaration, a `-> list[T]` annotation -- so the body that builds the
    /// list and every call site that reads it reach the same answer without
    /// consulting each other's lowering order. Monotone on purpose: the width a
    /// store already wrote cannot be re-decided by a later branch arm, so the
    /// flag deliberately stays out of the branch-join state.
    /// </summary>
    private readonly HashSet<string> listElemRuntimeBufPair = new();

    /// <summary>
    /// Outlined functions whose returned list's elements store the pair
    /// physically (listElemRuntimeBufPair on the callee's own list key). The
    /// element STRIDE is a property of the storage, so it has to cross the
    /// function boundary with the pointer -- a caller indexing with the wrong
    /// width reads past the element into the next one's bytes.
    /// </summary>
    private readonly HashSet<string> funcListReturnElemPair = new();

    /// <summary>
    /// The last call result's element pair flag, staged the way
    /// lastCallReturnListClass is: set where the call result is typed, consumed
    /// by the return-site propagation.
    /// </summary>
    private bool lastCallReturnElemPair;

    /// <summary>
    /// The byte width of one element in heap list `listQ` whose declared element
    /// type is `elemDt` -- `elemDt.SizeOf()` for everything except a list whose
    /// elements are stored buffer pairs, which are pointer+len = 4.
    /// </summary>
    private int ListElemStride(string listQ, DataType elemDt)
        => listElemRuntimeBufPair.Contains(listQ) ? 4 : elemDt.SizeOf();

    /// <summary>
    /// `xs[i]` on a list whose elements carry the pair -- the counterpart of
    /// listVarElemClass's re-tag on the read: the name that received the pointer
    /// gets the element's length fact, the len word loaded from `elemAddr` + 2.
    /// </summary>
    private void NoteListElemPairLen(string listQ, string resultName, Temporary elemAddr)
    {
        if (!listElemRuntimeBufPair.Contains(listQ)) return;
        Temporary lenAddr = MakeTemp(DataType.UINT16);
        Emit(new Binary(BinaryOp.Add, elemAddr, new Constant(2), lenAddr));
        Temporary lenWord = MakeTemp(DataType.UINT16);
        Emit(new LoadIndirect(lenAddr, lenWord, DataType.UINT16));
        bufferPairLen[resultName] = lenWord;
        // The loaded slot holds the pair's pointer half -- a `t[i]` on it is a
        // BytearrayLoad, the same shape a bytearray parameter takes.
        bytearrayParams.Add(resultName);
    }

    /// <summary>
    /// The stride counterpart of ListReturnElemClass: true when the list the
    /// return hands back stores its elements as physical pairs.
    /// </summary>
    private bool ListReturnElemIsPair(Expression? source, Val value)
    {
        string? valueListKey = value switch
        {
            Variable lv => lv.Name,
            Temporary lt => lt.Name,
            _ => null,
        };
        return valueListKey != null && listElemRuntimeBufPair.Contains(valueListKey);
    }

    /// <summary>
    /// The list key whose element pair flag `value` carries -- the same
    /// value-key resolution ListReturnElemType applies. Call results are tagged
    /// on the result temp's own name at the call site, so a plain key lookup
    /// answers outlined and inline returns alike.
    /// </summary>
    private string? ListPairSourceKey(Expression? source, Val value) => value switch
    {
        Variable lv when listElemRuntimeBufPair.Contains(lv.Name) => lv.Name,
        Temporary lt when listElemRuntimeBufPair.Contains(lt.Name) => lt.Name,
        _ => null,
    };

    /// <summary>
    /// A list binding moving to a new name (`x = f()`, `xs = otherList`, a field
    /// that stores a list, a literal's fresh variable) carries the element pair
    /// flag with it, exactly like listVarElemTypes's own copy: the dst name
    /// points at the same heap object, so it reads elements at the same stride.
    /// A source without the flag clears the destination's -- a rebind to a
    /// non-pair list must not keep it.
    /// </summary>
    private void PropagateListPair(string dstKey, string? srcKey)
    {
        if (srcKey != null && listElemRuntimeBufPair.Contains(srcKey))
            listElemRuntimeBufPair.Add(dstKey);
        else
            listElemRuntimeBufPair.Remove(dstKey);
    }

    /// <summary>
    /// The pointer half a pair store writes into storage that keeps no
    /// provenance -- a heap-list element, where a later `lind` yields a temp
    /// with no name and no maps. An arena buffer's value is an OFFSET into
    /// `_arena`, meaningful only through read8/write8, so it is materialized
    /// as `_arena + off` here: the element then holds a real address every
    /// consumer (`bald`, a call argument) reads uniformly. Named storage (a
    /// binding, a flattened field, a tuple slot) keeps the offset instead --
    /// its name still resolves through arenaBufferNames.
    /// </summary>
    private Val MarshalPairPtr(Val ptr)
    {
        if (ptr is Variable arenaVar && arenaBufferNames.Contains(arenaVar.Name))
        {
            Temporary abs = MakeTemp(DataType.UINT16);
            Emit(new Binary(BinaryOp.Add, new ArrayBase(ArenaArrayKey), arenaVar, abs));
            return abs;
        }
        return ptr;
    }

    /// <summary>
    /// Store the len half of a buffer pair into the heap element at `elemAddr` --
    /// the uint16 at offset +2 beside the pointer the caller just wrote at +0.
    /// </summary>
    private void EmitElemLenStore(Temporary elemAddr, Val lenVal)
    {
        Temporary lenAddr = MakeTemp(DataType.UINT16);
        Emit(new Binary(BinaryOp.Add, elemAddr, new Constant(2), lenAddr));
        Emit(new StoreIndirect(lenVal, lenAddr, DataType.UINT16));
    }

    /// <summary>
    /// The DataType a `list[T]` element physically is: T's own type when it has
    /// one, and for a single-field class the field's -- an element of
    /// `list[Addr]` stores the field's pointer, exactly as the append-side
    /// InferListElemType decides. `StringToDataType("Addr")` answers UNKNOWN and
    /// sent `scan()[0]` to the bit-test fallback: a silent read of bit 0 of the
    /// list pointer instead of the element.
    /// </summary>
    private DataType ListElemDataType(string? elemTypeText)
    {
        if (string.IsNullOrEmpty(elemTypeText)) return DataType.UNKNOWN;
        DataType dt = DataTypeExtensions.StringToDataType(elemTypeText);
        if (dt != DataType.UNKNOWN) return dt;
        if (QualifiedClassKey(elemTypeText) is { } ck
            && classFieldLayout.TryGetValue(ck, out var lay) && lay.Count == 1)
            return DataTypeExtensions.StringToDataType(lay[0].Type);
        return dt;
    }

    /// <summary>
    /// True when an ELEMENT TYPE can hold a buffer -- `bytearray`/`bytes`
    /// directly, or a single-field class whose one field is a buffer (the
    /// instance collapses to the field's pointer, so the element IS a buffer
    /// value). This is the question that decides a heap list's element stride,
    /// and it answers from the type alone so a call site and the callee's body
    /// -- whichever lowers first -- agree.
    /// </summary>
    private bool ListElemTypeCarriesPair(string? elemTypeText)
    {
        if (string.IsNullOrEmpty(elemTypeText)) return false;
        if (DeclaredTypeIsBuffer(elemTypeText)) return true;
        return QualifiedClassKey(elemTypeText) is { } ck
            && classFieldLayout.TryGetValue(ck, out var lay)
            && lay.Count == 1
            && DeclaredTypeIsBuffer(lay[0].Type);
    }

    /// <summary>
    /// Whether the value an APPEND expression produces is a buffer-carrier --
    /// the store-side counterpart of ListElemTypeCarriesPair, asked of the
    /// value itself so an argument with a live pair fact, an index read off a
    /// pair list, or a single-field constructor all answer alike.
    /// </summary>
    private bool ElemCarriesBufferPair(Expression e)
    {
        if (BufferLenOfExpr(e) != null) return true;
        if (e is IndexExpr { Target: VariableExpr lv } ix
            && ix.Index is not SliceExpr and not TupleExpr)
        {
            string lq = PairKeyOfName(lv.Name);
            for (int d = 0; d < 20 && variableAliases.TryGetValue(lq, out var lqn)
                        && lqn != null; d++)
                lq = lqn;
            if (listElemRuntimeBufPair.Contains(lq)) return true;
        }
        return e is CallExpr ctor
            && ClassNameOf(ctor.Callee) is { } cn
            && QualifiedClassKey(cn) is { } cq
            && classFieldLayout.TryGetValue(cq, out var cl)
            && cl.Count == 1
            && DeclaredTypeIsBuffer(cl[0].Type);
    }

    /// <summary>
    /// The length of the buffer value `key` names, following the value's own
    /// moves: alias hops first (the name is bound to another name's value, so its
    /// pair is that one's), then the recorded facts -- a pair entry, an arena
    /// buffer's live length variable, a hidden length parameter, and finally the
    /// array's own storage size when the name IS the buffer. Returns null when no
    /// hop answers: `key` does not name a buffer value.
    /// </summary>
    private Val? BufferLenOfName(string key)
    {
        string? cur = key;
        for (int depth = 0; cur != null && depth < 20; depth++)
        {
            if (bufferPairLen.TryGetValue(cur, out Val? pairLen))
                return pairLen;
            if (arenaBufferLenVar.TryGetValue(cur, out string? arenaLen))
                return new Variable(arenaLen, DataType.UINT16);
            if (bufferLengthParams.TryGetValue(cur, out string? hiddenLen))
                return new Variable(hiddenLen,
                    variableTypes.TryGetValue(hiddenLen, out var hdt) ? hdt : DataType.UINT16);
            if (arraySizes.TryGetValue(cur, out int size))
                return new Constant(LogicalArrayLen(cur, size));
            if (!variableAliases.TryGetValue(cur, out string? next) || next == cur)
            {
                // A flattened single field of a single-field buffer class names
                // the same storage the instance does -- `address__rom` IS
                // `address`. The fact lives on the instance name (the name the
                // buffer was bound to); hop up when the field key carries none.
                int us = cur.LastIndexOf('_');
                if (us > 0)
                {
                    string parent = cur[..us].TrimEnd('_');
                    if (parent.Length > 0 && parent != cur
                        && ClassOfStorageName(parent) is { } parentCls
                        && classFieldLayout.TryGetValue(parentCls, out var parentLay)
                        && parentLay.Count == 1 && DeclaredTypeIsBuffer(parentLay[0].Type))
                    {
                        cur = parent;
                        continue;
                    }
                }
                break;
            }
            cur = next;
        }
        return null;
    }

    /// <summary>
    /// The length of the buffer value an already-evaluated Val holds: a Variable
    /// or Temporary consults its name; anything else (a Constant, a bare address)
    /// is not a buffer value and answers nothing.
    /// </summary>
    private Val? BufferLenOfVal(Val? v) => v switch
    {
        // A Variable that names fixed array storage evaluates to the array's byte 0, not to
        // a buffer value (that is an ArrayBase): a module-level `w` tuple read through an
        // inlined scalar `w` that resolved to the same key is a number.
        Variable vv when arraySizes.ContainsKey(vv.Name) && !bytearrayParams.Contains(vv.Name)
            && !variableAliases.ContainsKey(vv.Name) && !arenaBufferNames.Contains(vv.Name)
            && !bufferPairLen.ContainsKey(vv.Name) => null,
        Variable vv => BufferLenOfName(vv.Name),
        Temporary tv => BufferLenOfName(tv.Name),
        // A fixed array evaluated as a value IS its base address: `return rom`
        // hands `ArrayBase(rom)` to the result slot, and the pair's length half
        // is the array's own size.
        ArrayBase ab when arraySizes.TryGetValue(ab.ArrayName, out int abSize)
            => new Constant(LogicalArrayLen(ab.ArrayName, abSize)),
        _ => null,
    };

    /// <summary>
    /// The pointer half of the buffer pair `key` names -- the VALUE to store
    /// where the buffer's base address is wanted. A name that IS fixed array
    /// storage carries the array's bytes as its value, so the pointer is its
    /// `ArrayBase` instead; a single-field instance's pointer is the field's;
    /// anything else that already holds a pointer value (a parameter's slot, a
    /// loaded element, an arena buffer's pointer) answers itself.
    /// </summary>
    private Val? BufferPtrOfName(string key)
    {
        string cur = key;
        for (int depth = 0; depth < 20; depth++)
        {
            // An alias IS the target's storage, so it is chased before
            // everything else: a bound-only field (`a._buf` folded to its
            // argument) can carry an `arraySizes` entry yet have no array of
            // its own -- its ArrayBase would name a symbol nobody emitted.
            if (variableAliases.TryGetValue(cur, out var next) && next != null && next != cur)
            {
                cur = next;
                continue;
            }
            if (TryResolveArrayStorageKey(cur, out var storage) && arraySizes.ContainsKey(storage))
                return new ArrayBase(storage);
            // The pointer maps answer before the single-field hop: a collapsed
            // instance that already holds a pointer (a loaded list element)
            // IS the pointer -- hopping to its field would ping-pong back.
            if (bufferPairLen.ContainsKey(cur) || bytearrayParams.Contains(cur)
                || arenaBufferLenVar.ContainsKey(cur) || bufferLengthParams.ContainsKey(cur))
                return new Variable(cur,
                    variableTypes.TryGetValue(cur, out var pdt) && pdt != DataType.UNKNOWN
                        ? pdt : DataType.UINT16);
            if (ClassOfStorageName(cur) is { } cls
                && classFieldLayout.TryGetValue(cls, out var lay) && lay.Count == 1
                && DeclaredTypeIsBuffer(lay[0].Type))
            {
                cur = cur + "_" + lay[0].Field;
                continue;
            }
            // A flattened field of a single-field buffer class IS the
            // instance's storage -- the pointer the instance holds lives in
            // the instance's own slot, not in a `base_field` name nobody
            // allocated. Same hop BufferLenOfName makes for the length half.
            int us = cur.LastIndexOf('_');
            if (us > 0)
            {
                string parent = cur[..us].TrimEnd('_');
                if (parent.Length > 0 && parent != cur
                    && ClassOfStorageName(parent) is { } parentCls
                    && classFieldLayout.TryGetValue(parentCls, out var parentLay)
                    && parentLay.Count == 1 && DeclaredTypeIsBuffer(parentLay[0].Type))
                {
                    cur = parent;
                    continue;
                }
            }
            return null;
        }
        return null;
    }

    /// <summary>
    /// The pointer half of an evaluated buffer value, for stores that put the
    /// pair's base address somewhere (a heap-list element, a field, a second
    /// binding): a Temporary is already the pointer; a Variable consults its
    /// name; anything else is not a buffer value.
    /// </summary>
    private Val? BufferPtrOfVal(Val? v) => v switch
    {
        Variable vv => BufferPtrOfName(vv.Name),
        // A temp's name can still be an alias onto the real pointer slot (a
        // getter's ResultTemp folded onto the loaded element's): the name
        // walk answers first, the bare temp only when nothing claimed it.
        Temporary tv => BufferPtrOfName(tv.Name) ?? tv,
        // A single-field constructor's eval can answer the field's ArrayBase
        // outright; the field's own name may be bound-only, so re-resolve it.
        ArrayBase ab => BufferPtrOfName(ab.ArrayName) ?? ab,
        _ => null,
    };

    /// <summary>
    /// The slot a length fact lives in, for mechanisms that address it by NAME
    /// (<c>bufferLengthParams</c>, and anything reading a parameter's hidden
    /// length): a <c>Variable</c> fact already is one; a <c>Temporary</c> or
    /// <c>Constant</c> lands in <c>&lt;ownerKey&gt;__len</c>, the same slot
    /// <see cref="NoteBufferLen"/> mints, so the pair map and the name map point
    /// at one word.
    /// </summary>
    private string MaterializePairLenSlot(string ownerKey, Val fact)
    {
        if (fact is Variable lv) return lv.Name;
        string slot = ownerKey + "__len";
        if (!variableTypes.ContainsKey(slot))
        {
            variableTypes[slot] = DataType.UINT16;
            Emit(new Copy(fact, new Variable(slot, DataType.UINT16)));
        }
        return slot;
    }

    /// <summary>
    /// Record that `dstKey` -- an already-qualified name that just received a
    /// buffer pointer -- now carries the length fact `len`. A null `len` means
    /// the write was not a buffer value: the stale fact, if any, is dropped.
    ///
    /// A `Constant` fact is recorded as-is -- the pair collapses to the pointer
    /// and no slot is emitted (coste cero). A `Variable`/`Temporary` fact moves
    /// the length into a slot that lives as long as `dstKey` does, minted as
    /// `dstKey + "__len"`, because the incoming slot's lifetime is the incoming
    /// value's -- a temp or a parameter of a frame that can end while the new
    /// binding lives on. Emitting the companion Copy here keeps every caller
    /// honest: the pair physically moves whole.
    /// </summary>
    private void NoteBufferLen(string dstKey, Val? len)
    {
        if (len == null)
        {
            bufferPairLen.Remove(dstKey);
            bytearrayParams.Remove(dstKey);
            return;
        }
        if (len is Constant)
        {
            bufferPairLen[dstKey] = len;
            // The pair collapsed, but the name's slot can still hold a pointer:
            // an ALIAS to fixed storage is not one (`x[i]` resolves through the
            // alias to the array's own storage); anything else received the
            // pointer by Copy and subscripts like any buffer parameter.
            if (variableAliases.ContainsKey(dstKey)) bytearrayParams.Remove(dstKey);
            else bytearrayParams.Add(dstKey);
            return;
        }
        string lenName = dstKey + "__len";
        variableTypes[lenName] = DataType.UINT16;
        Val lenVal = len is Temporary tl ? new Temporary(tl.Name, DataType.UINT16) : len;
        Emit(new Copy(lenVal, new Variable(lenName, DataType.UINT16)));
        bufferPairLen[dstKey] = new Variable(lenName, DataType.UINT16);
        // A name carrying a run-time length fact holds a buffer POINTER in a
        // slot of its own (the Copy above is what landed it there) -- the same
        // fact bytearrayParams records for a declared buffer parameter, needed
        // so `x[i]` on the binding lowers to BytearrayLoad instead of testing
        // a bit of the pointer.
        bytearrayParams.Add(dstKey);
    }

    /// <summary>
    /// Record that `dstKey` shares the length slot `len` directly -- for bindings
    /// that move the pair by sharing rather than copying: a parameter bound to a
    /// caller's length variable (the caller's slot outlives the callee frame) or
    /// the hidden length parameter's own registration. A `Constant` fact still
    /// collapses to the fact alone.
    /// </summary>
    private void ShareBufferLen(string dstKey, Val? len)
    {
        if (len == null)
        {
            bufferPairLen.Remove(dstKey);
            bytearrayParams.Remove(dstKey);
            return;
        }
        bufferPairLen[dstKey] = len;
        bytearrayParams.Add(dstKey);
    }

    /// <summary>
    /// The name a bare identifier's value is stored under, for pair-fact
    /// purposes: the scope-qualified spelling first, then the bare one -- the
    /// same choice ProbeBinding makes. The returned name still has aliases to
    /// walk, which BufferLenOfName does.
    /// </summary>
    private string PairKeyOfName(string name)
    {
        string scoped = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + name : name);
        if (bufferPairLen.ContainsKey(scoped) || arenaBufferLenVar.ContainsKey(scoped)
            || bufferLengthParams.ContainsKey(scoped) || arraySizes.ContainsKey(scoped)
            || variableAliases.ContainsKey(scoped))
            return scoped;
        return name;
    }

    /// <summary>
    /// The class a storage name is an instance of: an alias hop answers "this
    /// field IS that instance" (the `self.i2c = i2c` slot-alias case) before the
    /// binding's own class entry is consulted, mirroring the read side's chase.
    /// </summary>
    private string? ClassOfStorageName(string name)
    {
        string cur = name;
        for (int d = 0; d < 20; d++)
        {
            if (instanceClasses.TryGetValue(cur, out var cls) && cls != null)
                return cls;
            // Aliases into scratch temps are followed too: a loaded list
            // element is re-tagged on the `tmp_` it lands in, and the name it
            // was bound to must see that class through the alias.
            if (!variableAliases.TryGetValue(cur, out var next)
                || next == null || next == cur)
                break;
            cur = next;
        }
        return null;
    }

    /// <summary>
    /// True when `member` on `cls` is a @property whose getter is exactly
    /// `return self.<soleField>` -- the getter hands the instance's own scalar
    /// back, so the member read's pair is the receiver's pair. Any other body
    /// computes a new value and the question is left for the evaluated Val.
    /// </summary>
    private bool GetterReturnsSoleField(string cls, string member, string soleField)
    {
        if (ResolveMROPropertyClass(cls, member) is not { } propCls
            || !propertyGetters.Contains(propCls + "." + member)) return false;
        string sym = propCls + "_" + member;
        FunctionDef? fd = methodAstByName.TryGetValue(sym, out var f) ? f
            : inlineFunctions.TryGetValue(sym, out var f2) ? f2 : null;
        return fd?.Body?.Statements is { Count: 1 } stmts
            && stmts[0] is ReturnStmt
            {
                Value: MemberAccessExpr { Object: VariableExpr { Name: "self" } } retMa
            }
            && retMa.Member == soleField;
    }

    /// <summary>
    /// The length of the buffer an EXPRESSION evaluates to, where the shape alone
    /// can answer without re-emitting the expression:
    /// `x` reads the name's fact, `obj.f` reads the flattened field's fact (or
    /// the object's own when the class collapsed to that one field), `xs[i]`
    /// reads the list's element fact, `Ctor(rom)` of a single-field class
    /// answers the argument's fact (the instance IS the field). Anything else is
    /// left to BufferLenOfVal on the evaluated value -- this is the shape query,
    /// not a second evaluator.
    /// </summary>
    private Val? BufferLenOfExpr(Expression e)
    {
        switch (e)
        {
            case VariableExpr ve:
                return BufferLenOfName(PairKeyOfName(ve.Name))
                       ?? BufferLenOfName(ve.Name);

            case MemberAccessExpr ma:
            {
                // The storage the object half lives under: a plain name resolves
                // like VariableExpr, a member chain flattens the way the field
                // write spelled it (self._address -> <inst>_address).
                string? objKey = ma.Object switch
                {
                    VariableExpr ov => PairKeyOfName(ov.Name),
                    MemberAccessExpr omc => FlattenFieldChain(omc),
                    _ => null,
                };
                if (objKey == null) return null;

                // Single-field collapse: `x._rom` on a one-field instance IS the
                // instance's scalar, and a @property `return self._rom` hands the
                // same scalar back -- both answer the object's own pair.
                if (ClassOfStorageName(objKey) is { } objCls
                    && classFieldLayout.TryGetValue(objCls, out var objLay)
                    && objLay.Count == 1)
                {
                    string sole = objLay[0].Field;
                    if (ma.Member == sole
                        || GetterReturnsSoleField(objCls, ma.Member, sole))
                        return BufferLenOfName(objKey);
                }

                // A real field of a multi-field object: the pair lives under the
                // flattened name the field store wrote it to.
                return BufferLenOfName(objKey + "_" + ma.Member);
            }

            case CallExpr ctor when ClassNameOf(ctor.Callee) is { } ctorCls
                && QualifiedClassKey(ctorCls) is { } ctorClsQ
                && classFieldLayout.TryGetValue(ctorClsQ, out var ctorLay)
                && ctorLay.Count == 1:
            {
                // A single-field instance IS its field: `Addr(rom)`'s pair is the
                // pair of whichever argument __init__ stores into that field.
                int argIdx = 0;
                string srcParam = ctorLay[0].SourceParam;
                if (!string.IsNullOrEmpty(srcParam)
                    && functionParams.TryGetValue(ctorClsQ + "___init__", out var initParams))
                {
                    int pIdx = initParams.IndexOf(srcParam);
                    if (pIdx >= 1) argIdx = pIdx - 1; // drop implicit self
                }
                return argIdx < ctor.Args.Count ? BufferLenOfExpr(ctor.Args[argIdx]) : null;
            }

            default:
                return null;
        }
    }
}

partial class IRGenerator
{
    /// `x = f()` files x as an alias of the call's scratch result, and the copy
    /// coalescer folds that copy into the call's own dst -- the pointer lands in
    /// x's own slot while the scratch name it aliases to is never written. When
    /// the spelled name carries the element type itself (the Copy funnel put it
    /// there) and owns a slot, address THAT storage. Alias-only names -- an
    /// inline parameter bound to the caller's list -- keep the resolved key.
    private string PreferListStorageSpelling(string spelled, string qualified,
                                             string resolved, bool localShadowsModule)
    {
        if (mutableGlobals.ContainsKey(spelled) && listVarElemTypes.ContainsKey(spelled))
            return spelled;
        if (qualified.Length > 0 && qualified != resolved
            && listVarElemTypes.ContainsKey(qualified)
            && (mutableGlobals.ContainsKey(qualified) || variableTypes.ContainsKey(qualified)))
            return qualified;
        if (!localShadowsModule && spelled != resolved && spelled.Length > 0
            && listVarElemTypes.ContainsKey(spelled) && variableTypes.ContainsKey(spelled))
            return spelled;
        return resolved;
    }
}
