#!/usr/bin/env python3
"""Translate a Python source file into PyMCU's AST, as JSON.

PyMCU's own lexer and parser accept a subset of Python; this reads the same file
with CPython's `ast` and emits the SAME AST the C# parser would build, node for
node, so the rest of the compiler cannot tell the difference. That is the whole
design constraint: the AST is the contract, and nothing downstream changes.

Enabled with PYMCU_PY_PARSER=1. See Frontend/PythonAstReader.cs for the other half.

Usage:  pymcu_translate.py <file.py>      -> JSON on stdout
"""
import ast
import json
import re
import sys

BINOP = {
    ast.Add: "Add", ast.Sub: "Sub", ast.Mult: "Mul", ast.Div: "Div",
    ast.FloorDiv: "FloorDiv", ast.Mod: "Mod", ast.Pow: "Pow",
    ast.LShift: "LShift", ast.RShift: "RShift", ast.BitOr: "BitOr",
    ast.BitXor: "BitXor", ast.BitAnd: "BitAnd",
}
CMPOP = {
    ast.Eq: "Equal", ast.NotEq: "NotEqual", ast.Lt: "Less", ast.LtE: "LessEq",
    ast.Gt: "Greater", ast.GtE: "GreaterEq", ast.Is: "Is", ast.IsNot: "IsNot",
    ast.In: "In", ast.NotIn: "NotIn",
}
AUGOP = {
    ast.Add: "Add", ast.Sub: "Sub", ast.Mult: "Mul", ast.Div: "Div",
    ast.FloorDiv: "FloorDiv", ast.Mod: "Mod", ast.BitAnd: "BitAnd",
    ast.BitOr: "BitOr", ast.BitXor: "BitXor", ast.LShift: "LShift",
    ast.RShift: "RShift",
}


# The source of the file being translated, for the few decisions that need the
# spelling rather than the value (a triple-quoted string drops its leading newline).
SOURCE = ""


class Unsupported(Exception):
    """A construct the PyMCU AST has no shape for. Carries the POSITION so the message can
    point at it the way a parser error would.

    The column matters as much as the line. Every error raised from here used to report
    column 1, so the same program refused by both front ends got a caret from one and none
    from the other, which is a divergence in a flag that is supposed to be invisible."""

    def __init__(self, message, node=None):
        self.line = getattr(node, "lineno", 0) if node is not None else 0
        pos = position_of(node) if node is not None else {}
        self.col = pos.get("col", 0)
        self.length = pos.get("len", 0)
        super().__init__(message)


def _body_of(node):
    """The function's body, parsed with the nesting depth recorded."""
    _function_depth[0] += 1
    _enclosing_functions.append(node.name)
    try:
        return block(node.body)
    finally:
        _enclosing_functions.pop()
        _function_depth[0] -= 1


def s_nonlocal(node):
    # `nonlocal` binds to a name in an ENCLOSING FUNCTION, so with no enclosing function there
    # is nothing it can mean. CPython rejects it, but only in compile(), not in ast.parse(),
    # which is why reading the AST alone lets it through.
    if _function_depth[0] < 2:
        shown = node.names[0]
        where = (f"'{_enclosing_functions[-1]}' is defined at module level, so there is no outer "
                 "function for the name to come from"
                 if _function_depth[0] == 1 and _enclosing_functions
                 else "there is no function scope here at all")
        raise Unsupported(
            f"'nonlocal {shown}' has no enclosing function to bind to: {where}. "
            f"If '{shown}' is a module-level variable, the declaration that lets you assign it "
            f"is 'global {shown}'; if it is meant to be local, the line can go. "
            "`nonlocal` is for a def nested inside another def.", node)
    return {"k": "Nonlocal", "names": list(node.names)}


# How many function bodies we are inside, mirroring the C# parser's `functionDepth`. Only
# `nonlocal` reads it, and only so the two front ends refuse the same programs: the AST is the
# contract, and one of them accepting what the other rejects breaks it just as surely as a
# different node would.
_function_depth = [0]
_enclosing_functions = []
# Serial for the temps a subscript unpack desugars into. Shared with Parser.indexedUnpackSerial
# so both front ends emit `__isubN_k`.
_indexed_unpack_serial = [0]


def line_of(node):
    return getattr(node, "lineno", 0)


# Node kinds whose POSITION the two front ends agree on, so carrying it here cannot make them
# disagree. A leaf IS its token in both: CPython's col_offset for a Name, a string, a number or
# a True/False/None is the start of what was written, which is exactly where the hand-written
# parser stamps it (Parser.Leaf).
#
# Break and Continue are here because their CPython node IS the keyword: start and span both
# agree with the token the hand-written parser stamps.
#
# ast.BinOp is deliberately absent. CPython's col_offset for a BinOp is the start of the WHOLE
# expression, while the hand-written parser stamps a binary expression at its OPERATOR (`a // 0`
# gives the `//`). Carrying it would not close a divergence, it would open one in the other
# direction, with the two front ends naming different characters for the same error. Adding a
# kind here means first checking that both front ends locate it the same way.
# Tuple is here and not in DERIVED_KINDS, and it is the only entry whose LENGTH is carried
# rather than written. Measured over eight spellings: CPython puts a Tuple at the `(` when it
# is written with one and at the first element when it is not, which is where the hand-written
# parser stamps it too, and its span runs to the `)` or the last element, which is what the
# parser measures. There is no sub-token to prefer -- no keyword, no operator, no bracket that
# stands for the construct -- so the whole node is the answer on both sides.
#
# The multi-line spelling agrees as well, by both sides refusing: position_of drops the length
# when the node crosses lines and Parser.Spanning() does the same, for the same reason.
# List joins Tuple for the same reason and with one difference measured rather than assumed: a
# list ALWAYS starts at its `[`, so unlike a tuple there is no second spelling to reconcile. Its
# span runs to the `]` and is dropped across lines, which is what Parser.Spanning() does too.
#
# `ListComp` is a different CPython node and keeps its own entry in DERIVED_KINDS, so this
# cannot reach a comprehension by accident. Checked over `[]`, `[1]`, `[[1], [2]]`, a list
# written across two lines, one starting with a call, and a comprehension.
#   GenExp  CPython puts it at its `(` -- for `all(x for x in t)` that IS the call's own
#           paren -- and ends it at the `)`. The C# parser marks the same two tokens, so the
#           node's whole span is the answer on both sides.
POSITIONED_KINDS = ("Var", "Str", "Int", "Float", "Bool", "None",
                     "Break", "Continue", "Tuple", "List", "GenExp")

# Kinds this file has to COMPUTE some part of the position for, because taking the node whole
# would disagree with the hand-written parser. Each entry says which part to mark and how it is
# worked out; a kind belongs here only once that computation has been checked against real
# source rather than assumed.
#
# Two different reasons land a kind here, and only the first is about the column:
#
#   the COLUMN is not col_offset      Member, Slice
#   the LENGTH is not the node's span Raise, ListComp, Unary, Class, Param
#
# The second group is the one that looks like it belongs in POSITIONED_KINDS and does not.
# CPython puts a ClassDef at its `class` and an arg at its own name, exactly where Parser
# stamps them, so carrying the column is right -- but carrying the node's LENGTH is not, and
# it is wrong in a way that hides:
#
#   def take(buf: uint8[4])   arg span 13 (`buf: uint8[4]`)   the parser marks `buf`, 3
#   def take(n)               arg span 1                      agrees, by coincidence
#   class C(A, B): <newline>  span crosses lines, dropped     the parser marks `class`, 5
#   class C: pass             span 13 (`class C: pass`)       the parser marks `class`, 5
#
# An UNANNOTATED parameter agrees on its own, so the divergence appears only on the annotated
# ones -- which is every parameter the two diagnostics about parameters are ever raised for.
#
#   Member  the member name.   CPython gives the start of the whole `o.sep`; the name ends at
#           end_col_offset, so it starts at end_col_offset - len(attr).
#   Slice   the first colon.   CPython gives the start of the slice content; the colon sits
#           immediately after `lower`, or at the slice's own start when there is no lower.
#
# The three below start at CPython's col_offset and only their LENGTH has to be computed. They
# were in POSITIONED_KINDS, where the column matched and the underline did not: the hand-written
# parser marks a SUB-TOKEN of the node (a keyword, an operator, a bracket) and CPython's span is
# the whole node, so `raise ValueError(x)` came out underlined for 19 characters against the
# other front end's 5. Where the node also spans lines, position_of dropped the length entirely
# and the underline shrank to one character instead. Neither is a wrong character to point AT,
# which is why the column-only parity tests did not see it.
#
#   Raise     the `raise` keyword, 5.
#   ListComp  the opening `[`, 1.
#   Unary     the operator, whose length is its own spelling: `not a` marks `not`.
#   Class     the `class` keyword, 5. CPython puts a ClassDef at its `class`, with decorators
#             in a separate list, so only the length has to be written: a class always spans
#             more than one line and a span carries no length across lines.
#   Yield     the `yield` keyword, 5. One token, nothing inside it to stretch.
#   YieldFrom the two words, MEASURED from the source and not written as 10. `yield  from` with
#             extra spacing is valid Python, and a tab between the words is too, so the second
#             keyword does not start at a fixed offset. Two spellings, two rules, and only the
#             first one could ever have carried a number.
DERIVED_KINDS = ("Member", "Slice", "Raise", "ListComp", "Unary", "Class",
                  "Yield", "YieldFrom")

