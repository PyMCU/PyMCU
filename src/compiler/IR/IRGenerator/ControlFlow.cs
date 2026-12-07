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
using AstUnOp = PyMCU.Frontend.UnaryOp;
using AstBinOp = PyMCU.Frontend.BinaryOp;
using PyMCU.IR;
using PyMCU.Common;

namespace PyMCU.IR.IRGenerator;

public partial class IRGenerator
{
    /// <summary>
    /// The label an instruction jumps to, or null when it does not jump.
    /// </summary>
    private static string? JumpTargetOf(Instruction i) => i switch
    {
        Jump j => j.Target,
        JumpIfZero j => j.Target,
        JumpIfNotZero j => j.Target,
        JumpIfEqual j => j.Target,
        JumpIfNotEqual j => j.Target,
        JumpIfLessThan j => j.Target,
        JumpIfLessOrEqual j => j.Target,
        JumpIfGreaterThan j => j.Target,
        JumpIfGreaterOrEqual j => j.Target,
        JumpIfBitSet j => j.Target,
        JumpIfBitClear j => j.Target,
        _ => null,
    };

    /// <summary>
    /// True when anything emitted since <paramref name="from"/> jumps to
    /// <paramref name="label"/>.
    /// </summary>
    /// <remarks>
    /// EmitOptimizedConditionalJump lowers each operand of an `and` / `or` as it walks them,
    /// so it can emit a jump to the label it was given and only afterwards discover that the
    /// whole condition folds. `name == "PD2" or name == 2` under `jumpIfTrue = false` does
    /// exactly that: the left operand folds true and jumps over the rest, the right folds
    /// false and jumps to the caller's else label, and the two together answer "statically
    /// true". The caller then keeps only the then branch and never defines that else label.
    ///
    /// The jump left behind is unreachable -- the static path always jumps past it -- but a
    /// label that no one defines is not a dead instruction, it is a link error, and only
    /// PYMCU_NO_OPT=1 shows it because the optimizer deletes the jump first. So the caller
    /// asks this before abandoning a label, and defines it when the answer is yes.
    /// </remarks>
    private bool ConditionJumpedTo(string label, int from)
    {
        for (int i = from; i < currentInstructions.Count; ++i)
            if (JumpTargetOf(currentInstructions[i]) == label)
                return true;
        return false;
    }

    /// <summary>
    /// The literal a comparison operand stands for, when it stands for one (#330).
    ///
    /// An @inline expansion records its folded return value under the result temporary's name
    /// rather than handing back a Constant, so the operands of a comparison have to be asked
    /// the same question every other consumer of an @inline result asks. Anything that is not
    /// a temporary carrying a known value comes back untouched.
    ///
    /// The TEXT travels with the number. A one-character string reaches this compiler as its
    /// character code in one position and as an interned id in another, and comparing the two
    /// numbers compares two encodings of the same string (#211); the comparison above decides
    /// a pair by text exactly when both sides carry text, so dropping it here would answer a
    /// string comparison with an id comparison.
    /// </summary>
    private Val FoldedOperand(Val v)
    {
        // A function-local last assigned a compile-time value -- `dot = s.find(".")`
        // binds -1 -- reaches here as its storage Variable, and the comparison has to
        // be decided on the value the name provably holds. localConstantValues is
        // reconciled at every join to the entry all arms agree on, so a hit IS the
        // run-time value; a miss answers as before (adafruit_ht16k33's `if dot < 0`,
        // where the unfollowed arm slices a compile-time string by dot).
        if (v is Variable fv && localConstantValues.TryGetValue(fv.Name, out int lcv)
            && !ForeignFlowRead(fv.Name))
            return new Constant(lcv);
        if (v is not Temporary t) return v;
        if (!TryFoldedConstant(t, out int value)) return v;
        strConstantVariables.TryGetValue(t.Name, out string? text);
        return new Constant(value, text);
    }

    /// <summary>
    /// How the reader wrote the operand a comparison could not decide, for the guard warning
    /// to name (#330). Null when there is nothing worth naming -- a literal is decided by
    /// definition, and a shape with no short spelling is better left out of the sentence than
    /// described inaccurately.
    /// </summary>
    private static string? DescribeOperand(Expression e) => e switch
    {
        VariableExpr v => v.Name,
        MemberAccessExpr m when DescribeOperand(m.Object) is { } o => o + "." + m.Member,
        CallExpr c when DescribeOperand(c.Callee) is { } f => f + "(...)",
        _ => null,
    };

    /// The operand of the most recently emitted run-time comparison, as the reader spelled it.
    /// Read when a branch is entered, so a `raise CompileError` inside it can say which value
    /// the compiler could not decide instead of repeating advice the program already followed.
    private string? _pendingUndecidedOperand;

    /// What each open run-time branch could not decide, by depth. A branch entered for a reason
    /// that names nothing -- a match arm, a loop whose exit is unknown -- records null, so the
    /// warning falls back to the general sentence rather than naming a value from a branch that
    /// closed two statements ago.
    private readonly Dictionary<int, string?> _undecidedByBranchDepth = new();

    private void EnterRuntimeBranch(string? undecided)
    {
        _runtimeBranchDepth++;
        _undecidedByBranchDepth[_runtimeBranchDepth] = undecided;
        _runtimeBranchTokens.Add(_nextBranchToken++);
    }

    private void LeaveRuntimeBranch()
    {
        _undecidedByBranchDepth.Remove(_runtimeBranchDepth);
        _runtimeBranchDepth--;
        _runtimeBranchTokens.RemoveAt(_runtimeBranchTokens.Count - 1);
    }

    // One of the four ORDERED comparisons (< <= > >=), as a jump. jumpIfTrue emits the
    // DIRECT comparison -- always correct, IEEE754 included, because every backend's
    // float-compare routine answers the genuine `<`/`<=`/`>`/`>=` question. The opposite
    // sense (jumpIfTrue == false, used for an `if`'s jump-to-else) used to negate by
    // swapping to the algebraically opposite operator (NOT(a<b) == a>=b): true for every
    // ORDERED pair, but NaN makes BOTH a<b and a>=b false, so `if n > 1.0:` with n a NaN
    // took the then-branch instead of the else CPython takes (P2 AVR gaps bundle, item
    // 5) -- the swapped operator silently answered a different question for the one case
    // it was supposed to cover. Integer operands keep the single-jump swapped form (no
    // unordered case exists to get wrong); a float comparison takes the direct sense to a
    // label just past an unconditional jump to the real target, which only ever asks the
    // question every backend gets right.
    private void EmitOrderedComparisonJump(Val v1, Val v2, Frontend.BinaryOp op, string targetLabel,
                                           bool jumpIfTrue)
    {
        void EmitDirect(string trueTarget)
        {
            switch (op)
            {
                case Frontend.BinaryOp.Less: Emit(new JumpIfLessThan(v1, v2, trueTarget)); break;
                case Frontend.BinaryOp.LessEq: Emit(new JumpIfLessOrEqual(v1, v2, trueTarget)); break;
                case Frontend.BinaryOp.Greater: Emit(new JumpIfGreaterThan(v1, v2, trueTarget)); break;
                case Frontend.BinaryOp.GreaterEq: Emit(new JumpIfGreaterOrEqual(v1, v2, trueTarget)); break;
            }
        }

        if (jumpIfTrue) { EmitDirect(targetLabel); return; }

        bool isFloat = GetValType(v1) == DataType.FLOAT || GetValType(v2) == DataType.FLOAT;
        if (!isFloat)
        {
            switch (op)
            {
                case Frontend.BinaryOp.Less: Emit(new JumpIfGreaterOrEqual(v1, v2, targetLabel)); break;
                case Frontend.BinaryOp.LessEq: Emit(new JumpIfGreaterThan(v1, v2, targetLabel)); break;
                case Frontend.BinaryOp.Greater: Emit(new JumpIfLessOrEqual(v1, v2, targetLabel)); break;
                case Frontend.BinaryOp.GreaterEq: Emit(new JumpIfLessThan(v1, v2, targetLabel)); break;
            }
            return;
        }

        string skip = MakeLabel();
        EmitDirect(skip);
        Emit(new Jump(targetLabel));
        Emit(new Label(skip));
    }