# The two words of a delegation, for YieldFrom above. Anchored at the node's own start, so it
# cannot match a `yield from` further along the line.
YIELD_FROM = re.compile(r"yield[^\S\n]+from")

# The operator spellings, for Unary above. Parser.cs's decision table is the authority:
# "UnaryExpr the OPERATOR -- `-1` marks the `-`, `not a` marks the `not`".
UNARY_OP_TEXT = {ast.USub: "-", ast.UAdd: "+", ast.Invert: "~", ast.Not: "not"}

# The `def` keyword, which is what Parser stamps a FunctionDef with. Used by function_of, which
# is called directly and never reaches the dispatch above.
DEF_KEYWORD_LEN = 3

# `async def`, both words. CPython already puts an AsyncFunctionDef at its `async`, which is
# where Parser stamps a coroutine too now, so only the length is left to compute -- and the
# `def` is not in the AST, so it has to come out of the source.
ASYNC_INTRODUCER = re.compile(r"async[^\S\n]+def")


def async_introducer_len(node):
    """Characters from the `a` of `async` to the `f` of `def`, or None when it cannot be read.

    Not the constant 9. `async   def` is valid Python and compiles here, so the gap between the
    two words is whatever the author wrote; 9 would underline `async   d`, one character into a
    keyword. The spelling everyone actually writes is the one where 9 is right, which is what
    would have kept it alive.

    None rather than a guess when SOURCE is unavailable or the two words are split across lines
    by a backslash continuation: a length measured on one line and drawn on another underlines
    whatever happens to sit there, and no underline is the better answer.
    """
    if not SOURCE:
        return None
    lineno = getattr(node, "lineno", None)
    col = getattr(node, "col_offset", None)
    if lineno is None or col is None:
        return None
    lines = SOURCE.splitlines()
    if not 1 <= lineno <= len(lines):
        return None
    m = ASYNC_INTRODUCER.match(lines[lineno - 1], col)
    return None if m is None else m.end() - col


def derived_position(kind, node):
    """The 1-based column and length for a kind whose position CPython does not give directly."""
    if kind in ("Raise", "ListComp", "Unary", "Class", "Yield", "YieldFrom"):
        col = getattr(node, "col_offset", None)
        if col is None:
            return {}
        if kind in ("Raise", "Class", "Yield"):
            return {"col": col + 1, "len": 5}
        if kind == "YieldFrom":
            # None rather than a guess when the source is unavailable or the two words are
            # split across lines: a length measured on one line and drawn on another
            # underlines whatever happens to sit there.
            span = _yield_from_len(node)
            return {"col": col + 1} if span is None else {"col": col + 1, "len": span}
        if kind == "ListComp":
            return {"col": col + 1, "len": 1}
        op = UNARY_OP_TEXT.get(type(getattr(node, "op", None)))
        # An operator this table does not know would otherwise be underlined for a length
        # invented here. Fall back to the column alone, which is the honest half.
        return {"col": col + 1} if op is None else {"col": col + 1, "len": len(op)}
    if kind == "Member":
        end = getattr(node, "end_col_offset", None)
        name = getattr(node, "attr", None)
        if end is None or name is None:
            return {}
        return {"col": end - len(name) + 1, "len": max(1, len(name))}
    if kind == "Slice":
        lower = getattr(node, "lower", None)
        if lower is not None:
            end = getattr(lower, "end_col_offset", None)
            if end is None:
                return {}
            return {"col": end + 1, "len": 1}
        col = getattr(node, "col_offset", None)
        return {} if col is None else {"col": col + 1, "len": 1}
    return {}


def _yield_from_len(node):
    """Characters from the `y` of `yield` to the end of `from`, or None when unreadable."""
    if not SOURCE:
        return None
    lineno = getattr(node, "lineno", None)
    col = getattr(node, "col_offset", None)
    if lineno is None or col is None:
        return None
    lines = SOURCE.splitlines()
    if not 1 <= lineno <= len(lines):
        return None
    m = YIELD_FROM.match(lines[lineno - 1], col)
    return None if m is None else m.end() - col


def position_of(node):
    """1-based column and token length, or {} when CPython does not give them.

    CPython counts columns from 0 and PyMCU from 1. A node that spans lines reports no length,
    because the underline is drawn on one line and a span across two would be measured against
    the wrong one.
    """
    col = getattr(node, "col_offset", None)
    if col is None:
        return {}
    out = {"col": col + 1}
    end = getattr(node, "end_col_offset", None)
    if end is not None and getattr(node, "end_lineno", None) == getattr(node, "lineno", None):
        out["len"] = max(1, end - col)
    return out


def annotation_of(node):
    """PyMCU stores annotations as source text ('uint8[4]', 'const[str]'), in the exact
    spelling the C# parser produces: `-> None` is "void", a parenthesised multi-value
    return and `tuple[...]` both canonicalise to "tuple[a,b]", and no space follows a
    comma (TupleType.ElementTypes splits on the bare comma)."""
    if node is None:
        return ""
    # `uint8 | None`. Refused HERE, while the annotation is being read, so that both front ends
    # answer in the same phase (#240). Before this, ast.unparse turned it into the string
    # "uint8 | None" and handed it on as though it were a type name, and the program was refused
    # much later by whichever guard first noticed the text was not a type -- for an instance
    # member, one that says the annotation "must be an array type", to someone who wrote one.
    #
    # BitOr and not every BinOp: an array size is allowed to be an expression (`uint8[n*2]`),
    # and those come through here as BinOps too. Placed before the recursion below so a union
    # nested in a tuple annotation is caught as well.
    #
    # Text is word for word Parser.cs's UnionAnnotationRefusal. Change one, change both.
    # `uint8 | None` is READ here and JUDGED downstream, like every other annotation shape.
    # None-ness is a compile-time property in this compiler, so `X | None` means X; a union
    # that is still a union after the normaliser has dropped the None members keeps its
    # refusal, from the one site that judges every annotation name.
    #
    # BitOr and not every BinOp: an array size is allowed to be an expression (`uint8[n*2]`),
    # and those come through here as BinOps too.
    if isinstance(node, ast.BinOp) and isinstance(node.op, ast.BitOr):
        return annotation_of(node.left) + "|" + annotation_of(node.right)
    if isinstance(node, ast.Constant) and node.value is None:
        return "void"
    # A string annotation is the SAME annotation with quotes round it (#261). PyMCU already
    # resolves annotation names after the whole module is seen -- an UNQUOTED forward
    # reference compiles today on both front ends -- so the quotes were the only thing in the
    # way, and the text is returned as the type name the unquoted spelling would have produced.
    #
    # Only a type name: `"Vec"` or `"adafruit_si7021.SI7021"` (a dotted class, the same
    # text unquoted `busio.I2C` already produces, #342). `"Optional[Vec]"` falls through
    # to the refusals below, because a typing subscript as the whole quoted string is not
    # what the unquoted reader tokenises from one string token.
    #
    # Kept in step with Parser.cs's IsQuotedTypeName. Change one, change both.
    if isinstance(node, ast.Constant) and isinstance(node.value, str):
        parts = node.value.split(".")
        if parts and all(p.isidentifier() for p in parts):
            return node.value
    # `...` inside an annotation is CARRIED as its text now (#357). The C# reader does the
    # same, one normaliser in Common/AnnotationText.cs reads both, and the judging happens
    # downstream where the position is known. Refusing it in the readers meant `tuple[int, ...]`
    # was a SyntaxError about an ellipsis in a program whose real blocker was the union around
    # it, and meant the two front ends disagreed about `Callable[..., None]`.
    if isinstance(node, ast.Constant) and node.value is Ellipsis:
        return "..."
    if isinstance(node, ast.Tuple):
        return "tuple[" + ",".join(annotation_of(e) for e in node.elts) + "]"
    if isinstance(node, ast.Subscript) and isinstance(node.value, ast.Name) \
            and node.value.id == "tuple":
        index = node.slice
        elements = index.elts if isinstance(index, ast.Tuple) else [index]
        return "tuple[" + ",".join(annotation_of(e) for e in elements) + "]"
    # WHITELIST, because ast.unparse will happily render ANY expression into something that
    # looks like a type name and hand it on (#240). That is how `self.x: uint8[2] + None`
    # became the string "uint8[2]+None" and was refused, much later and by a guard about
    # something else, with advice to write the array type it had already written.
    #
    # The shapes here are exactly what ParseTypeAnnotation accepts on the other side: a bare
    # name, or a name with one subscript. A Subscript's slice is deliberately NOT restricted --
    # an array size may be an expression (`uint8[n*2]`), and the C# parser accepts that too.
    #
    # Blacklisting the operators seen in the wild was the other option and it is the wrong one
    # here for the usual reason: a shape nobody thought of would keep sailing through into a
    # late and misleading refusal, whereas a legitimate shape wrongly refused says so at once
    # and in the right place.
    # The subscripted form must be NAME[...], not any expression subscripted. ParseTypeAnnotation
    # consumes an Identifier and only then an optional '[', so `a.b[2]` and `f(1)[2]` are refused
    # by the hand-written parser. Allowing them here was an ACCEPTANCE divergence and the serious
    # kind: measured on the pre-#240 binary, `self.x: a.b[2] = [1, 2]` is refused by one front
    # end and compiles to an 803-byte MIR under the other. Pre-existing, not introduced here, and
    # closed by this line.
    # The name before the '[' must be a plain name or a DOTTED CHAIN of plain names. The chain
    # was refused here, which was right before ParseTypeAnnotation learned to read one (#342)
    # and is a divergence now: the hand-written parser reads `typing.Optional[uint8[2]]` and
    # hands it to the normaliser, and this reader refused it at the bracket. Anything else --
    # `f(1)[2]`, a subscript of a subscript -- is still not a name and is still refused, which
    # is the acceptance divergence this guard was written for.
    if isinstance(node, ast.Subscript) and not isinstance(node.value, (ast.Name, ast.Attribute)):
        raise Unsupported(
            f"'{ast.unparse(node)}' is not a type annotation PyMCU can read. The name before "
            "the '[' must be a plain type name, e.g. uint8[4]", node)
    if isinstance(node, ast.Subscript) and isinstance(node.value, ast.Attribute):
        cur = node.value
        while isinstance(cur, ast.Attribute):
            cur = cur.value
        if not isinstance(cur, ast.Name):
            raise Unsupported(
                f"'{ast.unparse(node)}' is not a type annotation PyMCU can read. The name "
                "before the '[' must be a plain type name, e.g. uint8[4]", node)

    # `busio.I2C`, the module-qualified spelling of a class (#342). Returned as the dotted
    # text, which is exactly what ParseTypeAnnotation now builds from its tokens, and resolved
    # downstream with every other annotation name. Only a chain of plain names: the head has to
    # be a module for the name to mean anything, and `f(x).I2C` is not one.
    if isinstance(node, ast.Attribute):
        parts = []
        cur = node
        while isinstance(cur, ast.Attribute):
            parts.append(cur.attr)
            cur = cur.value
        if isinstance(cur, ast.Name):
            parts.append(cur.id)
            return ".".join(reversed(parts))

    if not isinstance(node, (ast.Name, ast.Subscript)):
        raise Unsupported(
            f"'{ast.unparse(node)}' is not a type annotation PyMCU can read. Write one type "
            "name, optionally with a size or element type in brackets, e.g. uint8 or uint8[4]",
            node)

    text = ast.unparse(node)
    # The C# parser builds annotations from tokens, so `uint8[n * 2]` comes out `uint8[n*2]`.
    for spaced, tight in ((", ", ","), (" * ", "*"), (" + ", "+"), (" - ", "-"), (" // ", "//")):
        text = text.replace(spaced, tight)
    return text


# ── expressions ──────────────────────────────────────────────────────────────

def expr(node):
    if node is None:
        return None
    kind = type(node)
    handler = EXPR.get(kind)
    if handler is None:
        raise Unsupported(f"{kind.__name__} is not supported here", node)
    out = handler(node)
    if isinstance(out, dict) and "line" not in out:
        out["line"] = line_of(node)
    if isinstance(out, dict) and "col" not in out:
        k = out.get("k")
        if k in POSITIONED_KINDS:
            out.update(position_of(node))
        elif k in DERIVED_KINDS:
            out.update(derived_position(k, node))
    return out


def source_text_of(node):
    """The source the node was written as, or None when it cannot be recovered.

    A literal has to be quoted back as the user typed it. CPython hands over the VALUE, so
    `0xFFFFFFFFFF` would be reported as 1099511627775, a number that appears nowhere in the
    program the reader is looking at."""
    if SOURCE is None:
        return None
    try:
        return ast.get_source_segment(SOURCE, node)
    except Exception:
        return None


def int32_pattern(value, node):
    """The AST carries int, and 2^31..2^32-1 is a valid uint32 literal, so store the
    32-bit BIT PATTERN the way the C# parser does (unchecked (int)(uint))."""
    if value > 0xFFFFFFFF or value < -0x80000000:
        # Word for word what Parser.cs says, quoting included. A user searching for the
        # sentence, a doc citing it or a test matching it must not depend on which front
        # end ran.
        written = source_text_of(node) or str(value)
        raise Unsupported(f"Integer literal is too large: '{written}'", node)
    if value > 0x7FFFFFFF:
        return value - 0x100000000
    return value


def e_constant(node):
    v = node.value
    if v is None:
        return {"k": "None"}
    if isinstance(v, bool):
        return {"k": "Bool", "value": v}
    if isinstance(v, int):
        out = {"k": "Int", "value": int32_pattern(v, node)}
        # 2^31..2^32-1: the pattern reads negative, and the number is not (Parser.cs marks
        # the same literal Unsigned).
        if v > 0x7FFFFFFF:
            out["unsigned"] = True
        return out
    if isinstance(v, float):
        return {"k": "Float", "value": v}
    if isinstance(v, str):
        return {"k": "Str", "value": strip_triple_quote_newline(node, v)}
    if isinstance(v, bytes):
        # What the C# parser produces for b"...": a list of byte values.
        return {"k": "List", "bytes": True, "elements": [{"k": "Int", "value": b, "line": line_of(node)} for b in v]}
    if v is Ellipsis:
        raise Unsupported(
            "'...' is the Ellipsis literal, and PyMCU has no value for one. As a placeholder "
            "BODY it is accepted and means `pass`; in an expression -- assigned, passed, "
            "compared -- there is nothing for it to be.", node)
    raise Unsupported(f"literal of type {type(v).__name__}", node)


def s_expr_stmt(node):
    """`...` on its own line is the ordinary Python placeholder body and means `pass`.

    It reaches here as an expression statement holding Ellipsis, and the constant handler has
    no value to give back for one, so it used to answer "literal of type ellipsis" -- an
    internal spelling, for the most common way there is to sketch a function. Only the
    STATEMENT position is accepted: `x = ...` still has nothing to be, and says so by name.
    """
    if isinstance(node.value, ast.Constant) and node.value.value is Ellipsis:
        return {"k": "Pass"}
    return {"k": "ExprStmt", "expr": expr(node.value)}


def strip_triple_quote_newline(node, value):
    """A triple-quoted literal drops one leading newline. The PyMCU lexer does that on
    purpose -- so an asm() block reads as the lines it looks like -- and says so in
    Lexer.cs, which makes it a rule of the language rather than a bug to fix."""
    if not value.startswith("\n") and not value.startswith("\r\n"):
        return value
    segment = ast.get_source_segment(SOURCE, node) if SOURCE else None
    if segment is None:
        return value
    opener = segment.lstrip("rbfRBF")
    triple_double = chr(34) * 3
    triple_single = chr(39) * 3
    if opener.startswith(triple_double) or opener.startswith(triple_single):
        return value[2:] if value.startswith("\r\n") else value[1:]
    return value