    private int EmitOptimizedConditionalJump(Expression cond, string targetLabel, bool jumpIfTrue = false)
    {
        _pendingUndecidedOperand = null;

        // Every condition that reaches here is a truth test, including each operand of an
        // `and` / `or`, which recurses into this method. `if x and True:` tested the raw
        // instance handle for x and answered false for an object whose __bool__ says true.
        cond = LowerInstanceTruthiness(cond);

        // `if self.dp:` on a field that holds None. None is falsy in Python and its falseness
        // is known here, so the branch is decided at compile time and the side that cannot run
        // is not lowered. Without this the dead side WAS lowered, and an optional peripheral --
        // `self.dp = None` guarded by `if self.dp:` before every use, which is how every driver
        // writes one -- failed inside it, calling a method on a receiver with no class and
        // reporting a mangled symbol the user never wrote (PyMCU#334).
        if (IsNoneValued(cond))
        {
            if (jumpIfTrue) return -1;      // never true: fall through, skip nothing
            Emit(new Jump(targetLabel));    // always false: take the not-taken path
            return -1;
        }

        // A function name, an alias of one or a function-pointer slot is a function, and a function is truthy.
        if (cond is VariableExpr fnTruth && IsFunctionValuedName(fnTruth))
        {
            if (jumpIfTrue) Emit(new Jump(targetLabel));
            return 2;
        }
        if (cond is UnaryExpr { Op: AstUnOp.Not, Operand: VariableExpr fnNot } && IsFunctionValuedName(fnNot))
        {
            if (jumpIfTrue) return -1;
            Emit(new Jump(targetLabel));
            return -1;
        }

        // `not x` where x is bound to None -- the mirror of the check above: None is
        // falsy, so `not x` is always true and only the taken side may be lowered.
        // Without this the UnaryExpr was lowered as a run-time `not` on a slot that
        // never received a value (None has no storage), and BOTH branches were
        // compiled -- `if not pixel_order:` in neopixel.py's __init__ is this shape.
        if (cond is UnaryExpr { Op: AstUnOp.Not } notCond && IsNoneValued(notCond.Operand))
        {
            if (jumpIfTrue) Emit(new Jump(targetLabel));
            return 2;
        }

        // RFC 0009 section 5: `if v:` on a live optional is a tag read first -- None is
        // falsy whatever sits in the payload, and only a payload tag falls through to
        // the payload's own truthiness. Reading the payload under a None tag is the
        // exact garbage the tag exists to prevent.
        if (LiveOptionalTag(cond, decidesATest: true) is { } optCond)
        {
            Val optPayload = EvalOptionalCarry(cond);
            EmitOptionalTruthJump(optCond.tag, optPayload, optCond.members, targetLabel, jumpIfTrue);
            return 1;
        }
        if (cond is UnaryExpr { Op: AstUnOp.Not } notOpt
            && LiveOptionalTag(notOpt.Operand, decidesATest: true) is { } notOptTag)
        {
            Val notPayload = EvalOptionalCarry(notOpt.Operand);
            EmitOptionalTruthJump(notOptTag.tag, notPayload, notOptTag.members, targetLabel, !jumpIfTrue);
            return 1;
        }

        // `not x` where x is a compile-time string: the text decides the branch --
        // `not ""` is always true, `not "GRB"` always false. Without the fold the
        // `not` lowered as a run-time test, BOTH sides compiled, and a dead side's
        // rebind (`pixel_order = GRB` in neopixel's __init__) discarded the string
        // binding the `elif` arm still needed to see.
        if (cond is UnaryExpr { Op: AstUnOp.Not } notStr
            && TryConstStrTruthiness(notStr.Operand, out bool notStrTruthy))
        {
            if (notStrTruthy)
            {
                if (!jumpIfTrue) Emit(new Jump(targetLabel));
                return -1;
            }
            if (jumpIfTrue) Emit(new Jump(targetLabel));
            return 2;
        }

        // `if flag:` / `if not flag:` where flag is a name whose last write folded to a
        // compile-time value. A comparison already gets this through FoldedOperand --
        // `flag == False` decided the branch on the value localConstantValues says the
        // name provably holds -- but a bare truth test did not, so `if not lsb_first:`
        // lowered as a run-time jump over a constant and BOTH sides compiled. A rebind
        // in the dead arm then left a binding the join could only veto, and the
        // sequence the live arm established was dropped along with it.
        if (TryConstStrTruthiness(cond, out bool strCondTruthy))
        {
            if (strCondTruthy)
            {
                if (jumpIfTrue) Emit(new Jump(targetLabel));
                return 2;
            }
            if (!jumpIfTrue) Emit(new Jump(targetLabel));
            return -1;
        }
        if (TryConstIntTruthiness(cond, out bool condTruthy))
        {
            if (condTruthy)
            {
                if (jumpIfTrue) Emit(new Jump(targetLabel));
                return 2;
            }
            if (!jumpIfTrue) Emit(new Jump(targetLabel));
            return -1;
        }
        if (cond is UnaryExpr { Op: AstUnOp.Not } notInt
            && TryConstIntTruthiness(notInt.Operand, out bool notIntTruthy))
        {
            if (notIntTruthy)
            {
                if (!jumpIfTrue) Emit(new Jump(targetLabel));
                return -1;
            }
            if (jumpIfTrue) Emit(new Jump(targetLabel));
            return 2;
        }

        // An `if` does not lower its comparison through VisitBinary; it comes straight here and
        // becomes a conditional jump. That is how `a == b` over two bytes names emitted a
        // one-byte `jne` between the two array names and answered without reading either.
        if (cond is BinaryExpr seqCmp) RefuseSequenceComparison(seqCmp);

        int? ResolveInt(Expression expr)
        {
            if (expr is IntegerLiteral num) return num.Value;
            if (expr is VariableExpr v && !EntryBareHidden(v.Name) && globals.TryGetValue(v.Name, out var sym) && !sym.IsMemoryAddress)
                return sym.Value;
            // A class constant as the bit index: `if TIFR1[Timer1.TOV1]:`. A grouped
            // peripheral keeps its bit positions next to its registers, so this is the
            // spelling that form asks for, and without it the test fell to the generic
            // path -- the bit was materialized into a register as 0 or 1 and then
            // compared, ten bytes where SBIS answers in one. Reading `globals` emits
            // nothing, which is what lets this run inside a condition lowering.
            if (expr is MemberAccessExpr mem && ClassNameOf(mem.Object) is { } memCls
                && globals.TryGetValue(ClassAttrKey(memCls, mem.Member), out var clsSym)
                && !clsSym.IsMemoryAddress)
                return clsSym.Value;
            return null;
        }

        if (cond is BinaryExpr binExpr)
        {
            if (binExpr.Op == Frontend.BinaryOp.And || binExpr.Op == Frontend.BinaryOp.Or)
            {
                bool isAnd = binExpr.Op == Frontend.BinaryOp.And;

                bool? EmitSub(Expression sub, string label, bool ifTrue)
                {
                    int r = EmitOptimizedConditionalJump(sub, label, ifTrue);
                    if (r == 2) return true;
                    if (r == -1) return false;
                    if (r != 0) return null;
                    // The recursive call lowered its own copy; this fallback path evaluates the
                    // operand as a value and has to lower it too, or an instance operand is
                    // tested as its raw handle after all.
                    Val v = VisitExpression(LowerInstanceTruthiness(sub));
                    if (v is Constant c)
                    {
                        bool cval = c.Value != 0;
                        if (cval == ifTrue) Emit(new Jump(label));
                        return cval;
                    }

                    if (ifTrue) Emit(new JumpIfNotZero(v, label));
                    else Emit(new JumpIfZero(v, label));
                    return null;
                }

                // The right operand is reached only on the path the left decided: `A and B`
                // runs B when A held, `A or B` when it did not. That is the same proof
                // `if A:` hands its then-branch, so it narrows a live optional for B and
                // for nothing else -- `last is None or pos != last` reads the payload on
                // the only path that evaluates it (PyMCU#513). The arms this chain guards
                // belong to the WHOLE condition, which the caller narrows separately.
                bool? EmitRightSub(Expression right, string label, bool ifTrue) =>
                    UnderShortCircuitNarrowing(binExpr.Left, isAnd,
                        () => EmitSub(right, label, ifTrue));

                bool? leftTruth;
                bool? rightTruth;
                if ((!jumpIfTrue && isAnd) || (jumpIfTrue && !isAnd))
                {
                    leftTruth = EmitSub(binExpr.Left, targetLabel, jumpIfTrue);
                    // CPython's `and`/`or` never evaluate the right operand once the left
                    // has decided the chain -- and the right may not even be lowerable
                    // when it is dead: `self._chardict and char in self._chardict` guards
                    // a membership test against the field being None (adafruit_ht16k33).
                    rightTruth = leftTruth is { } ltv && (isAnd ? !ltv : ltv)
                        ? leftTruth
                        : EmitRightSub(binExpr.Right, targetLabel, jumpIfTrue);
                }
                else
                {
                    string skipLabel = MakeLabel();
                    leftTruth = EmitSub(binExpr.Left, skipLabel, !jumpIfTrue);
                    rightTruth = leftTruth is { } lt2 && (isAnd ? !lt2 : lt2)
                        ? leftTruth
                        : EmitRightSub(binExpr.Right, targetLabel, jumpIfTrue);
                    Emit(new Label(skipLabel));
                }

                if (leftTruth is not { } lt || rightTruth is not { } rt) return 1;
                return (isAnd ? lt && rt : lt || rt) ? 2 : -1;
            }

            if (binExpr.Op == Frontend.BinaryOp.In || binExpr.Op == Frontend.BinaryOp.NotIn ||
                binExpr.Op == Frontend.BinaryOp.Is || binExpr.Op == Frontend.BinaryOp.IsNot)
                return 0;

            // A binary operator that is not a comparison can never be decided here -- only
            // the six comparisons have cases below. Evaluating the operands anyway and then
            // returning 0 replays their side effects when the caller lowers the whole
            // expression itself: `while self._get_status() & 0x08:` in adafruit_bmp280's
            // conversion poll sent the status-register write+read twice per iteration.
            // VisitBinary applies the same register-operand rejection on that path.
            if (binExpr.Op is not (Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual
                                   or Frontend.BinaryOp.Less or Frontend.BinaryOp.LessEq
                                   or Frontend.BinaryOp.Greater or Frontend.BinaryOp.GreaterEq))
                return 0;

            // A comparison whose left operand is an instance of a class that defines the
            // operator's dunder is a METHOD CALL, not a numeric test, and it never reached the
            // method from here: an `if` does not go through VisitBinary, it becomes a
            // conditional jump right below, over the flattened instance handles. Those handles
            // are never written, so `if a == b:` compared two zeroed slots and answered "equal"
            // for every pair of instances, while the same comparison assigned to a name
            // dispatched correctly (PyMCU#491). Hand the whole comparison back to the value
            // path, which already dispatches it, and let the caller test the answer's
            // truthiness. Nothing has been lowered yet, so the operands are not evaluated
            // twice.
            // ... and the same for a comparison with an instance on either side that
            // dispatches to no dunder at all: CPython answers it by identity, or refuses it,
            // and the value path is where both of those live.
            if (BinaryDispatchesToDunder(binExpr.Left, binExpr.Op)
                || InstanceStorageName(binExpr.Left) != null
                || InstanceStorageName(binExpr.Right) != null)
                return 0;

            // Two code addresses: compared at run time by the value path.
            if (IsFunctionAddressCompare(binExpr)) return 0;

            // A name known to be None on either side makes the comparison the test of the other side.
            if (NoneValuedNameComparedForEquality(binExpr) != null)
                return 0;

            // `x == 0` / `x != 0` where x is a live Optional: None is never equal to a number and
            // there is no fault, so the value path decides on the tag before it reads the payload.
            if (binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual
                && binExpr.Left is not NoneLiteral && binExpr.Right is not NoneLiteral
                && (LiveOptionalTag(binExpr.Left) != null || LiveOptionalTag(binExpr.Right) != null))
                return 0;

            // A name bound to None against a run-time value: None equals nothing but None, and the value
            // path decides it (from the other side's tag when that is an Optional). Read here, the None
            // name's slot is never written and the comparison answered whatever that slot happened to hold.
            if (binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual
                && IsNoneValued(binExpr.Left) != IsNoneValued(binExpr.Right))
                return 0;

            RejectBareRegisterOperands(binExpr);

            // `if s == "running":` where s holds one of several texts. Interning gives equal
            // texts the same id, so the test is the id comparison and it is decided at run
            // time: reading the id is what this comparison means (see VisitBinary).
            bool cmpAgainstStrLiteral = binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual
                && (binExpr.Left is StringLiteral || binExpr.Right is StringLiteral);
            if (cmpAgainstStrLiteral) multiStrHandleReads++;
            Val v1 = VisitExpression(binExpr.Left);
            // `if count < bump():` -- read the name before the call, as VisitBinary does.
            if (!cmpAgainstStrLiteral && !OperandCanHaveAnEffect(binExpr.Left)
                && OperandCanHaveAnEffect(binExpr.Right))
                v1 = SnapshotRead(v1);
            Val v2 = VisitExpression(binExpr.Right);
            if (cmpAgainstStrLiteral) multiStrHandleReads--;

            // An @inline call in a CONDITION folds like one anywhere else (#330).
            //
            // An @inline expansion never hands back a Constant: it returns the temporary its
            // `return` was assigned into, and the literal is recorded under that temporary's
            // NAME. Every other consumer asks -- a call argument, an assignment, a later read
            // of a name -- so `x = port_of(p)` then `if x != 0` folded, and the same test
            // written in one line did not. A `Temporary` standing for a known literal was
            // indistinguishable here from a genuine run-time temporary, so the branch was
            // classified run-time, and a `raise CompileError` inside it was downgraded to a
            // warning telling the reader to declare `const` a parameter already declared
            // `const`.
            //
            // Temporaries only: a Variable already resolves through ResolveBinding on the way
            // in, so chasing one here would be a second answer to a question already answered.
            v1 = FoldedOperand(v1);
            v2 = FoldedOperand(v2);

            // ONLY a comparison can be decided here. The switch below covers the six
            // comparison operators and nothing else, so a folded `3 & 1` or `3 + 1` used bare
            // as a condition fell through every case and kept `condResult`'s initial false:
            // `if 3 & 1:` took the else branch, and the LCD driver never sent its 4-bit init
            // handshake because its four datasheet nibbles are written that way. Anything else
            // falls through to the generic path, which folds the arithmetic and tests the
            // value's truthiness.
            bool isComparison = binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual
                or Frontend.BinaryOp.Less or Frontend.BinaryOp.LessEq
                or Frontend.BinaryOp.Greater or Frontend.BinaryOp.GreaterEq;

            // `if pull == 1:` where `pull` is bound to None. None equals nothing but None, so the
            // test is decided here. Left to the run-time path, a None operand has no storage to
            // compare and BOTH branches of an `if/elif` chain over it were emitted one after the
            // other: `Pin(7, Pin.IN, pull=None)` wrote the pull-up and then the pull-down.
            // Only a number or None on the other side is decided; anything else is left alone.
            if (binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual)
            {
                bool leftNone = IsNoneValued(binExpr.Left);
                bool rightNone = IsNoneValued(binExpr.Right);
                bool otherIsNumber = leftNone ? v2 is Constant { Text: null } : v1 is Constant { Text: null };
                if ((leftNone && rightNone) || ((leftNone || rightNone) && otherIsNumber))
                {
                    bool noneRes = (leftNone && rightNone) == (binExpr.Op == Frontend.BinaryOp.Equal);
                    if (jumpIfTrue) { if (noneRes) Emit(new Jump(targetLabel)); }
                    else            { if (!noneRes) Emit(new Jump(targetLabel)); }
                    return noneRes ? 2 : -1;
                }
            }

            // The same two texts VisitBinary compares, asked on the path an `if` takes. A
            // condition never goes through VisitBinary: it becomes a conditional jump right
            // here, over the VALUES, and the value of a name bound to a multi-character string
            // is its storage slot, not its interned id. `str` is a one-byte slot and an id
            // needs two, so `x = "abc"` stored 256 into a uint8 and read 0 back; the
            // comparison against the literal's own 256 then had two disjoint ranges,
            // FoldComparisonByRange ruled it always-false, and the `then` branch was deleted
            // from the image with nothing said (#438). The compiler was holding both texts
            // the whole time -- StaticStringOf answers "abc" for that name -- and only this
            // path never asked.
            //
            // BOTH sides, never one, exactly as the Constant pair below: deciding a mixed
            // pair as "a string is never equal to a non-string" breaks the compile-time
            // guards whose other side carries no text. A multiStr operand is excluded for
            // the opposite reason -- its text is whatever the branch that ran left, so the
            // run-time id comparison IS the test (the same exclusion VisitBinary makes).
            if (isComparison && binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual
                && !IsMultiStrOperand(binExpr.Left) && !IsMultiStrOperand(binExpr.Right))
            {
                string? condLeftText = StaticStringOf(binExpr.Left) ?? (v1 as Constant)?.Text;
                string? condRightText = StaticStringOf(binExpr.Right) ?? (v2 as Constant)?.Text;
                if (condLeftText != null && condRightText != null)
                {
                    bool strRes = (condLeftText == condRightText)
                                  == (binExpr.Op == Frontend.BinaryOp.Equal);
                    if (jumpIfTrue) { if (strRes) Emit(new Jump(targetLabel)); }
                    else            { if (!strRes) Emit(new Jump(targetLabel)); }
                    return strRes ? 2 : -1;
                }
            }

            if (isComparison && FoldFloatComparison(binExpr.Op, v1, v2) is { } floatRes)
            {
                if (jumpIfTrue) { if (floatRes) Emit(new Jump(targetLabel)); }
                else            { if (!floatRes) Emit(new Jump(targetLabel)); }
                return floatRes ? 2 : -1;
            }

            if (v1 is Constant c1 && v2 is Constant c2 && isComparison)
            {
                // Two Constants standing for STRINGS compare by their text, not by their value.
                // The same string reaches this point with two different values depending on how
                // it got here: a one-character literal in expression position is its character
                // code (97), and the same literal read back through a name is an interned id
                // (256). Comparing the numbers compared two encodings of "a" and answered false,
                // and the `if` then folded away the branch that should have run (#211).
                // BOTH sides, never one. Deciding a mixed pair here as "a string is never equal
                // to a non-string" is the Python answer and it broke two compile-time guards:
                // `if name == "B"` inside an @inline, where the parameter carries no text and
                // the literal does, was numerically true and stopped firing. Requiring both
                // makes this strictly additive -- a pair that has no text on one side is
                // compared exactly as it was before.
                if (c1.Text != null && c2.Text != null
                    && binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual)
                {
                    bool textEq = c1.Text == c2.Text;
                    bool wantEq = binExpr.Op == Frontend.BinaryOp.Equal;
                    bool res = textEq == wantEq;

                    if (jumpIfTrue) { if (res) Emit(new Jump(targetLabel)); }
                    else            { if (!res) Emit(new Jump(targetLabel)); }
                    return res ? 2 : -1;
                }

                bool condResult = false;
                switch (binExpr.Op)
                {
                    case Frontend.BinaryOp.Equal: condResult = c1.Value == c2.Value; break;
                    case Frontend.BinaryOp.NotEqual: condResult = c1.Value != c2.Value; break;
                    case Frontend.BinaryOp.Less: condResult = c1.Value < c2.Value; break;
                    case Frontend.BinaryOp.LessEq: condResult = c1.Value <= c2.Value; break;
                    case Frontend.BinaryOp.Greater: condResult = c1.Value > c2.Value; break;
                    case Frontend.BinaryOp.GreaterEq: condResult = c1.Value >= c2.Value; break;
                }

                if (jumpIfTrue)
                {
                    if (condResult) Emit(new Jump(targetLabel));
                }
                else
                {
                    if (!condResult) Emit(new Jump(targetLabel));
                }

                // 2 = CT-true (only then branch needed), -1 = CT-false (only else needed)
                return condResult ? 2 : -1;
            }

            // Fold compile-time ptr-register comparisons: `if pin_reg == PIND:` where
            // pin_reg is a ptr parameter propagated through constantAddressVariables.
            if (v1 is MemoryAddress ma1 && v2 is MemoryAddress ma2)
            {
                bool condResult = false;
                switch (binExpr.Op)
                {
                    case Frontend.BinaryOp.Equal:    condResult = ma1.Address == ma2.Address; break;
                    case Frontend.BinaryOp.NotEqual: condResult = ma1.Address != ma2.Address; break;
                    case Frontend.BinaryOp.Less:     condResult = ma1.Address <  ma2.Address; break;
                    case Frontend.BinaryOp.LessEq:   condResult = ma1.Address <= ma2.Address; break;
                    case Frontend.BinaryOp.Greater:  condResult = ma1.Address >  ma2.Address; break;
                    case Frontend.BinaryOp.GreaterEq:condResult = ma1.Address >= ma2.Address; break;
                }

                if (jumpIfTrue) { if (condResult) Emit(new Jump(targetLabel)); }
                else            { if (!condResult) Emit(new Jump(targetLabel)); }
                return condResult ? 2 : -1;
            }

            // Both sides of the test have to be read in a type that can hold both, exactly as
            // in VisitBinary: an `if` takes this path instead, and without the same widening
            // `int8(100) > uint8(200)` read the 200 as the -56 its bits spell in int8.
            if (binExpr.Op is Frontend.BinaryOp.Equal or Frontend.BinaryOp.NotEqual
                or Frontend.BinaryOp.Less or Frontend.BinaryOp.LessEq
                or Frontend.BinaryOp.Greater or Frontend.BinaryOp.GreaterEq)
            {
                (v1, v2) = FlashStrComparisonOperands(binExpr.Op, binExpr.Left, binExpr.Right,
                                                      v1, v2, binExpr);
                if (FoldComparisonByRange(binExpr.Op, v1, v2) is { } known)
                {
                    if (jumpIfTrue) { if (known) Emit(new Jump(targetLabel)); }
                    else            { if (!known) Emit(new Jump(targetLabel)); }
                    return known ? 2 : -1;
                }
                DataType cmpType = ComparisonType(v1, v2);
                v1 = WidenForComparison(v1, cmpType, left: true);
                v2 = WidenForComparison(v2, cmpType);
                // An integer literal against a run-time float is a float literal (see
                // FloatOperand): `x < 0` otherwise converted the 0 on the chip every time.
                if (GetValType(v1) == DataType.FLOAT || GetValType(v2) == DataType.FLOAT)
                {
                    v1 = FloatOperand(v1);
                    v2 = FloatOperand(v2);
                }

                // The operand that kept this comparison from being decided, for a guard
                // warning inside the branch to name (#330). The side that is NOT a literal is
                // the one the reader has to change; when both are, the left one is named.
                _pendingUndecidedOperand =
                    (v1 is Constant ? null : DescribeOperand(binExpr.Left))
                    ?? (v2 is Constant ? null : DescribeOperand(binExpr.Right));
            }

            switch (binExpr.Op)
            {
                case Frontend.BinaryOp.Equal:
                    if (jumpIfTrue) Emit(new JumpIfEqual(v1, v2, targetLabel));
                    else Emit(new JumpIfNotEqual(v1, v2, targetLabel));
                    return 1;
                case Frontend.BinaryOp.NotEqual:
                    if (jumpIfTrue) Emit(new JumpIfNotEqual(v1, v2, targetLabel));
                    else Emit(new JumpIfEqual(v1, v2, targetLabel));
                    return 1;
                case Frontend.BinaryOp.Less:
                case Frontend.BinaryOp.LessEq:
                case Frontend.BinaryOp.Greater:
                case Frontend.BinaryOp.GreaterEq:
                    EmitOrderedComparisonJump(v1, v2, binExpr.Op, targetLabel, jumpIfTrue);
                    return 1;
            }
        }

        if (cond is BinaryExpr binExpr2 &&
            (binExpr2.Op == Frontend.BinaryOp.Equal || binExpr2.Op == Frontend.BinaryOp.NotEqual))
        {
            var indexExpr = binExpr2.Left as IndexExpr;
            var rhsExpr = binExpr2.Right;
            if (indexExpr == null)
            {
                indexExpr = binExpr2.Right as IndexExpr;
                rhsExpr = binExpr2.Left;
            }

            if (indexExpr != null)
            {
                bool targetIsArray = false;
                if (indexExpr.Target is VariableExpr ve)
                {
                    string q = string.IsNullOrEmpty(currentFunction) ? ve.Name : currentFunction + "." + ve.Name;
                    targetIsArray = arraySizes.ContainsKey(q);
                }

                if (!targetIsArray)
                {
                    var bitVal = ResolveInt(indexExpr.Index);
                    var targetVal = ResolveInt(rhsExpr);

                    if (bitVal.HasValue && targetVal.HasValue)
                    {
                        Val addr = VisitExpression(indexExpr.Target);
                        int bit = bitVal.Value;
                        int target = targetVal.Value;

                        bool invert = binExpr2.Op == Frontend.BinaryOp.NotEqual;
                        if (invert) target = target == 0 ? 1 : 0;

                        if (target == 0)
                        {
                            if (jumpIfTrue) Emit(new JumpIfBitClear(addr, bit, targetLabel));
                            else Emit(new JumpIfBitSet(addr, bit, targetLabel));
                            return 1;
                        }
                        else if (target == 1)
                        {
                            if (jumpIfTrue) Emit(new JumpIfBitSet(addr, bit, targetLabel));
                            else Emit(new JumpIfBitClear(addr, bit, targetLabel));
                            return 1;
                        }
                    }
                }
            }
        }

        if (cond is UnaryExpr unExpr && unExpr.Op == AstUnOp.Not)
        {
            if (unExpr.Operand is IndexExpr idx)
            {
                bool targetIsArray = false;
                if (idx.Target is VariableExpr ve)
                {
                    string q = string.IsNullOrEmpty(currentFunction) ? ve.Name : currentFunction + "." + ve.Name;
                    targetIsArray = arraySizes.ContainsKey(q);
                }

                if (!targetIsArray)
                {
                    var bitVal = ResolveInt(idx.Index);
                    if (bitVal.HasValue)
                    {
                        Val addr = VisitExpression(idx.Target);
                        int bit = bitVal.Value;

                        if (jumpIfTrue) Emit(new JumpIfBitClear(addr, bit, targetLabel));
                        else Emit(new JumpIfBitSet(addr, bit, targetLabel));
                        return 1;
                    }
                }
            }
        }

        if (cond is IndexExpr idx2)
        {
            bool targetIsArray = false;
            if (idx2.Target is VariableExpr ve)
            {
                string q = string.IsNullOrEmpty(currentFunction) ? ve.Name : currentFunction + "." + ve.Name;
                targetIsArray = arraySizes.ContainsKey(q);
            }

            if (!targetIsArray)
            {
                var bitVal = ResolveInt(idx2.Index);
                if (bitVal.HasValue)
                {
                    Val addr = VisitExpression(idx2.Target);
                    int bit = bitVal.Value;

                    if (jumpIfTrue) Emit(new JumpIfBitSet(addr, bit, targetLabel));
                    else Emit(new JumpIfBitClear(addr, bit, targetLabel));
                    return 1;
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// The truthiness of an operand that is a name bound to a compile-time string:
    /// "" is falsy, any other text truthy. False when the operand is not such a name --
    /// a run-time string's length is not known here, and a non-string is not this
    /// helper's question.
    /// </summary>
    private bool TryConstStrTruthiness(Expression operand, out bool truthy)
    {
        truthy = false;
        // A field the constructor filled with a known text: `if self.s:` after `H("")`.
        if (operand is MemberAccessExpr field && StaticStringOfField(field) is { } fieldText)
        {
            truthy = fieldText.Length > 0;
            return true;
        }
        if (operand is not VariableExpr ve) return false;
        string q = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + ve.Name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + ve.Name : ve.Name);
        string? text = ResolveStrConstant(q) ?? ResolveStrConstant(ve.Name);
        if (text == null) return false;
        truthy = text.Length > 0;
        return true;
    }

    /// <summary>
    /// The truthiness of an operand that is a name bound to a compile-time integer or
    /// float: 0/0.0 is falsy, anything else truthy. The maps asked are the ones a
    /// branch join already reconciles, so a hit is the value the name provably holds
    /// on every path that reaches the test -- the same basis FoldedOperand compares
    /// on. False when the name is not provably constant here.
    /// </summary>
    /// <summary>
    /// The truth value of a name that holds a fixed-length buffer or compile-time sequence:
    /// a bytearray/bytes/list is true when it is non-empty, and its length is known here.
    /// Without this `if not buf:` on a bytearray lowered as a run-time test of the NAME,
    /// which read the buffer's first byte -- `bytearray(4)` holding a zero there answered
    /// "empty", and `if not l_rom: l_rom = bytearray(8)` threw the caller's buffer away.
    /// </summary>
    private bool TryBufferTruthiness(Expression operand, out bool truthy)
    {
        truthy = false;
        if (operand is not VariableExpr ve) return false;
        // A run-time string and an arena buffer carry a run-time length.
        if (TryGetRuntimeStr(ve.Name, out _) || TryResolveArenaBuffer(ve.Name, out _)) return false;
        if (ResolveListLiteralParam(ve.Name) is ListExpr lit)
        {
            truthy = lit.Elements.Count > 0;
            return true;
        }
        if (ResolveArrayVar(ve.Name) is { } arr)
        {
            truthy = arr.Size > 0;
            return true;
        }
        if (ResolveConstSequence(ve.Name) is { } seq)
        {
            truthy = seq.Count > 0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// The truth of an operand that is None or a name bound to a compile-time string -- the two
    /// facts the jump chain of a condition decides on before it tests anything, and the value
    /// form of `and` / `or` has to decide on too.
    /// </summary>
    private bool TryStaticOperandTruth(Expression operand, out bool truthy)
    {
        truthy = false;
        if (operand is VariableExpr fnOperand && IsFunctionValuedName(fnOperand)) { truthy = true; return true; }
        return IsNoneValued(operand) || TryConstStrTruthiness(operand, out truthy);
    }

    private bool TryConstIntTruthiness(Expression operand, out bool truthy)
    {
        if (TryBufferTruthiness(operand, out truthy)) return true;
        truthy = false;
        if (operand is not VariableExpr ve) return false;
        string q = !string.IsNullOrEmpty(currentInlinePrefix)
            ? currentInlinePrefix + ve.Name
            : (!string.IsNullOrEmpty(currentFunction) ? currentFunction + "." + ve.Name : ve.Name);
        if (constantVariables.TryGetValue(q, out int cv)
            || localConstantValues.TryGetValue(q, out cv))
        {
            truthy = cv != 0;
            return true;
        }
        if (floatConstantVariables.TryGetValue(q, out double fv))
        {
            truthy = fv != 0.0;
            return true;
        }
        // A run-time local shadows a module global of the same spelling: asking the
        // bare name past this point would fold the branch on a binding the function
        // does not read.
        if (q != ve.Name && variableTypes.ContainsKey(q)) return false;
        // The entry file's bare-keyed binding is not an imported module's (EntryBareHidden).
        if (EntryBareHidden(ve.Name)) return false;
        if (constantVariables.TryGetValue(ve.Name, out cv)
            || (localConstantValues.TryGetValue(ve.Name, out cv) && !ForeignFlowRead(ve.Name)))
        {
            truthy = cv != 0;
            return true;
        }
        if (floatConstantVariables.TryGetValue(ve.Name, out fv))
        {
            truthy = fv != 0.0;
            return true;
        }
        if (globals.TryGetValue(ve.Name, out var sym) && !sym.IsMemoryAddress)
        {
            truthy = sym.Value != 0;
            return true;
        }
        return false;
    }

    // Python's truthiness for an instance: __bool__, else __len__ != 0, else always true.
    // PyMCU evaluates an instance as whatever scalar it collapsed to -- 0 for a multi-field
    // class -- so `if obj:` silently took the false branch for every object. Rewrite to the
    // protocol method the class defines, and refuse when it defines neither: a condition that
    // is constant-false by accident is worse to debug than a compile error.
    /// <summary>The expression with every function-valued name in a tested and/or/not replaced by `True`; the same
    /// object when there is none.</summary>
    private Expression TruthOnly(Expression e)
    {
        switch (e)
        {
            case VariableExpr v when IsFunctionValuedName(v):
                return new BooleanLiteral(true) { Line = e.Line, Column = e.Column };
            case BinaryExpr { Op: AstBinOp.And or AstBinOp.Or } b:
            {
                var l = TruthOnly(b.Left);
                var r = TruthOnly(b.Right);
                return ReferenceEquals(l, b.Left) && ReferenceEquals(r, b.Right)
                    ? e : new BinaryExpr(l, b.Op, r) { Line = b.Line, Column = b.Column, Length = b.Length };
            }
            case UnaryExpr { Op: AstUnOp.Not } u:
            {
                var o = TruthOnly(u.Operand);
                return ReferenceEquals(o, u.Operand)
                    ? e : new UnaryExpr(AstUnOp.Not, o) { Line = u.Line, Column = u.Column, Length = u.Length };
            }
            default:
                return e;
        }
    }

    private Expression LowerInstanceTruthiness(Expression cond)
    {
        // A function name, an alias of one or a function-pointer slot is a function, and a function is
        // truthy: every context that asks (if, while, not, and/or, ternary, bool()) shares this answer.
        if (cond is VariableExpr fnTruthy && IsFunctionValuedName(fnTruthy))
            return new BooleanLiteral(true) { Line = cond.Line, Column = cond.Column };
        // The same inside an and/or/not that is only being tested: its value is not used, so a function
        // operand is `True` there (`7 if (g or k == 5) else 8`), and the operands keep their order.
        if (cond is BinaryExpr { Op: AstBinOp.And or AstBinOp.Or } or UnaryExpr { Op: AstUnOp.Not }
            && TruthOnly(cond) is { } truthOnly && !ReferenceEquals(truthOnly, cond))
            cond = truthOnly;
        // The truth of a heap list is its length. The name holds the address of the list, which
        // is never zero, so testing the name answered true for an empty list.
        if (LowerHeapListTruth(cond) is { } listTruth) return listTruth;
        if (cond is UnaryExpr { Op: AstUnOp.Not } notList && LowerHeapListTruth(notList.Operand) is { } notListTruth)
            return new UnaryExpr(AstUnOp.Not, notListTruth) { Line = cond.Line, Column = cond.Column, Length = cond.Length };

        // The truth of a str held at run time. The slot holds the text's interned id, which is
        // never zero (ids start above the byte range), so testing the slot answered true for
        // the empty string. A slot that can hold "" is tested as `s != ""`.
        RefuseAmbiguousStrField(cond is UnaryExpr { Op: AstUnOp.Not } notAmb ? notAmb.Operand : cond);
        if (LowerRuntimeStrTruth(cond) is { } strTruth) return strTruth;
        // A `str` parameter of a compiled function is the flash address of the text, which is
        // never zero either; the text is empty when its first byte is the terminator.
        if (cond is VariableExpr { Name: var strParam } strParamRef && IsConstStrParameter(strParam))
            return new BinaryExpr(
                new IndexExpr(strParamRef, new IntegerLiteral(0)) { Line = cond.Line },
                PyMCU.Frontend.BinaryOp.NotEqual, new IntegerLiteral(0))
                { Line = cond.Line, Column = cond.Column, Length = cond.Length };
        if (cond is UnaryExpr { Op: AstUnOp.Not, Operand: VariableExpr { Name: var notStrParam } notStrParamRef }
            && IsConstStrParameter(notStrParam))
            return new BinaryExpr(
                new IndexExpr(notStrParamRef, new IntegerLiteral(0)) { Line = cond.Line },
                PyMCU.Frontend.BinaryOp.Equal, new IntegerLiteral(0))
                { Line = cond.Line, Column = cond.Column, Length = cond.Length };
        if (cond is UnaryExpr { Op: AstUnOp.Not } notStr && LowerRuntimeStrTruth(notStr.Operand) is { } notStrTruth)
            return new UnaryExpr(AstUnOp.Not, notStrTruth) { Line = cond.Line, Column = cond.Column, Length = cond.Length };

        // RFC 0008: an open romfs handle is truthy until close() -- both are
        // compile-time facts, so the condition is a literal.
        if (ResolveRomfsHandleExpr(cond) is { } romTruth)
            return new IntegerLiteral(romTruth.Closed ? 0 : 1);

        if (cond is MemberAccessExpr fieldAccess && FieldInstanceClass(fieldAccess) is { } fieldCls)
        {
            foreach (var m in new[] { "__bool__", "__len__" })
                if (ClassDefinesMethod(ResolveMROMethod(fieldCls, m), m))
                    return new CallExpr(new MemberAccessExpr(fieldAccess, m), new List<Expression>())
                        { Line = cond.Line, Column = cond.Column, Length = cond.Length };
        }

        if (cond is not VariableExpr ve) return cond;
        if (InstanceClassOfName(ve.Name) is not { } cls) return cond;
        foreach (var m in new[] { "__bool__", "__len__" })
            if (TryResolveInstanceMethodAst(ve.Name, m) != null)
                return new CallExpr(new MemberAccessExpr(ve, m), new List<Expression>())
                    { Line = cond.Line };
        string shown = cls.Contains('_') ? cls[(cls.LastIndexOf('_') + 1)..] : cls;
        throw UserError(
            $"'{ve.Name}' is an instance of '{shown}' with no __bool__ or __len__, so it has no " +
            $"truth value. Test a field or a method result instead (e.g. `if {ve.Name}.<field>:`).", ve);
    }

    /// <summary>
    /// Whether <paramref name="e"/> is a name that holds a str at run time and can hold the
    /// empty one: it is bound to "" and to another text somewhere (CollectMultiStrNames).
    /// </summary>
    private bool RuntimeStrCanBeEmpty(Expression e)
        => e is VariableExpr v
           && (multiStrCandidates.TryGetValue(StrBindingKey(v.Name), out var bound) && bound.Contains("")
               || TryGetMultiStr(v.Name, out _, out var held, out _) && held.Contains(""));

    /// <summary>
    /// The truth of a str held at run time, as the boolean it is, or null when
    /// <paramref name="e"/> is not one. The slot holds the interned id of the text, which is
    /// never zero (ids start above the byte range), so testing the slot answered true for the
    /// empty string; the id of "" is what it is compared with. The compare is emitted here and
    /// not written as `s != ""` because that spelling folds against the text the name held
    /// before the loop it is carried around.
    /// </summary>
    /// <summary>
    /// Whether a name or field is a slot that took a compiled function's str result
    /// (<see cref="strIdHolders"/>). Resolved by name only, so nothing is visited or emitted.
    /// </summary>
    private string? StrFieldReceiverClass(MemberAccessExpr m)
    {
        if (m.Object is not VariableExpr root) return null;
        string? cls = null;
        foreach (string prefix in new[]
                 {
                     currentInlinePrefix,
                     !string.IsNullOrEmpty(currentFunction) ? currentFunction + "." : null,
                     "",
                 })
        {
            if (prefix == null) continue;
            string baseName = ResolveAlias(prefix + root.Name);
            cls = classNames.Contains(baseName) ? baseName : ReceiverClassThroughAliases(baseName);
            if (cls != null) break;
        }
        if (cls == null && root.Name == "self" && methodInstanceTypes.TryGetValue(currentFunction ?? "", out var mc))
            cls = mc;
        // `self` in a method compiled on its own: the class is the one the method is named for.
        if (cls == null && root.Name == "self" && !string.IsNullOrEmpty(currentFunction)
            && string.IsNullOrEmpty(currentInlinePrefix))
            foreach (var cn in classNames)
                if (currentFunction.StartsWith(cn + "_", StringComparison.Ordinal)
                    && (cls == null || cn.Length > cls.Length)) cls = cn;
        if (cls == null) return null;
        // The scan names classes bare; the generator may prefix them with the module's.
        if (!string.IsNullOrEmpty(currentModulePrefix) && cls.StartsWith(currentModulePrefix, StringComparison.Ordinal))
            cls = cls[currentModulePrefix.Length..];
        return cls;
    }

    private bool StrResultFieldOf(MemberAccessExpr m)
    {
        if (strResultFields.Count == 0 || StrFieldReceiverClass(m) is not { } cls) return false;
        return StrFieldOfClass(cls, m.Member, 0) == true;
    }

    /// The class that stores the field answers for it; the bases are searched in order, every one
    /// of them. Null when no class in the chain stores it.
    private bool? StrFieldOfClass(string cls, string member, int depth)
    {
        if (strResultFields.TryGetValue(cls + "." + member, out var isStr)) return isStr;
        if (depth >= 20 || !strClassBases.TryGetValue(cls, out var bases)) return null;
        foreach (var b in bases)
            if (StrFieldOfClass(b, member, depth + 1) is { } r) return r;
        return null;
    }

    /// Whether the class or any base of it, every one searched, owns the field under a key in the set.
    private bool StrFieldKeyInChain(string cls, string member, HashSet<string> keys, int depth = 0)
        => keys.Contains(cls + "." + member)
           || depth < 20 && strClassBases.TryGetValue(cls, out var bases)
              && bases.Any(b => StrFieldKeyInChain(b, member, keys, depth + 1));

    /// A str-returning call was stored into this field through a receiver whose class the scan could
    /// not tell, so no class is marked and its truth cannot be tested as a str's: refuse, never guess.
    private void RefuseAmbiguousStrField(Expression e)
    {
        if (e is not MemberAccessExpr m || strFieldAmbiguous.Count + strFieldAmbiguousMembers.Count == 0
            || StrFieldReceiverClass(m) is not { } cls) return;
        if (!strFieldAmbiguousMembers.Contains(m.Member) && !StrFieldKeyInChain(cls, m.Member, strFieldAmbiguous)) return;
        throw UserError($"the field '{m.Member}' is stored the result of a call that returns str through a receiver "
            + "whose class is not known here, and more than one class has a field of that name, so a truth test "
            + "of it cannot tell an empty text from a number. Bind the receiver to a name from its constructor "
            + "call or annotate it with its class, or give the field a different name in each class", e);
    }

    private bool HoldsStrId(Expression e)
    {
        if (e is MemberAccessExpr fieldRead && StrResultFieldOf(fieldRead)) return true;
        if (e is VariableExpr sv && !string.IsNullOrEmpty(currentFunction)
            && string.IsNullOrEmpty(currentInlinePrefix))
        {
            if (strResultNames.Contains(currentFunction + "." + sv.Name)) return true;
            if (!variableTypes.ContainsKey(currentFunction + "." + sv.Name)
                && strResultNames.Contains(currentModulePrefix + sv.Name)) return true;
        }
        // An expansion's local is `inlineN.f.name`: the scan keyed it by the function it is bound in.
        if (e is VariableExpr iv && !string.IsNullOrEmpty(currentInlinePrefix)
            && currentInlinePrefix.TrimEnd('.') is var inlinePath && inlinePath.LastIndexOf('.') >= 0
            && strResultNames.Contains(inlinePath[(inlinePath.LastIndexOf('.') + 1)..] + "." + iv.Name)) return true;
        if (strIdHolders.Count == 0) return false;
        (VariableExpr? root, List<string> fields) = e switch
        {
            VariableExpr v => (v, new List<string>()),
            MemberAccessExpr m => FieldChainOf(m),
            _ => (null, new List<string>()),
        };
        if (root == null) return false;
        foreach (string prefix in new[]
                 {
                     currentInlinePrefix,
                     !string.IsNullOrEmpty(currentFunction) ? currentFunction + "." : null,
                     "",
                 })
        {
            if (prefix == null) continue;
            string key = ResolveAlias(prefix + root.Name);
            foreach (string f in fields) key = ResolveAlias(key + "_" + f);
            if (strIdHolders.Contains(key)) return true;
        }
        return false;
    }

    private Expression? LowerRuntimeStrTruth(Expression e)
    {
        Val slot;
        int mark = currentInstructions.Count;
        bool byName = false;
        if (RuntimeStrCanBeEmpty(e)) slot = VisitExpression(e);
        else if (HoldsStrId(e)) { byName = true; slot = VisitExpression(e); }
        else if (e is CallExpr { Callee: VariableExpr callee }
                 && ResolveCallee(callee.Name) is var fn && !inlineFunctions.ContainsKey(fn)
                 && functionReturnTypes.TryGetValue(fn, out var callRt) && callRt == "str")
            slot = VisitExpression(e);
        else if (e is CallExpr { Callee: MemberAccessExpr { Object: VariableExpr recv } meth }
                 && instanceClasses.TryGetValue(SlotInstanceKey(recv.Name), out var recvCls)
                 && recvCls + "_" + meth.Member is var mfn && !inlineFunctions.ContainsKey(mfn)
                 && functionReturnTypes.TryGetValue(mfn, out var methRt) && methRt == "str")
            slot = VisitExpression(e);
        else return null;
        // An id is wider than a byte: a byte-wide slot a name-based fact reached is a number.
        // A field of a class every store of which is a str result is the exception: the class
        // says what the slot holds wherever the slot is read, including the parameter a method
        // compiled on its own is handed the field through (it is no id holder by flow).
        bool classProvenField = e is MemberAccessExpr fieldOfClass && StrResultFieldOf(fieldOfClass);
        if (slot is not (Variable or Temporary)
            || byName && !classProvenField
               && slot is Variable { Type: not (DataType.UNKNOWN or DataType.UINT16) } unproven
               && !strIdHolders.Contains(unproven.Name))
        {
            if (!byName) return null;
            // A name that takes a call's str result AND a text known here was read as that text
            // (or sits in a byte slot): the result's id is not what this test would look at.
            if (e is VariableExpr unsure)
                throw UserError($"'{unsure.Name}' is bound to the result of a call that returns str and "
                    + "also to a string written in the source, so its text is not known here and a "
                    + "truth test of it would read only the literal. Bind the call result to a name "
                    + "of its own and test that one", e);
            currentInstructions.RemoveRange(mark, currentInstructions.Count - mark);
            return null;
        }
        Val emptyId = VisitExpression(new StringLiteral("") { Line = e.Line });
        Temporary truth = MakeTemp(DataType.UINT8);
        string done = MakeLabel();
        Emit(new Copy(new Constant(1), truth));
        Emit(new JumpIfNotEqual(slot, emptyId, done));
        Emit(new Copy(new Constant(0), truth));
        Emit(new Label(done));
        return new PreEvaluatedExpr(truth, null) { Line = e.Line, Column = e.Column, Length = e.Length };
    }

    /// <summary>
    /// `len(x) != 0` for a heap list named by <paramref name="e"/> (a variable or a field), else
    /// null. The length is read by the same lowering `len(x)` has, so it is right on every target.
    /// </summary>
    private Expression? LowerHeapListTruth(Expression e)
    {
        bool isHeapList = e switch
        {
            VariableExpr v => ResolveListVarQualified(v.Name) is { Length: > 0 } k && listVarElemTypes.ContainsKey(k),
            MemberAccessExpr { Object: VariableExpr o } m => listVarElemTypes.ContainsKey(ResolveNameKey(o.Name) + "_" + m.Member),
            _ => false,
        };
        if (!isHeapList) return null;
        return new BinaryExpr(
            new CallExpr(new VariableExpr("len") { Line = e.Line }, new List<Expression> { e }) { Line = e.Line },
            PyMCU.Frontend.BinaryOp.NotEqual, new IntegerLiteral(0)) { Line = e.Line, Column = e.Column, Length = e.Length };
    }

    private string? FieldInstanceClass(MemberAccessExpr access)
    {
        if (access.Object is not VariableExpr recv) return null;
        string? recvCls = InstanceClassOfName(recv.Name);
        if (string.IsNullOrEmpty(recvCls))
            foreach (string? key in new[]
                     {
                         string.IsNullOrEmpty(currentInlinePrefix) ? null : currentInlinePrefix + recv.Name,
                         string.IsNullOrEmpty(currentFunction) ? null : currentFunction + "." + recv.Name,
                         recv.Name,
                     })
            {
                if (key == null) continue;
                recvCls = ReceiverClassThroughAliases(key);
                if (!string.IsNullOrEmpty(recvCls)) break;
            }
        if (string.IsNullOrEmpty(recvCls) && recv.Name == "self" && !string.IsNullOrEmpty(currentFunction))
            foreach (var kv in fieldClasses)
            {
                int bar = kv.Key.IndexOf('|');
                if (bar <= 0 || kv.Key[(bar + 1)..] != access.Member) continue;
                string owner = kv.Key[..bar];
                if (currentFunction.StartsWith(owner + "_", StringComparison.Ordinal)) { recvCls = owner; break; }
            }
        if (string.IsNullOrEmpty(recvCls)) return null;
        return fieldClasses.TryGetValue(recvCls + "|" + access.Member, out var raw)
            ? ResolveConcreteClass(raw) : null;
    }

    /// <summary>
    /// The origin of the argument an if-chain is dispatching on, when it is testing one.
    /// `if pin_name == "PD2": ... else: raise` is the same shape as a match on a parameter and
    /// wants the same answer, and it is the shape the two sensor drivers use where the LCD uses
    /// a match (#193). Either side of the comparison, because `if "PD2" == pin_name` is the
    /// same test.
    /// </summary>
    private Expression? IfChainSubjectOrigin(Expression condition)
    {
        if (condition is not BinaryExpr { Op: PyMCU.Frontend.BinaryOp.Equal } cmp) return null;

        foreach (var side in new[] { cmp.Left, cmp.Right })
        {
            if (side is not VariableExpr ve) continue;
            if (argumentOrigin.TryGetValue(currentInlinePrefix + ve.Name, out var origin)
                || argumentOrigin.TryGetValue(ve.Name, out origin))
                return origin;
        }
        return null;
    }

    private void VisitIf(IfStmt stmt)
    {
        if (LowerInstanceTruthiness(stmt.Condition) is var loweredCond
            && !ReferenceEquals(loweredCond, stmt.Condition))
        {
            VisitIf(new IfStmt(loweredCond, stmt.ThenBranch,
                stmt.ElifBranches.Select(b => ((Expression)b.Condition, b.Body)).ToList(),
                stmt.ElseBranch) { Line = stmt.Line });
            return;
        }

        // An if-chain that dispatches on an argument is, when one of its arms refuses, a
        // refusal OF THAT ARGUMENT. Held for the whole chain, so the `else: raise` at the end
        // is covered too, which is where these drivers put theirs.
        var chainSubject = IfChainSubjectOrigin(stmt.Condition);
        if (chainSubject != null) blamedArgument.Add(chainSubject);
        try
        {
            VisitIfBody(stmt);
        }
        finally
        {
            if (chainSubject != null) blamedArgument.RemoveAt(blamedArgument.Count - 1);
        }
    }

    private void VisitIfBody(IfStmt stmt)
    {

        string endLabel = MakeLabel();
        string nextLabel = (stmt.ElifBranches.Count == 0 && stmt.ElseBranch == null) ? endLabel : MakeLabel();

        int condStart = currentInstructions.Count;
        int optResult = EmitOptimizedConditionalJump(stmt.Condition, nextLabel, false);
        // Captured now, before the body is lowered: anything inside it that emits its own
        // run-time comparison overwrites the field (#330).
        string? condUndecided = _pendingUndecidedOperand;
        bool skipThen = false;
        bool isRuntimeBranch = false;

        if (optResult == 1) isRuntimeBranch = true;

        if (optResult == -1) skipThen = true;
        else if (optResult == 2)
        {
            // CT-true: only visit then branch, skip else entirely (prevents CT
            // side-effects like compile_isr from the else branch being processed).
            // The condition may still have jumped to nextLabel on a path it then decided
            // was not taken (see ConditionJumpedTo), and dropping the else branch drops the
            // only definition of that label. Define it here: the jump is unreachable, so
            // falling straight out of the `if` is where it would go if it ever ran.
            bool nextIsTargeted = ConditionJumpedTo(nextLabel, condStart);
            VisitStatement(stmt.ThenBranch);
            if (nextIsTargeted) Emit(new Label(nextLabel));
            Emit(new Label(endLabel));
            return;
        }
        else if (optResult == 0)
        {
            Val condVal = VisitExpression(stmt.Condition);
            if (condVal is Constant c)
            {
                if (c.Value == 0)
                {
                    skipThen = true;
                    if (stmt.ElifBranches.Count == 0 && stmt.ElseBranch == null)
                    {
                        Emit(new Label(endLabel));
                        return;
                    }

                    Emit(new Jump(nextLabel));
                }
                else
                {
                    VisitStatement(stmt.ThenBranch);
                    Emit(new Label(endLabel));
                    return;
                }
            }
            else
            {
                Emit(new JumpIfZero(condVal, nextLabel));
                isRuntimeBranch = true;
            }
        }

        // True once any arm of the chain ran under a run-time guard: it decides whether an
        // arm that ends the sequence (return/raise) kills the statements after the chain
        // too. With no run-time arm, a compile-time-taken arm is the chain's whole story,
        // so its termination propagates; with one, the chain's end is reachable through it.
        bool anyRuntimeArm = isRuntimeBranch;

        // Arms are mutually exclusive, so a value one arm assigns cannot be in effect
        // while a sibling arm runs: each arm starts from the pre-chain state and the
        // merge keeps a binding only where every reachable arm agrees on it. Without
        // this a field set to a constant in one arm was still believed when another arm
        // READ it, the read folded, and `self._n = self._n + 1` in the second arm became
        // a store of the constant 1; and a name each arm assigns differently kept
        // whichever arm was lowered last, so a call after the chain handed the callee
        // that arm's value (PyMCU#327).
        var snapBefore = TakeBranchState();
        var branchSnaps = new List<BranchState?>();
        int firstUncondArm = -1;
        bool hasElse = stmt.ElseBranch != null;

        // RFC 0009 narrowing: each arm lowers under the condition's effect on that arm
        // (`v is not None` narrows the then-path, `v is None` narrows the fall-through),
        // accumulated across the chain in inheritOpt -- the pre-chain state plus the
        // false-effect of every earlier condition, which is what an elif/else runs
        // under. Narrowing and tag slots ride BranchState, so the shared join below
        // keeps a name narrowed only where every surviving path proves it.
        var inheritOpt = snapBefore;

        if (!skipThen)
        {
            RestoreBranchState(inheritOpt);
            ApplyOptionalCondEffect(stmt.Condition, true);
            if (isRuntimeBranch) EnterRuntimeBranch(condUndecided);
            VisitStatement(stmt.ThenBranch);
            if (isRuntimeBranch) LeaveRuntimeBranch();
            // A run-time-guarded arm's termination is conditional on its guard.
            if (isRuntimeBranch) _seqTerminated = false;
            if (stmt.ElifBranches.Count > 0 || stmt.ElseBranch != null)
                Emit(new Jump(endLabel));
            branchSnaps.Add(AlwaysLeaves(stmt.ThenBranch) ? null : TakeBranchState());
        }
        RestoreBranchState(inheritOpt);
        ApplyOptionalCondEffect(stmt.Condition, false);
        inheritOpt = TakeBranchState();

        for (int i = 0; i < stmt.ElifBranches.Count; ++i)
        {
            Emit(new Label(nextLabel));
            bool isLastElif = i == stmt.ElifBranches.Count - 1;
            nextLabel = (isLastElif && stmt.ElseBranch == null) ? endLabel : MakeLabel();

            // The value path below reads this expression again when the jump says "not decided here": it must be
            // the lowered one (a function name is `True`, an instance asks its __bool__), as the `if` is.
            var elifCond = LowerInstanceTruthiness(stmt.ElifBranches[i].Condition);
            var elifBlock = stmt.ElifBranches[i].Body;

            int elifCondStart = currentInstructions.Count;
            int elifOpt = EmitOptimizedConditionalJump(elifCond, nextLabel, false);
            string? elifUndecided = _pendingUndecidedOperand;
            bool skipElif = false;
            bool elifIsRuntime = false;

            if (elifOpt == 1) elifIsRuntime = true;

            if (elifOpt == -1) skipElif = true;
            else if (elifOpt == 2)
            {
                // CT-true elif: only visit this block, skip remaining branches. Same as the
                // `if` above -- the condition may have jumped to nextLabel before folding.
                bool elifNextIsTargeted = ConditionJumpedTo(nextLabel, elifCondStart);
                VisitStatement(elifBlock);
                // Unconditional only when nothing earlier ran under a run-time guard.
                if (anyRuntimeArm) _seqTerminated = false;
                if (elifNextIsTargeted) Emit(new Label(nextLabel));
                Emit(new Label(endLabel));
                return;
            }
            else if (elifOpt == 0)
            {
                Val elifVal = VisitExpression(elifCond);
                if (elifVal is Constant c)
                {
                    if (c.Value == 0)
                    {
                        skipElif = true;
                        Emit(new Jump(nextLabel));
                    }
                    else
                    {
                        // A constant-true elif is the chain's answer, same as elifOpt == 2
                        // folded inline: lower the arm and stop, or the `else:` below it is
                        // lowered too and its `raise` aborts a build that never reaches it.
                        VisitStatement(elifBlock);
                        if (anyRuntimeArm) _seqTerminated = false;
                        Emit(new Label(endLabel));
                        return;
                    }
                }
                else
                {
                    Emit(new JumpIfZero(elifVal, nextLabel));
                    elifIsRuntime = true;
                }
            }

            if (!skipElif)
            {
                RestoreBranchState(inheritOpt);
                ApplyOptionalCondEffect(elifCond, true);
                if (elifIsRuntime) EnterRuntimeBranch(elifUndecided);
                VisitStatement(elifBlock);
                if (elifIsRuntime) LeaveRuntimeBranch();
                if (elifIsRuntime) { anyRuntimeArm = true; _seqTerminated = false; }
                if (!isLastElif || stmt.ElseBranch != null) Emit(new Jump(endLabel));
                branchSnaps.Add(AlwaysLeaves(elifBlock) ? null : TakeBranchState());
            }
            RestoreBranchState(inheritOpt);
            ApplyOptionalCondEffect(elifCond, false);
            inheritOpt = TakeBranchState();
        }

        if (stmt.ElseBranch != null)
        {
            Emit(new Label(nextLabel));
            // The else runs when every earlier condition failed, so it is guarded by ANY
            // run-time arm in the chain, not only the `if`'s own condition.
            RestoreBranchState(inheritOpt);
            if (anyRuntimeArm) EnterRuntimeBranch(condUndecided);
            VisitStatement(stmt.ElseBranch);
            if (anyRuntimeArm) LeaveRuntimeBranch();
            // With a run-time arm before it the else is conditional; without one it is the
            // chain's unconditional continuation and its termination stands.
            if (anyRuntimeArm) _seqTerminated = false;
            // An else reached past only compile-time-decided conditions is the chain's
            // whole answer -- the way a match arm under a compile-time-matched subject is.
            // Even when it leaves (return/raise) its end state is the truth after the
            // chain: post-chain code is dead, but a binding written through it -- an
            // inline frame's result temp above all -- still has to flow out to the
            // caller, so its snapshot is kept instead of contributing nothing.
            bool elseUncond = !anyRuntimeArm;
            branchSnaps.Add(AlwaysLeaves(stmt.ElseBranch) && !elseUncond ? null : TakeBranchState());
            if (elseUncond) firstUncondArm = branchSnaps.Count - 1;
        }

        Emit(new Label(endLabel));

        // The merge keeps a binding only where every reachable arm agrees on it, and the
        // else-less fall-through is one more arm carrying the state from before the
        // chain. With an arm missing, a value only one arm assigns would look unanimous
        // and be re-established as a constant, which is what #132 relies on NOT
        // happening for an @inline returning a different value per branch. An arm that
        // cannot reach the merge (return/raise) contributes no snapshot -- except an
        // unconditional one, whose bindings are the chain's answer and survive as the
        // post-chain state (same as the match arm's firstUncondArm restore).
        List<string> disagreedStr;
        if (firstUncondArm >= 0)
        {
            RestoreBranchState(branchSnaps[firstUncondArm]!);
            disagreedStr = new List<string>();
        }
        else
        {
            // The fall-through arm is inheritOpt, not snapBefore: a no-else chain's
            // skipped path runs under every condition's false-effect (`if v is None:
            // return` leaves v narrowed to a value past it), which is what inheritOpt
            // accumulated. The other maps are identical between the two.
            disagreedStr = JoinBranchStates(branchSnaps, inheritOpt, hasElse);
        }

        // A name the arms left holding different texts has no single text here: it keeps
        // its id at run time and a read dispatches on it. Restoring the pre-branch value
        // printed the initializer on every path, with the store dropped and nothing said
        // (issue #145), so a disagreement becomes a multi-str, not a folded constant.
        foreach (var key in disagreedStr)
        {
            var candidates = new List<string?>();
            if (snapBefore.StrConstantVariables.TryGetValue(key, out var beforeVal))
                candidates.Add(beforeVal);
            foreach (var snap in branchSnaps)
                if (snap != null && snap.StrConstantVariables.TryGetValue(key, out var bv))
                    candidates.Add(bv);
            MarkMultiStr(key, candidates);
        }
    }

    /// <summary>
    /// Lowers `case Cls(...)`. Returns true when the branch is fully handled.
    ///
    /// The class test is decided at compile time from the subject's known class. Each
    /// sub-pattern is either a value to compare the field against or a name to bind to it,
    /// and the binds are applied only after every comparison has passed, so a pattern that
    /// fails half way leaves nothing behind.
    /// </summary>
    private bool VisitClassPattern(MatchStmt stmt, CaseBranch branch, CallExpr pattern,
                                   Val targetVal, string nextCaseLabel, string endLabel,
                                   out bool bodyLowered)
    {
        bodyLowered = false;
        if (pattern.Callee is not VariableExpr patName)
            throw UserError("match/case: a call is not a pattern; `case Cls(...)` matches a "
                          + "class, and its callee has to be a class name", pattern);

        string subjectClass = GetValClass(targetVal);
        if (string.IsNullOrEmpty(subjectClass))
            throw UserError(
                $"match/case: `case {patName.Name}(...)` needs the subject's class to be known "
                + "at compile time, and it is not here. Match on a value the program builds "
                + $"from a constructor (`p = {patName.Name}(...)` then `match p:`), or compare "
                + "the fields directly with if/elif", patName);

        string subjectShort = subjectClass.Contains('_')
            ? subjectClass[(subjectClass.LastIndexOf('_') + 1)..]
            : subjectClass;

        // A different class can never match: there is one static type per value here.
        if (subjectShort != patName.Name)
        {
            Emit(new Jump(nextCaseLabel));
            Emit(new Label(nextCaseLabel));
            return true;
        }

        classMatchArgs.TryGetValue(subjectClass, out var matchArgs);

        var tests = new List<(string Field, Expression Sub)>();
        int positional = 0;
        foreach (var arg in pattern.Args)
        {
            if (arg is KeywordArgExpr kw)
            {
                tests.Add((kw.Key, kw.Value));
                continue;
            }

            // Positional sub-patterns need __match_args__ to know which field each one is,
            // exactly as CPython does. Substituting the field layout would accept a program
            // CPython rejects with "accepts 0 positional sub-patterns".
            if (matchArgs == null || positional >= matchArgs.Count)
                throw UserError(
                    $"'{patName.Name}' accepts {matchArgs?.Count ?? 0} positional sub-pattern(s) "
                    + $"and {pattern.Args.Count} were given. A positional class pattern takes its "
                    + $"field order from __match_args__; add it to '{patName.Name}' "
                    + $"(`__match_args__ = (\"x\", \"y\")`), or name the fields in the pattern "
                    + $"(`case {patName.Name}(x=..., y=...)`)", patName);

            tests.Add((matchArgs[positional], arg));
            positional++;
        }

        // A capture is a BINDING, so it takes the key every read of that name resolves to
        // (QualifyBoundName). Qualifying with currentFunction alone wrote `main.px` at module
        // level while every read of `px` answered the module global, so the arm bound nothing
        // and printed the global's old value with no diagnostic; and it never consulted
        // currentInlinePrefix, so two expansions of one @inline shared a single capture slot.
        string Qualify(string name) => QualifyBoundName(name);

        // Comparisons first, binds after: a half-matched pattern must bind nothing.
        var binds = new List<(string Field, string Target)>();
        foreach (var (field, sub) in tests)
        {
            if (sub is VariableExpr cap && cap.Name != "_")
            {
                binds.Add((field, Qualify(cap.Name)));
                continue;
            }
            if (sub is VariableExpr) continue; // `_` matches anything and binds nothing

            Val fieldVal = VisitExpression(new MemberAccessExpr(stmt.Target, field));
            Val subVal = VisitExpression(sub);
            Temporary cmp = MakeTemp();
            Emit(new Binary(PyMCU.IR.BinaryOp.Equal, fieldVal, subVal, cmp));
            Emit(new JumpIfZero(cmp, nextCaseLabel));
        }

        foreach (var (field, qname) in binds)
        {
            Val fieldVal = VisitExpression(new MemberAccessExpr(stmt.Target, field));
            DataType dt = fieldVal switch
            {
                Variable v => v.Type,
                Temporary t => t.Type,
                _ => DataType.UINT8,
            };
            ForgetBeforePatternBind(qname);
            // A sub-pattern capture holds the FIELD's value, a scalar. Whatever the key held
            // before -- an alias, a class -- belongs to the name it is shadowing, not to this
            // binding: leaving the class behind refused `f"{px}"` inside the arm as "an
            // instance of 'P'" when px is the captured number.
            variableAliases.Remove(qname);
            instanceClasses.Remove(qname);
            dt = BoundNameStorageType(qname, dt);
            Emit(new Copy(fieldVal, new Variable(qname, dt)));
            variableTypes[qname] = dt;
        }

        if (!string.IsNullOrEmpty(branch.CaptureName))
        {
            string qname = Qualify(branch.CaptureName);
            ForgetBeforePatternBind(qname);
            // `case P() as a` on the subject `a` itself resolves the capture to the key the
            // subject already occupies. Filing `a -> a` there is a SELF-alias, and the alias
            // chases that have no depth guard (TryGetMultiStrMember, Call.cs) spin on it
            // forever: the compiler hung instead of emitting. A name that already is the
            // binding needs no alias.
            string aliasTarget = targetVal is Variable tv ? tv.Name : qname;
            if (aliasTarget != qname) variableAliases[qname] = aliasTarget;
            else variableAliases.Remove(qname);
            if (!string.IsNullOrEmpty(subjectClass)) instanceClasses[qname] = subjectClass;
            else instanceClasses.Remove(qname);
        }

        if (branch.Guard != null)
        {
            Val g = VisitExpression(branch.Guard);
            Emit(new JumpIfZero(g, nextCaseLabel));
        }

        // The body runs under a run-time condition whenever the pattern tested anything.
        EnterRuntimeBranch(null);
        if (branch.Body != null) VisitBlock((Block)branch.Body);
        LeaveRuntimeBranch();
        _seqTerminated = false;
        bodyLowered = true;

        Emit(new Jump(endLabel));
        Emit(new Label(nextCaseLabel));
        return true;
    }

    /// <summary>
    /// A match capture WRITES the captured name at run time, so every belief the key carried
    /// from the binding it shadows is stale for the rest of the arm. Without this the folded
    /// value of the shadowed global survived the bind and the arm printed it instead of the
    /// captured one, silently and with correct-looking firmware.
    /// </summary>
    private void ForgetBeforePatternBind(string key)
    {
        // The same sweep every rebind runs: a capture is a write, so a name that
        // carried a possible instance or a sequence binding into the match is the
        // captured value from here on, not what it was.
        ForgetBindingFactsForKey(key);
        narrowedOptionals.Remove(key);
        // Removing alone lets a later constant write re-fold the name, and the arm is one of
        // several: the key is runtime-mutable from here on, which is what killedConstants says.
        killedConstants.Add(key);
    }

    private void VisitMatch(MatchStmt stmt)
    {
        // A match on a parameter whose origin is known is, when one of its arms refuses, a
        // refusal OF THAT ARGUMENT. Remember which one for the duration of the match.
        bool blaming = false;
        if (stmt.Target is VariableExpr subjVe)
        {
            if (argumentOrigin.TryGetValue(currentInlinePrefix + subjVe.Name, out var subjOrigin)
                || argumentOrigin.TryGetValue(subjVe.Name, out subjOrigin))
            {
                blamedArgument.Add(subjOrigin);
                blaming = true;
            }
        }
        try
        {
            VisitMatchBody(stmt);
        }
        finally
        {
            if (blaming) blamedArgument.RemoveAt(blamedArgument.Count - 1);
        }
    }

    private void VisitMatchBody(MatchStmt stmt)
    {
        // Read the subject's None-ness from the AST, before lowering it. A name bound to None
        // has no value to read -- that is what None means here -- so visiting it would emit a
        // read of a name nothing writes, and the match would be decided on it (#306).
        bool subjectIsNone = IsNoneValued(stmt.Target);
        // RFC 0009 phase 3: `match v:` on a live union dispatches on the TAG byte --
        // `case int():` asks which member the tag names, `case None:` asks for the
        // None index, and a literal compares the payload as the member it can be.
        if (!subjectIsNone && stmt.Target is VariableExpr matchSubj
            && OptionalKeyOf(matchSubj.Name) is { } matchKey
            && optionalMembersByName.ContainsKey(matchKey)
            && optionalTagSlots.ContainsKey(matchKey)
            && !noneValuedNames.Contains(matchKey))
        {
            VisitUnionMatchBody(stmt, matchSubj, matchKey);
            return;
        }
        Val targetVal = subjectIsNone ? new NoneVal() : VisitExpression(stmt.Target);
        bool ctAlreadyMatched = false;
        string endLabel = MakeLabel();

        // Match arms are sibling paths, like the if/elif chain's: a compile-time binding
        // recorded while lowering one arm must not answer reads in the next arm's body,
        // and what survives the match is what every reachable path agrees on -- the arm
        // states plus the pre-match state when no arm catches the fall-through.
        var snapBefore = TakeBranchState();
        var armSnaps = new List<BranchState?>();
        // The first arm whose body runs unconditionally (a compile-time-matched pattern, or
        // an unguarded wildcard under a decided subject) decides the state after the match.
        int firstUncondArm = -1;
        // An unguarded wildcard answers every path no earlier arm took: nothing falls past it.
        bool wildcardCoversAll = false;

        // Every lowered arm is snapshotted, including one whose body leaves (a
        // compile-time-matched `case K: return v` is adopted wholesale below, and the
        // binding its `return` established -- the inline result temp -- is part of it).
        void CloseArmLocals()
        {
            armSnaps.Add(TakeBranchState());
            RestoreBranchState(snapBefore);
        }

        foreach (var branch in stmt.Branches)
        {
            string nextCaseLabel = MakeLabel();

            if (branch.Pattern != null)
            {
                if (branch.Pattern is ListExpr seq)
                {
                    string arrName = "";
                    if (targetVal is Variable v) arrName = v.Name;
                    else throw UserError("match/case sequence pattern: subject must be an array variable", stmt);
                    // The array lives under the key the enclosing function (or inline expansion)
                    // files it under -- `main.data`, not the bare `data` the subject names. Reading
                    // `data__0` named a slot nothing wrote, so a capture came out 0 and a literal
                    // in the pattern compared against 0 (#401).
                    ResolveForBase(arrName, out string patBase, out int patBaseSize);
                    if (patBaseSize > 0) arrName = patBase;

                    // `pair = [4, 5]` with nothing elsewhere indexing or iterating it at a
                    // run-time index never gets a real SRAM/register slot at all -- it is a pure
                    // compile-time constant sequence (the same representation `pair[0]` already
                    // resolves through, ResolveConstSequence). Reading `arrName + "__" + i` as a
                    // Variable in that case names a slot nothing ever wrote: every comparison
                    // read zero, so every `case [...]:` arm silently fell through to the next one
                    // (#401). The elements come from the constant sequence itself here instead of
                    // from array storage that was never materialized.
                    List<Expression>? constSeq = arraySizes.ContainsKey(arrName) ? null : ResolveConstSequence(arrName);

                    int patSize = seq.Elements.Count;
                    int? knownSize = constSeq?.Count ?? (arraySizes.TryGetValue(arrName, out int size) ? size : null);
                    if (knownSize is { } ks && ks != patSize)
                    {
                        Emit(new Jump(nextCaseLabel));
                        Emit(new Label(nextCaseLabel));
                        continue;
                    }

                    bool useSram = constSeq == null
                        && (arraysWithVariableIndex.Contains(arrName) || moduleSramArrays.Contains(arrName));
                    DataType elemDt = arrayElemTypes.TryGetValue(arrName, out var dt) ? dt
                        : constSeq != null ? InferConstSeqElemType(constSeq) : DataType.UINT8;

                    var captures = new List<(int Idx, string Name)>();
                    for (int i = 0; i < patSize; ++i)
                    {
                        Expression elem = seq.Elements[i];
                        Val elemVal;
                        if (constSeq != null)
                        {
                            elemVal = VisitExpression(constSeq[i]);
                        }
                        else if (useSram)
                        {
                            Temporary tmp = MakeTemp(elemDt);
                            Emit(new ArrayLoad(arrName, new Constant(i), tmp, elemDt, patSize));
                            elemVal = tmp;
                        }
                        else
                        {
                            elemVal = new Variable(arrName + "__" + i, elemDt);
                        }

                        if (elem is VariableExpr ve)
                        {
                            string qname = QualifyBoundName(ve.Name);
                            captures.Add((i, qname));
                        }
                        else
                        {
                            Val patVal = VisitExpression(elem);
                            Temporary cmp = MakeTemp();
                            Emit(new Binary(PyMCU.IR.BinaryOp.Equal, elemVal, patVal, cmp));
                            Emit(new JumpIfZero(cmp, nextCaseLabel));
                        }
                    }

                    if (branch.Guard != null)
                    {
                        Val g = VisitExpression(branch.Guard);
                        Emit(new JumpIfZero(g, nextCaseLabel));
                    }

                    foreach (var cap in captures)
                    {
                        Val src = constSeq != null ? VisitExpression(constSeq[cap.Idx])
                            : useSram ? (Val)MakeTemp(elemDt) : new Variable(arrName + "__" + cap.Idx, elemDt);
                        if (constSeq == null && useSram) Emit(new ArrayLoad(arrName, new Constant(cap.Idx), src, elemDt, patSize));
                        ForgetBeforePatternBind(cap.Name);
                        Emit(new Copy(src, new Variable(cap.Name, elemDt)));
                        variableTypes[cap.Name] = elemDt;
                    }

                    if (!string.IsNullOrEmpty(branch.CaptureName))
                    {
                        string qname = QualifyBoundName(branch.CaptureName);
                        ForgetBeforePatternBind(qname);
                        Emit(new Copy(targetVal, new Variable(qname, elemDt)));
                        variableTypes[qname] = elemDt;
                    }

                    if (branch.Body != null) VisitBlock((Block)branch.Body);
                    _seqTerminated = false;
                    CloseArmLocals();
                    Emit(new Jump(endLabel));
                    Emit(new Label(nextCaseLabel));
                    continue;
                }

                // A CLASS PATTERN: `case Point(x=0)` or `case Point(a, b)`. A call cannot
                // appear in a pattern in Python, so any CallExpr here is one of these, and
                // it was previously visited as an expression: the keyword form was lowered
                // as a constructor CALL and asked for the argument it was missing, and the
                // positional form resolved its capture names as reads and reported the very
                // names the pattern binds as undefined (issue #173).
                //
                // There is no runtime type tag on this target, so the isinstance half is a
                // compile-time decision: the subject either IS that class, and only the
                // sub-patterns cost anything, or it is not, and the case is dead.
                if (branch.Pattern is CallExpr classPat)
                {
                    if (VisitClassPattern(stmt, branch, classPat, targetVal, nextCaseLabel, endLabel,
                                          out bool classArmLowered))
                    {
                        // The class-pattern arm's body is always lowered behind run-time
                        // compares -- a sibling path, never the unconditional one.
                        if (classArmLowered) CloseArmLocals();
                        continue;
                    }
                }

                var alts = new List<Expression>();

                void Flatten(Expression e)
                {
                    if (e is BinaryExpr bin && bin.Op == Frontend.BinaryOp.BitOr) // AST BitOr for match alternation
                    {
                        Flatten(bin.Left);
                        Flatten(bin.Right);
                        return;
                    }

                    alts.Add(e);
                }

                Flatten(branch.Pattern);

                var altVals = alts.Select(VisitExpression).ToList<Val>();

                // A subject that folded to a compile-time CONSTANT is never None, so a
                // `case None` alternative cannot match it. Left in, the arm was lowered as a
                // run-time comparison against a value with no representation -- an arbitrary
                // register -- and which arm ran was decided by whatever that register held.
                // `busio.UART(parity=Parity.EVEN)` compared 1 against it to choose between
                // "no parity" and the parity it was given (#324).
                if (targetVal is Constant && altVals.Any(v => v is NoneVal))
                {
                    var keptAlts = new List<Expression>();
                    var keptVals = new List<Val>();
                    for (int ai = 0; ai < altVals.Count; ++ai)
                    {
                        if (altVals[ai] is NoneVal) continue;
                        keptAlts.Add(alts[ai]);
                        keptVals.Add(altVals[ai]);
                    }
                    alts = keptAlts;
                    altVals = keptVals;
                }

                // `match x:` where x is None. None is not a Constant -- it has no value to
                // compare against -- so every arm stayed a run-time comparison and every arm
                // was LOWERED, including arms whose bodies refuse at compile time. `pull = None`
                // is how CircuitPython spells "no pull", and it was refused with "Pull-down
                // resistor not supported on AVR", from the arm the program never selected
                // (#306).
                //
                // None is decidable here: it matches `case None` and the wildcard, and nothing
                // else. A pattern that is itself None is the only hit.
                bool allAltsConst = targetVal is Constant;
                if (allAltsConst)
                {
                    foreach (var v in altVals)
                        if (!(v is Constant))
                        {
                            allAltsConst = false;
                            break;
                        }
                }
                bool subjectIsDecided = allAltsConst || subjectIsNone;
                bool skipBody = false;
                if (subjectIsNone)
                {
                    if (altVals.Any(v => v is NoneVal))
                    {
                        ctAlreadyMatched = true;
                    }
                    else
                    {
                        Emit(new Jump(nextCaseLabel));
                        skipBody = true;
                    }
                }
                else if (allAltsConst)
                {
                    bool anyMatch = false;
                    var ct = targetVal as Constant;
                    foreach (var v in altVals)
                    {
                        // Match a STRING pattern on its text, not on its value: the same
                        // one-character string is its character code in expression position and
                        // an interned id through a name, so `match c: case "a"` compared two
                        // spellings of "a" and fell through to the wildcard (#211). Both sides
                        // or neither, so a numeric pattern is compared exactly as before.
                        var alt = (Constant)v;
                        bool hit = alt.Text != null && ct!.Text != null
                            ? alt.Text == ct.Text
                            : alt.Value == ct!.Value;
                        if (hit)
                        {
                            anyMatch = true;
                            break;
                        }
                    }

                    if (!anyMatch)
                    {
                        Emit(new Jump(nextCaseLabel));
                        skipBody = true;
                    }
                    else
                    {
                        ctAlreadyMatched = true;
                    }
                }
                else if (alts.Count == 1)
                {
                    Temporary cmpRes = MakeTemp();
                    Emit(new Binary(PyMCU.IR.BinaryOp.Equal, targetVal, altVals[0], cmpRes));
                    Emit(new JumpIfZero(cmpRes, nextCaseLabel));
                }
                else
                {
                    string matchLabel = MakeLabel();
                    foreach (var altVal in altVals)
                    {
                        Temporary cmp = MakeTemp();
                        Emit(new Binary(PyMCU.IR.BinaryOp.Equal, targetVal, altVal, cmp));
                        Emit(new JumpIfNotZero(cmp, matchLabel));
                    }

                    Emit(new Jump(nextCaseLabel));
                    Emit(new Label(matchLabel));
                }

                if (!skipBody)
                {
                    if (!string.IsNullOrEmpty(branch.CaptureName))
                    {
                        string qname = QualifyBoundName(branch.CaptureName);
                        ForgetBeforePatternBind(qname);
                        DataType dt = targetVal is Variable v2
                            ? v2.Type
                            : (targetVal is Temporary t2 ? t2.Type : GetValType(targetVal));
                        Emit(new Copy(targetVal, new Variable(qname, dt)));
                        variableTypes[qname] = dt;
                    }

                    if (branch.Guard != null)
                    {
                        Val g = VisitExpression(branch.Guard);
                        Emit(new JumpIfZero(g, nextCaseLabel));
                    }

                    // Non-CT match body: the pattern comparison was runtime, so the body
                    // is guarded by a runtime condition. Increment depth so that any
                    // CompileError raise inside the body is not a false-positive abort.
                    bool matchBodyIsRuntime = !subjectIsDecided;
                    if (matchBodyIsRuntime) EnterRuntimeBranch(null);
                    if (branch.Body != null) VisitBlock((Block)branch.Body);
                    if (matchBodyIsRuntime) LeaveRuntimeBranch();
                    // A compile-time-decided subject makes the matched arm unconditional,
                    // so its termination propagates; a run-time match keeps it conditional.
                    if (matchBodyIsRuntime) _seqTerminated = false;
                    if (!matchBodyIsRuntime && firstUncondArm < 0)
                        firstUncondArm = armSnaps.Count;
                    CloseArmLocals();
                    Emit(new Jump(endLabel));
                }
            }
            else
            {
                // Wildcard (case _:) — only runs if no prior case matched.
                // When ctAlreadyMatched is false the subject was runtime, so the wildcard
                // body is also runtime-guarded (we arrive here only if no case matched).
                if (!ctAlreadyMatched)
                {
                    if (!string.IsNullOrEmpty(branch.CaptureName))
                    {
                        string qname = QualifyBoundName(branch.CaptureName);
                        ForgetBeforePatternBind(qname);
                        DataType dt = targetVal is Variable v2
                            ? v2.Type
                            : (targetVal is Temporary t2 ? t2.Type : GetValType(targetVal));
                        Emit(new Copy(targetVal, new Variable(qname, dt)));
                        variableTypes[qname] = dt;
                    }

                    if (branch.Guard != null)
                    {
                        Val g = VisitExpression(branch.Guard);
                        Emit(new JumpIfZero(g, nextCaseLabel));
                    }

                    // A None subject is as decided as a constant one: reaching the wildcard
                    // means no `case None` matched it, which is a compile-time fact (#306).
                    bool wildcardIsRuntime = !(targetVal is Constant) && targetVal is not NoneVal;
                    if (wildcardIsRuntime) EnterRuntimeBranch(null);
                    if (branch.Body != null) VisitBlock((Block)branch.Body);
                    if (wildcardIsRuntime) LeaveRuntimeBranch();
                    if (wildcardIsRuntime) _seqTerminated = false;
                    if (!wildcardIsRuntime && firstUncondArm < 0)
                        firstUncondArm = armSnaps.Count;
                    if (branch.Guard == null) wildcardCoversAll = true;
                    CloseArmLocals();
                    Emit(new Jump(endLabel));
                }
            }

            Emit(new Label(nextCaseLabel));
        }

        // Reconcile the per-arm states the way the if/elif chain does. An arm that ran
        // unconditionally is the state after the match; otherwise a name keeps its
        // compile-time value only where every reachable path -- each lowered arm, plus the
        // pre-match state when no arm catches the fall-through -- agrees on it.
        if (firstUncondArm >= 0)
        {
            RestoreBranchState(armSnaps[firstUncondArm] ?? snapBefore);
        }
        else if (armSnaps.Count > 0)
        {
            // The unguarded wildcard answers every path no earlier arm took, so only a
            // match without one has a fall-through carrying the pre-match state.
            var disagreedStr = JoinBranchStates(armSnaps, snapBefore, wildcardCoversAll);
            foreach (var key in disagreedStr)
            {
                var candidates = new List<string?>();
                if (snapBefore.StrConstantVariables.TryGetValue(key, out var beforeVal))
                    candidates.Add(beforeVal);
                foreach (var snap in armSnaps)
                    if (snap != null && snap.StrConstantVariables.TryGetValue(key, out var bv))
                        candidates.Add(bv);
                MarkMultiStr(key, candidates);
            }
        }

        Emit(new Label(endLabel));
    }

    /// <summary>
    /// RFC 0009 phase 3: `match v:` on a live union dispatches on the TAG byte. A
    /// member-type pattern (`case int():`, `case float():`) compares the tag to the
    /// member index the type names; `case None:` compares it to the None index; a
    /// literal pattern (`case 5:`) compares the payload read AS the member the
    /// literal could be. Inside the arm the subject narrows exactly as `is None`
    /// narrows it, so a payload read takes the member's width.
    /// </summary>
    private void VisitUnionMatchBody(MatchStmt stmt, VariableExpr subj, string key)
    {
        var members = optionalMembersByName[key];
        Val tag = optionalTagSlots[key];
        int noneIdx = NoneIndex(members);
        // The payload val is read for its tag carry only -- a member test never
        // needs the payload itself, and a literal pattern retypes it per member.
        Val payload = EvalOptionalCarry(subj);
        string endLabel = MakeLabel();
        var preMatch = TakeBranchState();
        var armEnds = new List<BranchState?>();

        foreach (var branch in stmt.Branches)
        {
            RestoreBranchState(preMatch);
            string nextCaseLabel = MakeLabel();

            if (branch.Pattern == null)
            {
                // `case _:` -- the wildcard always matches.
                UnionMatchBindCaptures(branch, subj, payload, key, members, -1);
                EnterRuntimeBranch(null);
                if (branch.Body != null) VisitBlock((Block)branch.Body);
                LeaveRuntimeBranch();
                armEnds.Add(TakeBranchState());
                Emit(new Jump(endLabel));
                Emit(new Label(nextCaseLabel));
                continue;
            }

            // Flatten `case a | b:` alternation into alternatives.
            var alts = new List<Expression>();
            void FlattenPat(Expression e)
            {
                if (e is BinaryExpr bin && bin.Op == AstBinOp.BitOr) { FlattenPat(bin.Left); FlattenPat(bin.Right); return; }
                alts.Add(e);
            }
            FlattenPat(branch.Pattern);

            // Classify every alternative: member indices it names (tag compares),
            // or a literal it compares the payload against.
            var tagIdx = new List<int>();
            var literalAlts = new List<(int memberIdx, Val lit)>();
            foreach (var alt in alts)
            {
                if (alt is CallExpr cp)
                {
                    if (cp.Callee is not VariableExpr patName)
                        throw UserError(
                            "match/case: a call is not a pattern; `case T(...)` on a union "
                            + "matches a member type, and its callee has to be a member's "
                            + "type name", cp);
                    var idxs = IsinstanceMemberIndices(new VariableExpr(patName.Name), members);
                    if (idxs.Count == 0)
                        throw UserError(
                            $"match/case: '{patName.Name}' is not a member of this union "
                            + $"({UnionDisplay(members)}) -- the tag can never be it.", cp);
                    tagIdx.AddRange(idxs);
                    continue;
                }
                if (alt is NoneLiteral || (alt is VariableExpr nv && nv.Name is "None" or "NoneType"))
                {
                    if (noneIdx >= 0) tagIdx.Add(noneIdx);
                    continue;
                }
                // A literal (or a name resolving to a constant): compares against the
                // payload read as each member that can hold it.
                Val litVal = alt is VariableExpr or MemberAccessExpr ? VisitExpression(alt)
                    : alt is UnaryExpr { Op: AstUnOp.Negate } neg
                        ? new Constant(-(VisitExpression(neg.Operand) as Constant)?.Value ?? 0)
                        : VisitExpression(alt);
                if (litVal is not (Constant or FloatConstant))
                    throw UserError(
                        "match/case on a union takes a member type (`case int():`), `case None:`, "
                        + "or a literal the payload can equal -- this pattern is none of those.", alt);
                long litLong = litVal is Constant lc ? lc.Value
                    : (long)(litVal as FloatConstant)!.Value;
                bool litIsFloat = litVal is FloatConstant;
                bool litIsBool = alt is BooleanLiteral;
                for (int i = 0; i < members.Count; ++i)
                {
                    if (i == noneIdx) continue;
                    string mn = members[i];
                    bool can = litIsFloat ? mn == "float"
                        : litIsBool ? (mn == "bool" || IsIntMember(mn))
                        : (IsIntMember(mn) || mn == "bool" || mn == "float");
                    if (!can) continue;
                    // An int literal that an int member cannot hold can never equal it.
                    if (!litIsFloat && !litIsBool && IsIntMember(mn) && !IntMemberFits(mn, litLong))
                        continue;
                    literalAlts.Add((i, litVal));
                }
            }

            if (tagIdx.Count == 0 && literalAlts.Count == 0)
            {
                // No member can match this pattern: the arm is dead.
                Emit(new Jump(nextCaseLabel));
                Emit(new Label(nextCaseLabel));
                continue;
            }

            string armLabel = MakeLabel();
            bool singleTagArm = tagIdx.Distinct().Count() == 1 && literalAlts.Count == 0;
            if (singleTagArm)
                // One tag test per arm, fall through into the body -- the shape a
                // reader's CPI/BREQ chain takes.
                Emit(new JumpIfNotEqual(tag, new Constant(tagIdx[0]), nextCaseLabel));
            else
                foreach (var i in tagIdx.Distinct())
                    Emit(new JumpIfEqual(tag, new Constant(i), armLabel));
            foreach (var (mi, lv) in literalAlts)
            {
                string litSkip = MakeLabel();
                Emit(new JumpIfNotEqual(tag, new Constant(mi), litSkip));
                Temporary litCmp = MakeTemp(DataType.UINT8);
                Val litAs = lv;
                if (MemberDataType(members[mi]) == DataType.FLOAT && lv is Constant lci)
                    litAs = new FloatConstant(lci.Value);
                Emit(new Binary(PyMCU.IR.BinaryOp.Equal, MemberRead(payload, mi, members), litAs, litCmp));
                Emit(new JumpIfNotZero(litCmp, armLabel));
                Emit(new Label(litSkip));
            }
            if (!singleTagArm)
            {
                Emit(new Jump(nextCaseLabel));
                Emit(new Label(armLabel));
            }

            // The arm narrows when the pattern names exactly one member.
            int singleIdx = (tagIdx.Count + literalAlts.Count == 1)
                ? (tagIdx.Count == 1 ? tagIdx[0] : literalAlts[0].memberIdx) : -1;
            if (singleIdx >= 0)
            {
                if (singleIdx == noneIdx) MarkOptionalNone(key);
                else narrowedOptionals[key] = singleIdx;
            }
            UnionMatchBindCaptures(branch, subj, payload, key, members, singleIdx);

            if (branch.Guard != null)
            {
                Val g = VisitExpression(branch.Guard);
                Emit(new JumpIfZero(g, nextCaseLabel));
            }

            EnterRuntimeBranch(null);
            if (branch.Body != null) VisitBlock((Block)branch.Body);
            LeaveRuntimeBranch();
            armEnds.Add(TakeBranchState());
            Emit(new Jump(endLabel));
            Emit(new Label(nextCaseLabel));
        }

        // Past the match the subject is whatever the surviving paths leave: each
        // arm's end state, plus the pre-match state for the path no arm took. The
        // unguarded wildcard answers every path no earlier arm took, so only a
        // match without one has a fall-through carrying the pre-match state.
        bool wildcardCoversAll = stmt.Branches.Any(b => b.Pattern == null);
        var disagreedStr = JoinBranchStates(armEnds, preMatch, wildcardCoversAll);
        foreach (var k in disagreedStr)
        {
            var candidates = new List<string?>();
            if (preMatch.StrConstantVariables.TryGetValue(k, out var beforeVal))
                candidates.Add(beforeVal);
            foreach (var snap in armEnds)
                if (snap != null && snap.StrConstantVariables.TryGetValue(k, out var bv))
                    candidates.Add(bv);
            MarkMultiStr(k, candidates);
        }
        Emit(new Label(endLabel));
    }

    /// Bind `case T(x)` positional captures and `case ... as name` on a union arm:
    /// the name takes the subject's payload at the narrowed member's width (the
    /// widest read when the arm did not narrow to one member).
    private void UnionMatchBindCaptures(CaseBranch branch, VariableExpr subj, Val payload,
        string key, List<string> members, int singleIdx)
    {
        var pattern = branch.Pattern;
        var capNames = new List<string>();
        if (pattern is CallExpr cp)
            foreach (var arg in cp.Args)
                if (arg is VariableExpr av && av.Name != "_") capNames.Add(av.Name);
        if (!string.IsNullOrEmpty(branch.CaptureName)) capNames.Add(branch.CaptureName);
        foreach (var cn in capNames)
        {
            string qname = QualifyBoundName(cn);
            var dt = singleIdx >= 0 && singleIdx < members.Count
                ? MemberDataType(members[singleIdx]) : GetValType(payload);
            Val src = singleIdx >= 0 ? MemberRead(payload, singleIdx, members) : payload;
            ForgetBindingFactsForKey(qname);
            Emit(new Copy(src, new Variable(qname, dt)));
            variableTypes[qname] = dt;
        }
    }
    /// it against the state of the first iteration is wrong for every iteration after it.
    ///
    /// Deliberately conservative about method calls: any call on an instance drops that
    /// instance's fields, because deciding which fields a method touches means walking the
    /// method (and everything it calls). Losing a fold is a size cost; keeping a stale one is
    /// a wrong number.
    /// </summary>
    private void InvalidateConstantsAssignedIn(Statement body, Expression? condition = null)
    {
        var names = new HashSet<string>();
        var receivers = new HashSet<(string Instance, string Method)>();
        CollectMutatedNames(body, names, receivers);
        CollectCalls(condition, receivers);
        if (names.Count == 0 && receivers.Count == 0) return;

        foreach (var name in names)
        {
            // A name the loop can read ahead of its first write still needs the value it
            // carried in. When that value is a compile-time constant with no runtime
            // storage of its own -- the binding an expansion gives a literal argument --
            // dropping it leaves the read to fail "not defined". Give the name real
            // storage initialized to that constant instead: the same binding a
            // reassigned parameter takes when the caller passes a variable. Names the
            // loop rebinds before any read (the `for` variable) and `const[...]` names
            // are skipped: the first needs no pre-loop value and writing the second is
            // the user's error, not a missing binding.
            bool readsFirst = LoopReadsBeforeWrite(name, body, condition);
            foreach (var key in CandidateKeys(name))
            {
                if (readsFirst && !declaredConstants.Contains(key) && !HasRuntimeBinding(key))
                    MaterializeConstantBinding(key);
                constantVariables.Remove(key);
                strConstantVariables.Remove(key);
                // A loop body is lowered once and runs many times, so what the name held on the
                // first iteration is not what a call inside the loop may hand a callee.
                localConstantValues.Remove(key);
                // `x = None` ahead of the loop then `x = <value>` inside it: the
                // noneValued/narrowed records the entry state carries cannot fold
                // `x is None` in the body -- iteration two holds the payload. A
                // capable name answers the test through its tag byte instead.
                noneValuedNames.Remove(key);
                narrowedOptionals.Remove(key);
                floatConstantVariables.Remove(key);
            }
        }

        // `obj.method()` writes only the fields that method assigns to. Dropping every field
        // of the receiver instead was too much: a Pin's `_bit` is written once in __init__ and
        // read as a compile-time constant forever after, and without it the backend cannot
        // emit the bit access at all ("Bit index must be constant for reading").
        foreach (var (instance, method) in receivers)
        {
            // A pair tagged with "=" is a direct member WRITE, not a call: the field is named
            // outright, so there is nothing to look up in the method.
            // `root.field` names an instance a field holds: its class is the field's declared one
            // and its storage is flattened under the root's key plus the field (`bus_w_phase`).
            int dotAt = instance.IndexOf('.');
            string? heldCls = dotAt > 0
                ? FieldInstanceClass(new MemberAccessExpr(new VariableExpr(instance[..dotAt]), instance[(dotAt + 1)..]))
                : null;
            var written = method.StartsWith("=", StringComparison.Ordinal)
                ? new[] { method[1..] }
                : dotAt > 0
                    ? (heldCls == null ? Array.Empty<string>()
                        : FieldsWrittenBy(ResolveMROMethod(heldCls, method) + "_" + method).ToArray())
                    : FieldsMutatedBy(instance, method).ToArray();
            var instancePrefixes = dotAt > 0
                ? ResolvedKeys(instance[..dotAt]).Select(k => k + "_" + instance[(dotAt + 1)..]).ToList()
                : ResolvedKeys(instance).ToList();

            foreach (var field in written)
                foreach (var prefix in instancePrefixes)
                {
                    constantVariables.Remove(prefix + "_" + field);
                    constantVariables.Remove(prefix + "." + field);
                    strConstantVariables.Remove(prefix + "_" + field);
                    strConstantVariables.Remove(prefix + "." + field);
                    localConstantValues.Remove(prefix + "_" + field);
                    localConstantValues.Remove(prefix + "." + field);
                    // The noneValued/narrowed marks may only go where a tag byte answers
                    // `is None` instead: a union field (a None write plus a scalar write)
                    // carries one, so its marks are as stale as a bare name's across the
                    // back-edge. A field that holds an INSTANCE (`self._font = None` in
                    // __init__, `= BitmapFont(...)` in the method) is not a union member --
                    // instances have no member slot -- so its noneValued record IS the
                    // field's None-ness. Dropping it left `not self._font` unfolded with
                    // no tag to consult, the branch join dropped the field's class
                    // binding, and `self._font.draw_char()` minted a callee nobody emits
                    // (adafruit_framebuf's text() under `while True:`).
                    if (UnionOwnerClass(prefix) is { } writtenFieldCls
                        && IsUnionField(writtenFieldCls, field, out _))
                    {
                        noneValuedNames.Remove(prefix + "_" + field);
                        noneValuedNames.Remove(prefix + "." + field);
                        narrowedOptionals.Remove(prefix + "_" + field);
                        narrowedOptionals.Remove(prefix + "." + field);
                    }
                    // Removing alone lets a later constant write re-track the name: a method
                    // that stores different literals on different paths (DHTBase.measure's
                    // `self.failed = True` on the error arms, `= False` on the success tail)
                    // leaves the LAST write's value folded into every later read, including
                    // reads on the paths the other value took. The name is runtime-mutable
                    // for the rest of the compile, which is what killedConstants records.
                    killedConstants.Add(prefix + "_" + field);
                    killedConstants.Add(prefix + "." + field);
                    // A single-field instance IS its field: the value lives under the
                    // instance's own name, with no `_field` suffix to drop. Left in place,
                    // `self.value = self.value + 1` inside a method's loop folded every later
                    // read -- and the method's `return self.value` -- to the constructor's
                    // value, so a Fader that summed 0..9 returned 3.
                    constantVariables.Remove(prefix);
                    strConstantVariables.Remove(prefix);
                    localConstantValues.Remove(prefix);
                    killedConstants.Add(prefix);
                    DropHeldFieldAliases(prefix + "_" + field);
                }
        }
    }

    /// <summary>
    /// A field reached through a held instance (`gen__recv_seen`, the machine's view of its
    /// receiver's `seen`) is stored under the name the held instance ALIASES (`r_seen`). The
    /// facts about the write have to leave both spellings, or the aliased one keeps folding.
    /// </summary>
    private void DropHeldFieldAliases(string key)
    {
        for (int i = key.IndexOf('_', 1); i > 0; i = key.IndexOf('_', i + 1))
        {
            string head = key[..i];
            if (!variableAliases.ContainsKey(head)) continue;
            string real = FollowAliases(head) + key[i..];
            constantVariables.Remove(real);
            strConstantVariables.Remove(real);
            localConstantValues.Remove(real);
            noneValuedNames.Remove(real);
            narrowedOptionals.Remove(real);
            killedConstants.Add(real);
        }
    }

    /// Whether a bare-name hit in <c>localConstantValues</c> is stale at the current
    /// emission point. The map holds module-global values as a flow fact: a read in the
    /// same module flow (`main`, or an @inline expansion a module-level call pulled in)
    /// sees the last store, which is right. A read inside another function is not ordered
    /// against those stores -- the body can run before or after any of them -- so the hit
    /// is refused there and the name answers at run time (489b650a). Names a function
    /// writes through `global` are never recorded at all, so this only ever declines the
    /// module-reassigned subset.
    /// </summary>
    private bool ForeignFlowRead(string name) =>
        currentFunction is not ("" or "main") && reassignedGlobals.Contains(name);

    /// <summary>
    /// True when <paramref name="key"/> already resolves to runtime storage: a variable, a
    /// mutable global, a live-optional slot, or an alias that reaches one. Only a name with
    /// NONE of those loses every binding when its constant is dropped.
    /// </summary>
    private bool HasRuntimeBinding(string key)
    {
        if (variableTypes.ContainsKey(key) || mutableGlobals.ContainsKey(key)
            || optionalMembersByName.ContainsKey(key)) return true;
        string? cur = key;
        for (int d = 0; d < 10 && cur != null && variableAliases.TryGetValue(cur, out var next); d++)
        {
            cur = next;
            if (cur != null
                && (variableTypes.ContainsKey(cur) || mutableGlobals.ContainsKey(cur)
                    || optionalMembersByName.ContainsKey(cur))) return true;
        }
        return false;
    }

    /// <summary>
    /// True when <paramref name="name"/> can be read before a write to it is guaranteed inside
    /// the loop: the while condition reads it first, or the body reads it on a path a same-level
    /// write does not dominate. Writes nested in an `if`/`try`/inner loop never dominate --
    /// their arm may not run -- so only reads up to the first TOP-LEVEL write count.
    /// </summary>
    private static bool LoopReadsBeforeWrite(string name, Statement body, Expression? condition)
    {
        if (condition != null && ExprReadsName(condition, name)) return true;
        foreach (var s in body is Block b ? b.Statements : new List<Statement> { body })
        {
            if (StatementSubtreeReads(s, name)) return true;
            if (IsDominatingWrite(s, name)) return false;
        }
        return false;
    }

    /// <summary>
    /// Every read of <paramref name="name"/> inside <paramref name="s"/>, nested statements
    /// included -- a read inside an `if` arm still needs the binding on the paths that reach it.
    /// A plain assignment's target is a write, not a read (`x = 1` does not read x), but every
    /// other position reads, including an augmented-assign target (`x += 1` reads x first).
    /// </summary>
    private static bool StatementSubtreeReads(Statement s, string name)
        => TypeInference.WalkStatements(s).Any(inner => StatementOwnExprsRead(inner, name));

    private static bool StatementOwnExprsRead(Statement s, string name) => s switch
    {
        AssignStmt a => ExprReadsName(a.Value, name)
            || (a.Target is not VariableExpr && ExprReadsName(a.Target, name)),
        AugAssignStmt aug => ExprReadsName(aug.Value, name) || ExprReadsName(aug.Target, name),
        AnnAssign an => ExprReadsName(an.Value, name),
        VarDecl vd => ExprReadsName(vd.Init, name),
        TupleUnpackStmt tu => ExprReadsName(tu.Value, name),
        ReturnStmt r => ExprReadsName(r.Value, name),
        ExprStmt es => ExprReadsName(es.Expr, name),
        IfStmt i => ExprReadsName(i.Condition, name)
            || i.ElifBranches.Any(b => ExprReadsName(b.Condition, name)),
        WhileStmt w => ExprReadsName(w.Condition, name),
        ForStmt f => ExprReadsName(f.Iterable, name) || ExprReadsName(f.RangeStart, name)
            || ExprReadsName(f.RangeStop, name) || ExprReadsName(f.RangeStep, name),
        WithStmt wi => ExprReadsName(wi.ContextExpr, name),
        MatchStmt m => ExprReadsName(m.Target, name)
            || m.Branches.Any(br => ExprReadsName(br.Pattern, name) || ExprReadsName(br.Guard, name)),
        AssertStmt a => ExprReadsName(a.Condition, name),
        RaiseStmt r => ExprReadsName(r.MessageExpr, name),
        _ => false,
    };

    /// <summary>A same-level statement that binds <paramref name="name"/> unconditionally:
    /// plain/annotated/declared assignment, tuple unpack, `with ... as`, and the `for` variable
    /// (rebound on every iteration before the body reads it). Augmented assignment reads first,
    /// so it never reaches here -- the read check fires on it earlier.</summary>
    private static bool IsDominatingWrite(Statement s, string name) => s switch
    {
        AssignStmt { Target: VariableExpr { Name: var t } } => t == name,
        AnnAssign a => a.Target == name,
        VarDecl vd => vd.Name == name,
        TupleUnpackStmt tu => tu.Targets.Contains(name),
        WithStmt w => w.AsName == name,
        ForStmt f => f.VarName == name || f.Var2Name == name,
        _ => false,
    };

    private static bool ExprReadsName(Expression? e, string name) => e switch
    {
        null => false,
        VariableExpr v => v.Name == name,
        BinaryExpr b => ExprReadsName(b.Left, name) || ExprReadsName(b.Right, name),
        UnaryExpr u => ExprReadsName(u.Operand, name),
        CallExpr c => ExprReadsName(c.Callee, name) || c.Args.Any(a => ExprReadsName(a, name)),
        KeywordArgExpr k => ExprReadsName(k.Value, name),
        StarArgExpr s => ExprReadsName(s.Value, name),
        DoubleStarArgExpr d => ExprReadsName(d.Value, name),
        MemberAccessExpr m => ExprReadsName(m.Object, name),
        IndexExpr i => ExprReadsName(i.Target, name) || ExprReadsName(i.Index, name),
        SliceExpr s => ExprReadsName(s.Start, name) || ExprReadsName(s.Stop, name)
            || ExprReadsName(s.Step, name),
        TernaryExpr t => ExprReadsName(t.Condition, name) || ExprReadsName(t.TrueVal, name)
            || ExprReadsName(t.FalseVal, name),
        TupleExpr t => t.Elements.Any(x => ExprReadsName(x, name)),
        ListExpr l => l.Elements.Any(x => ExprReadsName(x, name)),
        SetExpr s => s.Elements.Any(x => ExprReadsName(x, name)),
        DictExpr d => d.Entries.Any(kv => ExprReadsName(kv.Key, name) || ExprReadsName(kv.Value, name)),
        FStringExpr f => f.Parts.Any(p => p.IsExpr && ExprReadsName(p.Expr, name)),
        ListCompExpr lc => ExprReadsName(lc.Element, name) || ExprReadsName(lc.Iterable, name)
            || ExprReadsName(lc.Iterable2, name) || ExprReadsName(lc.Filter, name),
        GeneratorExpr g => ExprReadsName(g.Element, name) || ExprReadsName(g.Iterable, name)
            || ExprReadsName(g.Iterable2, name) || ExprReadsName(g.Filter, name),
        WalrusExpr w => ExprReadsName(w.Value, name),
        YieldExpr y => ExprReadsName(y.Value, name),
        AwaitExpr a => ExprReadsName(a.Operand, name),
        LambdaExpr l => ExprReadsName(l.Body, name),
        _ => false,
    };

    /// <summary>
    /// Emit the store that turns a compile-time-only binding into a runtime local holding the
    /// same value, so a loop that rebinds the name keeps answering its earlier reads.
    /// </summary>
    private void MaterializeConstantBinding(string key)
    {
        if (constantVariables.TryGetValue(key, out int iv)
            || localConstantValues.TryGetValue(key, out iv))
        {
            var dt = MaterializedIntType(key, iv, out bool declared);
            // A local, or a parameter written without an annotation, is sized by the value it
            // holds now; a store the loop makes later is checked against that (WidthSeeds).
            if (!declared) dt = InferredSlot(key, dt);
            variableTypes[key] = dt;
            Emit(new Copy(new Constant(iv), new Variable(key, dt)));
            return;
        }
        if (floatConstantVariables.TryGetValue(key, out double fv))
        {
            variableTypes[key] = DataType.FLOAT;
            Emit(new Copy(new FloatConstant(fv), new Variable(key, DataType.FLOAT)));
        }
    }

    /// <summary>
    /// The width a materialized int takes: the parameter's declared type when the binding is an
    /// expansion's (`inline<i>.param`), else the value's own width on the same ladder a literal
    /// assignment applies (InferExprType's IntegerLiteral arm). A blanket INT16 here forced the
    /// slot signed, which dragged `t = t + self.g[y][x]` accumulators to i16 and emitted a
    /// whole second `write_decimal_i16` where main stayed unsigned.
    /// </summary>
    private DataType MaterializedIntType(string key, long value, out bool declared)
    {
        declared = false;
        if (!string.IsNullOrEmpty(currentInlinePrefix)
            && key.StartsWith(currentInlinePrefix, StringComparison.Ordinal)
            && inlineStack.Count > 0
            && inlineStack[^1].CalleeName is { Length: > 0 } callee
            && functionParams.TryGetValue(callee, out var ps)
            && functionParamTypes.TryGetValue(callee, out var pts))
        {
            int idx = ps.IndexOf(key[currentInlinePrefix.Length..]);
            // An unannotated parameter reads as uint8 in that table, which is no declaration:
            // `scroll(-1, 0)` bound delta_y to -1 and a loop that rebinds it stored 255.
            bool written = !functionParamDeclared.TryGetValue(callee, out var decl)
                || idx < 0 || idx >= decl.Count || decl[idx].Length > 0;
            if (idx >= 0 && idx < pts.Count && pts[idx] != DataType.UNKNOWN && written)
            {
                declared = true;
                return pts[idx];
            }
        }
        return value switch
        {
            < short.MinValue => DataType.INT32,
            < sbyte.MinValue => DataType.INT16,
            < 0 => DataType.INT8,
            <= byte.MaxValue => DataType.UINT8,
            <= ushort.MaxValue => DataType.UINT16,
            _ => DataType.UINT32,
        };
    }

    /// <summary>
    /// Every storage name <paramref name="name"/> can stand for: the qualified spellings, plus
    /// whatever it is aliased to. `self` inside an expanded method is an alias for the caller's
    /// instance, and the fields live under the instance's name, not under `self`.
    /// </summary>
    private IEnumerable<string> ResolvedKeys(string name)
    {
        var seen = new HashSet<string>();
        foreach (var key in CandidateKeys(name))
        {
            string? cur = key;
            for (int depth = 0; depth < 10 && cur != null; depth++)
            {
                if (!seen.Add(cur)) break;
                yield return cur;
                if (!variableAliases.TryGetValue(cur, out cur)) break;
            }
        }
    }

    /// <summary>
    /// The fields `<paramref name="instance"/>.<paramref name="method"/>()` can assign to,
    /// following the methods it calls on itself. Empty when the class or the method cannot be
    /// resolved, which leaves the folds in place: this runs to prevent a stale value, and a
    /// method nobody can find writes nothing that this loop will observe.
    /// </summary>
    private IEnumerable<string> FieldsMutatedBy(string instance, string method)
    {
        string? cls = InstanceClassOfName(instance);
        // The method may be inherited: `adafruit_dht_DHT22` has no `temperature`
        // of its own -- it lives under `adafruit_dht_DHTBase_temperature`, and
        // looking it up under the concrete name found nothing and kept the fold.
        return cls == null ? Enumerable.Empty<string>()
                           : FieldsWrittenBy(ResolveMROMethod(cls, method) + "_" + method);
    }

    /// <summary>
    /// The method-name -> AST map <see cref="MethodMutatesField"/> needs to resolve
    /// `self.m()` inside a method of <paramref name="cls"/>: the class's own methods plus
    /// every inherited one, the nearest definition winning. With no map a self-call counts
    /// as writing every field -- `_adjusted_index` calling `self._bytes_per_buffer()`
    /// reported `_buffer_size` mutated, and the loop invalidation dropped a compile-time
    /// field constant it then had to fold (adafruit_ht16k33's scroll/marquee).
    /// </summary>
    private IReadOnlyDictionary<string, FunctionDef> SiblingMethodsOf(string cls)
    {
        var map = new Dictionary<string, FunctionDef>();
        for (string? cur = cls; cur != null;)
        {
            // classBasePrefixes values carry the trailing '_' of a mangled class prefix;
            // OwningClassOf's answer does not. One separator, no more: 'Cls__put' strips to
            // '_put', and two separators would eat the leading underscore of a private name.
            string pfx = cur.EndsWith("_", StringComparison.Ordinal) ? cur : cur + "_";
            foreach (var src in new Dictionary<string, FunctionDef>[] { instanceMethodDefs, methodAstByName })
                foreach (var kv in src)
                    if (kv.Key.StartsWith(pfx, StringComparison.Ordinal))
                        map.TryAdd(kv.Key[pfx.Length..], kv.Value);
            foreach (var kv in inlineFunctions)
                if (kv.Key.StartsWith(pfx, StringComparison.Ordinal) && kv.Value != null)
                    map.TryAdd(kv.Key[pfx.Length..], kv.Value!);
            // The map's values carry the trailing '_' its keys do not, so the next
            // hop must strip it before the lookup -- without that the walk ends at
            // the second class and a deeper ancestor's methods (HT16K33's on a
            // Seg14x4 grandchild) are reported unresolvable, which reads as "this
            // self-call may write anything" and drops every field's fold.
            if (!classBasePrefixes.TryGetValue(
                    cur.EndsWith("_", StringComparison.Ordinal) ? cur[..^1] : cur,
                    out var b) || string.IsNullOrEmpty(b))
                break;
            cur = b;
        }
        return map;
    }

    /// <summary>
    /// True when `<paramref name="callee"/>` (`Class_method`) is fully resolvable AND writes no
    /// field of its receiver, directly or through a method it calls on one of its own fields.
    ///
    /// This exists because <see cref="FieldsWrittenBy"/> returns an empty sequence for BOTH
    /// "writes nothing" and "cannot be resolved". Where that method is used -- invalidating
    /// folds around a loop -- collapsing the two is safe, because an unresolvable method writes
    /// nothing the loop will observe. A caller deciding whether a field may stay constant needs
    /// them apart: reading "unknown" as "writes nothing" there is a silent wrong value.
    ///
    /// So this answers only the question it can answer safely, and returns false for anything
    /// it cannot see through, including a nested call on a field whose class does not resolve.
    /// </summary>
    private bool MethodWritesNoField(string callee)
    {
        string? cls = OwningClassOf(callee);
        if (cls == null || !classFieldLayout.TryGetValue(cls, out var layout)) return false;

        FunctionDef? def = null;
        if (!instanceMethodDefs.TryGetValue(callee, out def)
            && !methodAstByName.TryGetValue(callee, out def)
            && !inlineFunctions.TryGetValue(callee, out def)) return false;
        if (def == null) return false;

        var sibs = SiblingMethodsOf(cls);
        foreach (var (field, type, _) in layout)
        {
            if (MethodMutatesFieldPublic(def, field, sibs)) return false;

            // A call on a field that holds an instance can write through it. Following that
            // is what FieldsWrittenBy does; here it is enough to refuse to answer, because
            // the caller's fallback is the conservative mark it would have made anyway.
            if (NestedMethodsCalledOn(def, field).Any()) return false;

            // The direct spelling of the same reach: `self.<field>.<leaf> = v` writes
            // through the held instance without any call to follow.
            if (classFieldLayout.ContainsKey(type)
                && DirectNestedWritesOn(def, cls, field, type).Any()) return false;
        }

        return true;
    }

    /// <summary>
    /// The fields the method compiled under <paramref name="callee"/> (`Class_method`) can
    /// assign to, following the methods it calls on itself. Empty when the class or the method
    /// cannot be resolved, which leaves the folds in place: this runs to prevent a stale value,
    /// and a method nobody can find writes nothing the caller will observe.
    /// </summary>
    private IEnumerable<string> FieldsWrittenBy(string callee)
    {
        var paths = new List<string>();
        CollectFieldsWrittenBy(callee, "", paths, new HashSet<string>());
        return paths;
    }

    /// <summary>
    /// The same set as <see cref="FieldsWrittenBy"/>, but only the paths that reach THROUGH a
    /// field holding an instance, each with the declared type of the leaf.
    ///
    /// The receiver's own fields are excluded because their caller already handles them off the
    /// class layout; what it cannot handle is `inner_v`, which is not a field name of any class
    /// and so was never given storage. The type comes back because the layout the caller would
    /// look the name up in does not contain it either.
    ///
    /// Only WRITTEN paths, never every nested field: a driver holding a Pin and calling
    /// `self.pin.high()` must keep `_bit` a compile-time constant, which the backend requires
    /// for the mask and is not an optimization to trade away.
    /// </summary>
    private IEnumerable<(string Path, string Type)> NestedFieldsWrittenBy(string callee)
    {
        var typed = new List<(string, string)>();
        CollectNestedFieldsWrittenBy(callee, "", typed, new HashSet<string>());
        return typed;
    }

    private void CollectNestedFieldsWrittenBy(string callee, string prefix,
                                              List<(string, string)> typed, HashSet<string> visiting)
    {
        if (!visiting.Add(callee) || visiting.Count > 8) return;

        string? cls = OwningClassOf(callee);
        if (cls == null || !classFieldLayout.TryGetValue(cls, out var layout)) return;

        FunctionDef? def = null;
        if (!instanceMethodDefs.TryGetValue(callee, out def)
            && !methodAstByName.TryGetValue(callee, out def)
            && !inlineFunctions.TryGetValue(callee, out def)) return;
        if (def == null) return;

        var sibsN = SiblingMethodsOf(cls);
        foreach (var (field, type, _) in layout)
        {
            // Only below the first hop: at prefix "" this is the receiver's own field, which the
            // caller marks off the layout.
            if (prefix.Length > 0 && MethodMutatesFieldPublic(def, field, sibsN))
                typed.Add((prefix + field, type));

            if (!classFieldLayout.ContainsKey(type)) continue;
            foreach (string inner in NestedMethodsCalledOn(def, field))
                CollectNestedFieldsWrittenBy(type + "_" + inner, prefix + field + "_", typed, visiting);

            // A write can reach the nested field with no call in sight: `self.<field>.<leaf>
            // = v` assigns through the held instance directly, and missing it left the leaf
            // registered as the constructor's constant while the method stored into it.
            foreach (var (leaf, leafType) in DirectNestedWritesOn(def, cls, field, type))
                typed.Add((prefix + field + "_" + leaf, leafType));
        }
    }

    /// <summary>
    /// The leaf paths <paramref name="def"/> writes DIRECTLY through the field
    /// <paramref name="field"/> -- `self.&lt;field&gt;.&lt;leaf&gt; = v`, no method call in
    /// sight -- each with the leaf's declared type. <see cref="NestedMethodsCalledOn"/>
    /// covers `self.&lt;field&gt;.&lt;method&gt;()`; the plain assignment is the same
    /// mutation reached without a call, and a class that only ever assigns through its
    /// held instance looked, to every caller of these, like it wrote nothing at all.
    ///
    /// The chain is also accepted rooted at a bare <paramref name="field"/> name, because a
    /// promoted field reads bare inside the method that owns it: a generator machine's
    /// receiver is the field `_recv`, so `_recv.bag.total` in `poll` reaches the same leaf
    /// `self.bag.total` did in the source method.
    /// </summary>
    private IEnumerable<(string LeafPath, string LeafType)> DirectNestedWritesOn(
        FunctionDef def, string cls, string field, string fieldClass)
    {
        foreach (var st in TypeInference.WalkStatements(def.Body.Statements))
        {
            Expression? target = st switch
            {
                AssignStmt a => a.Target,
                AugAssignStmt ag => ag.Target,
                _ => null,
            };
            if (target is not MemberAccessExpr { Object: MemberAccessExpr } tmem) continue;

            // The member chain leading to the object written through; the target's own
            // member completes it: `<root>.<hop...>.<leaf> = v`.
            var chain = new List<string> { tmem.Member };
            Expression? cur = tmem.Object;
            while (cur is MemberAccessExpr hop) { chain.Insert(0, hop.Member); cur = hop.Object; }
            if (cur is not VariableExpr { Name: var root }) continue;

            List<string> leaf;
            if (root == "self")
            {
                // `self.<field>.<leaf>` -- the ordinary spelling.
                if (chain.Count < 2 || chain[0] != field) continue;
                leaf = chain.Skip(1).ToList();
            }
            else if (root == field && chain.Count >= 2
                     && classFieldLayout.TryGetValue(cls, out var ownLay)
                     && ownLay.Any(f => f.Field == field))
            {
                // `<field>.<leaf>` -- the bare spelling a promoted field takes, as in the
                // receiver `_recv` of a generator machine's poll. Requiring the name to be
                // a real field of the callee's class keeps a like-named local or global
                // from claiming the reach.
                leaf = chain;
            }
            else continue;

            // The leaf type, resolved through the layouts under the field's class; a chain
            // that leaves the known layouts yields nothing rather than a guessed type.
            string? type = fieldClass;
            foreach (var seg in leaf)
            {
                if (type == null || !classFieldLayout.TryGetValue(type, out var lay)
                    || lay.FirstOrDefault(f => f.Field == seg).Field == null)
                {
                    type = null;
                    break;
                }
                type = lay.First(f => f.Field == seg).Type;
            }
            if (type != null)
                yield return (string.Join("_", leaf), type);
        }
    }

    /// <summary>
    /// Accumulate into <paramref name="paths"/> the flattened field paths the method writes,
    /// relative to its receiver: `_value` for its own field, `inner__state` for a field of an
    /// instance it holds. A nested instance is reached through a call, so the recursion follows
    /// `self.&lt;field&gt;.&lt;method&gt;()` -- an Outer that only forwards to its Inner still
    /// leaves the Inner's state changed.
    /// </summary>
    private void CollectFieldsWrittenBy(string callee, string prefix, List<string> paths,
                                        HashSet<string> visiting)
    {
        if (!visiting.Add(callee) || visiting.Count > 8) return;

        string? cls = OwningClassOf(callee);
        if (cls == null || !classFieldLayout.TryGetValue(cls, out var layout)) return;

        FunctionDef? def = null;
        if (!instanceMethodDefs.TryGetValue(callee, out def)
            && !methodAstByName.TryGetValue(callee, out def)
            && !inlineFunctions.TryGetValue(callee, out def)) return;
        if (def == null) return;

        var sibsW = SiblingMethodsOf(cls);
        foreach (var (field, type, _) in layout)
        {
            if (MethodMutatesFieldPublic(def, field, sibsW)) paths.Add(prefix + field);

            // `self.<field>.<method>()` where <field> holds an instance: what that method
            // writes lives under the flattened `<field>_<its field>` name.
            if (!classFieldLayout.ContainsKey(type)) continue;
            foreach (string inner in NestedMethodsCalledOn(def, field))
                CollectFieldsWrittenBy(type + "_" + inner, prefix + field + "_", paths, visiting);

            // `self.<field>.<inner> = v`: a write straight into the held instance, no method
            // between. A generator method is lowered this way -- its machine keeps the method's
            // `self` as `_recv`, so `self.seen = ...` becomes `self._recv.seen = ...`.
            foreach (var (leaf, _) in DirectNestedWritesOn(def, cls, field, type))
                paths.Add(prefix + field + "_" + leaf);
        }
    }

    /// <summary>The methods `<paramref name="method"/>` calls on `self.<paramref name="field"/>`.</summary>
    private static IEnumerable<string> NestedMethodsCalledOn(FunctionDef method, string field)
    {
        var found = new HashSet<string>();
        void E(Expression? e)
        {
            switch (e)
            {
                case null: return;
                case CallExpr { Callee: MemberAccessExpr { Object: MemberAccessExpr
                        { Object: VariableExpr { Name: "self" }, Member: var f } } m } c when f == field:
                    found.Add(m.Member);
                    foreach (var a in c.Args) E(a);
                    return;
                case CallExpr c2: E(c2.Callee); foreach (var a in c2.Args) E(a); return;
                case MemberAccessExpr ma: E(ma.Object); return;
                case BinaryExpr b: E(b.Left); E(b.Right); return;
                case UnaryExpr u: E(u.Operand); return;
                case KeywordArgExpr kw: E(kw.Value); return;
                case IndexExpr ix: E(ix.Target); E(ix.Index); return;
                case TernaryExpr t: E(t.Condition); E(t.TrueVal); E(t.FalseVal); return;
                case TupleExpr tu: foreach (var el in tu.Elements) E(el); return;
                case ListExpr le: foreach (var el in le.Elements) E(el); return;
            }
        }
        void S(Statement st)
        {
            switch (st)
            {
                case AssignStmt a: E(a.Value); return;
                case AugAssignStmt aug: E(aug.Value); return;
                case AnnAssign an: E(an.Value); return;
                case VarDecl vd: E(vd.Init); return;
                case ExprStmt es: E(es.Expr); return;
                case ReturnStmt r: E(r.Value); return;
                case IfStmt i:
                    E(i.Condition);
                    foreach (var (c, _) in i.ElifBranches) E(c);
                    return;
                case WhileStmt w: E(w.Condition); return;
                // The old recursion skipped the for-iterable and every match arm's
                // target/pattern/guard -- calls inside them were invisible.
                case ForStmt f: E(f.Iterable); return;
                case WithStmt wi: E(wi.ContextExpr); return;
                case MatchStmt m:
                    E(m.Target);
                    foreach (var br in m.Branches)
                    {
                        E(br.Pattern);
                        if (br.Guard != null) E(br.Guard);
                    }
                    return;
            }
        }
        foreach (var st in TypeInference.WalkStatements(method.Body)) S(st);
        return found;
    }

    /// <summary>The class a `Class_method` symbol belongs to, or null when there is no such class.</summary>
    private string? OwningClassOf(string callee)
    {
        int cut = callee.LastIndexOf('_');
        while (cut > 0)
        {
            string cls = callee.Substring(0, cut);
            if (classFieldLayout.ContainsKey(cls)) return cls;
            cut = callee.LastIndexOf('_', cut - 1);
        }
        return null;
    }

    private IEnumerable<string> CandidateKeys(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)) yield return currentInlinePrefix + name;
        if (!string.IsNullOrEmpty(currentFunction)) yield return currentFunction + "." + name;
        if (!string.IsNullOrEmpty(currentModulePrefix)) yield return currentModulePrefix + name;
        yield return name;
    }

    /// <summary>
    /// Names a statement can write: assignment targets (plain, member and subscript), loop
    /// variables, and the receiver of any method call.
    /// </summary>
    private static void CollectMutatedNames(Statement? st, HashSet<string> names, HashSet<(string, string)> receivers)
    {
        foreach (var s in TypeInference.WalkStatements(st))
        {
            switch (s)
            {
                case AssignStmt a: CollectTarget(a.Target, names, receivers); CollectCalls(a.Value, receivers); break;
                case AugAssignStmt aug: CollectTarget(aug.Target, names, receivers); CollectCalls(aug.Value, receivers); break;
                case AnnAssign an: names.Add(an.Target); CollectCalls(an.Value, receivers); break;
                case VarDecl vd: names.Add(vd.Name); CollectCalls(vd.Init, receivers); break;
                case TupleUnpackStmt tu: foreach (var t in tu.Targets) names.Add(t); CollectCalls(tu.Value, receivers); break;
                case ExprStmt es: CollectCalls(es.Expr, receivers); break;
                case ReturnStmt r: CollectCalls(r.Value, receivers); break;
                case ForStmt f:
                    names.Add(f.VarName);
                    if (!string.IsNullOrEmpty(f.Var2Name)) names.Add(f.Var2Name);
                    // A call in the iterable or the range bounds runs too.
                    CollectCalls(f.Iterable, receivers);
                    CollectCalls(f.RangeStart, receivers);
                    CollectCalls(f.RangeStop, receivers);
                    CollectCalls(f.RangeStep, receivers);
                    break;
                case WhileStmt w: CollectCalls(w.Condition, receivers); break;
                case IfStmt i:
                    CollectCalls(i.Condition, receivers);
                    foreach (var (cond, _) in i.ElifBranches) CollectCalls(cond, receivers);
                    break;
                case WithStmt wi:
                    if (!string.IsNullOrEmpty(wi.AsName)) names.Add(wi.AsName);
                    CollectCalls(wi.ContextExpr, receivers);
                    break;
                case MatchStmt m:
                    CollectCalls(m.Target, receivers);
                    foreach (var br in m.Branches)
                    {
                        if (!string.IsNullOrEmpty(br.CaptureName)) names.Add(br.CaptureName);
                        CollectCalls(br.Pattern, receivers);
                        CollectCalls(br.Guard, receivers);
                    }
                    break;
            }
        }
    }

    private static void CollectTarget(Expression target, HashSet<string> names, HashSet<(string, string)> receivers)
    {
        switch (target)
        {
            case VariableExpr v: names.Add(v.Name); return;
            case MemberAccessExpr { Object: VariableExpr obj } m:
                names.Add(obj.Name + "_" + m.Member);
                names.Add(obj.Name + "." + m.Member);
                // The receiver may be an alias: inside a state machine's poll() the body
                // writes `self.total`, and the storage is named after the instance the caller
                // bound. Recording the pair lets the caller resolve `self` before building
                // the key, which the flattened names above cannot do on their own.
                receivers.Add((obj.Name, "=" + m.Member));
                return;
            case IndexExpr { Target: VariableExpr arr }: names.Add(arr.Name); return;
            default: return;
        }
    }

    /// <summary>The receivers of method calls inside an expression: each may write its fields.</summary>
    private static void CollectCalls(Expression? e, HashSet<(string, string)> receivers)
    {
        switch (e)
        {
            case null: return;
            case CallExpr c:
                if (c.Callee is MemberAccessExpr { Object: VariableExpr recv } rm)
                    receivers.Add((recv.Name, rm.Member));
                // `self.w.read()`: the receiver is an instance a field holds, named by the pair.
                else if (c.Callee is MemberAccessExpr { Object: MemberAccessExpr { Object: VariableExpr fieldRoot } fieldRecv } fm)
                    receivers.Add((fieldRoot.Name + "." + fieldRecv.Member, fm.Member));
                CollectCalls(c.Callee, receivers);
                foreach (var a in c.Args) CollectCalls(a, receivers);
                return;
            case BinaryExpr b: CollectCalls(b.Left, receivers); CollectCalls(b.Right, receivers); return;
            case UnaryExpr u: CollectCalls(u.Operand, receivers); return;
            case MemberAccessExpr m:
                // `obj.member` with no call parens can still invoke a property or
                // zero-arg method (adafruit_dht's `dht.temperature` runs measure(),
                // which writes `self._last_called`). Treat it like the call it lowers
                // to; a member that is a plain field resolves to no method and
                // invalidates nothing downstream.
                if (m.Object is VariableExpr mRecv) receivers.Add((mRecv.Name, m.Member));
                CollectCalls(m.Object, receivers);
                return;
            case IndexExpr ix: CollectCalls(ix.Target, receivers); CollectCalls(ix.Index, receivers); return;
            case TernaryExpr t:
                CollectCalls(t.Condition, receivers);
                CollectCalls(t.TrueVal, receivers);
                CollectCalls(t.FalseVal, receivers);
                return;
            case FStringExpr fs:
                foreach (var p in fs.Parts) CollectCalls(p.Expr, receivers);
                return;
            case ListExpr l: foreach (var x in l.Elements) CollectCalls(x, receivers); return;
            case TupleExpr tp: foreach (var x in tp.Elements) CollectCalls(x, receivers); return;
            case KeywordArgExpr k: CollectCalls(k.Value, receivers); return;
            default: return;
        }
    }

    private void VisitWhile(WhileStmt stmt)
    {
        if (LowerInstanceTruthiness(stmt.Condition) is var loweredWhileCond
            && !ReferenceEquals(loweredWhileCond, stmt.Condition))
        {
            VisitWhile(new WhileStmt(loweredWhileCond, stmt.Body) { Line = stmt.Line });
            return;
        }

        PreRegisterLoopCarriedBufferOptionalTargets(stmt.Body);
        string startLabel = MakeLabel();
        string endLabel = MakeLabel();
        loopStack.Add(new LoopLabels { ContinueLabel = startLabel, BreakLabel = endLabel,
                                       FinallyDepth = finallyStack.Count });

        // The condition and the body are emitted ONCE but run many times, so nothing either
        // of them can change may be folded from the value it happens to hold on the way in.
        // Without this a counter method expanded in a loop folded its own field
        // (`self.n = self.n + 1` became `n = 1`, and the loop printed 1, 1, 1); doing it after
        // the condition instead left `while c.bump() < 4:` folded to the first value it
        // returned, so the comparison vanished and the loop never ended.
        var strBeforeLoop = new Dictionary<string, string?>(strConstantVariables);
        var loopSnap = TakeBranchState();
        InvalidateConstantsAssignedIn(stmt.Body, stmt.Condition);

        Emit(new Label(startLabel));

        int whileOpt = EmitOptimizedConditionalJump(stmt.Condition, endLabel, false);
        if (whileOpt == -1)
        {
            // The body never runs: the invalidation above dropped bindings for writes
            // that provably do not happen, so the pre-loop state stands untouched.
            Emit(new Label(endLabel));
            loopStack.RemoveAt(loopStack.Count - 1);
            RestoreBranchState(loopSnap);
            return;
        }

        bool isRuntimeLoop = whileOpt == 1;
        bool bodyDead = false;

        if (whileOpt == 0)
        {
            Val condVal = VisitExpression(stmt.Condition);
            if (condVal is Constant c)
            {
                if (c.Value == 0)
                {
                    Emit(new Jump(endLabel));
                    bodyDead = true;
                }
            }
            else
            {
                Emit(new JumpIfZero(condVal, endLabel));
                isRuntimeLoop = true;
            }
        }

        // Inside an @inline expansion, a loop whose exit the compiler cannot predict makes
        // everything after it conditional on run-time data. `raise` uses that: the abort rule
        // in VisitRaise must not treat the "not found" arm of a search loop as an
        // unconditional raise (FixedDict's `while ...: probe` followed by `raise KeyError`).
        if (inlineStack.Count > 0) inlineStack[^1].SawDynamicLoop = true;

        // RFC 0009: the condition's narrowing holds inside the body (`while r is not
        // None:` narrows r there). Past the loop nothing the condition proved survives:
        // the exit joins the body's end state with loopSnap -- taken before the
        // effect -- so a name stays narrowed only where both agree, and a name the
        // body rewrote dropped its narrowing on the way. Tag slots gained inside DO
        // persist -- the byte exists whichever path ran -- and the slot map's
        // union-join in JoinBranchStates is what keeps them.
        ApplyOptionalCondEffect(stmt.Condition, true);
        if (isRuntimeLoop) EnterRuntimeBranch(null);
        VisitStatement(stmt.Body);
        if (isRuntimeLoop) LeaveRuntimeBranch();
        Emit(new Jump(startLabel));
        Emit(new Label(endLabel));
        loopStack.RemoveAt(loopStack.Count - 1);

        if (bodyDead)
        {
            // A body lowered under a condition that folded to false still wrote its
            // maps; none of those writes run, so the state after the loop is the one
            // it entered with.
            RestoreBranchState(loopSnap);
            return;
        }

        // The exit merges "the body ran at least once" with "it never ran": a name
        // survives only where the body's end state and the pre-loop state agree. A
        // str the body rebound holds either text at the exit -- folding the body's
        // value made a loop that never ran print the text from inside it.
        JoinLoopState(loopSnap, TakeBranchState(), strBeforeLoop);
    }

    private void VisitBreak(BreakStmt stmt)
    {
        if (loopStack.Count == 0) throw UserError("Break statement outside of loop", stmt);
        var loop = Enumerable.Last<LoopLabels>(loopStack);

        // `for/while ... else`: this break exits the loop whose else clause must NOT run, so
        // clear the flag the desugared test reads (Parser.AttachLoopElse). The flag then stops
        // being a compile-time constant -- it was folded to 1 by the initialiser emitted before
        // the loop, and leaving that in place would fold the trailing test to "always taken"
        // and run the else body on the broken-out path, which is the bug this lowering exists
        // to avoid. A break that is never emitted (its branch folded away) can never run, so
        // leaving the constant alone in that case is right.
        if (stmt.LoopElseFlag.Length > 0)
        {
            VisitStatement(new AssignStmt(new VariableExpr(stmt.LoopElseFlag), new IntegerLiteral(0)));
            foreach (var key in new[]
                     {
                         stmt.LoopElseFlag,
                         currentInlinePrefix + stmt.LoopElseFlag,
                         currentFunction + "." + stmt.LoopElseFlag,
                         currentModulePrefix + stmt.LoopElseFlag,
                     })
            {
                constantVariables.Remove(key);
                // FoldedOperand answers `if flag == 1` from localConstantValues too --
                // and a branch join restores the pre-branch snapshot, so a plain
                // Remove there resurrects the folded 1 the clear just erased. The
                // kill survives every restore and the join filters both maps on it.
                localConstantValues.Remove(key);
                killedConstants.Add(key);
            }
        }

        EmitPendingFinally(loop.FinallyDepth);   // run finallys between this break and the loop
        Emit(new Jump(loop.BreakLabel));
    }

    private void VisitContinue(ContinueStmt stmt)
    {
        if (loopStack.Count == 0) throw UserError("Continue statement outside of loop", stmt);
        var loop = Enumerable.Last<LoopLabels>(loopStack);
        EmitPendingFinally(loop.FinallyDepth);   // run finallys between this continue and the loop
        Emit(new Jump(loop.ContinueLabel));
    }

    /// The file the CALL SITE is written in, to pair with `currentStmtLine`.
    ///
    /// Frame ZERO of the inline stack, not the innermost. `currentStmtLine` is only updated at
    /// `inlineDepth == 0`, so the line belongs to the statement in the function being lowered
    /// at depth 0, and the file that pairs with it is that function's. Reading the innermost
    /// frame instead names the driver that expanded the last helper: measured, `Servo("PZ9")`
    /// written in the entry file reported the servo package's `__init__.py` line 5, which is a
    /// licence comment.
    ///
    /// Null means the entry file, and here that is a statement rather than a fallback: the
    /// caller is the entry file exactly when frame zero recorded no path of its own.
    private string? CallSiteSourcePath()
    {
        string path = inlineStack.Count > 0 ? inlineStack[0].CallerSourcePath : currentSourcePath;
        return string.IsNullOrEmpty(path) ? null : path;
    }

    private void VisitRaise(RaiseStmt stmt)
    {
        string resolvedMessage = stmt.Message;
        Expression? dynamicMessage = stmt.MessageExpr;
        if (!string.IsNullOrEmpty(stmt.MessageName))
        {
            string qualified = string.IsNullOrEmpty(currentFunction)
                ? stmt.MessageName
                : currentFunction + "." + stmt.MessageName;
            string? named = ResolveStrConstant(qualified) ?? ResolveStrConstant(stmt.MessageName);
            if (named != null)
                resolvedMessage = named;
            else if (stmt.ErrorType == "CompileError")
                throw UserError(
                    $"raise {stmt.ErrorType}({stmt.MessageName}): '{stmt.MessageName}' is not a " +
                    "string constant known at compile time. The message must be one or more " +
                    "string literals, or the name of a module-level constant declared as " +
                    $"`{stmt.MessageName}: str = \"...\"`", stmt);
            else
                dynamicMessage ??= new VariableExpr(stmt.MessageName) { Line = stmt.Line };
        }

        // An integer argument (`raise OSError(5)`, `raise OSError(errno.ETIMEDOUT)`,
        // `raise OSError(code)` where code is a runtime int) is not a message: it is the
        // word e.errno and e.args[0] read. Classified before the fold, which would
        // otherwise spell the number into string text and lose the distinction.
        // An integer argument is classified against the raise's OWN recorded scope, so
        // the answer here and the one a handler's e.errno check derives from the same
        // site agree -- in particular inside an @inline expansion, where currentFunction
        // names the caller but the site names the callee the raise is written in.
        RaisedSite? ownSite = stmt.ErrorType == "CompileError" ? null
            : raisedSites.FirstOrDefault(s => ReferenceEquals(s.Stmt, stmt));
        int intArgConst = 0;
        bool intArgIsConst = false;
        bool intArg = dynamicMessage != null && stmt.ErrorType != "CompileError"
            && IsStaticallyIntExpr(dynamicMessage,
                ownSite?.ModulePrefix ?? currentModulePrefix ?? "",
                ownSite?.FnFullName
                    ?? (inlineStack.Count > 0 && inlineStack[^1].CalleeName.Length > 0
                        ? inlineStack[^1].CalleeName : currentFunction),
                ownSite?.FnDef, stmt,
                out intArgConst, out intArgIsConst);

        if (!intArg && dynamicMessage != null && stmt.ErrorType != "CompileError"
            && TryFoldRaiseMessageToString(dynamicMessage, out string folded))
        {
            resolvedMessage = folded;
            dynamicMessage = null;
        }

        if (stmt.ErrorType == "CompileError")
        {
            string msg = resolvedMessage.Length > 0 ? resolvedMessage : "CompileError";
            // Only branches opened INSIDE the current inline expansion make the raise
            // conditional: a `raise` at the top of an @inline body must abort even when
            // the user wrapped the CALL in a while/if (the expansion is reachable
            // whenever the call is). Compare against the depth at expansion entry.
            int baseDepth = inlineStack.Count > 0 ? inlineStack[^1].EntryBranchDepth : 0;
            if (_runtimeBranchDepth <= baseDepth)
            {
                // Statically unconditional: the raise is reachable without any runtime
                // guard. Abort compilation immediately — this is the intended ZCA path.
                // Inside an @inline expansion the raise's own line belongs to the library,
                // while the diagnostic is printed against the file being compiled -- so a
                // library line number lands on an unrelated line of the user's program, or
                // past its end (machine.py:115 reported against an 8-line sketch).
                // currentStmtLine stays frozen at the call site during an expansion, which
                // is the line whoever reads the error can actually act on.
                // When the refusal is about an argument whose position is known, that is what
                // the caret belongs on: the reader has to change that value, and inside a six
                // pin constructor "one of these is wrong" is not enough to act on. Otherwise
                // the call site's line, unlocated, as before.
                //
                // Both of these name the caller's FILE alongside the caller's line, and both
                // declare the choice. Leaving the file to the fallback meant "the entry file",
                // which is the caller only when the caller happens to be the entry file: with
                // the call written in a middle module, `Servo("PZ9")` on mid.py:5 reported
                // main.py:5, a line that mentions no pin in a file that contains none.
                // Issue #230.
                if (blamedArgument.Count > 0)
                {
                    var at = blamedArgument[^1];
                    throw new ArchitectureError(msg, at.Line > 0 ? at.Line : stmt.Line,
                                                at.Column, at.Length > 0 ? at.Length : 1)
                        { File = CallSiteSourcePath(), LocationIsFinal = true };
                }
                int raiseLine = inlineDepth > 0 && currentStmtLine > 0 ? currentStmtLine : stmt.Line;
                throw new ArchitectureError(msg, raiseLine, 0)
                    { File = CallSiteSourcePath(), LocationIsFinal = true };
            }

            // Inside a runtime-conditional branch: the const-propagation chain failed to
            // fold the guard to a compile-time value (e.g. mode: uint8 instead of
            // const[uint8]). Aborting would be a false positive — the raise might never
            // execute at runtime.
            // CompileError must NEVER mutate into a runtime instruction; it is a
            // compile-time-only concept. Emit nothing and warn the developer.
            //
            // The advice NAMES THE VALUE the compiler could not decide (#330). It used to say
            // "declare the guarding parameter as const[...]" unconditionally, which for the
            // shape that produced this issue told the reader to do what the program had
            // already done: both parameters were `const`, and what was undecided was the
            // comparison, not the declaration. A reader cannot tell a false warning from a
            // real one when the advice is the same sentence either way.
            _undecidedByBranchDepth.TryGetValue(_runtimeBranchDepth, out string? undecided);
            string advice = undecided != null
                ? $"`{undecided}` is not known at compile time here, so the branch could not be "
                  + "pruned. A guard is decided only when every value in its condition is fixed "
                  + "at compile time: a literal, a parameter declared `const` and passed a "
                  + "literal at every call site, a chip fact such as `__CHIP__`, or an `@inline` "
                  + "call over those."
                : "The branch could not be pruned, so the guard was not checked. A guard is "
                  + "decided only when every value in its condition is fixed at compile time: a "
                  + "literal, a parameter declared `const` and passed a literal at every call "
                  + "site, a chip fact such as `__CHIP__`, or an `@inline` call over those.";
            PyMCU.Common.Diagnostic.Warning(line: stmt.Line, code: "guard-unverified", text:
                $"CompileError guard could not be verified at compile time " +
                $"(line {stmt.Line}): {msg}. " + advice);
            return;
        }

        // A runtime exception raised at a point the expansion always reaches has no handler and
        // no diagnostic, so it aborts compilation. `SawDynamicLoop` is what keeps that rule off
        // the shape it does not mean: a lookup that probes a table and raises when the search
        // runs out reaches its raise only for data the compiler cannot see.
        //
        // `handlerCodeStack` is the other exclusion, for the same reason: a `raise` inside an
        // `except` body is a re-raise to the NEXT handler up, and it is reached only when the
        // try body actually raised -- a run-time condition the compiler does not decide.
        // Lowering it as an abort made `try: x = s.index(v) except ValueError: raise
        // ValueError(...)` fail the build on a string the try always resolves
        // (adafruit_pixelbuf.parse_byteorder).
        if (!string.IsNullOrEmpty(stmt.ErrorType) && inlineStack.Count > 0 &&
            tryCatchStack.Count == 0 && handlerCodeStack.Count == 0 &&
            !inlineStack[^1].SawDynamicLoop &&
            !inlineStack[^1].SawConditionalExit &&
            _runtimeBranchDepth <= inlineStack[^1].EntryBranchDepth)
        {
            string reason = resolvedMessage.Length > 0 ? resolvedMessage : stmt.ErrorType;
            int line = currentStmtLine > 0 ? currentStmtLine : stmt.Line;

            // Deliberately unlocated, and deliberately NOT `stmt`.
            //
            // This fires while an @inline callee is being expanded, so `stmt` is the callee's
            // `raise` and `currentStmtLine` is the CALLER's call site. The call site is the
            // right place: the reader wrote `probe(3)` and that is the line they can change;
            // the `raise` inside the library is not theirs to edit. Measured with the callee in
            // another module, it reports the caller's file and line.
            //
            // Passing `stmt` would move the report onto the callee's raise and take its line
            // while the file comes from whichever module is being lowered -- the two halves of
            // a location arriving from different places, which is the failure this issue
            // exists to remove. So the node is in hand and is not passed, on purpose. Pinned by
            // test_a_raise_inside_an_inlined_callee_reports_the_call_site.
            //
            // The FILE is named, and the choice is declared. Leaving it null used to mean the
            // entry file by omission, and that is the caller only when the caller happens to be
            // the entry file: with the call written in a middle module, `Servo("PZ9")` on
            // mid.py:5 was reported as main.py:5, a line that mentions no pin in a file that
            // contains none. `LocationIsFinal` is what keeps the stamp in `Generate` off it,
            // since the exception class cannot tell this raise from a compiler-generated one.
            // Issue #230.
            throw new ArchitectureError($"{stmt.ErrorType}: {reason}", line, 0)
                { File = CallSiteSourcePath(), LocationIsFinal = true };
        }

        if (inlineStack.Count > 0 && _runtimeBranchDepth > inlineStack[^1].EntryBranchDepth)
            inlineStack[^1].SawConditionalExit = true;

        // A bare `raise` (no type) re-raises the exception currently being handled. Re-signal from
        // the handler's saved code variable (SignalError reloads R22 from it), so it is correct even
        // if the handler clobbered R22. Outside a handler (no saved code) fall back to keeping R22.
        // `raise e` naming the exception this handler bound (`except X as e`) is the
        // same re-raise in CPython's spelling: no exception object exists here, but
        // the code and message word it stands for are exactly what a bare `raise`
        // re-signals -- so take the bare-raise path for it.
        bool reraisesBound = false;
        (string CodeVar, string ExnType, string? Snap) reraiseBinding = default;
        Val code;
        if (stmt.ErrorType.Length > 0
            && TryGetExceptionBinding(stmt.ErrorType, out reraiseBinding))
        {
            code = new Variable(reraiseBinding.CodeVar, DataType.UINT8);
            reraisesBound = true;
        }
        else if (stmt.ErrorType.Length > 0)
            code = ResolveBinding(stmt.ErrorType);
        else if (handlerCodeStack.Count > 0)
            code = new Variable(handlerCodeStack[^1], DataType.UINT8);
        else
            // No enclosing handler in the unit being lowered: a bare `raise` can only
            // re-signal the stale shared record left by whoever handled last, which
            // printed the wrong exception rather than refusing. A helper that
            // re-raises the exception being handled has to expand into the handler's
            // scope -- that is what `@inline` is for.
            throw UserError(
                "bare `raise` with no enclosing except handler: PyMCU re-raises through "
                + "a snapshot the handler reserves, which a separately compiled function "
                + "cannot see; mark the helper @inline so the raise expands at the call "
                + "site", stmt);

        // The message, alongside the code. A string literal is one store of the flash address
        // of the interned text (#369). A non-literal (f-string, concatenation, call) stores
        // each runtime piece into the exception-args record and a raise-site id; print(e)
        // dispatches on the id and replays that site's print sequence (#435).
        //
        // A bare re-raise writes nothing: the word still holds the message of the exception
        // being handled, which is the one being re-raised. `raise e` on the bound name is
        // the same re-raise, so it writes nothing either.
        bool writesMessage = !string.IsNullOrEmpty(stmt.ErrorType) && !reraisesBound;
        // RFC 0014 family 7: a `raise E(...)` that lowers is the fact the driver used
        // to regex the source for. Reported here -- after the re-raise cases are
        // excluded, whether or not the message machinery is on, and from whatever
        // file the raise lives in: a raise inside an installed library lowers to
        // the same report machinery and must not lose its message.
        //
        // The report is deferred, not emitted now: every non-inline def in an
        // imported module is queued for lowering, so a raise in a function nothing
        // calls still passes this point, and the token would stage console writers
        // for a message no reachable raise can deliver. The enclosing function's IR
        // name is recorded instead; GenerateCore emits once reachability is known.
        if (writesMessage && stmt.HasArgument)
        {
            if (string.IsNullOrEmpty(currentFunction))
                Logger.NeedsExnmsg();
            else
                raiseMessageFunctions.Add(currentFunction);
        }
        bool dynamicStored = false;
        // The adapter of a native module reads one NUL-terminated string out of the kernel and
        // builds the host-side exception from it. A message assembled at run time (an f-string,
        // a concatenation, a call) or an integer argument (`raise OSError(5)`) has no such
        // string, so it cannot cross; refuse it where it is written instead of dropping it.
        if (LibraryMode && writesMessage && (intArg || dynamicMessage != null))
            throw UserError(
                "a raise in a native module carries its message to CircuitPython as one fixed "
                + "string: use a string literal here (`raise ValueError(\"bad length\")`), not "
                + (intArg ? "an integer or errno argument." : "a value computed at run time."),
                stmt);
        if (intArg && programRecordsRaiseMessages && writesMessage)
        {
            // `raise E(n)` with an integer argument: the int lands in the exception arg
            // word (what e.errno and e.args[0] read) and the site carries a piece that
            // knows how to print it -- `[Errno n] NAME` for OSError, the bare number for
            // every other type.
            EmitIntRaiseArg(dynamicMessage!, stmt, intArgConst, intArgIsConst, code);
            dynamicStored = true;
        }
        else if (!intArg && dynamicMessage != null && programRecordsRaiseMessages && writesMessage)
        {
            EmitDynamicRaiseMessage(dynamicMessage, stmt);
            dynamicStored = true;
        }
        else if (programHasDynamicRaiseMessage && writesMessage)
        {
            // A literal raise in a program that also has a deferred-print raise must clear
            // the site id, or print(e) would replay the previous raise's pieces.
            DeclareExceptionSiteVar();
            Emit(new Copy(new Constant(0), new Variable(ExceptionSiteVar, DataType.UINT8)));
        }

        // `E("")` was given an argument, so its args is ('',) and e.args[0] is '' -- not the
        // IndexError of a bare `E()`. It stores the address of an empty string, which is
        // non-zero, where `E()` stores zero.
        bool emptyArgument = stmt.HasArgument && string.IsNullOrEmpty(resolvedMessage)
            && dynamicMessage == null;
        if (programRecordsRaiseMessages && writesMessage
            && (!string.IsNullOrEmpty(resolvedMessage) || emptyArgument) && !dynamicStored)
        {
            DeclareExceptionMessageVar();
            Emit(new Copy(new FlashStrAddr(InternStringAsFlash(resolvedMessage!)),
                          new Variable(ExceptionMessageVar, DataTypeExtensions.PointerType())));
            NoteRaiseMessageStore();
        }
        else if (programRecordsRaiseMessages && programReportsRaiseMessage
                 && writesMessage
                 && string.IsNullOrEmpty(resolvedMessage) && dynamicMessage == null)
        {
            // A typed raise with no message must not leave the previous raise's message
            // behind: the unhandled report would print `E:<Type>: <stale>` for an
            // exception that said nothing.
            DeclareExceptionMessageVar();
            Emit(new Copy(new Constant(0), new Variable(ExceptionMessageVar, DataTypeExtensions.PointerType())));
        }

        // A re-raise (bare `raise`, or `raise e` on the bound name) writes no record of
        // its own: what propagates must be the record of the exception being re-raised,
        // restored from this handler's snapshot -- a nested handled raise under it has
        // already overwritten the shared words. A bare `raise` outside any handler
        // re-signals the in-flight error, whose record is still the live one.
        string? restorePrefix = null;
        if (!writesMessage)
        {
            restorePrefix = reraisesBound ? reraiseBinding.Snap
                : handlerSnapStack.Count > 0 ? handlerSnapStack[^1] : null;
        }

        EmitRaiseUnwind(code, unhandledInMain: true, restorePrefix);
    }

    private void VisitTry(TryStmt stmt)
    {
        // T-flag propagation model (replaces SJLJ setjmp/longjmp):
        //
        //   - Each CALL in the try body is followed by BranchOnError(catchDispatch)
        //     which emits BRTS on AVR — fires only when the callee set T=1 (SignalError).
        //   - Non-CanFail callees clear T via CLT before RET (injected by the backend for
        //     CanFail functions) or leave T=0 (they never touch T unless they signal error).
        //   - At catchDispatch, R22 holds the error code loaded by SignalError; the
        //     dispatch compares R22 against each handler's expected exception code.
        //
        // This replaces the 22-byte jmpbuf + _setjmp/_longjmp overhead with a single
        // BRTS per call site — zero cost on the happy path.

        bool hasFinally = stmt.Finally != null && stmt.Finally.Count > 0;
        string catchDispatch = MakeLabel();
        string afterLabel    = MakeLabel();

        // The error code lives in the error register (R22 on AVR) when BranchOnError
        // fires.  We use the sentinel Variable("__exn_r22_capture") as a read-only alias
        // for that register: the backend compiles LoadIntoReg("__exn_r22_capture", "R24")
        // as MOV R24, R22, with zero SRAM overhead.
        //
        // The code is saved to a stable per-try variable at the dispatcher (below) so it survives
        // handler body code — which may clobber R22 — for a bare `raise` and the dispatch compares.
        int tryExnId = exnCodeId++;
        string exnCodeVar = "__exn_code_" + tryExnId;
        variableTypes[exnCodeVar] = DataType.UINT8;   // so the allocator gives it a home
        Val exnCode = new Variable(exnCodeVar, DataType.UINT8);

        // A snapshot of the delivered record is taken at each handler's entry when the
        // handler can still observe it after the globals move on: a bound `except ... as e`
        // name answers reads from it, and a re-raise inside the handler propagates it
        // rather than whatever a nested handled raise last stored. It cannot run at the
        // dispatcher itself: the copies the marker expands to are free to clobber R22,
        // which the dispatch compares and the no-match re-signal still read. On the
        // matched path the compares have already consumed it, and the delivered record
        // is untouched -- only a handler body writes it.
        //
        // The prefix exists whenever the try has handlers: which handler bodies actually
        // observe the record is decidable only after they have lowered (a bare `raise`
        // reached through an @inline call is not a RaiseStmt in this body), so each of
        // them emits the save tentatively and audits the restore afterwards.
        string? snapPrefix = stmt.Handlers.Count > 0 ? "__exh_" + tryExnId : null;

        // Compile the try body. After each Call instruction, insert BranchOnError so
        // that any SignalError from the callee jumps to the catch dispatcher.
        int bodyStart = currentInstructions.Count;

        // A `raise` lexically inside this body is caught here (delivered straight to
        // catchDispatch) rather than propagated to the caller. Scope this to the body
        // only: a `raise` in a handler/finally is a re-raise and must propagate.
        // A finally is also pushed so a `return` escaping the body (or else) runs it first.
        //
        // The try's exits are sibling paths the way if-arms are: a binding the body
        // established must not answer a read inside a handler (the exception can fire
        // before the write), and what survives past the try is what the happy path and
        // every handler agree on. Each arm lowers from the pre-try state and the merge
        // joins them; the unmatched path counts too -- the SignalError that re-delivers
        // the exception does not mark the IR label after it unreachable.
        var trySnap = TakeBranchState();
        var tryArms = new List<BranchState?>();
        bool pushedFinally = hasFinally;
        if (pushedFinally) finallyStack.Add(stmt.Finally!);
        tryCatchStack.Add(catchDispatch);
        tryFinallyFloor.Add(finallyStack.Count);
        foreach (var s in stmt.Body)
        {
            if (_seqTerminated) break;
            VisitStatement(s);
        }
        // A return/raise inside the body ended only the body's own sequence; the handlers
        // and the statements after the try stay reachable.
        _seqTerminated = false;
        tryCatchStack.RemoveAt(tryCatchStack.Count - 1);
        tryFinallyFloor.RemoveAt(tryFinallyFloor.Count - 1);

        // Post-process: find every Call emitted inside the try body and insert a
        // BranchOnError guard immediately after it. We iterate in reverse so that
        // inserting at position i does not shift the indices of earlier Calls.
        // A Call already followed by a BranchOnError is guarded by a nested try
        // lowered earlier (nested passes run before this one); only the innermost
        // enclosing try may guard a call — its no-match path re-signals to this
        // dispatch via enclosingCatch, so skipping keeps the ordering correct.
        var callIndices = new List<int>();
        int totalCalls = 0;
        for (int i = bodyStart; i < currentInstructions.Count; i++)
        {
            if (currentInstructions[i] is not Call) continue;
            totalCalls++;
            int j = i + 1;
            while (j < currentInstructions.Count && currentInstructions[j] is DebugLine) j++;
            if (j < currentInstructions.Count && currentInstructions[j] is BranchOnError) continue;
            callIndices.Add(i);
        }

        for (int i = callIndices.Count - 1; i >= 0; i--)
            currentInstructions.Insert(callIndices[i] + 1, new BranchOnError(catchDispatch));

        // Happy path: the try body raised nothing. Run the `else` block (if any) FIRST — it is
        // emitted here, after the body's BranchOnError guards were inserted above, so a raise in
        // `else` is NOT caught by this try (it propagates), matching Python. Then the finally.
        if (stmt.ElseBody != null)
        {
            foreach (var s in stmt.ElseBody)
            {
                if (_seqTerminated) break;
                VisitStatement(s);
            }
            _seqTerminated = false;
        }
        // Pop the pending finally now: the remaining exits (happy, handlers, unmatched) emit it
        // explicitly, and a `return` inside the finally itself must not re-trigger it.
        if (pushedFinally) finallyStack.RemoveAt(finallyStack.Count - 1);
        EmitFinallyBody(stmt);
        // The happy path reaches afterLabel unless the body or the else left the sequence.
        bool happyLeaves = stmt.Body.Any(AlwaysLeaves)
                           || (stmt.ElseBody?.Any(AlwaysLeaves) ?? false);
        tryArms.Add(happyLeaves ? null : TakeBranchState());
        Emit(new Jump(afterLabel));

        // RFC 0008: `try: self._font = open(...); ... except OSError:` -- a body that
        // emitted no Call and no raise cannot throw, so the handlers are dead code and
        // the dispatch they hang off unreachable. Every throw path lowers to one of
        // those two shapes: a callee signals through T (BranchOnError guards every
        // Call) and a lexical raise / runtime fault emits SignalError. A body with
        // neither leaves the happy path as the only path, and its end state is the
        // post-try state -- joining handler arms here would veto exactly the bindings
        // the provably-infallible body established. totalCalls, not callIndices:
        // a call a nested try already guarded still proves the body can throw --
        // its no-match arm re-signals outward through enclosingCatch to THIS
        // dispatch.
        if (totalCalls == 0
            && !currentInstructions.Skip(bodyStart).Any(i => i is SignalError))
        {
            Emit(new Label(afterLabel));
            return;
        }

        // ── Catch dispatcher ─────────────────────────────────────────────────
        // Handlers lower from the pre-try state: an exception can fire at any call in
        // the body, so only what was true on entry is known inside a handler.
        RestoreBranchState(trySnap);
        Emit(new Label(catchDispatch));

        // Save the error code (still in R22) to a stable variable so a bare `raise` and the
        // comparisons below survive handler code that clobbers R22. __exn_r22_capture is the
        // read-only R22 alias; the copy's destination gets a normal (call-surviving) home.
        Emit(new Copy(new Variable("__exn_r22_capture", DataType.UINT8), new Variable(exnCodeVar, DataType.UINT8)));

        for (int i = 0; i < stmt.Handlers.Count; i++)
        {
            var (exnType, handlerBody) = stmt.Handlers[i];
            string skipLabel = MakeLabel();
            // The dispatch compares run under entry state, and so does the body: a
            // sibling handler's writes cannot answer a read here.
            RestoreBranchState(trySnap);

            // `except (A, B):` arrives as the comma-joined text of its alternatives (#346).
            // One name is the ordinary case and is the single-element split, so the two
            // spellings share this code rather than one of them getting a second path.
            string[] alternatives = exnType.Split(',', StringSplitOptions.RemoveEmptyEntries);
            bool catchAll = alternatives.Length == 0
                            || alternatives.Any(a => a is "Exception" or "BaseException");
            List<int>? expected = null;
            if (!catchAll)
            {
                // The codes each alternative accepts. `except OSError` also matches what was
                // raised UNDER it -- TimeoutError, or a `class F(OSError)` -- but only codes a
                // raise in this program can actually deliver: the subtree expansion reads
                // raisedExnCodes, so `except OSError` keeps its single compare in a program
                // that never raises an OSError subclass.
                var expectedSets = alternatives
                    .Select(a => ExpectedExceptionCodes(a, stmt)).ToList();
                var allExpected = expectedSets.SelectMany(s => s).Distinct().ToList();
                expected = allExpected;
                if (allExpected.Count == 1)
                {
                    // The single-code form keeps the instructions it has had, to the byte: one
                    // comparison and a skip. A tuple of one -- or a base whose subclasses are
                    // never raised -- is the same program as a bare name and must not cost
                    // more than one.
                    Val expectedCode = new Constant(allExpected[0]);
                    Val matchTemp = MakeTemp(DataType.UINT8);
                    Emit(new Binary(PyMCU.IR.BinaryOp.Equal, exnCode, expectedCode, matchTemp));
                    Emit(new JumpIfZero(matchTemp, skipLabel));
                }
                else
                {
                    // Each candidate jumps INTO the body, and only after the last one has
                    // failed does control fall through to the next handler.
                    string bodyLabel = MakeLabel();
                    foreach (int cand in allExpected)
                    {
                        Val matchTemp = MakeTemp(DataType.UINT8);
                        Emit(new Binary(PyMCU.IR.BinaryOp.Equal, exnCode,
                                     new Constant(cand), matchTemp));
                        Emit(new JumpIfNotZero(matchTemp, bodyLabel));
                    }
                    Emit(new Jump(skipLabel));
                    Emit(new Label(bodyLabel));
                }
            }

            // The finally is pending while the handler body runs, so a `return`/`break`/`continue`
            // inside the handler runs it first. The saved code is pushed so a bare `raise` re-raises
            // the right exception. Both are popped before the explicit finally on the normal exit.
            if (pushedFinally) finallyStack.Add(stmt.Finally!);
            handlerCodeStack.Add(exnCodeVar);

            // `except X as e`: the name is in scope for this handler body and nowhere else, so
            // a read of it afterwards is an ordinary undefined name rather than a stale object
            // (#369). A nested try binds its own name over this one and restores it on the way
            // out, which is what lets two bindings be live at once.
            string? bound = stmt.BoundName(i);
            string boundKey = bound == null ? "" : QualifyExceptionBinding(bound);
            bool hadOuter = bound != null && exceptionBindings.TryGetValue(boundKey, out var outerBinding);
            var savedOuter = hadOuter ? exceptionBindings[boundKey] : default;
            List<RaisedSite>? outerSites = null;
            bool hadOuterSites = bound != null
                && exceptionCatchableSites.TryGetValue(boundKey, out outerSites);
            if (bound != null)
            {
                // `except X as e` binds e -- a write like any other, so the facts an
                // earlier `e` carried (a possible instance off a branch merge, a
                // constant fold, an alias) die before the handler's own binding is
                // filed; a read inside the body resolves through exceptionBindings
                // either way.
                ForgetBindingFacts(bound);
                exceptionBindings[boundKey] = (exnCodeVar, exnType, snapPrefix);
                // The raises this handler can actually see land in it: its own expected
                // set, minus the codes an earlier sibling already catches. e.errno and
                // e.args[0]-as-a-value gate on every one of them carrying an integer.
                exceptionCatchableSites[boundKey] =
                    CatchableRaiseSites(stmt, i, catchAll, expected);
            }

            // This handler reads the record past whatever nested raises it runs: save the
            // delivered exception into its snapshot words on the matched path. The compare
            // chain above is already done with R22, so the copies may use it freely. The
            // mark is tentative: a body that never re-signals the record leaves it dead
            // weight and the audit below drops it.
            //
            // The save is emitted for EVERY handler and the real prefix is pushed for the
            // body either way: a bare `raise` can reach this handler through an @inline it
            // calls or a nested def -- not a RaiseStmt this body holds -- and only a
            // non-null stack entry makes the expansion emit the restore the audit counts.
            int snapMarkIndex = -1;
            if (snapPrefix != null)
            {
                Emit(new ExnRecordMark(snapPrefix, Restore: false));
                snapMarkIndex = currentInstructions.Count - 1;
            }
            int restoresBefore = snapRestorePrefixes.Count;
            handlerSnapStack.Add(snapPrefix);

            foreach (var s in handlerBody)
            {
                if (_seqTerminated) break;
                VisitStatement(s);
            }
            _seqTerminated = false;

            // An unbound handler's snapshot is observable only by a re-raise in its body,
            // which lowers to a restore mark on this prefix -- a fresh `raise X(...)`
            // writes a record of its own and needs none of it. The audit counts every
            // restore emitted while this body lowered, whichever instruction list it
            // landed in: a nested @inline expands into this list at the call site, while
            // a class method lowers apart under the same stack entry. When none landed,
            // drop the save so it costs no code.
            if (snapMarkIndex >= 0 && bound == null
                && !snapRestorePrefixes.Skip(restoresBefore).Contains(snapPrefix!))
            {
                currentInstructions.RemoveAt(snapMarkIndex);
            }

            if (bound != null)
            {
                if (hadOuter) exceptionBindings[boundKey] = savedOuter;
                else exceptionBindings.Remove(boundKey);
                if (hadOuterSites) exceptionCatchableSites[boundKey] = outerSites!;
                else exceptionCatchableSites.Remove(boundKey);
            }
            handlerCodeStack.RemoveAt(handlerCodeStack.Count - 1);
            handlerSnapStack.RemoveAt(handlerSnapStack.Count - 1);
            if (pushedFinally) finallyStack.RemoveAt(finallyStack.Count - 1);

            EmitFinallyBody(stmt);
            tryArms.Add(handlerBody.Any(AlwaysLeaves) ? null : TakeBranchState());
            Emit(new Jump(afterLabel));

            Emit(new Label(skipLabel));
        }

        // No handler matched (or finally-only): the error is NOT handled here, so it must keep
        // propagating — not halt unconditionally. Run finally, then re-deliver the still-pending
        // error (R22 holds its code; SignalError code 0 leaves R22 untouched):
        //   - an enclosing try in this function catches it (re-deliver to its dispatcher);
        //   - otherwise re-raise to the caller (RET with T set) so normal uncaught propagation
        //     carries it up — reaching main, where it halts via __pymcu_unhandled_exn;
        //   - in main itself there is no caller, so halt directly.
        RestoreBranchState(trySnap);
        if (hasFinally) EmitFinallyBody(stmt);
        // The finally is ordinary code and is free to use R22 (a division in it did), so after
        // one the pending code is reloaded from the copy the dispatcher saved: re-raising with
        // "leave R22 as it is" handed the caller whatever the finally left there, and a caller's
        // `except ZeroDivisionError` no longer matched its own exception.
        Val pendingCode = hasFinally ? exnCode : new Constant(0);
        string? enclosingCatch = tryCatchStack.Count > 0 ? tryCatchStack[^1] : null;
        if (enclosingCatch != null)
            Emit(new SignalError(pendingCode, enclosingCatch));
        else if (currentFunction != "main")
            Emit(new SignalError(pendingCode, null));
        else if (hasFinally)
        {
            // The unhandled report names the type from R22, so it is reloaded here too.
            string unhandled = MakeLabel();
            Emit(new SignalError(pendingCode, unhandled));
            Emit(new Label(unhandled));
            Emit(new Call("__pymcu_unhandled_exn", new List<Val>(), new NoneVal()));
        }
        else
            Emit(new Call("__pymcu_unhandled_exn", new List<Val>(), new NoneVal()));

        // The unmatched path propagates the error away -- SignalError re-delivers to an
        // enclosing dispatcher or returns to the caller, and the unhandled-exn call halts.
        // None of them falls through to afterLabel, so the path contributes no state to
        // the merge; joining it would drop every binding the try body established.
        tryArms.Add(null);
        var tryDisagreed = JoinBranchStates(tryArms, trySnap, exhaustive: true);
        foreach (var key in tryDisagreed)
        {
            var candidates = new List<string?>();
            if (trySnap.StrConstantVariables.TryGetValue(key, out var tb)) candidates.Add(tb);
            foreach (var snap in tryArms)
                if (snap != null && snap.StrConstantVariables.TryGetValue(key, out var bv))
                    candidates.Add(bv);
            MarkMultiStr(key, candidates);
        }

        Emit(new Label(afterLabel));
    }


    /// <summary>
    /// The code an except alternative compares against. A dotted type
    /// (`except adafruit_irremote.IRNECRepeatException:`) names the class through its module:
    /// the qualifier resolves an `import ... as` alias first, then dots mangle to underscores,
    /// which is the key the module's exception classes are scanned under. A module member that
    /// exists but is not an exception has no entry in constantVariables, so the refusal names
    /// the type rather than finding the member and comparing the code against, say, a pin.
    /// </summary>
    private Val ResolveExceptionCode(string name, ASTNode at)
    {
        if (!name.Contains('.')) return ResolveBinding(name);

        string head = name.Split('.')[0];
        string qualified = TryImportedAlias(head, out var realMod) && realMod != null
            ? realMod + name.Substring(head.Length)
            : name;
        string mangled = qualified.Replace('.', '_');
        if (constantVariables.TryGetValue(mangled, out int code)
            || constantVariables.TryGetValue(currentModulePrefix + mangled, out code))
            return new Constant(code);

        throw UserError(
            $"'{name}' is not a known exception type -- no class by that name deriving "
            + "from Exception is defined on the module it names", at);
    }

    /// <summary>
    /// The codes an `except` alternative accepts: its own code, plus every code a raise in
    /// this program can deliver whose class descends from it -- the OSError subtree is the
    /// one place dispatch follows inheritance (BuiltinExceptionNames.Parents explains why
    /// the edge set stops there). A name that resolves to a non-constant gets no expansion,
    /// exactly as before.
    /// </summary>
    private List<int> ExpectedExceptionCodes(string name, ASTNode at)
    {
        var codes = new List<int>();
        if (ResolveExceptionCode(name, at) is Constant { } cc)
            codes.Add(cc.Value);
        else
            return codes;
        foreach (int c in raisedExnCodes)
            if (!codes.Contains(c) && ExceptionDescendsFrom(c, codes[0]))
                codes.Add(c);
        return codes;
    }

    /// Whether the exception raised under <paramref name="code"/> is a subclass of
    /// <paramref name="ancestor"/> -- walking every OSError subtree edge the scan
    /// recorded (a class with several in-subtree bases descends from each).
    private bool ExceptionDescendsFrom(int code, int ancestor)
    {
        var seen = new HashSet<int>();
        var pending = new Stack<int>();
        pending.Push(code);
        while (pending.Count > 0)
        {
            int c = pending.Pop();
            if (!seen.Add(c) || !exceptionParents.TryGetValue(c, out var parents))
                continue;
            foreach (int parent in parents)
            {
                if (parent == ancestor) return true;
                pending.Push(parent);
            }
        }
        return false;
    }

    /// <paramref name="code"/> IS <paramref name="ancestor"/> or descends from it.
    private bool ExceptionIsOrDescendsFrom(int code, int ancestor)
        => code == ancestor || ExceptionDescendsFrom(code, ancestor);

    /// The raise sites whose code the handler at <paramref name="handlerIndex"/> can
    /// actually see land in it: its alternatives' expected codes (or every raise, for a
    /// catch-all `except`), minus the codes an earlier sibling handler catches first. A
    /// bare `raise`/`raise e` records no site -- it re-signals the exception in flight,
    /// which one of the listed raises built, so the arg check still sees its origin.
    private List<RaisedSite> CatchableRaiseSites(TryStmt stmt, int handlerIndex,
                                               bool catchAll, List<int>? expected)
    {
        var earlier = new HashSet<int>();
        for (int j = 0; j < handlerIndex; j++)
        {
            string[] jAlts = stmt.Handlers[j].ExnType
                .Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (jAlts.Length == 0 || jAlts.Any(a => a is "Exception" or "BaseException"))
                earlier.UnionWith(raisedExnCodes);
            else
                foreach (var c in jAlts.SelectMany(a => ExpectedExceptionCodes(a, stmt)))
                    earlier.Add(c);
        }
        return raisedSites
            .Where(s => (catchAll || expected!.Contains(s.Code)) && !earlier.Contains(s.Code))
            .ToList();
    }

    /// The argument expression a raise was given, or null for a literal-string message or
    /// a bare `raise E()`. A MessageName arrives as a bare name, which is exactly the
    /// VariableExpr the expression form would have carried.
    private static Expression? RaiseSiteArg(RaisedSite site)
        => site.Stmt.MessageExpr
           ?? (site.Stmt.MessageName != null ? new VariableExpr(site.Stmt.MessageName) : null);

    /// Whether the raise this site records carries an integer argument -- the same answer
    /// VisitRaise got when it lowered the statement, because both ask
    /// IsStaticallyIntExpr under the site's own scope.
    private bool RaiseSiteArgIsInt(RaisedSite site)
        => RaiseSiteArg(site) is { } arg && IsStaticallyInt(site, arg);

    /// The narrowest DataType this site's integer raise argument is proven to fit: a
    /// constant's own magnitude, or a runtime expression's declared type resolved under
    /// the site's own scope (function param, an annotated local, a module global, an
    /// instance field). Falls back to INT32 -- the arg word's own width -- for anything
    /// this ladder cannot narrow (a register `.value` read, a computed expression, an
    /// unannotated local seen only as "some int"); that default is always safe, because
    /// it is the width the value is already stored at, never a truncation of it.
    private DataType RaiseSiteArgWidth(RaisedSite site)
        => RaiseSiteArg(site) is { } arg
            ? ExprIntWidth(arg, site.ModulePrefix, site.FnFullName, site.FnDef, site.Stmt)
            : DataType.INT32;

    private DataType ExprIntWidth(Expression e, string modulePrefix, string? fnFullName,
                                  PyMCU.Frontend.FunctionDef? fnDef,
                                  PyMCU.Frontend.Statement? atStmt)
    {
        if (IsStaticallyIntExpr(e, modulePrefix, fnFullName, fnDef, atStmt,
                                out int cv, out bool isConst)
            && isConst)
            return ConstIntWidth(cv);
        if (e is VariableExpr ve)
        {
            if (fnFullName != null && functionParams.TryGetValue(fnFullName, out var ps))
            {
                int pi = ps.IndexOf(ve.Name);
                if (pi >= 0 && functionParamTypes.TryGetValue(fnFullName, out var pts)
                    && pi < pts.Count)
                    return pts[pi];
            }
            if (fnDef != null && LocalIntBindingWidth(fnDef, ve.Name, atStmt) is { } localWidth)
                return localWidth;
            foreach (var key in RaiseSiteNameKeys(ve.Name, modulePrefix, fnFullName))
                if (variableTypes.TryGetValue(key, out var vt)) return vt;
            foreach (var key in RaiseSiteNameKeys(ve.Name, modulePrefix, fnFullName))
                if (mutableGlobals.TryGetValue(key, out var gt)) return gt;
            if (globals.TryGetValue(modulePrefix + ve.Name, out var gv)
                || globals.TryGetValue(ve.Name, out gv))
                return gv.Type;
        }
        if (e is MemberAccessExpr ma && ma.Object is VariableExpr ove
            && InstanceClassOfName(ove.Name) is { } fieldCls
            && TryGetSlotFieldLayout(fieldCls, ma.Member, out _, out var fieldType, out _))
            return fieldType;
        return DataType.INT32;
    }

    /// `n: T = <expr>` / `n: T` inside the raising function, T read off the declaration --
    /// the width half of LocalIntBinding's answer, using the same walk and the same "last
    /// write that can reach the raise decides" rule. Null (not false) when the function
    /// never annotates the name, so the caller's own INT32 default applies rather than a
    /// narrower guess.
    private DataType? LocalIntBindingWidth(PyMCU.Frontend.FunctionDef? fnDef, string name,
                                         PyMCU.Frontend.Statement? atStmt)
    {
        if (fnDef?.Body is not PyMCU.Frontend.Block body) return null;
        DataType? seen = null;
        bool found = false;
        var stmts = new List<PyMCU.Frontend.Statement>();
        CollectStatementsBefore(body.Statements, atStmt, stmts, ref found);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case PyMCU.Frontend.AnnAssign { Target: var at } an when at == name:
                    seen = DataTypeExtensions.StringToDataType(an.Annotation);
                    break;
                case PyMCU.Frontend.VarDecl vd when vd.Name == name:
                    seen = DataTypeExtensions.StringToDataType(vd.VarType);
                    break;
            }
        }
        return seen;
    }

    private static DataType ConstIntWidth(int value)
        => value < 0
            ? (value >= short.MinValue ? DataType.INT16 : DataType.INT32)
            : value <= byte.MaxValue ? DataType.UINT8
            : value <= ushort.MaxValue ? DataType.UINT16
            : DataType.UINT32;

    /// The width safe for printing e.errno / e.args[0] as a bare integer for a specific
    /// catch: the widest argument any raise this handler can catch might store, so a
    /// handler that can see both a small table errno AND a 32-bit seeded one still prints
    /// both correctly. Every site here already passed the caller's all-int gate.
    private DataType ExceptionArgPrintWidth(List<RaisedSite> sites)
    {
        DataType widest = DataType.UINT8;
        foreach (var s in sites)
        {
            DataType w = RaiseSiteArgWidth(s);
            if ((int)w > (int)widest) widest = w;
        }
        return widest;
    }

    /// The catchable-site list a bound exception name is in scope under -- the same
    /// qualification ladder TryGetExceptionBinding walks.
    private bool TryGetExceptionCatchable(string name, out List<RaisedSite> sites)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)
            && exceptionCatchableSites.TryGetValue(currentInlinePrefix + name, out sites!))
            return true;
        if (!string.IsNullOrEmpty(currentFunction)
            && exceptionCatchableSites.TryGetValue(currentFunction + "." + name, out sites!))
            return true;
        return exceptionCatchableSites.TryGetValue(name, out sites!);
    }

    /// `e.errno` on a bound exception. MicroPython's .errno is simply args[0] on any
    /// exception, but PyMCU keeps the OSError gate the task asks for: reading it where the
    /// handler could also catch a non-OSError would hand back numbers for exceptions that
    /// never meant them as error codes. The value itself is the arg word the raise
    /// stored -- allowed only when every raise this handler can catch carried an integer,
    /// because there is no value that could serve both a stored string and a stored int.
    internal Val ExceptionErrnoValue(string boundName, string exnType, Expression at)
        => ExceptionIntArgValue(boundName, exnType, at, "errno");

    /// `e.args[0]` read as a value: the same stored integer, without the OSError-subtree
    /// restriction -- args[0] is the raise's argument whatever its type.
    internal Val ExceptionArgsItemValue(string boundName, string exnType, Expression at)
        => ExceptionIntArgValue(boundName, exnType, at, "args[0]");

    private Val ExceptionIntArgValue(string boundName, string exnType, Expression at,
                                   string member)
    {
        if (member == "errno")
        {
            int osCode = BuiltinExceptionNames.Codes["OSError"];
            string[] alts = exnType.Split(',', StringSplitOptions.RemoveEmptyEntries);
            bool osOnly = alts.Length > 0 && alts.All(a =>
            {
                string alt = a.Trim();
                if (alt is "Exception" or "BaseException") return false;
                return TryExceptionCodeOf(alt, at) is { } c
                       && ExceptionIsOrDescendsFrom(c, osCode);
            });
            if (!osOnly)
                throw UserError(
                    $"'{boundName}.errno' is the error code of an OSError -- reading it "
                    + $"on a '{exnType}' handler, which can also catch exceptions that are "
                    + "not OSError, would answer a number the raise never meant as an "
                    + "error code. Catch 'OSError' (or a subclass) to read it.", at);
        }

        if (!TryGetExceptionCatchable(boundName, out var sites)
            || !sites.All(RaiseSiteArgIsInt))
            throw UserError(
                $"'{boundName}.{member}' reads the raise's integer argument, which only "
                + "exists when every raise this handler can catch was given one -- "
                + "a bare raise, a string message, or an argument of unknown type in the "
                + "code it can catch means there is no integer to read.", at);

        // The snapshot word, not the shared one: a nested handled raise under this
        // handler has already overwritten __exn_arg0 with ITS argument.
        TryGetExceptionBinding(boundName, out var argBinding);
        string arg0 = argBinding.Snap != null
            ? ExnSnapVar(argBinding.Snap, ExceptionArgVar(0))
            : ExceptionArgVar(0);
        variableTypes[arg0] = DataType.INT32;
        mutableGlobals[arg0] = DataType.INT32;
        return new Variable(arg0, DataType.INT32);
    }

    /// The code an exception-type name resolves to, or null when it names nothing
    /// raisable -- the non-throwing half of ResolveExceptionCode, for the e.errno gate.
    private int? TryExceptionCodeOf(string name, ASTNode at)
    {
        try
        {
            return ResolveExceptionCode(name, at) is Constant c ? c.Value : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// The key an `except ... as` name is held under, qualified the way every other local is,
    /// so a name bound in one @inline expansion is not the name bound in another.
    private string QualifyExceptionBinding(string name)
    {
        return KeyDecidedByPass("QualifyExceptionBinding", name, () =>
            !string.IsNullOrEmpty(currentInlinePrefix) ? currentInlinePrefix + name
            : null);
    }

    /// The binding an `except ... as` name is currently in scope under, if any. The lookup
    /// walks the same qualifications ResolveNameKey does, because the name may be read from
    /// inside an expansion nested under the handler that bound it.
    private bool TryGetExceptionBinding(string name, out (string CodeVar, string ExnType, string? Snap) binding)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix)
            && exceptionBindings.TryGetValue(currentInlinePrefix + name, out binding)) return true;
        if (!string.IsNullOrEmpty(currentFunction)
            && exceptionBindings.TryGetValue(currentFunction + "." + name, out binding)) return true;
        return exceptionBindings.TryGetValue(name, out binding);
    }


    /// Whether an expression reads the MESSAGE of an exception bound by `except ... as`, and
    /// the word holding its flash address if so.
    ///
    /// Three spellings, one answer: the bound name itself (`print(e)`), `str(e)`, and
    /// `e.args[0]`, which is the one adafruit_dht's simpletest writes. They read the same word
    /// because there is one message and one live exception; `args` is a one-element sequence
    /// by construction, so any index but 0 is refused rather than folded to the same thing.
    internal bool TryExceptionMessage(Expression e, out Val pointer, out string? snapPrefix)
    {
        pointer = new Constant(0);
        snapPrefix = null;
        string? name = e switch
        {
            VariableExpr v => v.Name,
            CallExpr { Callee: VariableExpr { Name: "str" }, Args: [VariableExpr sv] } => sv.Name,
            IndexExpr
            {
                Target: MemberAccessExpr { Object: VariableExpr av, Member: "args" },
                Index: IntegerLiteral { Value: 0 },
            } => av.Name,
            _ => null,
        };
        if (name == null || !TryGetExceptionBinding(name, out var msgBinding)) return false;

        DeclareExceptionMessageVar();
        snapPrefix = msgBinding.Snap;
        // The snapshot word, not the live one: what the name stands for is the record
        // this try was delivered, which a nested handled raise has since overwritten.
        pointer = new Variable(
            snapPrefix != null ? ExnSnapVar(snapPrefix, ExceptionMessageVar) : ExceptionMessageVar,
            DataTypeExtensions.PointerType());
        return true;
    }

    /// `e.args[0]` when the live exception was raised with no argument: its args is `()`,
    /// so the subscript raises IndexError. The message word is zero exactly then -- and the
    /// deferred-print site id too, when the program has one.
    internal void EmitExceptionArgsIndexCheck(Val pointer, string? snapPrefix)
    {
        string hasArg = MakeLabel();
        Emit(new JumpIfNotZero(pointer, hasArg));
        if (programHasDynamicRaiseMessage)
        {
            DeclareExceptionSiteVar();
            Emit(new JumpIfNotZero(new Variable(
                snapPrefix != null ? ExnSnapVar(snapPrefix, ExceptionSiteVar) : ExceptionSiteVar,
                DataType.UINT8), hasArg));
        }
        EmitGuardedBuiltinRaise("IndexError", "tuple index out of range");
        Emit(new Label(hasArg));
    }

    /// `print(e.args)`: CPython prints the args tuple -- `()` for a raise that carried
    /// no argument, `(message,)` for one that did (a one-element tuple keeps the
    /// trailing comma). Which of the two the caught exception carries is a run-time
    /// fact -- the raise leaves the message word zero (and the deferred-print site id
    /// zero) only when it was raised bare -- so both halves are emitted behind the
    /// check rather than chosen here.
    internal void EmitExceptionArgsTuplePrint(string writeStrFn, string? snapPrefix)
    {
        EmitStreamStr(writeStrFn, "(");
        string hasArg = MakeLabel();
        string after = MakeLabel();
        DeclareExceptionMessageVar();
        string msgVar = snapPrefix != null
            ? ExnSnapVar(snapPrefix, ExceptionMessageVar) : ExceptionMessageVar;
        Emit(new JumpIfNotZero(new Variable(msgVar, DataTypeExtensions.PointerType()), hasArg));
        if (programHasDynamicRaiseMessage)
        {
            DeclareExceptionSiteVar();
            string siteVar = snapPrefix != null
                ? ExnSnapVar(snapPrefix, ExceptionSiteVar) : ExceptionSiteVar;
            Emit(new JumpIfNotZero(new Variable(siteVar, DataType.UINT8), hasArg));
        }
        Emit(new Jump(after));
        Emit(new Label(hasArg));
        if (programHasDynamicRaiseMessage)
        {
            // The printer replays the LIVE record's slots: restore this binding's
            // snapshot first so they hold the caught exception's pieces again.
            if (snapPrefix != null)
                Emit(new ExnRecordMark(snapPrefix, Restore: true));
            EmitExceptionArgsPrint();
        }
        else
            Emit(new Call(ResolveRuntimeWriteStrFn(),
                new List<Val> { new Variable(msgVar, DataTypeExtensions.PointerType()) },
                new NoneVal()));
        EmitStreamStr(writeStrFn, ",");
        Emit(new Label(after));
        EmitStreamStr(writeStrFn, ")");
    }

    /// `e.args[<not 0>]`, which would otherwise read the one message under another index.
    internal void RefuseBadArgsIndex(Expression e)
    {
        if (e is not IndexExpr
            {
                Target: MemberAccessExpr { Object: VariableExpr av, Member: "args" },
                Index: var idx,
            }) return;
        if (!TryGetExceptionBinding(av.Name, out _)) return;
        if (idx is IntegerLiteral { Value: 0 }) return;

        throw UserError(
            $"'{av.Name}.args' holds one item, the message written at the raise, so "
            + $"'{av.Name}.args[0]' is the only index it has.", e);
    }


    /// The message word is a MODULE-LEVEL global, and saying so is what keeps it alive.
    ///
    /// The store happens in the function that raises and the read in the function that
    /// handles, which are never the same function. A word the optimizer does not know is
    /// global is one whose store is dead in the only function that performs it, so the
    /// address was written and then deleted, and `print(e)` printed whatever the word held --
    /// nothing. The strings stayed in flash, unreferenced, which is what the firmware looked
    /// like: correct apart from the one instruction that mattered.
    private void DeclareExceptionMessageVar()
    {
        variableTypes[ExceptionMessageVar] = DataTypeExtensions.PointerType();
        mutableGlobals[ExceptionMessageVar] = DataTypeExtensions.PointerType();
    }

    private void DeclareExceptionSiteVar()
    {
        variableTypes[ExceptionSiteVar] = DataType.UINT8;
        mutableGlobals[ExceptionSiteVar] = DataType.UINT8;
    }

    /// <summary>
    /// Fold a raise message to a compile-time string when every piece is already known.
    /// <c>f"bad {1}"</c> is "bad 1"; a name whose value is not a string constant fails.
    /// </summary>
    private bool TryFoldRaiseMessageToString(Expression e, out string text)
    {
        text = "";
        e = RewriteStringBuilding(e);
        if (e is CallExpr { Callee: VariableExpr { Name: "str" }, Args.Count: 1 } sc)
            e = sc.Args[0];

        if (StaticStringOf(e) is { } s) { text = s; return true; }
        if (e is IntegerLiteral il) { text = il.Value.ToString(); return true; }
        if (e is BooleanLiteral bl) { text = bl.Value ? "True" : "False"; return true; }
        if (e is NoneLiteral) { text = "None"; return true; }
        if (e is VariableExpr ve)
        {
            foreach (string key in RaiseMessageNameKeys(ve.Name))
                if (constantVariables.TryGetValue(key, out int cv)) { text = cv.ToString(); return true; }
            // `_GAINS` names a module-level tuple of constants: CPython interpolates
            // the repr `(1, 4, 16, 60)` -- the int-slot fallback would print the
            // name's scalar binding instead, a bare 0 (adafruit_tcs34725).
            if (ModuleConstListValues(ve.Name) is { } tv)
            {
                text = "(" + string.Join(", ", tv) + (tv.Count == 1 ? "," : "") + ")";
                return true;
            }
        }

        if (e is FStringExpr fs)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var p in fs.Parts)
            {
                if (!p.IsExpr) { sb.Append(p.Text); continue; }
                if (!string.IsNullOrEmpty(p.FormatSpec)) return false;
                if (p.Expr == null || !TryFoldRaiseMessageToString(p.Expr, out var piece)) return false;
                sb.Append(piece);
            }
            text = sb.ToString();
            return true;
        }

        if (e is BinaryExpr { Op: Frontend.BinaryOp.Add } add
            && TryFoldRaiseMessageToString(add.Left, out var left)
            && TryFoldRaiseMessageToString(add.Right, out var right))
        {
            text = left + right;
            return true;
        }

        return false;
    }

    private IEnumerable<string> RaiseMessageNameKeys(string name)
    {
        if (!string.IsNullOrEmpty(currentInlinePrefix))
            yield return currentInlinePrefix + name;
        if (!string.IsNullOrEmpty(currentFunction))
            yield return currentFunction + "." + name;
        yield return name;
    }

    /// <summary>
    /// Whether a raise's argument is an integer -- decided statically, without evaluating,
    /// so the answer is the same at the raise and at the `except` that checks e.errno
    /// before the raising function has lowered. The <paramref name="constVal"/>/
    /// <paramref name="isConst"/> outs carry the value when it is also a compile-time
    /// constant (`errno.ETIMEDOUT`, a literal, a folded binary of constants). An
    /// unprovable shape -- an unannotated name, a call whose return type is undeclared --
    /// answers false: the raise lowers through the dynamic-message machinery either way,
    /// which for a single integer piece still stores the arg word, so nothing is lost
    /// except e.errno, and refusing that is louder than guessing.
    /// </summary>
    /// The same answer against a recorded raise site's scope -- the module prefix and the
    /// function the raise is written in, which may not be the function currently lowering.
    private bool IsStaticallyInt(RaisedSite site, Expression e)
        => IsStaticallyIntExpr(e, site.ModulePrefix, site.FnFullName, site.FnDef,
                               site.Stmt, out _, out _);

    private bool IsStaticallyIntExpr(Expression e, string modulePrefix, string? fnFullName,
                                     PyMCU.Frontend.FunctionDef? fnDef,
                                     PyMCU.Frontend.Statement? atStmt,
                                     out int constVal, out bool isConst)
    {
        constVal = 0;
        isConst = false;
        switch (e)
        {
            case IntegerLiteral il:
                constVal = il.Value; isConst = true; return true;
            case BooleanLiteral:
            case NoneLiteral:
            case StringLiteral:
            case FStringExpr:
            case TupleExpr:
            case ListExpr:
                return false;
            case VariableExpr ve:
            {
                foreach (var key in RaiseSiteNameKeys(ve.Name, modulePrefix, fnFullName))
                {
                    if (constantVariables.TryGetValue(key, out constVal))
                    { isConst = true; return true; }
                }
                // A str constant name is a message, not an errno.
                foreach (var key in RaiseSiteNameKeys(ve.Name, modulePrefix, fnFullName))
                    if (ResolveStrConstant(key) != null) return false;
                // An int-typed parameter or a name an earlier lowering already typed.
                if (fnFullName != null
                    && functionParams.TryGetValue(fnFullName, out var ps))
                {
                    int pi = ps.IndexOf(ve.Name);
                    if (pi >= 0 && functionParamTypes.TryGetValue(fnFullName, out var pts)
                        && pi < pts.Count)
                        return IsScalarIntType(pts[pi]);
                }
                // `n = GPIOR0.value` / `n: uint8 = ...` local to the raising function:
                // the binding is in the body the site walk recorded, decidable without
                // lowering it -- and asked BEFORE variableTypes so the answer here and
                // the answer at the handler's e.errno check (asked before the function
                // lowers, when variableTypes cannot know it) are the same.
                if (fnDef != null && LocalIntBinding(fnDef, ve.Name, atStmt) is { } bound)
                    return bound;
                foreach (var key in RaiseSiteNameKeys(ve.Name, modulePrefix, fnFullName))
                {
                    if (variableTypes.TryGetValue(key, out var vt))
                        return IsScalarIntType(vt);
                }
                foreach (var key in RaiseSiteNameKeys(ve.Name, modulePrefix, fnFullName))
                {
                    if (mutableGlobals.TryGetValue(key, out var gt))
                        return IsScalarIntType(gt);
                }
                if (globals.TryGetValue(modulePrefix + ve.Name, out var gv)
                    || globals.TryGetValue(ve.Name, out gv))
                    return IsScalarIntType(gv.Type);
                return false;
            }
            case MemberAccessExpr ma:
            {
                // `errno.ETIMEDOUT`, `mod.CONST`, an instance field a constant was stored
                // into -- the evaluator answers them all, as a compile-time int.
                if (TryConstEvalSite(e, modulePrefix, out int cv))
                { constVal = cv; isConst = true; return true; }
                // `mod.CONST` where mod is an imported module: filed under
                // <mod>_<member> in globals (compile-time int) or mutableGlobals, the
                // same mangling VisitMemberAccess resolves. The constant evaluator does
                // not climb module members, so the lookup is repeated here.
                if (ma.Object is VariableExpr mv)
                {
                    string moduleBase = modules.ContainsKey(mv.Name)
                        && TryImportedAlias(mv.Name, out var realMod) && realMod != null
                        ? realMod.Replace('.', '_') : mv.Name;
                    string mangled = moduleBase + "_" + ma.Member;
                    if (globals.TryGetValue(mangled, out var msym))
                    { constVal = msym.Value; isConst = true; return true; }
                    if (mutableGlobals.TryGetValue(mangled, out var mt))
                        return IsScalarIntType(mt);
                }
                // `p.value` on a ptr[T] reads the register -- always numeric.
                if (ma.Member == "value") return true;
                // `o.field` on a known instance whose declared field type is an int.
                if (ma.Object is VariableExpr ove
                    && InstanceClassOfName(ove.Name) is { } fieldCls
                    && TryGetSlotFieldLayout(fieldCls, ma.Member, out _, out var fieldType,
                                             out _)
                    && IsScalarIntType(fieldType))
                    return true;
                return false;
            }
            case UnaryExpr { Op: AstUnOp.Negate or AstUnOp.BitNot } un:
            {
                if (TryConstEvalSite(e, modulePrefix, out int uv))
                { constVal = uv; isConst = true; return true; }
                return IsStaticallyIntExpr(un.Operand, modulePrefix, fnFullName, fnDef,
                                           atStmt, out _, out _);
            }
            case BinaryExpr be:
            {
                if (TryConstEvalSite(e, modulePrefix, out int bv))
                { constVal = bv; isConst = true; return true; }
                if (StaticStringOf(e) != null) return false;
                return be.Op is AstBinOp.Add or AstBinOp.Sub or AstBinOp.Mul
                        or AstBinOp.FloorDiv or AstBinOp.Mod or AstBinOp.BitAnd
                        or AstBinOp.BitOr or AstBinOp.BitXor or AstBinOp.LShift
                        or AstBinOp.RShift or AstBinOp.Pow
                    && IsStaticallyIntExpr(be.Left, modulePrefix, fnFullName, fnDef,
                                           atStmt, out _, out _)
                    && IsStaticallyIntExpr(be.Right, modulePrefix, fnFullName, fnDef,
                                           atStmt, out _, out _);
            }
            case CallExpr ce:
            {
                if (ce.Callee is VariableExpr { Name: "str" }) return false;
                if (TryConstEvalSite(e, modulePrefix, out int ccv))
                { constVal = ccv; isConst = true; return true; }
                string? calleeKey = ce.Callee is VariableExpr cv2
                    ? (functionReturnTypes.ContainsKey(modulePrefix + cv2.Name)
                        ? modulePrefix + cv2.Name
                        : functionReturnTypes.ContainsKey(cv2.Name) ? cv2.Name : null)
                    : null;
                return calleeKey != null
                    && IsScalarIntType(DataTypeExtensions.StringToDataType(
                        functionReturnTypes[calleeKey] ?? ""));
            }
            case TernaryExpr te:
            {
                if (TryConstEvalSite(e, modulePrefix, out int tv))
                { constVal = tv; isConst = true; return true; }
                return IsStaticallyIntExpr(te.TrueVal, modulePrefix, fnFullName, fnDef,
                                           atStmt, out _, out _)
                    && IsStaticallyIntExpr(te.FalseVal, modulePrefix, fnFullName, fnDef,
                                           atStmt, out _, out _);
            }
            default:
                return TryConstEvalSite(e, modulePrefix, out constVal) && (isConst = true);
        }
    }

    /// <summary>
    /// The qualified keys a name in a raise's own scope resolves under -- the same ladder
    /// <see cref="RaiseMessageNameKeys"/> climbs for the CURRENT function, applied to the
    /// recorded site's scope (which may be a function that has not lowered yet).
    /// </summary>
    private static IEnumerable<string> RaiseSiteNameKeys(string name, string modulePrefix,
                                                       string? fnFullName)
    {
        if (fnFullName != null) yield return fnFullName + "." + name;
        if (!string.IsNullOrEmpty(modulePrefix)) yield return modulePrefix + name;
        yield return name;
    }

    /// A compile-time int for an expression in a raise's scope, answered by the constant
    /// evaluator; false (not a throw) when it is not constant, whatever the reason.
    private bool TryConstEvalSite(Expression e, string modulePrefix, out int value)
    {
        try { value = EvaluateConstantExpr(e); return true; }
        catch (Exception) { }
        value = 0;
        return false;
    }

    /// `n = <expr>` / `n: T = <expr>` inside the raising function: whether the name is
    /// bound to a statically-int value when control reaches <paramref name="atStmt"/>
    /// (the raise being classified) -- the last write that can reach it decides, matching
    /// how the lowering itself would see it. Null when the function never binds the name
    /// there, which is "ask the tables", not "no".
    private bool? LocalIntBinding(PyMCU.Frontend.FunctionDef? fnDef, string name,
                                  PyMCU.Frontend.Statement? atStmt)
    {
        if (fnDef?.Body is not PyMCU.Frontend.Block body) return null;
        bool? seen = null;
        bool found = false;
        var stmts = new List<PyMCU.Frontend.Statement>();
        CollectStatementsBefore(body.Statements, atStmt, stmts, ref found);
        foreach (var st in stmts)
        {
            switch (st)
            {
                case PyMCU.Frontend.AssignStmt { Target: VariableExpr tv } a
                    when tv.Name == name:
                    seen = IsStaticallyIntExpr(a.Value, "", null, null, null, out _, out _);
                    break;
                case PyMCU.Frontend.AnnAssign { Target: var at } an when at == name:
                    seen = IsScalarIntType(DataTypeExtensions.StringToDataType(an.Annotation))
                        || (an.Value != null
                            && IsStaticallyIntExpr(an.Value, "", null, null, null,
                                                   out _, out _));
                    break;
                case PyMCU.Frontend.VarDecl vd when vd.Name == name:
                    seen = IsScalarIntType(DataTypeExtensions.StringToDataType(vd.VarType));
                    break;
                case PyMCU.Frontend.ForStmt f when f.VarName == name:
                    // `for n in range(...)` binds ints; any other iterable is not provable.
                    seen = f.RangeStart != null || f.RangeStop != null;
                    break;
            }
        }
        return seen;
    }

    /// The statements that can still execute ahead of <paramref name="atStmt"/>, in
    /// WalkStatements order. Two differences decide what a binding means at a raise:
    /// the walk stops when it reaches <paramref name="atStmt"/> itself (a later write
    /// is not yet a binding there), and a block's tail after a statement that
    /// AlwaysLeaves is unreachable -- `code = "oops"; raise OSError(code); code: uint8 = 5`
    /// keeps the string binding at the raise instead of the dead `uint8` write past it
    /// retyping it. Each statement's own blocks are descended into before its
    /// termination is asked, the same order WalkStatements yields them, and a nested
    /// block's dead tail stops only that block's list.
    private static void CollectStatementsBefore(
        IEnumerable<PyMCU.Frontend.Statement> stmts, PyMCU.Frontend.Statement? atStmt,
        List<PyMCU.Frontend.Statement> acc, ref bool found)
    {
        foreach (var st in stmts)
        {
            if (found) return;
            if (ReferenceEquals(st, atStmt)) { found = true; return; }
            acc.Add(st);
            switch (st)
            {
                case PyMCU.Frontend.Block b:
                    CollectStatementsBefore(b.Statements, atStmt, acc, ref found);
                    break;
                case PyMCU.Frontend.IfStmt ifs:
                    CollectStatementsBefore(new[] { ifs.ThenBranch }, atStmt, acc, ref found);
                    foreach (var (_, eb) in ifs.ElifBranches)
                        CollectStatementsBefore(new[] { eb }, atStmt, acc, ref found);
                    if (ifs.ElseBranch != null)
                        CollectStatementsBefore(new[] { ifs.ElseBranch }, atStmt, acc,
                                                ref found);
                    break;
                case PyMCU.Frontend.WhileStmt w:
                    CollectStatementsBefore(new[] { w.Body }, atStmt, acc, ref found);
                    break;
                case PyMCU.Frontend.ForStmt f:
                    CollectStatementsBefore(new[] { f.Body }, atStmt, acc, ref found);
                    break;
                case PyMCU.Frontend.WithStmt ws:
                    CollectStatementsBefore(new[] { ws.Body }, atStmt, acc, ref found);
                    break;
                case PyMCU.Frontend.TryStmt t:
                    CollectStatementsBefore(t.Body, atStmt, acc, ref found);
                    foreach (var (_, h) in t.Handlers)
                        CollectStatementsBefore(h, atStmt, acc, ref found);
                    if (t.Finally != null)
                        CollectStatementsBefore(t.Finally, atStmt, acc, ref found);
                    if (t.ElseBody != null)
                        CollectStatementsBefore(t.ElseBody, atStmt, acc, ref found);
                    break;
                case PyMCU.Frontend.MatchStmt m:
                    foreach (var c in m.Branches)
                        if (c.Body != null)
                            CollectStatementsBefore(new[] { c.Body }, atStmt, acc,
                                                    ref found);
                    break;
            }
            if (found || AlwaysLeaves(st)) return;
        }
    }

    /// <summary>
    /// Store a non-literal raise message as a site id plus typed slots, so print(e) can
    /// replay the same sequence the streaming f-string printer would have written (#435).
    /// </summary>
    private void EmitDynamicRaiseMessage(Expression message, RaiseStmt at)
    {
        Expression prepared = RewriteStringBuilding(message);
        if (prepared is CallExpr { Callee: VariableExpr { Name: "str" }, Args.Count: 1 } sc)
            prepared = sc.Args[0];

        FStringExpr fs;
        if (prepared is FStringExpr f)
            fs = f;
        else
            fs = new FStringExpr(new List<FStringPart>
            {
                new() { IsExpr = true, Expr = prepared },
            }) { Line = prepared.Line };

        var pieces = new List<FStringPart>();
        void Flatten(FStringExpr fse)
        {
            foreach (var p in fse.Parts)
            {
                if (p.IsExpr && p.Expr is FStringExpr nested && string.IsNullOrEmpty(p.FormatSpec))
                    Flatten(nested);
                else
                    pieces.Add(p);
            }
        }
        Flatten(fs);

        var site = new RaiseMessageSite { Id = nextRaiseSiteId++ };
        int intUsed = 0, floatUsed = 0;

        foreach (var p in pieces)
        {
            if (!p.IsExpr)
            {
                if (p.Text.Length > 0)
                    site.Pieces.Add(new RaiseMessagePiece { Literal = p.Text });
                continue;
            }

            Expression piece = p.Expr!;
            if (string.IsNullOrEmpty(p.FormatSpec) && TryFoldRaiseMessageToString(piece, out var foldedPiece))
            {
                site.Pieces.Add(new RaiseMessagePiece { Literal = foldedPiece });
                continue;
            }

            // `raise X(obj)` where obj is an instance: the message word carries
            // strings, not objects -- there is no __str__ to render one. The
            // payload's class name is the message: `except X` still dispatches
            // on the type, and a handler that prints it sees what was raised
            // rather than a meaningless field value (unmodified
            // adafruit_irremote raises FailedToDecode(msg) with a namedtuple).
            if (piece is VariableExpr pieceVar
                && InstanceClassOfName(pieceVar.Name) is { } pieceCls)
            {
                site.Pieces.Add(new RaiseMessagePiece
                {
                    Literal = pieceCls.Contains('_')
                        ? pieceCls[(pieceCls.LastIndexOf('_') + 1)..]
                        : pieceCls,
                });
                continue;
            }

            RejectInstanceInterpolation(piece);
            Val v = VisitExpression(piece);
            DataType vt = GetValType(v);
            var rec = new RaiseMessagePiece { FormatSpec = p.FormatSpec ?? "" };

            if (vt == DataType.FLOAT || v is FloatConstant
                || (p.FormatSpec ?? "").EndsWith("f", StringComparison.Ordinal))
            {
                // A float piece, or an int under an f spec -- print converts it the same
                // way (`f"{5:.1f}"` -> "5.0"), so the slot is a float either way.
                int slot = floatUsed++;
                string name = ExceptionFloatArgVar(slot);
                variableTypes[name] = DataType.FLOAT;
                mutableGlobals[name] = DataType.FLOAT;
                Val farg = v is Constant icv ? new FloatConstant(icv.Value) : v;
                if (farg is not FloatConstant && GetValType(farg) != DataType.FLOAT)
                {
                    Temporary ftmp = MakeTemp(DataType.FLOAT);
                    Emit(new Copy(farg, ftmp));
                    farg = ftmp;
                }
                Emit(new Copy(farg, new Variable(name, DataType.FLOAT)));
                rec.FloatSlot = slot;
                rec.PrintAs = DataType.FLOAT;
            }
            else
            {
                int slot = intUsed++;
                string name = ExceptionArgVar(slot);
                variableTypes[name] = DataType.INT32;
                mutableGlobals[name] = DataType.INT32;
                Temporary widened = MakeTemp(DataType.INT32);
                Emit(new Copy(v, widened));
                Emit(new Copy(widened, new Variable(name, DataType.INT32)));
                rec.IntSlot = slot;
                rec.PrintAs = IsScalarIntType(vt) ? vt : DataType.INT32;
                rec.IsBool = IsBoolExpr(piece);
            }

            site.Pieces.Add(rec);
        }

        DeclareExceptionSiteVar();
        Emit(new Copy(new Constant(site.Id), new Variable(ExceptionSiteVar, DataType.UINT8)));
        raiseMessageSites.Add(site);
        NoteRaiseMessageStore();
    }

    /// <summary>
    /// Store an integer raise argument: the arg word holds the integer (args[0] IS this
    /// word -- that is what e.errno and e.args[0]-as-a-value read), and the site id marks
    /// how it prints. OSError gets the errno piece, which renders `[Errno n] NAME`; every
    /// other type renders the bare integer, which is also what the site prints when a
    /// MicroPython subclass of OSError carries one (the name format is OSError-only).
    /// </summary>
    private void EmitIntRaiseArg(Expression arg, RaiseStmt at,
                                 int intArgConst, bool intArgIsConst, Val code)
    {
        string arg0 = ExceptionArgVar(0);
        variableTypes[arg0] = DataType.INT32;
        mutableGlobals[arg0] = DataType.INT32;

        Val v = intArgIsConst ? new Constant(intArgConst) : VisitExpression(arg);
        DataType vt = GetValType(v);
        if (v is not Constant && vt != DataType.INT32)
        {
            Temporary widened = MakeTemp(DataType.INT32);
            Emit(new Copy(v, widened));
            v = widened;
        }
        Emit(new Copy(v, new Variable(arg0, DataType.INT32)));

        var site = new RaiseMessageSite { Id = nextRaiseSiteId++ };
        if (code is Constant { Value: var codeVal }
            && ExceptionIsOrDescendsFrom(codeVal, BuiltinExceptionNames.Codes["OSError"]))
        {
            site.Pieces.Add(new RaiseMessagePiece
            {
                IsErrnoArg = true,
                IntSlot = intArgIsConst ? -1 : 0,
                ErrnoConst = intArgConst,
                ErrnoConstKnown = intArgIsConst,
                // Only read when the code is not a compile-time constant (a known
                // constant renders as a pre-built flash string, never through PrintInt):
                // the raise argument's own declared width, the same as the sibling
                // non-errno branch below, so a 32-bit seeded errno is not handed to a
                // narrower printer than the value it prints.
                PrintAs = intArgIsConst ? DataType.INT32 : (IsScalarIntType(vt) ? vt : DataType.INT32),
            });
        }
        else if (intArgIsConst)
        {
            site.Pieces.Add(new RaiseMessagePiece { Literal = intArgConst.ToString() });
        }
        else
        {
            site.Pieces.Add(new RaiseMessagePiece
            {
                IntSlot = 0,
                PrintAs = IsScalarIntType(vt) ? vt : DataType.INT32,
                IsBool = IsBoolExpr(arg),
            });
        }

        DeclareExceptionSiteVar();
        Emit(new Copy(new Constant(site.Id), new Variable(ExceptionSiteVar, DataType.UINT8)));
        raiseMessageSites.Add(site);
        NoteRaiseMessageStore();
    }

    /// <summary>
    /// Replay the live exception's message: site 0 is the flash string, any other id is
    /// the print sequence recorded at that raise.
    /// </summary>
    internal void EmitExceptionMessagePrint()
    {
        Emit(new Call(ExceptionMessagePrinter, new List<Val>(), new NoneVal()));
    }

    /// The args-context print (`print(e.args[0])`, `print(e.args)`): an errno site has a
    /// second rendering -- the bare integer, not `[Errno n] NAME` -- so it calls its own
    /// printer. The choice reads the precomputed programRaisesErrnoArg, not the raises
    /// lowered so far: a handler can print args before the function holding the
    /// `raise OSError(n)` has lowered.
    internal void EmitExceptionArgsPrint()
    {
        sawExceptionArgsPrint = true;
        Emit(new Call(programRaisesErrnoArg ? ExceptionArgsPrinter : ExceptionMessagePrinter,
                      new List<Val>(), new NoneVal()));
    }

    internal Function SynthesizeExceptionMessagePrinter()
        => SynthesizeExceptionPrinter(ExceptionMessagePrinter, false);

    /// The args-context printer (`print(e.args[0])`, `print(e.args)`): identical site
    /// dispatch, except an errno piece renders the bare integer -- args[0] IS that
    /// integer, where print(e)'s rendering is MicroPython's `[Errno n] NAME`.
    internal Function SynthesizeExceptionArgsPrinter()
        => SynthesizeExceptionPrinter(ExceptionArgsPrinter, true);

    private Function SynthesizeExceptionPrinter(string printerName, bool argMode)
    {
        var savedInstructions = currentInstructions;
        var savedFunction = currentFunction;
        var savedModulePrefix = currentModulePrefix;
        var savedInlinePrefix = currentInlinePrefix;
        int savedInlineDepth = inlineDepth;
        var savedLoopStack = loopStack;
        var savedInlineStack = inlineStack;
        int savedLastLine = lastLine;
        var savedFunctionGlobals = currentFunctionGlobals;

        currentInstructions = new List<Instruction>();
        currentFunction = printerName;
        currentModulePrefix = "";
        currentInlinePrefix = "";
        inlineDepth = 0;
        loopStack = new List<LoopLabels>();
        inlineStack = new List<InlineContext>();
        lastLine = -1;
        currentFunctionGlobals = new HashSet<string>();

        string writeStrFn = ResolveWriteStrFn();
        string floatFn = ResolveFloatWriteFn();
        string after = MakeLabel();
        string litPath = MakeLabel();

        DeclareExceptionMessageVar();
        var msgVar = new Variable(ExceptionMessageVar, DataTypeExtensions.PointerType());

        // The site dispatch exists only while some raise stores one -- a program whose
        // raises are all literals never declares __exn_site, so reading it would
        // dispatch on an unwritten word.
        if (raiseMessageSites.Count > 0)
        {
            DeclareExceptionSiteVar();
            var siteVar = new Variable(ExceptionSiteVar, DataType.UINT8);
            Emit(new JumpIfZero(siteVar, litPath));

            foreach (var site in raiseMessageSites)
            {
                string next = MakeLabel();
                Emit(new JumpIfNotEqual(siteVar, new Constant(site.Id), next));
                foreach (var piece in site.Pieces)
                    EmitRaiseMessagePiece(piece, writeStrFn, floatFn, argMode);
                Emit(new Jump(after));
                Emit(new Label(next));
            }

            Emit(new Jump(after));
        }

        Emit(new Label(litPath));
        // A raise that carried no message leaves the word at zero; printing through it
        // would stream flash from address 0, so a cleared message prints nothing.
        Emit(new JumpIfZero(msgVar, after));
        Emit(new Call(ResolveRuntimeWriteStrFn(),
            new List<Val> { msgVar },
            new NoneVal()));
        Emit(new Label(after));
        Emit(new Return(new NoneVal()));

        var fn = new Function
        {
            Name = printerName,
            ReturnType = DataType.VOID,
            Body = new List<Instruction>(currentInstructions),
            CanFail = false,
        };

        currentInstructions = savedInstructions;
        currentFunction = savedFunction;
        currentModulePrefix = savedModulePrefix;
        currentInlinePrefix = savedInlinePrefix;
        inlineDepth = savedInlineDepth;
        loopStack = savedLoopStack;
        inlineStack = savedInlineStack;
        lastLine = savedLastLine;
        currentFunctionGlobals = savedFunctionGlobals;
        return fn;
    }

    /// <summary>
    /// The tail the unhandled-exception runtime calls after printing `E:<Type>`:
    /// ": " and the recorded message when one exists, then the CRLF the type table
    /// leaves off when this function is linked. Reached from raw asm only.
    /// </summary>
    internal Function SynthesizeExceptionMessageTail()
    {
        var savedInstructions = currentInstructions;
        var savedFunction = currentFunction;
        var savedModulePrefix = currentModulePrefix;
        var savedInlinePrefix = currentInlinePrefix;
        int savedInlineDepth = inlineDepth;
        var savedLoopStack = loopStack;
        var savedInlineStack = inlineStack;
        int savedLastLine = lastLine;
        var savedFunctionGlobals = currentFunctionGlobals;

        currentInstructions = new List<Instruction>();
        currentFunction = ExceptionMessageTail;
        currentModulePrefix = "";
        currentInlinePrefix = "";
        inlineDepth = 0;
        loopStack = new List<LoopLabels>();
        inlineStack = new List<InlineContext>();
        lastLine = -1;
        currentFunctionGlobals = new HashSet<string>();

        string writeStrFn = ResolveRuntimeWriteStrFn();
        string printMsg = MakeLabel();
        string done = MakeLabel();

        DeclareExceptionMessageVar();
        var msgVar = new Variable(ExceptionMessageVar, DataTypeExtensions.PointerType());

        // A deferred-print raise marks the site id; a literal one marks the word.
        // Either means "there is a message" and earns the ": " ahead of it.
        if (raiseMessageSites.Count > 0)
        {
            DeclareExceptionSiteVar();
            Emit(new JumpIfNotZero(new Variable(ExceptionSiteVar, DataType.UINT8), printMsg));
        }
        Emit(new JumpIfZero(msgVar, done));
        Emit(new Label(printMsg));
        Emit(new Call(writeStrFn,
            new List<Val> { new FlashStrAddr(InternStringAsFlash(": ")) },
            new NoneVal()));
        Emit(new Call(ExceptionMessagePrinter, new List<Val>(), new NoneVal()));
        Emit(new Label(done));
        Emit(new Call(writeStrFn,
            new List<Val> { new FlashStrAddr(InternStringAsFlash("\r\n")) },
            new NoneVal()));
        Emit(new Return(new NoneVal()));

        var fn = new Function
        {
            Name = ExceptionMessageTail,
            ReturnType = DataType.VOID,
            Body = new List<Instruction>(currentInstructions),
            CanFail = false,
        };

        currentInstructions = savedInstructions;
        currentFunction = savedFunction;
        currentModulePrefix = savedModulePrefix;
        currentInlinePrefix = savedInlinePrefix;
        inlineDepth = savedInlineDepth;
        loopStack = savedLoopStack;
        inlineStack = savedInlineStack;
        lastLine = savedLastLine;
        currentFunctionGlobals = savedFunctionGlobals;
        return fn;
    }

    private void EmitRaiseMessagePiece(RaiseMessagePiece piece, string writeStrFn,
                                       string floatFn, bool argMode = false)
    {
        if (piece.IsErrnoArg)
        {
            EmitErrnoMessagePiece(piece, writeStrFn, floatFn, argMode);
            return;
        }
        if (piece.Literal != null)
        {
            EmitStreamStr(writeStrFn, piece.Literal);
            return;
        }

        if (piece.FloatSlot >= 0)
        {
            var fvar = new Variable(ExceptionFloatArgVar(piece.FloatSlot), DataType.FLOAT);
            if (!string.IsNullOrEmpty(piece.FormatSpec))
            {
                // Same call print() emits for f"{v:W.Nf}" -- the spec was captured at the
                // raise, so the replayed text matches what print would have written.
                var (fwidth, prec, fpad) = ParseFloatFormatSpec(piece.FormatSpec);
                Emit(new Call(ResolveFloatFmtFn(), new List<Val>
                {
                    fvar,
                    new Constant(prec),
                    new Constant(fwidth),
                    new Constant(fpad == '0' ? 1 : 0),
                }, MakeTemp(DataType.UINT8)));
                return;
            }
            EmitStreamVal(floatFn, fvar);
            return;
        }

        var stored = new Variable(ExceptionArgVar(piece.IntSlot), DataType.INT32);
        if (piece.IsBool)
        {
            EmitStreamBool(writeStrFn, new VariableExpr(ExceptionArgVar(piece.IntSlot)));
            return;
        }

        if (!string.IsNullOrEmpty(piece.FormatSpec))
        {
            var (width, radix, pad, upper) = ParseFormatSpec(piece.FormatSpec);
            bool signed = piece.PrintAs is DataType.INT8 or DataType.INT16 or DataType.INT32;
            int flags = (upper ? 0x01 : 0) | (signed ? 0x02 : 0) | (pad == '0' ? 0x04 : 0);
            Temporary valArg = MakeTemp(DataType.INT32);
            Emit(new Copy(stored, valArg));
            // A bare :x/:X (no field width, no zero pad) takes the minimal hex writer;
            // the generic formatter stays for everything with padding or another radix.
            if (radix == 16 && width == 0 && pad != '0')
            {
                string? hexFn = ResolveHexFn();
                if (hexFn != null)
                {
                    Emit(new Call(hexFn, new List<Val> { valArg, new Constant(flags) },
                        MakeTemp(DataType.UINT8)));
                    return;
                }
            }
            Emit(new Call(ResolveFmtFn(), new List<Val>
            {
                valArg,
                new Constant(radix),
                new Constant(width),
                new Constant(flags),
            }, MakeTemp(DataType.UINT8)));
            return;
        }

        EmitStreamVal(floatFn, stored, piece.PrintAs);
    }

    /// An errno piece -- `raise OSError(n)` with an integer n. print(e) renders
    /// MicroPython's `[Errno n] NAME`; the args contexts (e.args[0], e.args) render the
    /// bare integer, because args[0] IS that integer. The name is literal text when the
    /// code is a compile-time constant, and a scan of BuiltinErrnoNames when it is not --
    /// a register-read errno still gets its symbolic name. A code outside the table
    /// prints as the bare integer, which is what MicroPython does with it.
    private void EmitErrnoMessagePiece(RaiseMessagePiece piece, string writeStrFn,
                                       string floatFn, bool argMode)
    {
        var arg0 = new Variable(ExceptionArgVar(0), DataType.INT32);
        // piece.PrintAs is this raise site's own declared width (set in EmitIntRaiseArg),
        // not the arg word's storage width: a table-sized errno prints on the u8/u16
        // writer, and only a genuinely wide seeded value pays for the 32-bit one.
        void PrintInt() => EmitStreamVal(floatFn, arg0, piece.PrintAs);

        if (piece.ErrnoConstKnown)
        {
            if (argMode || !BuiltinErrnoNames.TryGetName(piece.ErrnoConst, out string name))
                EmitStreamStr(writeStrFn, piece.ErrnoConst.ToString());
            else
                EmitStreamStr(writeStrFn, $"[Errno {piece.ErrnoConst}] {name}");
            return;
        }
        if (argMode)
        {
            PrintInt();
            return;
        }

        // Runtime integer: the `[Errno ` prefix and the symbolic name only print when the
        // code is a known errno -- each table entry guards its own name, and the
        // fall-through is the bare number an unknown code prints as.
        string done = MakeLabel();
        foreach (var (code, name) in BuiltinErrnoNames.Names)
        {
            string next = MakeLabel();
            Temporary hit = MakeTemp(DataType.UINT8);
            Emit(new Binary(PyMCU.IR.BinaryOp.Equal, arg0, new Constant(code), hit));
            Emit(new JumpIfZero(hit, next));
            EmitStreamStr(writeStrFn, "[Errno ");
            PrintInt();
            EmitStreamStr(writeStrFn, "] " + name);
            Emit(new Jump(done));
            Emit(new Label(next));
        }
        PrintInt();
        Emit(new Label(done));
    }

    private void EmitFinallyBody(TryStmt stmt)
    {
        if (stmt.Finally == null) return;
        // Emitted once per exit path, so a return inside one emission must not bleed into
        // the lowering of the next.
        foreach (var s in stmt.Finally)
        {
            if (_seqTerminated) break;
            VisitStatement(s);
        }
        _seqTerminated = false;
    }

    // Deliver a raise: to the local catch dispatcher when it is inside a try body in the same
    // function (jump, no T-flag, no return), otherwise to the caller through the T-flag.
    //
    // Pending finallys of the tries this raise escapes run first, innermost out (Python
    // unwinds through them before the next handler sees the exception). The floor is the
    // target try's own-finally slot: entries above it belong to lexically deeper scopes the
    // raise leaves; the target's runs at its dispatch.
    //
    // A raise inside an @inline expansion leaves the callee before it reaches any finally the
    // CALLER pushed. Expanding those here, inside the callee's frame, ran them in a frame they
    // were not written in: a `with` whose `__exit__` calls the same method the body calls was
    // refused as recursive, because the expansion was still marked active when the exit
    // expanded it again (cp-servo's `with ContinuousServo(pwm)`, whose set_duty_u16 carries a
    // run-time division). So the callee runs only its own finallys and jumps to a landing that
    // the expansion emits once the caller's frame is back, and the landing raises again from
    // there -- which is where Python runs the `__exit__`, once, as the exception leaves the
    // `with`. A raise with no caller finally to cross keeps the direct form.
    //
    // `unhandledInMain` selects the entry-function form. Propagating there emits `SET; RET`,
    // and the RET pops a return address that was never pushed: the stack pointer is at the
    // top of SRAM and execution goes wherever those bytes point. avr8sharp reports a stack
    // underflow at that instruction and nothing reaches the UART, where the documented
    // behaviour is `E:<TypeName>` and a halt (#339). The unhandled path was reached only by an
    // exception RETURNING into main from a callee; a raise written in main's own body, or in an
    // @inline expansion inside it -- a driver's `raise ValueError` in a method called from the
    // top level -- took the propagate form. `currentFunction` stays "main" through an
    // expansion, so both are this one test. The code still has to reach R22 for the handler
    // to name the type, which is what the label form of SignalError does: it loads R22 and
    // jumps. The jump lands on the next instruction, which is the call the exception runtime
    // keys off.
    // Whether the text of an exception of this type is read by anything: a handler that binds
    // it (`except ZeroDivisionError as e` or a catch-all one). Only then is the text interned and
    // stored, so a program that never prints the exception carries neither the string nor the
    // store. In a library the generated adapter of a native module is the reader. The unhandled
    // report is deliberately not one: it is on in nearly every program that prints (a library
    // somewhere raises with a message), and the standard library divides in many places, so
    // counting it would put the string and a store at every guard.
    private bool RuntimeExceptionTextIsRead(string exceptionType)
        => LibraryMode   // the generated adapter of a native module reads the word after every call
           || (facts.BindsExceptionObject
               && (facts.BoundHandlersCatchAll || facts.BoundHandlerTypes.Contains(exceptionType)));

    // A run-time failure the compiler raises on its own -- a zero divisor, a missing dict key --
    // is a raise with no message statement, so the message word was never written and print(e)
    // answered an empty line where CPython has text. This writes CPython's text for it, in the
    // same word a literal raise writes, ahead of the signal.
    private void RecordRuntimeExceptionText(string exceptionType, string text)
    {
        if (!programRecordsRaiseMessages || !RuntimeExceptionTextIsRead(exceptionType)) return;
        DeclareExceptionMessageVar();
        Emit(new Copy(new FlashStrAddr(InternStringAsFlash(text)),
                      new Variable(ExceptionMessageVar, DataTypeExtensions.PointerType())));
        NoteRaiseMessageStore();
    }

    private void EmitRaiseUnwind(Val code, bool unhandledInMain, string? restorePrefix = null)
    {
        string? localCatch = tryCatchStack.Count > 0 ? tryCatchStack[^1] : null;
        int floor = localCatch != null ? tryFinallyFloor[^1] : 0;

        if (inlineStack.Count > 0 && floor < inlineStack[^1].FinallyDepth)
        {
            var ctx = inlineStack[^1];
            EmitPendingFinally(ctx.FinallyDepth);
            string landing = MakeLabel();
            ctx.RaiseLandings.Add((landing, code, unhandledInMain, restorePrefix));
            Emit(new Jump(landing));
            return;
        }

        EmitPendingFinally(floor);
        // The restore belongs between the pending finallys and the signal: a finally can
        // run a nested handled raise of its own, and the record must be the re-raised
        // exception's again by the time the next dispatcher snapshots it.
        if (restorePrefix != null)
            Emit(new ExnRecordMark(restorePrefix, Restore: true));
        if (unhandledInMain && localCatch == null && currentFunction == "main")
        {
            string unhandled = MakeLabel();
            Emit(new SignalError(code, unhandled));
            Emit(new Label(unhandled));
            Emit(new Call("__pymcu_unhandled_exn", new List<Val>(), new NoneVal()));
            return;
        }
        Emit(new SignalError(code, localCatch));
    }

    // The landings the expansion's raises jumped to (EmitRaiseUnwind), emitted by the
    // expansion once the caller's frame is restored. Normal flow jumps over them.
    private void EmitRaiseLandings(InlineContext ctx)
    {
        if (ctx.RaiseLandings.Count == 0) return;
        bool savedSeqTerminated = _seqTerminated;
        string after = MakeLabel();
        Emit(new Jump(after));
        foreach (var (landing, code, unhandledInMain, restorePrefix) in ctx.RaiseLandings)
        {
            Emit(new Label(landing));
            EmitRaiseUnwind(code, unhandledInMain, restorePrefix);
        }
        Emit(new Label(after));
        _seqTerminated = savedSeqTerminated;
    }

    /// Expand the ExnRecordMark placeholders left by VisitTry and the re-raise paths.
    /// The record's field set is complete only now: every raise in the program has
    /// lowered, so mutableGlobals names every __exn_* word in use. A save expands to
    /// copies into the try's __exh_<id>_* words, a restore to copies back, and each
    /// snapshot word is registered so the allocator gives it a home.
    private void ExpandExceptionRecordMarks(ProgramIR irProgram)
    {
        var fields = new List<(string Name, DataType T)>();
        if (mutableGlobals.ContainsKey(ExceptionMessageVar))
            fields.Add((ExceptionMessageVar, DataTypeExtensions.PointerType()));
        if (mutableGlobals.ContainsKey(ExceptionSiteVar))
            fields.Add((ExceptionSiteVar, DataType.UINT8));
        for (int k = 0; mutableGlobals.ContainsKey(ExceptionArgVar(k)); k++)
            fields.Add((ExceptionArgVar(k), DataType.INT32));
        for (int k = 0; mutableGlobals.ContainsKey(ExceptionFloatArgVar(k)); k++)
            fields.Add((ExceptionFloatArgVar(k), DataType.FLOAT));
        if (fields.Count == 0)
        {
            foreach (var fn in irProgram.Functions)
                fn.Body.RemoveAll(i => i is ExnRecordMark);
            return;
        }

        foreach (var fn in irProgram.Functions)
        {
            for (int i = 0; i < fn.Body.Count; i++)
            {
                if (fn.Body[i] is not ExnRecordMark m) continue;
                var copies = new List<Instruction>(fields.Count);
                foreach (var f in fields)
                {
                    string sn = ExnSnapVar(m.Prefix, f.Name);
                    variableTypes[sn] = f.T;
                    mutableGlobals[sn] = f.T;
                    Val snap = new Variable(sn, f.T);
                    Val live = new Variable(f.Name, f.T);
                    copies.Add(m.Restore ? new Copy(snap, live) : new Copy(live, snap));
                }
                fn.Body.RemoveAt(i);
                fn.Body.InsertRange(i, copies);
                i += copies.Count - 1;
            }
        }
    }

    // Run the pending finally blocks above `floor` (innermost first) on a control-flow exit that
    // escapes them: `return` runs all (floor 0); `break`/`continue` run only those between the
    // statement and the loop. The run slice is removed while running so a return inside one of
    // those finallys does not re-run it (outer finallys below `floor` stay pending).
    private void EmitPendingFinally(int floor = 0)
    {
        if (finallyStack.Count <= floor) return;
        var slice = finallyStack.GetRange(floor, finallyStack.Count - floor);
        var saved = finallyStack;
        finallyStack = finallyStack.GetRange(0, floor);
        try
        {
            for (int k = slice.Count - 1; k >= 0; k--)
            {
                // Every pending finally must emit even when an inner one ends in `return`:
                // the terminated flag is per-sequence state, and each finally is its own.
                _seqTerminated = false;
                foreach (var s in slice[k])
                {
                    if (_seqTerminated) break;
                    VisitStatement(s);
                }
            }
            _seqTerminated = false;
        }
        finally
        {
            // The floor slice was handed to the run above -- an exception inside it
            // must not leave the floor list standing in for the real stack, or the
            // enclosing `with`'s own pop meets an empty list (the read_bus() `with
            // self._mgr as bus:` + `return` demandant crashed exactly there).
            finallyStack = saved;
        }
    }
}