def e_boolop(node):
    op = "And" if isinstance(node.op, ast.And) else "Or"
    acc = expr(node.values[0])
    for v in node.values[1:]:
        acc = {"k": "Binary", "left": acc, "op": op, "right": expr(v), "line": line_of(node)}
    return acc


def e_compare(node):
    # `a < b < c` is `a < b and b < c`, which is how the C# parser lowers it too.
    left = expr(node.left)
    acc = None
    for op, right_node in zip(node.ops, node.comparators):
        op_name = CMPOP.get(type(op))
        if op_name is None:
            raise Unsupported(f"comparison operator {type(op).__name__}", node)
        right = expr(right_node)
        cmp_node = {"k": "Binary", "left": left, "op": op_name, "right": right, "line": line_of(node)}
        acc = cmp_node if acc is None else {
            "k": "Binary", "left": acc, "op": "And", "right": cmp_node, "line": line_of(node)}
        left = right
    return acc


def e_unary(node):
    if isinstance(node.op, ast.USub):
        # NOT folded: the C# parser keeps `-5` as a negation over a literal, and type
        # inference reads that shape (a negated literal joins with int8 to force
        # signedness). Folding it here changed the inferred width of a parameter.
        return {"k": "Unary", "op": "Negate", "operand": expr(node.operand)}
    if isinstance(node.op, ast.Not):
        return {"k": "Unary", "op": "Not", "operand": expr(node.operand)}
    if isinstance(node.op, ast.Invert):
        return {"k": "Unary", "op": "BitNot", "operand": expr(node.operand)}
    if isinstance(node.op, ast.UAdd):
        return expr(node.operand)
    raise Unsupported(f"unary operator {type(node.op).__name__}", node)


def e_call(node):
    args = [expr(a) for a in node.args]
    for kw in node.keywords:
        if kw.arg is None:
            # `f(**d)`: the entries of a compile-time mapping, spliced in by the IR
            # generator. CPython puts it in `keywords` with arg=None (#368).
            args.append({"k": "DoubleStarArg", "value": expr(kw.value), "line": line_of(node)})
            continue
        args.append({"k": "Keyword", "key": kw.arg, "value": expr(kw.value), "line": line_of(node)})
    return {"k": "Call", "callee": expr(node.func), "args": args}


def e_subscript(node):
    # `m[x, y]` (#352) is READ here and JUDGED in the IR generator. The pair is one Tuple index,
    # which is what CPython builds and what `__getitem__(self, key)` receives; whether it means
    # anything depends on the class, and no reader knows the classes.
    #
    # The refusal that remains, for a class with no such dunder, therefore lives in ONE place
    # that both front ends reach, instead of the same sentence written twice and asked to stay
    # in step by a comment.
    return {"k": "Index", "target": expr(node.value), "index": expr(node.slice)}


def e_slice(node):
    return {"k": "Slice", "start": expr(node.lower), "stop": expr(node.upper), "step": expr(node.step)}


def e_joinedstr(node):
    parts = []
    for piece in node.values:
        if isinstance(piece, ast.Constant) and isinstance(piece.value, str):
            parts.append({"isExpr": False, "text": piece.value, "spec": ""})
        elif isinstance(piece, ast.FormattedValue):
            spec = ""
            if piece.format_spec is not None:
                # The spec is itself a JoinedStr; only a constant one has meaning here.
                bits = []
                for sp in piece.format_spec.values:
                    if isinstance(sp, ast.Constant) and isinstance(sp.value, str):
                        bits.append(sp.value)
                    else:
                        raise Unsupported("a computed format spec", node)
                spec = "".join(bits)
            parts.append({"isExpr": True, "expr": expr(piece.value), "text": "", "spec": spec})
        else:
            raise Unsupported("f-string part", node)
    return {"k": "FString", "parts": parts}


def e_listcomp(node):
    if len(node.generators) not in (1, 2):
        raise Unsupported("a comprehension with more than two 'for' clauses", node)
    gen = node.generators[0]
    if not isinstance(gen.target, ast.Name):
        raise Unsupported("a comprehension whose loop target is not a plain name", node)
    filters = list(gen.ifs)
    var2, iter2 = "", None
    if len(node.generators) == 2:
        gen2 = node.generators[1]
        if not isinstance(gen2.target, ast.Name):
            raise Unsupported("a comprehension whose second target is not a plain name", node)
        var2, iter2 = gen2.target.id, expr(gen2.iter)
        filters += list(gen2.ifs)
    if len(filters) > 1:
        raise Unsupported("a comprehension with more than one condition", node)
    return {
        "k": "ListComp", "element": expr(node.elt), "varName": gen.target.id,
        "iterable": expr(gen.iter), "var2Name": var2, "iterable2": iter2,
        "filter": expr(filters[0]) if filters else None,
    }


def e_genexp(node):
    # A generator expression has no value of its own: the IR generator unrolls it inside
    # all()/any()/sum()/min()/max() over an iterable whose length is known at compile time
    # and refuses it anywhere else. The clause rules are the comprehension's own.
    out = e_listcomp(node)
    out["k"] = "GenExp"
    return out


def e_lambda(node):
    # An unannotated lambda parameter is uint8 in the C# parser, not untyped.
    return {"k": "Lambda", "params": params_of(node.args, default_type="uint8"),
            "body": expr(node.body)}


EXPR = {
    ast.Constant: e_constant,
    ast.Name: lambda n: {"k": "Var", "name": n.id},
    ast.BinOp: lambda n: {"k": "Binary", "left": expr(n.left),
                          "op": BINOP.get(type(n.op)) or _bad_binop(n),
                          "right": expr(n.right)},
    ast.BoolOp: e_boolop,
    ast.Compare: e_compare,
    ast.UnaryOp: e_unary,
    ast.Call: e_call,
    ast.Attribute: lambda n: {"k": "Member", "object": expr(n.value), "member": n.attr},
    ast.Subscript: e_subscript,
    ast.Slice: e_slice,
    ast.List: lambda n: {"k": "List", "elements": [expr(e) for e in n.elts]},
    ast.Tuple: lambda n: {"k": "Tuple", "elements": [expr(e) for e in n.elts]},
    ast.Set: lambda n: {"k": "Set", "elements": [expr(e) for e in n.elts]},
    ast.Dict: lambda n: {"k": "Dict", "entries": [
        {"key": expr(k), "value": expr(v)} for k, v in zip(n.keys, n.values)]},
    ast.JoinedStr: e_joinedstr,
    ast.ListComp: e_listcomp,
    ast.GeneratorExp: e_genexp,
    ast.IfExp: lambda n: {"k": "Ternary", "trueVal": expr(n.body),
                          "condition": expr(n.test), "falseVal": expr(n.orelse)},
    ast.NamedExpr: lambda n: {"k": "Walrus", "varName": n.target.id, "value": expr(n.value)},
    ast.Lambda: e_lambda,
    ast.Await: lambda n: {"k": "Await", "operand": expr(n.value)},
    ast.Yield: lambda n: {"k": "Yield", "value": expr(n.value)},
    ast.YieldFrom: lambda n: {"k": "YieldFrom", "value": expr(n.value)},
    # `f(*xs)`: the elements are spliced at compile time, so the node carries the sequence.
    ast.Starred: lambda n: {"k": "StarArg", "value": expr(n.value)},
}


def _bad_binop(node):
    raise Unsupported(f"operator {type(node.op).__name__}", node)


# ── statements ───────────────────────────────────────────────────────────────

def block(statements):
    """A suite. Nested defs and classes are statements here, the way the C# parser
    treats them inside a body (a nested def must be @inline; the IR generator says so)."""
    out = []
    for st in statements:
        if isinstance(st, ast.FunctionDef):
            out.append(function_of(st))
            continue
        if isinstance(st, ast.AsyncFunctionDef):
            out.append(function_of(st, is_async=True))
            continue
        if isinstance(st, ast.ClassDef):
            out.append(class_of(st))
            continue
        translated = stmt(st)
        if translated is None:
            continue
        if isinstance(translated, list):
            out.extend(translated)
        else:
            out.append(translated)
    return {"k": "Block", "statements": out}


# Constructs the hand-written parser refuses with a sentence written for the reader. The
# bridge has no handler for them either, but "Delete is not supported" is not the same answer
# as the one Parser.cs gives, and which front end ran is not supposed to change what a user is
# told. Word for word, so the two agree.
#
# Only entries whose text has been copied from Parser.cs belong here. Everything else falls
# through to the generic sentence below, which is honest about being generic.
REFUSALS = {
    ast.Delete: ("'del' is not supported: storage here is static, so a name cannot be "
                 "unbound and nothing would be freed. Remove the statement, or narrow the "
                 "variable's scope by moving it into the function that uses it."),
}


def stmt(node):
    kind = type(node)
    handler = STMT.get(kind)
    if handler is None:
        raise Unsupported(REFUSALS.get(kind, f"{kind.__name__} is not supported"), node)
    out = handler(node)
    if isinstance(out, dict) and "line" not in out:
        out["line"] = line_of(node)
    if isinstance(out, dict) and "col" not in out:
        k = out.get("k")
        if k in POSITIONED_KINDS:
            out.update(position_of(node))
        elif k in DERIVED_KINDS:
            out.update(derived_position(k, node))
    return out


def s_assign(node):
    if len(node.targets) != 1:
        # `a = b = value`: the C# parser expands it into one assignment per target.
        return [dict(assign_one(t, node.value), line=line_of(node)) for t in node.targets]
    return assign_one(node.targets[0], node.value)


def _is_subscript_unpack_elt(el):
    if isinstance(el, ast.Starred):
        el = el.value
    return isinstance(el, ast.Subscript)


def unpack_into_subscripts(target, value):
    # WORD FOR WORD the same desugar as Parser.ParseIndexedUnpack: bind the RHS
    # to `__isubN` (the shape `t = struct.unpack(...)` already lowers) then
    # store t[k] into each original target. Adafruit sht31d writes
    # `word[i*2], crc[i*2], word[(i*2)+1], crc[(i*2)+1] = struct.unpack(...)`.
    serial = _indexed_unpack_serial[0]
    _indexed_unpack_serial[0] = serial + 1
    line = line_of(target)
    temp = f"__isub{serial}"
    bind = {"k": "Assign", "target": {"k": "Var", "name": temp},
            "value": expr(value), "annotatedType": None, "line": line}
    stores = []
    for i, el in enumerate(target.elts):
        if isinstance(el, ast.Starred):
            raise Unsupported(
                "starred unpacking into a subscript is not supported; unpack into names first",
                target)
        stores.append({
            "k": "Assign",
            "target": expr(el),
            "value": {"k": "Index", "target": {"k": "Var", "name": temp},
                      "index": {"k": "Int", "value": i}},
            "annotatedType": None, "line": line,
        })
    return {"k": "Block", "statements": [bind] + stores, "line": line}


def assign_one(target, value):
    if isinstance(target, (ast.Tuple, ast.List)):
        if any(_is_subscript_unpack_elt(el) for el in target.elts):
            return unpack_into_subscripts(target, value)
        names, starred = [], -1
        for i, el in enumerate(target.elts):
            if isinstance(el, ast.Starred):
                starred = i
                el = el.value
            # A name, or an attribute of one carried as its dotted text (#344). The C# parser
            # builds the same string from its tokens, and VisitTupleUnpack rewrites a dotted
            # target into the assignment an author would write on its own line.
            if isinstance(el, ast.Name):
                names.append(el.id)
                continue
            parts = []
            cur = el
            while isinstance(cur, ast.Attribute):
                parts.append(cur.attr)
                cur = cur.value
            if not parts or not isinstance(cur, ast.Name):
                raise Unsupported("an unpacking target must be a name or an attribute of one, "
                                  "such as `a, b = ...` or `self.a, self.b = ...`", target)
            parts.append(cur.id)
            names.append(".".join(reversed(parts)))
        return {"k": "TupleUnpack", "targets": names, "value": expr(value), "starredIndex": starred}
    return {"k": "Assign", "target": expr(target), "value": expr(value), "annotatedType": None}


def _split_top_level(text, sep):
    """Split on `sep` at bracket depth 0. Mirrors AnnotationText.SplitTopLevel /
    TopLevelPipeMembers (C#) closely enough for the one question this file asks of
    it: does a bracket survive Normalize, and did the raw text ever spell a union."""
    parts = []
    depth = 0
    cur = []
    for ch in text:
        if ch == "[":
            depth += 1
        elif ch == "]":
            depth -= 1
        if ch == sep and depth == 0:
            parts.append("".join(cur))
            cur = []
        else:
            cur.append(ch)
    parts.append("".join(cur))
    return parts


def _is_none_spelling(name):
    return name.strip() in ("None", "void")


def _is_union_annotation(annotation):
    """True when the RAW annotation text spells `Optional[X]`, `Union[...]` or
    `X | None` -- i.e. AnnotationText.UnionMembers(annotation) would answer
    non-null, before Normalize has had a chance to collapse it. Used only to
    decide AnnAssign-vs-VarDecl/Assign the same way Parser.cs does; the member
    list itself is read again, from the ANNOTATION FIELD, by
    PythonAstReader.cs's own call to AnnotationText.UnionMembers -- this does
    not need to (and does not try to) reproduce that list."""
    ann = annotation.strip()
    if len(ann) >= 2 and ann[0] in "\"'" and ann[-1] == ann[0]:
        inner = ann[1:-1].strip()
        if inner and '"' not in inner and "'" not in inner:
            return _is_union_annotation(inner)
    if "|" in ann:
        return True
    lb = ann.find("[")
    if lb >= 0 and ann.endswith("]"):
        bare = ann[:lb].rsplit(".", 1)[-1]
        if bare in ("Optional", "Union"):
            return True
    return False


def _collapses_to_bracket_free(annotation):
    """Mirrors the bracket-dropping slice of AnnotationText.Normalize (C#): true
    when Normalize(annotation) ends up with no '[' at all -- `Optional[bytearray]`
    normalizes to "bytearray" (a local's declaration becomes a VarDecl, exactly
    as the hand-written parser's ParseTypeAnnotation already returns the
    NORMALIZED text before Parser.cs's own `type.Contains('[')` check runs).
    `Optional[list[int]]` normalizes to "list[int]", which still has a bracket,
    so this answers False for it -- only the Optional/Union/pipe layers are
    unwrapped here, same as Normalize itself. Kept in step with
    AnnotationText.cs's Normalize; change one, change both."""
    ann = annotation.strip()
    if len(ann) >= 2 and ann[0] in "\"'" and ann[-1] == ann[0]:
        inner = ann[1:-1].strip()
        if inner and '"' not in inner and "'" not in inner:
            return _collapses_to_bracket_free(inner)
    if "|" in ann:
        kept = []
        for m in _split_top_level(ann, "|"):
            m = m.strip()
            if _is_none_spelling(m):
                continue
            if m not in kept:
                kept.append(m)
        if len(kept) == 1:
            return _collapses_to_bracket_free(kept[0])
        return "[" not in ann
    lb = ann.find("[")
    if lb < 0 or not ann.endswith("]"):
        return True
    bare = ann[:lb].rsplit(".", 1)[-1]
    if bare in ("Optional", "Union"):
        members = []
        for m in _split_top_level(ann[lb + 1:-1], ","):
            m = m.strip()
            if not m or _is_none_spelling(m):
                continue
            if m not in members:
                members.append(m)
        if len(members) == 1:
            return _collapses_to_bracket_free(members[0])
        return False
    return False


def s_annassign(node):
    annotation = annotation_of(node.annotation)
    target = node.target
    # The three shapes the C# parser distinguishes, kept exactly: a subscripted
    # annotation is an AnnAssign UNLESS Optional/Union collapses it bracket-free
    # (`Optional[bytearray]` normalizes to "bytearray", so the hand-written
    # parser's own bracket check -- run on the ALREADY-NORMALIZED text -- never
    # sees a bracket there; this reader used to test the RAW text and routed
    # every `Optional[bytearray] = None` local to AnnAssign, one phase before
    # PythonAstReader.cs ever gets to normalize it, so a local of this shape
    # never became the VarDecl its CS-front-end twin did. A field annotation
    # (`self.x: Optional[T]`) is the one case that keeps AnnAssign even after
    # collapsing -- Parser.cs's own `unionMembers != null && name.Contains('.')`
    # branch, because a plain Assign node has nowhere to carry the member list.
    # `self.x: T = v` is an annotated member assignment, and everything else is
    # a declaration.
    is_union = _is_union_annotation(annotation)
    target_is_dotted = isinstance(target, ast.Attribute) and isinstance(target.value, ast.Name)
    if (not _collapses_to_bracket_free(annotation)) or (is_union and target_is_dotted):
        if isinstance(target, ast.Name):
            name = target.id
        elif isinstance(target, ast.Attribute) and isinstance(target.value, ast.Name):
            name = f"{target.value.id}.{target.attr}"
        else:
            raise Unsupported("only simple variables or instance members can be annotated", node)
        return {"k": "AnnAssign", "target": name, "annotation": annotation, "value": expr(node.value)}

    if isinstance(target, ast.Attribute) and isinstance(target.value, ast.Name):
        if node.value is None:
            raise Unsupported("an annotated instance member needs an initial value", node)
        return {"k": "Assign", "target": expr(target), "value": expr(node.value),
                "annotatedType": annotation}

    if not isinstance(target, ast.Name):
        raise Unsupported("only simple variables or instance members can be annotated", node)
    return {"k": "VarDecl", "name": target.id, "varType": annotation, "init": expr(node.value)}


def s_augassign(node):
    # `a **= 2` is rewritten into `a = a ** 2`, the same shape the C# parser produces:
    # the binary operator already lowers, so there is no AugOp for Pow to lower as well.
    if isinstance(node.op, ast.Pow):
        return {"k": "Assign", "target": expr(node.target),
                "value": {"k": "Binary", "left": expr(node.target), "op": "Pow",
                          "right": expr(node.value), "line": line_of(node)}}
    op = AUGOP.get(type(node.op))
    if op is None:
        raise Unsupported(f"augmented operator {type(node.op).__name__}", node)
    return {"k": "AugAssign", "target": expr(node.target), "op": op, "value": expr(node.value)}


def s_if(node):
    # CPython nests elif as an If inside orelse; PyMCU keeps them as a flat list.
    elifs = []
    else_branch = None
    cursor = node.orelse
    parent_col = node.col_offset
    while cursor:
        # CPython represents `elif` and `else:` + a nested `if` identically; PyMCU does not
        # (one is a flat elif list, the other an else branch). The column separates them:
        # an elif starts where its parent does, a nested if is indented past it.
        if len(cursor) == 1 and isinstance(cursor[0], ast.If) \
                and cursor[0].col_offset == parent_col:
            inner = cursor[0]
            elifs.append({"condition": expr(inner.test), "body": block(inner.body)})
            cursor = inner.orelse
        else:
            else_branch = block(cursor)
            break
    return {"k": "If", "condition": expr(node.test), "then": block(node.body),
            "elifs": elifs, "else": else_branch}


def s_for(node):
    if isinstance(node.target, ast.Name):
        var_name, var2 = node.target.id, ""
    elif isinstance(node.target, ast.Tuple) and len(node.target.elts) == 2 \
            and all(isinstance(e, ast.Name) for e in node.target.elts):
        var_name, var2 = node.target.elts[0].id, node.target.elts[1].id
    else:
        raise Unsupported("a for target that is not one or two plain names", node)

    body = block(node.body)
    # `for ... else`: the else clause runs only when the loop was not broken out of. The
    # C# reader lowers it (LoopElseDesugar), the same way the hand-written parser does.
    else_body = block(node.orelse) if node.orelse else None

    # `for i in range(...)` carries the bounds, not an iterable -- same split the
    # C# parser makes, and the IR generator depends on it.
    it = node.iter
    if isinstance(it, ast.Call) and isinstance(it.func, ast.Name) and it.func.id == "range" \
            and not it.keywords:
        args = [expr(a) for a in it.args]
        if len(args) == 1:
            start, stop, step = None, args[0], None
        elif len(args) == 2:
            start, stop, step = args[0], args[1], None
        elif len(args) == 3:
            start, stop, step = args
        else:
            raise Unsupported("range() with that many arguments", node)
        return {"k": "For", "varName": var_name, "var2Name": var2, "rangeStart": start,
                "rangeStop": stop, "rangeStep": step, "iterable": None, "body": body,
                "else": else_body}

    return {"k": "For", "varName": var_name, "var2Name": var2, "rangeStart": None,
            "rangeStop": None, "rangeStep": None, "iterable": expr(it), "body": body,
            "else": else_body}


def s_while(node):
    return {"k": "While", "condition": expr(node.test), "body": block(node.body),
            "else": block(node.orelse) if node.orelse else None}


def s_with(node):
    # `with a as x, b as y:` nests, innermost last -- the same shape the C# parser builds.
    body = block(node.body)
    result = None
    for item in reversed(node.items):
        as_name = ""
        if item.optional_vars is not None:
            if not isinstance(item.optional_vars, ast.Name):
                raise Unsupported("a with target that is not a plain name", node)
            as_name = item.optional_vars.id
        # The inner with is the body DIRECTLY, not a block wrapping it: that is the shape
        # the C# parser builds, and the trees have to match node for node.
        result = {"k": "With", "context": expr(item.context_expr), "asName": as_name,
                  "body": body if result is None else result, "line": line_of(node)}
        body = result
    if result is None:
        raise Unsupported("with without a context manager", node)
    return result


def s_raise(node):
    # `raise X() from e` (#434, reversing the refusal half of #277). The cause is parsed
    # by CPython -- a syntax error in it still surfaces -- and never translated: there is
    # no traceback to attach it to, so the compiled form is `raise X(...)`. Read here so
    # the node is not silently dropped unseen; then discarded, matching the C# parser.
    _ = node.cause

    # PyMCU records the exception NAME and either a literal message or the expression
    # a deferred print will replay (#435).
    if node.exc is None:
        return {"k": "Raise", "errorType": "", "message": "", "messageName": None,
                "messageExpr": None, "hasArg": False}

    exc = node.exc
    if isinstance(exc, ast.Name):
        return {"k": "Raise", "errorType": exc.id, "message": "", "messageName": None,
                "messageExpr": None, "hasArg": False}
    if isinstance(exc, ast.Call) and isinstance(exc.func, ast.Name):
        message, message_name, message_expr = "", None, None
        if exc.args:
            arg = exc.args[0]
            if isinstance(arg, ast.Constant) and isinstance(arg.value, str):
                message = arg.value
            elif isinstance(arg, ast.Name):
                message_name = arg.id
            else:
                # Non-literal message: f-string, concatenation, call. Carried and lowered
                # as a deferred print when some handler binds a name (#435). A program
                # that never reads the message drops it, the same gate a literal already
                # has (#369).
                message_expr = expr(arg)
        return {"k": "Raise", "errorType": exc.func.id, "message": message,
                "messageName": message_name, "messageExpr": message_expr,
                "hasArg": bool(exc.args)}
    raise Unsupported("that raise form", node)


def s_try_star(node):
    # Reached through STMT, so it replaces the generic fallback, which named the AST class
    # (`TryStar is not supported`) rather than anything the program wrote.
    raise Unsupported(
        "'except*' (exception groups) is not supported. PyMCU signals one exception at a "
        "time, so there is no group to split. Write 'except <Type>:'",
        node.handlers[0] if node.handlers else node)


def s_try(node):
    handlers = []
    for h in node.handlers:
        exn = ""
        # Both refusals are the C# parser's, word for word (#196). This front end used to take
        # `as e` and drop the binding, and to unparse a tuple into a type name nothing defines,
        # so the same program built here and was refused there.
        # `except (A, B):` (#346). Carried as the comma-joined text the C# parser builds from
        # its tokens; VisitTry compares the error code against each alternative, all of them
        # reaching the one body.
        if isinstance(h.type, ast.Tuple):
            if not h.type.elts:
                raise Unsupported(
                    "'except ():' names no exception type, so nothing can reach this handler. "
                    "Name the types to catch, or write 'except:' to catch any", h)
            for el in h.type.elts:
                # A dotted type (`except (mod.A, mod.B):`) unparses to the same text the
                # C# parser builds from its tokens. Anything that is not a name or a
                # dotted chain rooted in one is refused AT the element, which is where
                # the hand-written parser's Consume points.
                cur = el
                while isinstance(cur, ast.Attribute):
                    cur = cur.value
                if not isinstance(cur, ast.Name):
                    raise Unsupported(
                        "an exception type inside the parentheses after 'except' must be a "
                        f"name or a dotted module.Type, and '{ast.unparse(el)}' is not", el)
            exn = ",".join(ast.unparse(el) for el in h.type.elts)
        elif h.type is not None:
            exn = ast.unparse(h.type)
        # `except X as e` binds a bounded exception object (#369): the type code the
        # dispatcher already compares, and the static id of a string-literal message.
        handlers.append({"exnType": exn, "name": h.name,
                         "body": [s for s in block(h.body)["statements"]]})
    return {
        "k": "Try",
        "body": block(node.body)["statements"],
        "handlers": handlers,
        "finally": block(node.finalbody)["statements"] if node.finalbody else None,
        "else": block(node.orelse)["statements"] if node.orelse else None,
    }


def s_assert(node):
    message = ""
    if node.msg is not None:
        if isinstance(node.msg, ast.Constant) and isinstance(node.msg.value, str):
            message = node.msg.value
        else:
            raise Unsupported("an assert message that is not a string literal", node)
    return {"k": "Assert", "condition": expr(node.test), "message": message}


def s_match(node):
    branches = []
    for case in node.cases:
        pattern, capture = pattern_of(case.pattern)
        branches.append({
            "pattern": pattern,
            "guard": expr(case.guard) if case.guard is not None else None,
            "capture": capture,
            "body": block(case.body),
        })
    return {"k": "Match", "target": expr(node.subject), "branches": branches}


def pattern_of(pat):
    """Returns (pattern expression or None for the wildcard, capture name)."""
    if isinstance(pat, ast.MatchValue):
        return expr(pat.value), ""
    if isinstance(pat, ast.MatchSingleton):
        return expr(ast.Constant(value=pat.value, lineno=line_of(pat), col_offset=0)), ""
    if isinstance(pat, ast.MatchAs):
        if pat.pattern is None:
            return None, (pat.name or "")
        inner, _ = pattern_of(pat.pattern)
        return inner, (pat.name or "")
    if isinstance(pat, ast.MatchClass):
        # `case T(...)` is read by the C# parser as the call expression `T(...)`:
        # the class is the callee and the inner patterns read as its arguments
        # (a capture name is a Var, which is what pattern_element produces).
        args = [pattern_element(p) for p in pat.patterns]
        for attr, kp in zip(pat.kwd_attrs, pat.kwd_patterns):
            args.append({"k": "Keyword", "key": attr, "value": pattern_element(kp),
                         "line": line_of(pat)})
        return {"k": "Call", "callee": expr(pat.cls), "args": args,
                "line": line_of(pat)}, ""
    if isinstance(pat, ast.MatchOr):
        # `case 'PB0' | 'PB1':` is a BitOr chain in the PyMCU AST, which is what
        # CompileTimeEvaluator.FlattenOrPattern walks -- not a tuple.
        acc = pattern_of(pat.patterns[0])[0]
        for alt in pat.patterns[1:]:
            acc = {"k": "Binary", "left": acc, "op": "BitOr",
                   "right": pattern_of(alt)[0], "line": line_of(pat)}
        return acc, ""
    if isinstance(pat, ast.MatchSequence):
        # `case [0xFF, cmd, data]:` -- the C# parser reads the whole pattern as an ordinary
        # expression, so a capture inside a sequence is a NAME, not a hole.
        return {"k": "List", "elements": [pattern_element(p) for p in pat.patterns],
                "line": line_of(pat)}, ""
    raise Unsupported(f"match pattern {type(pat).__name__}", pat)


def pattern_element(pat):
    """A pattern in a position where the C# parser would have read an expression:
    a capture is the name itself, a wildcard is the name '_'."""
    if isinstance(pat, ast.MatchAs):
        if pat.pattern is None:
            return {"k": "Var", "name": pat.name or "_", "line": line_of(pat)}
        inner = pattern_element(pat.pattern)
        return inner
    if isinstance(pat, ast.MatchStar):
        # The C# parser reads the pattern as an expression and stops at the `*`. Reading it
        # here as a plain capture bound the name to one element and left the rest of the
        # sequence unmatched, so `case [head, *tail]` took the arm for every length and
        # printed the wrong element.
        raise Unsupported("a star pattern (`*rest`) in a sequence pattern is not supported: "
                          "match the elements by position, or take the tail with a slice", pat)
    value, _ = pattern_of(pat)
    if value is None:
        return {"k": "Var", "name": "_", "line": line_of(pat)}
    return value


def s_import(node):
    out = []
    for alias in node.names:
        entry = {"k": "Import", "module": alias.name, "symbols": [], "level": 0,
                 "aliases": {}, "moduleAlias": alias.asname or "", "line": line_of(node)}
        out.append(entry)
    return out


def s_importfrom(node):
    symbols, aliases = [], {}
    for alias in node.names:
        if alias.name == "*":
            symbols.append("*")
            continue
        symbols.append(alias.name)
        if alias.asname:
            aliases[alias.name] = alias.asname
    return {"k": "Import", "module": node.module or "", "symbols": symbols,
            "level": node.level or 0, "aliases": aliases, "moduleAlias": ""}


STMT = {
    ast.Assign: s_assign,
    ast.AnnAssign: s_annassign,
    ast.AugAssign: s_augassign,
    ast.Expr: lambda n: s_expr_stmt(n),
    ast.Return: lambda n: {"k": "Return", "value": expr(n.value)},
    ast.If: s_if,
    ast.For: s_for,
    ast.While: s_while,
    ast.With: s_with,
    ast.Raise: s_raise,
    ast.Try: s_try,
    ast.TryStar: s_try_star,
    ast.Assert: s_assert,
    ast.Match: s_match,
    ast.Pass: lambda n: {"k": "Pass"},
    ast.Break: lambda n: {"k": "Break"},
    ast.Continue: lambda n: {"k": "Continue"},
    ast.Global: lambda n: {"k": "Global", "names": list(n.names)},
    ast.Nonlocal: s_nonlocal,
    ast.Import: s_import,
    ast.ImportFrom: s_importfrom,
}


# ── functions and classes ────────────────────────────────────────────────────

def params_of(args, default_type=""):
    positional = list(args.posonlyargs) + list(args.args)
    posonly = len(args.posonlyargs)
    defaults = list(args.defaults)
    pad = len(positional) - len(defaults)
    out = []
    for i, a in enumerate(positional):
        default = defaults[i - pad] if i >= pad else None
        out.append({"name": a.arg, "type": annotation_of(a.annotation) or default_type,
                    "default": expr(default) if default is not None else None,
                    **({"posonly": True} if i < posonly else {}),
                    **param_position(a)})
    # `*args` sits between the positional parameters and the keyword-only ones, exactly where
    # Python puts it, so a keyword-only parameter after it keeps its position in the list.
    if args.vararg is not None:
        out.append({"name": args.vararg.arg, "type": annotation_of(args.vararg.annotation) or "",
                    "default": None, "vararg": True, **param_position(args.vararg)})
    for a, d in zip(args.kwonlyargs, args.kw_defaults):
        out.append({"name": a.arg, "type": annotation_of(a.annotation) or default_type,
                    "default": expr(d) if d is not None else None, "kwonly": True,
                    **param_position(a)})
    if args.kwarg is not None:
        out.append({"name": args.kwarg.arg, "type": annotation_of(args.kwarg.annotation) or "",
                    "default": None, "kwarg": True, **param_position(args.kwarg)})
    return out


def param_position(arg):
    """The parameter NAME, which is where Parser stamps a Param.

    ast.arg spans `name: annotation`, so its own length is not the name's. Writing the name's
    length is exact rather than approximate: it is the string the AST already carries.
    """
    col = getattr(arg, "col_offset", None)
    line = getattr(arg, "lineno", None)
    if col is None or line is None:
        return {}
    return {"line": line, "col": col + 1, "len": max(1, len(arg.arg))}


TYPE_PARAMS_MESSAGE = ("PEP 695 type parameters are not supported: PyMCU has no generics, and the "
                       "bracket opens a scope of its own that a body would read its names from. "
                       "Write the function over the concrete type")


def refuse_type_params(node):
    """`def f[T](...)`, `class Box[T]`: the C# parser stops at the `[`; the AST carries the list in
    a field nothing read, so the bracket vanished, `def f[T, T]` compiled (CPython rejects it),
    and a `T` in the body resolved to the module's T instead of the parameter (#521). The
    refusal lands on the `[`, where the C# parser's lands."""
    params = getattr(node, "type_params", None)
    if not params:
        return
    first = params[0]
    col = getattr(first, "col_offset", 0)
    if SOURCE:
        lines = SOURCE.splitlines()
        if 0 < first.lineno <= len(lines):
            at = lines[first.lineno - 1].rfind("[", 0, col + 1)
            if at >= 0:
                col = at
    probe = ast.Name(id="[", ctx=ast.Load(), lineno=first.lineno, col_offset=col,
                     end_lineno=first.lineno, end_col_offset=col + 1)
    raise Unsupported(TYPE_PARAMS_MESSAGE, probe)


def function_of(node, is_async=False):
    refuse_type_params(node)
    # Two defaults the C# parser applies and the rest of the compiler reads:
    # an undeclared return type is "void" (not empty), and every __dunder__ is
    # implicitly @inline (which is what makes an undecorated __init__ work).
    return_type = annotation_of(node.returns) or "void"
    implicit_inline = len(node.name) >= 4 and node.name.startswith("__") and node.name.endswith("__")

    position = position_of(node)
    if "col" in position:
        marked = async_introducer_len(node) if is_async else DEF_KEYWORD_LEN
        if marked is None:
            position.pop("len", None)
        else:
            position["len"] = marked

    fn = {
        "k": "Function", "name": node.name, "params": params_of(node.args),
        "returnType": return_type, "body": _body_of(node),
        "isInline": implicit_inline, "isClassMethod": False, "isInterrupt": False, "vector": 0,
        "isPropertyGetter": False, "isPropertySetter": False, "propertyName": "",
        "isNaked": False, "isExtern": False, "externSymbol": "", "isExportC": False,
        "isOutline": False, "warning": "", "isPio": False, "pioParams": {},
        "isAsync": is_async, "line": line_of(node),
        # function_of is called straight from translate() and block(), never through
        # stmt(), so the position stamping there does not reach it and has to be applied
        # here. CPython puts a FunctionDef at its `def`, with decorators in a separate
        # list, which is where Parser stamps it too.
        #
        # The length is the `def` keyword and is written here rather than taken from the
        # node: a function ALWAYS spans more than one line, so position_of dropped the
        # length every time and the underline was one character against the other front
        # end's three.
        #
        # `async def` is left alone, and it is a KNOWN GAP, not an oversight. CPython puts
        # an AsyncFunctionDef at its `async` and the hand-written parser stamps the `def`
        # six characters later, so the two front ends already name different characters.
        # Underlining three from the `async` would draw `^~~` over `asy`: a length fix
        # applied on top of a position divergence makes the output worse, not better.
        # Pinned by test_an_async_def_is_the_known_position_gap.
        **position,
    }
    for dec in node.decorator_list:
        apply_decorator(fn, dec, node)
    return fn


def apply_decorator(fn, dec, node):
    # Bare names.
    if isinstance(dec, ast.Name):
        name = dec.id
        if name == "inline":
            fn["isInline"] = True
        elif name == "property":
            fn["isPropertyGetter"] = True
            fn["isInline"] = True
        elif name == "naked":
            fn["isNaked"] = True
        elif name in ("used", "export_c"):
            fn["isExportC"] = True
        elif name == "outline":
            fn["isOutline"] = True
        elif name == "staticmethod":
            pass
        elif name == "classmethod":
            # Compile-time class-namespace population: cls is the receiver class.
            # Force-inlined, matching the C# front end (Parser.cs).
            fn["isClassMethod"] = True
            fn["isInline"] = True
        elif name == "asm_pio":
            fn["isPio"] = True
        elif name == "interrupt":
            fn["isInterrupt"] = True
            fn["vector"] = 0x04
        else:
            raise Unsupported(f"unknown decorator @{name}", node)
        return

    # `@x.setter` and `@rp2.asm_pio`.
    if isinstance(dec, ast.Attribute):
        if dec.attr == "setter" and isinstance(dec.value, ast.Name):
            fn["isPropertySetter"] = True
            fn["isInline"] = True
            fn["propertyName"] = dec.value.id
            return
        if dec.attr == "asm_pio":
            fn["isPio"] = True
            return
        raise Unsupported(f"unknown decorator @{ast.unparse(dec)}", node)

    # Called decorators.
    if isinstance(dec, ast.Call):
        target = dec.func
        name = target.id if isinstance(target, ast.Name) else getattr(target, "attr", "")
        if name == "interrupt":
            fn["isInterrupt"] = True
            fn["vector"] = 0x04
            if dec.args:
                vec = dec.args[0]
                if not (isinstance(vec, ast.Constant) and isinstance(vec.value, int)):
                    raise Unsupported("@interrupt() vector must be a literal address", node)
                fn["vector"] = vec.value
            return
        if name == "extern":
            fn["isExtern"] = True
            if not dec.args or not isinstance(dec.args[0], ast.Constant) \
                    or not isinstance(dec.args[0].value, str):
                raise Unsupported('@extern("symbol") needs a string literal', node)
            fn["externSymbol"] = dec.args[0].value
            return
        if name == "warning":
            if not dec.args or not isinstance(dec.args[0], ast.Constant) \
                    or not isinstance(dec.args[0].value, str):
                raise Unsupported('@warning("...") needs a string literal', node)
            fn["warning"] = dec.args[0].value
            return
        if name == "asm_pio":
            fn["isPio"] = True
            for kw in dec.keywords:
                if kw.arg is None:
                    raise Unsupported("**kwargs in @asm_pio", node)
                fn["pioParams"][kw.arg] = expr(kw.value)
            return
        raise Unsupported(f"unknown decorator @{name}(...)", node)

    raise Unsupported("that decorator form", node)


def class_of(node):
    refuse_type_params(node)
    bases = []
    for b in node.bases:
        bases.append(ast.unparse(b))
    # IsStatic is not a decorator: the C# parser sets it on every class it builds, and the
    # only class decorator it accepts is @value.
    cls = {"k": "Class", "name": node.name, "bases": bases, "body": block(node.body),
           "isStatic": True, "isDataclass": False, "isValue": False, "line": line_of(node),
           # class_of is called straight from translate() and block(), never through stmt(),
           # so its DERIVED_KINDS entry is not reached and the position has to be applied here.
           # Exactly the same trap function_of documents two definitions above; the first time
           # it cost a front-end divergence that only the LENGTH column showed.
           **derived_position("Class", node)}
    for dec in node.decorator_list:
        name = dec.id if isinstance(dec, ast.Name) else \
            (dec.func.id if isinstance(dec, ast.Call) and isinstance(dec.func, ast.Name) else "")
        if name == "value":
            cls["isValue"] = True
        else:
            raise Unsupported(f"unknown class decorator @{name or ast.unparse(dec)}", node)
    return cls


def translate(source, filename):
    global SOURCE
    SOURCE = source
    _indexed_unpack_serial[0] = 0
    tree = ast.parse(source, filename=filename)
    program = {"imports": [], "functions": [], "globals": []}
    for node in tree.body:
        if isinstance(node, (ast.Import, ast.ImportFrom)):
            result = stmt(node)
            program["imports"].extend(result if isinstance(result, list) else [result])
        elif isinstance(node, ast.FunctionDef):
            program["functions"].append(function_of(node))
        elif isinstance(node, ast.AsyncFunctionDef):
            program["functions"].append(function_of(node, is_async=True))
        elif isinstance(node, ast.ClassDef):
            program["globals"].append(class_of(node))
        else:
            result = stmt(node)
            if result is None:
                continue
            program["globals"].extend(result if isinstance(result, list) else [result])
    return program


def main():
    if len(sys.argv) != 2:
        print(json.dumps({"error": "usage: pymcu_translate.py <file.py>", "line": 0}))
        return 2
    path = sys.argv[1]
    try:
        with open(path, "r", encoding="utf-8") as fh:
            source = fh.read()
    except OSError as e:
        print(json.dumps({"error": f"cannot read {path}: {e}", "line": 0}))
        return 2

    try:
        program = translate(source, path)
    except SyntaxError as e:
        # CPython's offset is already 1-based.
        print(json.dumps({"error": f"{e.msg}", "line": e.lineno or 0, "col": e.offset or 0}))
        return 1
    except Unsupported as e:
        print(json.dumps({"error": str(e), "line": e.line, "col": e.col, "len": e.length}))
        return 1

    json.dump(program, sys.stdout)
    return 0


if __name__ == "__main__":
    sys.exit(main())
