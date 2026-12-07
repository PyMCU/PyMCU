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

namespace PyMCU.Frontend;

public class Parser
{
    private readonly IReadOnlyList<Token> tokens;
    /// The refusal for a raise message that is neither literals nor a name.
    ///
    /// WORD FOR WORD the same string as the CPython bridge's (pymcu_translate.py, s_raise).
    /// The two front ends refused the same programs at different columns AND with different
    /// text (#236); the bridge's version said only what was wrong, this one says what is
    /// accepted, so this is the wording that survived. Change one and change the other, or the
    /// parity test in tests/driver/test_frontend_diagnostic_parity.py fails, which is what it
    /// is for.
    ///
    /// The old lead clause was "Expected ')' after the error message", which described the
    /// parser's predicament rather than the program's. It went with the old column.
    private const string RaiseMessageRefusal =
        "a raise message must be one or more adjacent string literals, or the name of a " +
        "module-level string constant";

    private const string UnionAnnotationRefusal =
        "a union type annotation is not supported. PyMCU needs one concrete type, because the " +
        "storage for a value is decided at compile time and two types do not share a size";

    private int pos = 0;
    private int functionDepth = 0;

    // The names of the functions currently being parsed, outermost first. Only used so a
    // diagnostic can say WHICH function it is talking about; `functionDepth` remains the
    // authority on nesting.
    private readonly List<string> enclosingFunctions = new();

    // Extra modules from a comma-separated `import a, b, c`: ParseImportStatement returns
    // the first and queues the rest here for the caller to drain.
    private readonly Queue<ImportStmt> pendingImports = new();

    // Serial for the temps a subscript unpack desugars into (`word[i], crc[i] = ...`
    // becomes `__isubN_0, __isubN_1 = ...` then two indexed stores). Shared with the
    // CPython bridge's `_indexed_unpack_serial` so both front ends emit the same names.
    private int indexedUnpackSerial;

    public Parser(IReadOnlyList<Token> tokens)
    {
        this.tokens = tokens;
    }

    public ProgramNode ParseProgram()
    {
        var prog = new ProgramNode();

        while (!Check(TokenType.EndOfFile))
        {
            if (Match(TokenType.Newline)) continue;

            if (Check(TokenType.From) || Check(TokenType.Import))
            {
                prog.Imports.Add(ParseImportStatement());
                while (pendingImports.Count > 0)
                    prog.Imports.Add(pendingImports.Dequeue());
            }
            else if (Check(TokenType.At) && DecoratorsLeadToClass())
            {
                prog.GlobalStatements.Add(ParseClassDefinitionWithDecorators());
            }
            else if (Check(TokenType.Identifier) && Peek().Value == "async" && PeekNext().Type == TokenType.Def)
            {
                var (asyncTok, defTok) = (Peek(), PeekNext());
                Advance(); // consume `async`
                var asyncFn = ParseFunction();
                asyncFn.IsAsync = true;
                StampAsyncIntroducer(asyncFn, asyncTok, defTok);
                prog.Functions.Add(asyncFn);
            }
            else if (Check(TokenType.Def) || Check(TokenType.At))
            {
                prog.Functions.Add(ParseFunction());
            }
            else
            {
                // The statement parser's own error is the specific one and is rethrown as it
                // stands. It used to be wrapped -- "Expected function definition, import, or
                // valid statement. Original error: " + e.Message -- which put a generic
                // sentence in front of a message written to be read, and the phrase "Original
                // error:" in front of that, telling the reader they are looking at compiler
                // internals rather than at their program. The wrapper never improved an inner
                // message: `@classmethod` arrived here carrying its own account of why, and
                // `...` arrived carrying a position, and both were buried. It also lost the
                // inner error's line and column, since Error() re-reads the CURRENT token,
                // which by then is wherever the parser stopped unwinding.
                prog.GlobalStatements.Add(ParseStatement());
            }
        }

        return prog;
    }

    public Expression ParseExpressionPublic() => ParseExpression();

    private Token Peek() => pos >= tokens.Count ? tokens[^1] : tokens[pos];

    private Token PeekNext()
    {
        int next = pos + 1;
        return next >= tokens.Count ? tokens[^1] : tokens[next];
    }

    private Token PeekAt(int offset)
    {
        int idx = pos + offset;
        return idx >= tokens.Count ? tokens[^1] : tokens[idx];
    }

    private Token Previous() => pos == 0 ? tokens[0] : tokens[pos - 1];

    private Token Advance()
    {
        if (pos < tokens.Count) pos++;
        return tokens[pos - 1];
    }

    private bool Check(TokenType type) => Peek().Type == type;

    private bool Match(TokenType type)
    {
        if (Check(type))
        {
            Advance();
            return true;
        }

        return false;
    }

    private Token Consume(TokenType type, string errorMessage)
    {
        if (Check(type)) return Advance();
        Error(errorMessage);
        return default; // Unreachable
    }

    private void ConsumeStatementEnd()
    {
        if (Match(TokenType.Semicolon))
        {
            Match(TokenType.Newline);
            return;
        }

        if (Match(TokenType.Newline)) return;
        if (Check(TokenType.Dedent)) return;
        if (Check(TokenType.EndOfFile)) return;

        // '@' between two expressions is matrix multiplication. It is never valid here, and
        // the statement-end message named neither it nor the operator, so a reader met
        // "Expected newline or end of block" pointing at their '@' (#169). There is no
        // accept-it option: the IR has no matrix type for __matmul__ to dispatch to.
        if (Check(TokenType.At))
            Error("the '@' operator (matrix multiplication) is not supported; PyMCU has no "
                  + "matrix type");

        Error("Expected newline or end of block");
    }

    // Shared with the Python front end (Frontend/PyParser/pymcu_translate.py), which had a
    // shorter text of its own: "@classmethod is not supported (no runtime class object)", with
    // neither the reason nor a way forward. Two front ends answering the same program with two
    // different messages is its own defect (#196), so the text lives in one place in each and
    // reads the same.
    //
    // The @staticmethod alternative this used to offer is GONE because it does not work.
    // Measured: `A.make()` on a @staticmethod answers "Function 'A_make' expects 1 arguments,
    // but 0 were provided" -- the method still carries self. The module-level factory does
    // work, verified by compiling one, so it is the only thing offered.
    internal const string ClassMethodUnsupported =
        "@classmethod is not supported: there is no runtime class object on bare metal for cls "
        + "to be. Write a module-level factory function instead (`def make() -> T:` returning "
        + "`T(...)`), which compiles.";

    /// Reports at the next token. Correct only for a message about what is COMING, such as
    /// "Expected ')'", where Peek() is the thing that was not what it should have been.
    ///
    /// For a refusal -- "X is not supported" -- it is the wrong token, because by then X has
    /// been consumed and Peek() is whatever follows. Use ErrorAt with the token the message is
    /// about. Two shapes come out of getting this wrong and they look like different bugs:
    ///
    ///   Peek() is a real token   the caret lands on what follows, the `for` of a generator
    ///                            expression or the `]` closing a comprehension
    ///   Peek() is a NEWLINE      the caret lands on the indentation, because a newline token
    ///                            carries a hardcoded column 1 and the line it terminates
    ///
    /// The second is the one that reads as "this diagnostic has no position at all".
    private void Error(string message)
    {
        var t = Peek();
        if (t.Type == TokenType.EndOfFile)
            throw new SyntaxError("Unexpected EOF while parsing", t.Line, t.Column, 1);
        throw new SyntaxError(message, t.Line, t.Column, t.Length);
    }

    /// Reports at the token the message is ABOUT, which for a refusal is the construct being
    /// refused rather than whatever follows it.
    private void ErrorAt(Token at, string message) =>
        throw new SyntaxError(message, at.Line, at.Column, at.Length);

    /// Reports across a RANGE of tokens, for a refusal about a whole expression rather than
    /// about one token of it.
    ///
    /// The length is dropped when the two tokens are on different lines, for the same reason
    /// Spanning() drops it: a length measured on one line and drawn on another underlines
    /// whatever happens to sit there.
    private void ErrorSpanning(Token first, Token last, string message)
    {
        // Zero, not first.Length, when the tokens are on different lines. Falling back to the
        // first token's length underlines the first token of a multi-line expression, which
        // says "this bit" about the one part that may be fine. Measured: the CPython bridge
        // drops the length here (position_of), so anything else is a parity divergence in the
        // underline while the column agrees, which is the class the parity test was widened
        // to catch.
        int span = first.Line == last.Line
            ? Math.Max(1, last.Column + last.Length - first.Column)
            : 0;
        throw new SyntaxError(message, first.Line, first.Column, span);
    }

    /// The last token of the union type expression the cursor is sitting inside.
    ///
    /// So the refusal can underline the WHOLE union rather than the `|` that gave it away. The
    /// CPython bridge marks the whole thing, because its BinOp node spans it, and the two have
    /// to agree on the underline and not only the column.
    ///
    /// Stops at the first token that cannot be part of a type: the `=`, the `:`, the newline.
    private Token UnionEndToken()
    {
        Token last = Peek();
        for (int i = pos; i < tokens.Count; i++)
        {
            Token t = tokens[i];
            if (t.Type is not (TokenType.Pipe or TokenType.Identifier or TokenType.None
                or TokenType.Number or TokenType.LBracket or TokenType.RBracket
                or TokenType.Comma or TokenType.Star or TokenType.Dot)) break;
            last = t;
        }
        return last;
    }

    /// The last token of the argument that starts at the cursor, found by scanning to the `)`
    /// that closes the call.
    ///
    /// Needed because the caller wants to underline a whole expression it deliberately did NOT
    /// parse. Newlines are skipped rather than returned so a message written across lines ends
    /// at its last real token.
    private Token ArgumentEndToken()
    {
        int depth = 0;
        Token last = Peek();
        for (int i = pos; i < tokens.Count; i++)
        {
            Token t = tokens[i];
            if (t.Type == TokenType.EndOfFile) break;
            if (t.Type is TokenType.LParen or TokenType.LBracket or TokenType.LBrace) depth++;
            else if (t.Type is TokenType.RBracket or TokenType.RBrace) depth--;
            else if (t.Type == TokenType.RParen)
            {
                if (depth == 0) break;
                depth--;
            }
            if (t.Type != TokenType.Newline) last = t;
        }
        return last;
    }

    private void IndentError(string message)
    {
        var t = Peek();
        throw new IndentationError(message, t.Line, t.Column, t.Length);
    }

    // Index of the first character of an f-string replacement field that sits outside every
    // bracket and every quoted run and satisfies `match`, or -1. The markers that end a field
    // (':', '!', '=') all also occur inside the expression, so every search for one has to skip
    // the same two kinds of text.
    private static int ScanField(string src, Func<string, int, bool> match)
    {
        int depth = 0;
        char quote = (char)0;
        for (int k = 0; k < src.Length; k++)
        {
            char ch = src[k];
            if (quote != (char)0)
            {
                if (ch == (char)92) k++;
                else if (ch == quote) quote = (char)0;
                continue;
            }

            if (ch == (char)34 || ch == (char)39) quote = ch;
            else if (ch == '(' || ch == '[' || ch == '{') depth++;
            else if (ch == ')' || ch == ']' || ch == '}') depth--;
            else if (depth == 0 && match(src, k)) return k;
        }

        return -1;
    }

    /// Is this the text of a type name someone could have written without quotes?
    ///
    /// A quoted annotation is the SAME annotation with quotes round it (#261). An unquoted
    /// forward reference already compiles, and so does an unquoted dotted class
    /// (`busio.I2C`, #342). `"Vec"` and `"adafruit_si7021.SI7021"` therefore pass;
    /// `"Optional[Vec]"` does not: a typing subscript as the whole quoted string is not
    /// what the unquoted reader would have tokenised from a single string token.
    /// Adafruit si7021 writes <c>obj: "adafruit_si7021.SI7021"</c>.
    private static bool IsQuotedTypeName(string s)
    {
        if (s.Length == 0) return false;
        int i = 0;
        while (i < s.Length)
        {
            if (!char.IsLetter(s[i]) && s[i] != '_') return false;
            i++;
            while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
            if (i == s.Length) return true;
            if (s[i] != '.') return false;
            i++;
            if (i == s.Length) return false;
        }
        return false;
    }

    /// <summary>
    /// The bracketed part of an annotation, from the '[' to its match, as text (#345).
    ///
    /// The reader this replaces accepted one bracket holding a bare name or a number, so the
    /// moment anything else appeared inside -- a dotted name, a nested subscript, a `...`, an
    /// empty `[]` -- the parse stopped at the bracket it wanted, at a column inside the
    /// annotation, without ever using the word annotation. Every one of those shapes has a
    /// true sentence waiting for it in CheckAnnotationNames, which was simply never reached.
    ///
    /// So the shape is READ here and JUDGED there. This function decides nothing about which
    /// annotations are legal; it only gets the whole of one into the string the rest of the
    /// compiler already reads.
    ///
    /// The spelling is unchanged for everything that compiled before: tokens are joined with
    /// no separator at all, which is what the old reader produced for `uint8[4]`, `uint8[n*3]`,
    /// `const[uint8[4]]` and `tuple[uint8,uint16]`, and what pymcu_translate.py produces on the
    /// other side by stripping the spaces out of ast.unparse.
    /// </summary>
    private string ReadAnnotationSubscript()
    {
        int openPos = pos;
        var text = new System.Text.StringBuilder();
        int depth = 0;
        do
        {
            Token t = Peek();
            if (t.Type == TokenType.EndOfFile || t.Type == TokenType.Newline)
            {
                // At the token the reader can act on -- the '[' that was never closed -- and
                // not at wherever the run of tokens gave out, which is the end of the file.
                pos = openPos;
                Error("the type annotation is missing its closing ']'");
            }

            // `...` inside an annotation is CARRIED into the text now, not refused here (#357).
            //
            // It was refused because a known head returns from CheckAnnotationNames without
            // looking inside, so carrying it would have let one front end compile what the
            // other refuses. That reasoning was right about the risk and wrong about the cure:
            // the CPython bridge accepted `Callable[..., None]` all along, so refusing it here
            // WAS the divergence. Both readers now produce the same text, one normaliser reads
            // it, and the judging happens downstream where the position is known -- which is
            // the only place that can tell a tuple whose length matters from one whose does not.

            if (t.Type == TokenType.LBracket) depth++;
            else if (t.Type == TokenType.RBracket) depth--;
            text.Append(TokenText(t));
            Advance();
        } while (depth > 0);
        return text.ToString();
    }

    /// <summary>The characters a token was written with, for rebuilding annotation text.</summary>
    private static string TokenText(Token t) => t.Type switch
    {
        TokenType.LBracket => "[",
        TokenType.RBracket => "]",
        TokenType.Comma => ",",
        TokenType.Dot => ".",
        TokenType.Star => "*",
        TokenType.Plus => "+",
        TokenType.Minus => "-",
        TokenType.Pipe => "|",
        TokenType.Colon => ":",
        TokenType.LParen => "(",
        TokenType.RParen => ")",
        TokenType.None => "None",
        TokenType.String => (char)34 + t.Value + (char)34,
        _ => t.Value,
    };

    private string ParseTypeAnnotation()
    {
        // The first token of the annotation, kept so the union refusal below can underline
        // the whole annotation. It used to be the identifier token, which the string branch
        // does not produce.
        Token annotationStart = Peek();
        string typeStr;
        // `x: ...` -- the whole annotation is an ellipsis. Read as the text, so the sentence it
        // gets comes from the one place that answers for every unreadable annotation name and
        // is therefore the same sentence the CPython bridge produces (#357).
        if (AtEllipsis())
        {
            Advance();
            Advance();
            Advance();
            return "...";
        }
        // `None` is a KEYWORD token, not an identifier, so a union member spelled `None` never
        // reached the identifier below: `uint8 | None` ended the parse asking for a type name
        // in a program that had written one. The return position has always read it; every
        // other position now does too, and the normaliser is what decides what it means.
        if (Check(TokenType.None))
        {
            Advance();
            // NOT a return: `None | uint8` is the same union written the other way round, and
            // returning here ended the annotation at the `None` and asked for the closing
            // bracket of the parameter list.
            typeStr = "None";
            while (Check(TokenType.Pipe))
            {
                Advance();
                // The inner call returns the NORMALIZED member text, which drops a
                // trailing `| None`; the union-member read needs the spelled text,
                // so the raw string accumulates the inner raw, not the return.
                ParseTypeAnnotation();
                typeStr += "|" + _lastAnnotationRaw;
            }
            _lastAnnotationRaw = typeStr;
            return PyMCU.Common.AnnotationText.Normalize(typeStr);
        }
        if (Check(TokenType.String))
        {
            // A string annotation is the SAME annotation with quotes round it (#261).
            //
            // PyMCU already resolves annotation names after the whole module is seen -- an
            // UNQUOTED forward reference, where the class is defined below the function that
            // names it, compiles today on both front ends. A dotted class (`busio.I2C`,
            // #342) is the same name with dots, so `"adafruit_si7021.SI7021"` is that
            // spelling quoted, not a second resolution mechanism.
            string inner = Peek().Value;
            if (!IsQuotedTypeName(inner))
                Error("string ('forward reference') type annotations are not supported; " +
                      "use the bare class name (e.g. `-> Vec`, not `-> " + (char)34 + "Vec" + (char)34 + "`)");
            Advance();
            typeStr = inner;
        }
        else
        {
            var t = Consume(TokenType.Identifier, "Expected type identifier");
            typeStr = t.Value;

            // `busio.I2C`, the module-qualified spelling of a class (#342). It is the same
            // class the bare name reaches -- `from busio import I2C` and `p: I2C` compiles
            // today -- and the same dotted name is already read in an expression one line
            // below the annotation that refused it. Read here and resolved with the rest of
            // the annotation names, so the reader who wrote a real class gets the program
            // and the reader who wrote a typo gets a sentence about the name, not about a
            // bracket the parser wanted.
            while (Check(TokenType.Dot))
            {
                Advance();
                typeStr += "." + Consume(TokenType.Identifier,
                    "Expected a name after '.' in the type annotation").Value;
            }
        }

        if (Check(TokenType.LBracket))
            typeStr += ReadAnnotationSubscript();

        // `uint8 | None` is READ here and JUDGED downstream, like every other annotation shape.
        //
        // It used to be refused right here, because a union of two real types has no width the
        // two share. `X | None` is not that: None-ness is a compile-time property in this
        // compiler, so the annotation means X and the compiler already knows which call sites
        // passed a value. Whether the members include None is a question about the TEXT, and
        // one normaliser answers it for both front ends; a union that is still a union after
        // that keeps its refusal, from the site that judges every other annotation.
        while (Check(TokenType.Pipe))
        {
            Advance();
            ParseTypeAnnotation();
            typeStr += "|" + _lastAnnotationRaw;
        }

        // The spellings that mean something this compiler already has, rewritten to the
        // spelling the rest of it reads (#356, #357). The CPython bridge's reader calls the
        // same function on the same text, so the two front ends cannot drift here.
        _lastAnnotationRaw = typeStr;
        return PyMCU.Common.AnnotationText.Normalize(typeStr);
    }

    // The raw text of the most recently parsed annotation, set by ParseTypeAnnotation's
    // outermost return (nested union members overwrite it mid-parse, then the outer call
    // puts the whole annotation back). Read for the union-member list Normalize erases
    // (RFC 0009: `-> Optional[X]` returns "X" but the tag byte needs the members).
    private string _lastAnnotationRaw = "";

    /// <summary>
    /// The union-member list of the annotation just parsed, or null when it spelled
    /// no runtime-None union. Read-once: the raw text is cleared so a following
    /// unannotated position cannot inherit it.
    /// </summary>
    private List<string>? ConsumeLastUnionMembers()
    {
        var members = PyMCU.Common.AnnotationText.UnionMembers(_lastAnnotationRaw);
        _lastAnnotationRaw = "";
        return members;
    }

    // Return position also accepts the parenthesized multi-value form
    //   def divmod8(a: uint8, b: uint8) -> (uint8, uint8):
    // which is normalized to the textual "tuple[uint8,uint8]" so it and the explicit
    // tuple[...] spelling share one validation path in the IR generator.
    // As in Python, `(T)` is just a parenthesized T; only a comma makes it a tuple.
    private string ParseReturnTypeAnnotation()
    {
        // `-> None` is the void spelling. `-> None | uint8` is the same union as
        // `uint8 | None` written the other way round (CPython accepts both), so a
        // pipe after the None keeps reading as an annotation; without this the
        // `|` was left on the stream and the ':' diagnostic blamed the wrong token.
        if (Check(TokenType.None))
        {
            Advance();
            // The raw slot still holds the LAST parameter's annotation text -- a
            // `Union[...]` param would leak its members onto a `-> None` return.
            if (!Check(TokenType.Pipe)) { _lastAnnotationRaw = ""; return "void"; }
            string typeStr = "None";
            while (Check(TokenType.Pipe))
            {
                Advance();
                ParseTypeAnnotation();
                typeStr += "|" + _lastAnnotationRaw;
            }
            _lastAnnotationRaw = typeStr;
            return PyMCU.Common.AnnotationText.Normalize(typeStr);
        }

        if (!Check(TokenType.LParen)) return ParseTypeAnnotation();

        Advance(); // (
        if (Check(TokenType.RParen))
            Error("Empty return annotation '()'; use '-> None' for a function that returns nothing");

        var elements = new List<string>();
        bool sawComma = false;
        while (true)
        {
            if (Check(TokenType.RParen)) break;   // trailing comma, e.g. -> (uint8,)
            elements.Add(ParseTypeAnnotation());
            if (!Match(TokenType.Comma)) break;
            sawComma = true;
        }

        Consume(TokenType.RParen, "Expected ')' to close the return type annotation");

        // `(X)` is X, so a one-element parenthesised annotation keeps the member's
        // raw text -- `-> (Optional[int])` IS a runtime-optional return. A real
        // tuple's member text is not the function's, and must not be.
        if (elements.Count == 1 && !sawComma) return elements[0];
        _lastAnnotationRaw = "";
        return "tuple[" + string.Join(",", elements) + "]";
    }

    private FunctionDef ParseFunction()
    {
        bool isInline = false;
        bool isClassMethod = false;
        bool isOutline = false;
        bool isInterrupt = false;
        int vector = 0;
        bool isPropertyGetter = false;
        bool isPropertySetter = false;
        string propSetterOf = "";
        bool isNaked = false;
        bool isExportC = false;
        bool isExtern = false;
        string externSymbol = "";
        string warningMessage = "";
        bool isPioProgram = false;
        var pioParams = new Dictionary<string, Expression>();

        while (Check(TokenType.At))
        {
            Advance();
            var decorator = Consume(TokenType.Identifier, "Expected decorator name");
            if (decorator.Value == "inline")
            {
                isInline = true;
            }
            else if (decorator.Value == "extern")
            {
                isExtern = true;
                Consume(TokenType.LParen, "Expected '(' after @extern");
                var symTok = Consume(TokenType.String,
                    "Expected C symbol name as a string literal in @extern(" + (char)34 + "name" + (char)34 + ")");
                externSymbol = symTok.Value;
                Consume(TokenType.RParen, "Expected ')' after @extern symbol name");
            }
            else if (decorator.Value == "property")
            {
                isPropertyGetter = true;
                isInline = true;
            }
            else if (decorator.Value == "asm_pio")
            {
                // @asm_pio(...) -- MicroPython-style PIO program. The body is PIO
                // assembly handled by the PIO assembler, not the CPU codegen.
                isPioProgram = true;
                ParsePioDecoratorArgs(pioParams);
            }
            else if (decorator.Value == "rp2" && Check(TokenType.Dot))
            {
                // @rp2.asm_pio(...) -- the dotted MicroPython form. Must be checked
                // before the generic dotted (property setter/getter) branch below.
                Advance();
                var sub = Consume(TokenType.Identifier, "Expected 'asm_pio' after '@rp2.'");
                if (sub.Value != "asm_pio")
                    Error("Unknown decorator '@rp2." + sub.Value + "'");
                isPioProgram = true;
                ParsePioDecoratorArgs(pioParams);
            }
            else if (Check(TokenType.Dot))
            {
                Advance();
                var suffix = Consume(TokenType.Identifier, "Expected a name after '.' in a decorator");
                if (suffix.Value == "setter")
                {
                    isPropertySetter = true;
                    isInline = true;
                    propSetterOf = decorator.Value;
                }
                else if (suffix.Value == "getter")
                {
                    isPropertyGetter = true;
                    isInline = true;
                }
                else if (decorator.Value == "micropython"
                         && (suffix.Value == "native" || suffix.Value == "viper"))
                {
                    // Accepted and ignored, which is the honest outcome rather than a kinder
                    // rejection: both exist to ask MicroPython's interpreter to emit machine
                    // code for this function, and PyMCU compiles every function to machine
                    // code already. There is nothing left for them to ask for, so they are
                    // no-ops here BY CONSTRUCTION and not by omission -- and an unmodified
                    // MicroPython program building is the whole point of the compat layer.
                }
                else
                {
                    // NOT "unknown property modifier". Only `.setter` and `.getter` make a
                    // dotted decorator a property modifier; everything else here is simply a
                    // decorator this compiler does not know, and naming a feature the program
                    // does not use sends the reader hunting for a `@property` they never
                    // wrote. The `@rp2.asm_pio` branch above already words it this way.
                    Error($"Unknown decorator '@{decorator.Value}.{suffix.Value}'. A dotted "
                          + "decorator is a property modifier only when it ends in '.setter' or "
                          + "'.getter'.");
                }
            }
            else if (decorator.Value == "interrupt")
            {
                isInterrupt = true;
                vector = 0x04;

                if (Check(TokenType.LParen))
                {
                    Advance();
                    var vectorToken = Consume(TokenType.Number, "Expected vector address");
                    string text = vectorToken.Value;
                    int b = 10;
                    if (text.Length >= 2 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
                    {
                        b = 16;
                        text = text.Substring(2);
                    }

                    try
                    {
                        vector = Convert.ToInt32(text, b);
                    }
                    catch
                    {
                        Error("Invalid vector address");
                    }

                    Consume(TokenType.RParen, "Expected ')'");
                }
            }
            else if (decorator.Value == "staticmethod")
            {
                // Ignored
            }
            else if (decorator.Value == "classmethod")
            {
                // Compile-time class-namespace population: cls is the receiver class
                // (Mode.add_values, setattr(cls, name, value), cls.string[k] = v).
                // Expanded at each call, like @inline, because there is no runtime class object.
                isClassMethod = true;
                isInline = true;
            }
            else if (decorator.Value == "naked")
            {
                isNaked = true;
            }
            else if (decorator.Value == "used" || decorator.Value == "export_c")
            {
                // Keep the function alive with external linkage even with no Python
                // caller, so inline asm (e.g. an RTOS context switch) can `bl` it.
                isExportC = true;
            }
            else if (decorator.Value == "outline")
            {
                // RFC 0001 Model A: compile this ZCA method once as a shared
                // subroutine taking the instance fields as params (no force-inline).
                isOutline = true;
            }
            else if (decorator.Value == "warning")
            {
                // @warning("..."): record the message. The IR generator prints it
                // (once per function) as an informational note when a call to the
                // decorated function is expanded; it does NOT abort compilation.
                Consume(TokenType.LParen, "Expected '(' after @warning");
                var msgTok = Consume(TokenType.String,
                    "Expected a string message in @warning(" + (char)34 + "..." + (char)34 + ")");
                warningMessage = msgTok.Value;
                Consume(TokenType.RParen, "Expected ')' after @warning message");
            }
            else
            {
                Error("Unknown decorator: " + decorator.Value);
            }

            Consume(TokenType.Newline, "Expected newline after decorator");
        }

        // The `def` keyword, kept for Located() below. NOT the decorator above it: CPython
        // puts a FunctionDef at its `def` too, with the decorators in a separate list, so
        // marking the keyword is what keeps the two front ends agreeing.
        Token defKeyword = Consume(TokenType.Def, "Expected 'def'");
        if (!Check(TokenType.Identifier))
        {
            Error("Expected function name, but found " + Peek().Value + " (Type: " + Peek().Type + ")");
        }

        var nameToken = Advance();
        string name = nameToken.Value;

        if (name.Length >= 4 && name.StartsWith("__") && name.EndsWith("__"))
        {
            isInline = true;
        }

        if (Check(TokenType.LBracket)) Error(TypeParamsMessage);
        Consume(TokenType.LParen, "Expected '(' after function name");
        var parameters = ParseParameters();
        Consume(TokenType.RParen, "Expected ')' after parameters");

        string returnType = "void";
        List<string>? returnMembers = null;
        if (Match(TokenType.Arrow))
        {
            returnType = ParseReturnTypeAnnotation();
            // The member list of `-> Optional[X]` / `-> Union[X, None]` / `-> X | None`;
            // null for a plain return annotation (RFC 0009).
            returnMembers = ConsumeLastUnionMembers();
        }

        Consume(TokenType.Colon, "Expected ':' before function body");

        functionDepth++;
        enclosingFunctions.Add(name);
        // The depth is raised BEFORE the suite is parsed, in either form, so `nonlocal` and the
        // other depth-sensitive checks see the same nesting for `def f(): ...` as for the
        // indented spelling.
        var body = ParseSuite("Expected newline after function definition");
        enclosingFunctions.RemoveAt(enclosingFunctions.Count - 1);
        functionDepth--;

        var func = new FunctionDef(name, parameters, returnType, body, isInline, isInterrupt, vector)
        {
            ReturnMembers = returnMembers,
            IsClassMethod = isClassMethod,
            IsPropertyGetter = isPropertyGetter,
            IsPropertySetter = isPropertySetter,
            PropertyName = propSetterOf,
            IsNaked = isNaked,
            IsExportC = isExportC,
            IsExtern = isExtern,
            ExternSymbol = externSymbol,
            WarningMessage = warningMessage,
            IsOutline = isOutline,
            IsPioProgram = isPioProgram,
            PioParams = pioParams,
            Line = nameToken.Line
        };
        // The `def` keyword. A FunctionDef is a combining node, so this is a DECISION, and the
        // one the message needs: "'f' is declared to return uint8 but can reach the end of its
        // body" is about the whole function, and the reader is told to add a return "on the
        // remaining path", which is not a single token the compiler can mark. The annotation
        // was the other candidate and was rejected: pointing at `-> uint8` reads as "change
        // this type", which is the opposite of the remedy the sentence gives.
        Located(func, defKeyword);
        return func;
    }

    // Parses the optional keyword-argument list of an @asm_pio / @rp2.asm_pio
    // decorator into raw expressions (evaluated later by the PIO assembler):
    //   @asm_pio(out_init=(PIO.OUT_LOW,), sideset_init=PIO.OUT_LOW, autopull=True)
    // Only keyword arguments are accepted (the decorator takes no positional args).
    private void ParsePioDecoratorArgs(Dictionary<string, Expression> into)
    {
        if (!Check(TokenType.LParen)) return;   // bare @asm_pio with no parentheses
        Advance(); // (
        while (Check(TokenType.Newline)) Advance();
        if (!Check(TokenType.RParen))
        {
            do
            {
                while (Check(TokenType.Newline)) Advance();
                if (Check(TokenType.RParen)) break;
                var key = Consume(TokenType.Identifier, "Expected keyword argument name in @asm_pio(...)").Value;
                Consume(TokenType.Equal, "Expected '=' after '" + key + "' in @asm_pio(...)");
                into[key] = ParseExpression();
            } while (Match(TokenType.Comma));
            while (Check(TokenType.Newline)) Advance();
        }
        Consume(TokenType.RParen, "Expected ')' to close @asm_pio(...)");
    }

    private ClassDef ParseClassDefinitionWithDecorators()
    {
        bool isValue = false;
        while (Check(TokenType.At))
        {
            Advance(); // consume @
            var dec = Consume(TokenType.Identifier, "Expected decorator name after '@'");
            if (dec.Value == "value")
                isValue = true;
            else
                Error("Unknown class decorator: @" + dec.Value);
            Consume(TokenType.Newline, "Expected newline after class decorator");
        }
        var classDef = ParseClassDefinition();
        classDef.IsValue = isValue;
        return classDef;
    }

    private ClassDef ParseClassDefinition()
    {
        var classKeyword = Consume(TokenType.Class, "Expected 'class'");
        string name = Consume(TokenType.Identifier, "Expected class name").Value;
        var bases = new List<string>();
        if (Match(TokenType.LParen))
        {
            if (!Check(TokenType.RParen))
            {
                do
                {
                    // `class NeoPixel(adafruit_pixelbuf.PixelBuf)`, the module-qualified
                    // spelling of a base class (#343). The parser used to stop at the dot and
                    // ask for the closing bracket of a bracket list that is balanced, so the
                    // reader was sent to a line that is correct -- and when the module really
                    // is missing, the bracket hid the sentence that says which one. Recorded
                    // as the dotted text, which is what the CPython bridge's class_of already
                    // produces, so the two front ends hand the same base name downstream.
                    string baseName = Consume(TokenType.Identifier, "Expected base class name").Value;
                    while (Check(TokenType.Dot))
                    {
                        Advance();
                        baseName += "." + Consume(TokenType.Identifier,
                            "Expected a name after '.' in the base class").Value;
                    }
                    bases.Add(baseName);
                } while (Match(TokenType.Comma));
            }

            Consume(TokenType.RParen, "Expected ')'");
        }

        if (Check(TokenType.LBracket)) Error(TypeParamsMessage);
        Consume(TokenType.Colon, "Expected ':'");
        var body = ParseSuite("Expected newline after class definition");
        return Located(new ClassDef(name, bases, body) { IsStatic = true }, classKeyword);
    }

    private List<Param> ParseParameters()
    {
        var parameters = new List<Param>();

        if (Check(TokenType.RParen)) return parameters;

        // Everything after a bare `*` or a `*args` can only be passed by name.
        bool keywordOnly = false;

        do
        {
            // `/` (PEP 570): every parameter before it can only be passed by position. It was
            // a syntax error here while the CPython front end accepted it (#389).
            if (Check(TokenType.Slash))
            {
                Advance();
                if (parameters.Count == 0 || keywordOnly || parameters.Any(p => p.IsPositionalOnly))
                    Error("'/' must follow at least one parameter and come before '*'");
                foreach (var p in parameters) p.IsPositionalOnly = true;
                if (Check(TokenType.RParen)) break;
                continue;
            }

            // Bare '*' is the PEP 3102 keyword-only separator (common in
            // CircuitPython APIs, e.g. busio.UART(tx, rx, *, baudrate=9600)).
            // The parameters after it are marked keyword-only, and a call that reaches
            // one of them by position is refused where the arguments are bound.
            //
            // `*args` is the other reading of the same token, and it is a PARAMETER: the
            // positions the call site did not give a declared parameter are known there, so
            // the name binds a compile-time sequence (#368).
            if (Check(TokenType.Star))
            {
                Advance();
                keywordOnly = true;
                if (Check(TokenType.Comma) || Check(TokenType.RParen))
                {
                    if (Check(TokenType.RParen)) break;
                    continue;
                }

                var varName = Consume(TokenType.Identifier, "Expected parameter name after '*'");
                parameters.Add(Located(new Param(varName.Value, ParseOptionalParamAnnotation())
                {
                    IsVarArg = true,
                }, varName));
                continue;
            }

            // `def f(**kwargs)`: the keyword arguments the call site wrote and this function
            // does not declare. They are literals at the call, so the name binds a
            // compile-time mapping and there is no dictionary to allocate (#368).
            if (Check(TokenType.DoubleStar))
            {
                Advance();
                var kwName = Consume(TokenType.Identifier, "Expected parameter name after '**'");
                parameters.Add(Located(new Param(kwName.Value, ParseOptionalParamAnnotation())
                {
                    IsKwArg = true,
                }, kwName));

                // Python puts `**kwargs` last, and so does the CPython front end by grammar.
                // Without this the same signature parsed here and was refused there.
                if (Match(TokenType.Comma) && !Check(TokenType.RParen))
                    Error("'**" + kwName.Value + "' must be the last parameter");
                break;
            }

            var name = Consume(TokenType.Identifier, "Expected parameter name");
            string type = "";
            List<string>? unionMembers = null;
            if (Match(TokenType.Colon))
            {
                type = ParseTypeAnnotation();
                // `p: Optional[X]` / `p: Union[...]`: the member list survives the
                // annotation's normalization, which erases it (RFC 0009).
                unionMembers = ConsumeLastUnionMembers();
            }

            Expression? defaultVal = null;
            if (Match(TokenType.Equal))
            {
                defaultVal = ParseExpression();
            }

            parameters.Add(Located(new Param(name.Value, type, defaultVal)
                { UnionMembers = unionMembers, IsKeywordOnly = keywordOnly }, name));

            // `!Check(RParen)` after the comma is the trailing comma, which `black` writes on
            // every multi-line signature and which the CPython front end already accepts -- so
            // without this the same source compiled or not depending on PYMCU_PY_PARSER. The
            // call path learned it in #228 and the bare-`*` branch above already breaks on
            // RParen; this was the one arm of the same rule left out.
        } while (Match(TokenType.Comma) && !Check(TokenType.RParen));

        return parameters;
    }

    /// The annotation on a `*args` or `**kwargs` parameter, which Python allows and which
    /// libraries do write. It describes an element or a value, never the collection, so
    /// nothing downstream reads it; it is carried rather than refused so that annotating a
    /// signature cannot be what stops a library from compiling.
    private string ParseOptionalParamAnnotation() =>
        Match(TokenType.Colon) ? ParseTypeAnnotation() : "";

    /// <summary>
    /// The body after a `:`, in either of Python's two spellings (#250).
    ///
    /// The indented form is the one this parser always had. The ONE-LINE form -- `if x: p.on()`,
    /// `while x: x = 0`, `def f(): return 1`, `class C: pass` -- was refused with "Expected
    /// newline", which names the token the parser wanted rather than the construct it met, and
    /// the CPython bridge accepted it and lowered it. So the same file compiled on one front end
    /// and was refused by the other, in four shapes.
    ///
    /// The bridge is the oracle here rather than a second implementation to keep in step: it is
    /// CPython's own grammar, so its answers ARE Python's. Measured against it, and matched:
    ///
    ///     if x: a; b                accepted, a semicolon list is one suite
    ///     if x: if y: pass          refused, a compound statement is not a simple statement
    ///     if x: a  /  else: b       accepted, each clause chooses its own form
    ///     class C: pass             accepted
    ///
    /// Callers use this in place of the old `Consume(Newline) + ParseBlock()` pair, so a clause
    /// that did not opt in keeps the indented-only behaviour rather than silently gaining a form.
    /// </summary>
    private Block ParseSuite(string newlineMessage = "Expected newline")
    {
        if (StartsInlineSuite()) return ParseInlineSuite();
        Consume(TokenType.Newline, newlineMessage);
        return ParseBlock();
    }

    /// The same, for clauses whose header ended with ConsumeStatementEnd() rather than a bare
    /// Consume(Newline): `try`, each `except`, `else`, `finally` and `with`.
    private Block ParseSuiteAfterStatementEnd()
    {
        if (StartsInlineSuite()) return ParseInlineSuite();
        ConsumeStatementEnd();
        return ParseBlock();
    }

    /// Whether a one-line body follows the `:`, rather than a newline ending the header.
    ///
    /// Dedent and EndOfFile are excluded deliberately: neither can begin a statement, and
    /// treating them as an inline body would answer a truncated file with a message about
    /// one-line bodies instead of the missing block it actually has.
    private bool StartsInlineSuite()
        => !Check(TokenType.Newline) && !Check(TokenType.Dedent) && !Check(TokenType.EndOfFile);

    /// <summary>
    /// A one-line suite: one or more SIMPLE statements on the same line, separated by `;`.
    ///
    /// Python does not allow a compound statement here (`if x: if y: pass` is a SyntaxError in
    /// CPython too), and this refuses it by name rather than by the generic statement error,
    /// because the generic one would point inside the nested construct and describe the program
    /// as malformed where it is only nested.
    /// </summary>
    private Block ParseInlineSuite()
    {
        var block = new Block();
        while (true)
        {
            if (Check(TokenType.If) || Check(TokenType.While) || Check(TokenType.For)
                || Check(TokenType.Def) || Check(TokenType.Class) || Check(TokenType.Try)
                || Check(TokenType.With) || Check(TokenType.At))
            {
                Error($"'{Peek().Value}' cannot start a one-line body: after a ':' on the same "
                      + "line, only simple statements are allowed, and CPython refuses this too. "
                      + "Put the body on its own indented line");
            }

            block.Statements.Add(ParseStatement());

            // ParseStatement consumes the statement's own terminator, so a `;` only remains when
            // the statement did not end the line.
            if (Match(TokenType.Semicolon))
            {
                // `if x: a;` with nothing after the semicolon is legal Python.
                if (Check(TokenType.Newline) || Check(TokenType.EndOfFile)) break;
                continue;
            }
            break;
        }

        // The body's own terminator has already been consumed by the last statement. Anything
        // left before the newline is not part of this suite.
        while (Match(TokenType.Newline)) { }
        return block;
    }

    private Block ParseBlock()
    {
        if (!Match(TokenType.Indent)) IndentError("Expected an indented block");

        var block = new Block();
        while (!Check(TokenType.Dedent) && !Check(TokenType.EndOfFile))
        {
            if (Match(TokenType.Newline)) continue;
            block.Statements.Add(ParseStatement());
        }

        if (!Match(TokenType.Dedent) && !Check(TokenType.EndOfFile))
        {
            IndentError("Unindent does not match any outer indentation level");
        }

        return block;
    }

    // Returns true if the current @ sequence (one or more @identifier\n pairs) leads to 'class'.
    private bool DecoratorsLeadToClass()
    {
        int offset = 0;
        while (PeekAt(offset).Type == TokenType.At)
        {
            offset++; // skip @
            if (PeekAt(offset).Type != TokenType.Identifier) return false;
            offset++; // skip decorator name
            if (PeekAt(offset).Type != TokenType.Newline) return false;
            offset++; // skip newline
        }
        return PeekAt(offset).Type == TokenType.Class;
    }

    // `...` is three Dot tokens: the lexer has no ellipsis token, and there is no PyMCU value
    // for one, so it cannot be an expression here. As a BODY it is the ordinary Python
    // placeholder and means exactly `pass`, which is what it becomes. Any other position is
    // refused by name in ParsePrimary rather than left to "Expected expression".
    private bool AtEllipsis() =>
        Check(TokenType.Dot) && PeekNext().Type == TokenType.Dot && PeekAt(2).Type == TokenType.Dot;

    private Statement ParseStatement()
    {
        if (AtEllipsis())
        {
            var dots = Peek();
            Advance();
            Advance();
            Advance();
            ConsumeStatementEnd();
            return Located(new PassStmt(), dots);
        }

        // `async with` / `async for`: named here rather than dying two tokens later as
        // "Expected newline or end of block". Both need the coroutine lowering, which is the
        // piece that does not exist yet -- not the statement itself.
        if (Check(TokenType.Identifier) && Peek().Value == "async"
            && (PeekNext().Type == TokenType.With || PeekNext().Type == TokenType.For))
        {
            string form = PeekNext().Type == TokenType.With ? "async with" : "async for";
            Error($"'{form}' is not supported: it suspends, and the coroutine-to-state-machine "
                  + "lowering is not implemented yet (`async def` parses but does not lower "
                  + $"either). Use the plain '{form.Substring(6)}' and drive the wait from a "
                  + "cooperative loop.");
        }

        // `del x`: on a target with no heap there is nothing to free -- every variable has a
        // static home for the whole program. Say that, instead of "Expected newline".
        if (Check(TokenType.Identifier) && Peek().Value == "del"
            && PeekNext().Type == TokenType.Identifier)
            Error("'del' is not supported: storage here is static, so a name cannot be "
                  + "unbound and nothing would be freed. Remove the statement, or narrow the "
                  + "variable's scope by moving it into the function that uses it.");

        // `async def ...` -- a coroutine. `async` is a soft keyword (an identifier),
        // so detect it before the `def` dispatch and flag the parsed function.
        if (Check(TokenType.Identifier) && Peek().Value == "async" && PeekNext().Type == TokenType.Def)
        {
            var (asyncTok, defTok) = (Peek(), PeekNext());
            Advance(); // consume `async`
            if (functionDepth > 0)
                Error("Nested function definitions require the @inline decorator");
            var asyncFn = ParseFunction();
            asyncFn.IsAsync = true;
            StampAsyncIntroducer(asyncFn, asyncTok, defTok);
            return asyncFn;
        }

        if (Check(TokenType.If)) return ParseIfStatement();
        if (Check(TokenType.Match)) return ParseMatchStatement();
        if (Check(TokenType.While)) return ParseWhileStatement();
        if (Check(TokenType.For)) return ParseForStatement();
        if (Check(TokenType.At) && DecoratorsLeadToClass())
            return ParseClassDefinitionWithDecorators();
        if (Check(TokenType.Def) || Check(TokenType.At))
        {
            if (functionDepth > 0)
            {
                bool isInlineDecorator = Check(TokenType.At) && PeekNext().Value == "inline";
                if (!isInlineDecorator)
                {
                    Error("Nested function definitions require the @inline decorator");
                }
            }

            return ParseFunction();
        }

        if (Check(TokenType.Return)) return ParseReturnStatement();
        if (Check(TokenType.Import) || Check(TokenType.From)) return ParseImportStatement();
        if (Check(TokenType.Global)) return ParseGlobalStatement();
        if (Check(TokenType.Nonlocal)) return ParseNonlocalStatement();
        if (Check(TokenType.Class)) return ParseClassDefinition();

        if (Match(TokenType.Break))
        {
            var kw = Previous();
            ConsumeStatementEnd();
            return Located(new BreakStmt(), kw);
        }

        if (Match(TokenType.Continue))
        {
            var kw = Previous();
            ConsumeStatementEnd();
            return Located(new ContinueStmt(), kw);
        }

        // Stamped, like the Break and Continue directly above. It was the only one of the three
        // that was not, and that single omission is the whole of #244: a statement with no line
        // never reaches the DebugLine emitter, so a `pass` produced no line-map entry under this
        // parser and did under the CPython bridge, which stamps every statement.
        //
        // The rule this settles, and it was already the compiler's own: a statement that
        // generates NO CODE still gets a record, so a debugger can stop on the line the user
        // wrote. A docstring already did. `while True: pass` -- the embedded idle loop, in
        // around two hundred corpus files -- did not.
        if (Match(TokenType.Pass))
        {
            var kw = Previous();
            ConsumeStatementEnd();
            return Located(new PassStmt(), kw);
        }

        if (Check(TokenType.Raise)) return ParseRaiseStatement();
        if (Check(TokenType.Try)) return ParseTryStatement();
        if (Check(TokenType.With)) return ParseWithStatement();
        if (Check(TokenType.Assert)) return ParseAssertStatement();

        return ParseSimpleStatement();
    }

    private Statement ParseReturnStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.Return, "Expected 'return'");
        Expression? value = null;
        if (!Check(TokenType.Newline) && !Check(TokenType.Semicolon))
        {
            var tupleStart = Peek();
            value = ParseExpression();
            // A bare comma-separated return is a tuple: `return a, b` is `return (a, b)`.
            // Without this the parser stopped at the first element and choked on the comma,
            // so multi-value return required explicit parentheses.
            value = ParseCommaTupleTail(value, tupleStart);
        }

        ConsumeStatementEnd();
        return new ReturnStmt(value) { Line = line };
    }

    private Statement ParseRaiseStatement()
    {
        int line = Peek().Line;
        Token raiseKeyword = Consume(TokenType.Raise, "Expected 'raise'");
        // A bare `raise` (no type) re-raises the current exception inside an except handler.
        // ErrorType "" marks that re-raise; VisitRaise re-signals the pending code (in R22).
        string errorType = "";
        string message = "";
        string? messageName = null;
        Expression? messageExpr = null;
        bool hasArgument = false;
        if (Check(TokenType.Identifier))
        {
            errorType = Advance().Value;
            if (Check(TokenType.LParen))
            {
                Advance();
                while (Check(TokenType.Newline)) Advance();
                // The first token of the message argument, kept so a refusal can underline the
                // argument rather than report at wherever parsing stopped.
                Token messageStart = Peek();
                int messageStartPos = pos;
                hasArgument = !Check(TokenType.RParen);
                if (Check(TokenType.String))
                {
                    var parts = new System.Text.StringBuilder();
                    while (Check(TokenType.String) || Check(TokenType.Newline))
                    {
                        if (Check(TokenType.Newline)) Advance();
                        else parts.Append(Advance().Value);
                    }

                    message = parts.ToString();
                }
                else if (Check(TokenType.Identifier))
                {
                    messageName = Advance().Value;
                    while (Check(TokenType.Newline)) Advance();
                }

                // A non-literal message -- f-string, concatenation, call -- is carried as
                // MessageExpr and lowered as a deferred print when some handler binds a name
                // (#435 / RFC 0005). When no handler reads the message, the expression is
                // still parsed (a syntax error still surfaces) and then dropped, the same
                // zero-cost gate a program without `as e` already has for a literal (#369).
                if (!Check(TokenType.RParen))
                {
                    pos = messageStartPos;
                    message = "";
                    messageName = null;
                    messageExpr = ParseExpression();
                    while (Check(TokenType.Newline)) Advance();
                }

                // Blame the ARGUMENT, not the token the parser happened to stop on.
                if (!Check(TokenType.RParen))
                    ErrorSpanning(messageStart, ArgumentEndToken(), RaiseMessageRefusal);
                Consume(TokenType.RParen, RaiseMessageRefusal);
            }
        }

        // `raise X() from e` (#434, reversing the refusal half of #277). Parsed and
        // discarded: there is no traceback and no `__cause__` on this target, so the
        // clause is indistinguishable from `raise X()` once compiled. A syntax error
        // inside Y is still caught; the expression is never name-resolved, the same
        // treatment a non-call raise MESSAGE already gets (#262).
        if (Check(TokenType.From))
        {
            Advance();
            ParseExpression();
        }

        ConsumeStatementEnd();
        return Located(new RaiseStmt(errorType, message, messageName, messageExpr)
            { Line = line, HasArgument = hasArgument }, raiseKeyword);
    }

    private Statement ParseTryStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.Try, "Expected 'try'");
        Consume(TokenType.Colon, "Expected ':' after 'try'");
        var tryBlock = ParseSuiteAfterStatementEnd();
        var body = tryBlock.Statements;

        var handlers = new List<(string, List<Statement>)>();
        var handlerNames = new List<string?>();
        while (Check(TokenType.Except))
        {
            Consume(TokenType.Except, "Expected 'except'");

            // Three unsupported spellings of the except header, each of which used to report
            // where the parser stopped and so described the program as missing what it has: a
            // tuple of types read as no type at all, `as e` as a missing colon, and `except*`
            // as no type either (#196). They are named here instead, because the rest of
            // try/except works and the reader has a handler that compiles one line above.
            if (Check(TokenType.Star))
                Error("'except*' (exception groups) is not supported. PyMCU signals one "
                      + "exception at a time, so there is no group to split. Write "
                      + "'except <Type>:'");

            // `except (A, B):` (#346). The advice this used to give -- write one clause per
            // type -- is what the compiler now does itself: the alternatives are carried as
            // one comma-joined string and the dispatcher compares the error code against each
            // in turn, all of them falling into the one body. The types are names resolved at
            // compile time, the same as the single-type form's one name, so there is nothing
            // here that wants a run-time tuple.
            string exnType;
            if (Match(TokenType.LParen))
            {
                var alternatives = new List<string>();
                if (!Check(TokenType.RParen))
                    do
                    {
                        if (Check(TokenType.RParen)) break;   // trailing comma
                        alternatives.Add(ConsumeDottedExceptionType(
                            "Expected an exception type inside the parentheses after 'except'"));
                    } while (Match(TokenType.Comma));
                Consume(TokenType.RParen, "Expected ')' after the exception types");
                if (alternatives.Count == 0)
                    Error("'except ():' names no exception type, so nothing can reach this "
                          + "handler. Name the types to catch, or write 'except:' to catch any");
                exnType = string.Join(",", alternatives);
            }
            else
            {
                exnType = Check(TokenType.Colon)
                    ? ""
                    : ConsumeDottedExceptionType("Expected exception type after 'except'");
            }

            // `except X as e` binds a bounded exception object: the type code the dispatcher
            // already compares, and the static id of a string-literal message. One exception is
            // live at a time in this model, so neither needs a heap (#369).
            string? boundName = null;
            if (Match(TokenType.As))
                boundName = Consume(TokenType.Identifier,
                    "Expected a name after 'as' in an except clause").Value;

            Consume(TokenType.Colon, "Expected ':' after exception type");
            var handlerBlock = ParseSuiteAfterStatementEnd();
            handlers.Add((exnType, handlerBlock.Statements));
            handlerNames.Add(boundName);
        }

        // Optional `else`: runs when the try body raised no exception (Python order: except* else? finally?).
        List<Statement>? elseBody = null;
        if (Check(TokenType.Else))
        {
            Consume(TokenType.Else, "Expected 'else'");
            Consume(TokenType.Colon, "Expected ':' after 'else'");
            elseBody = ParseSuiteAfterStatementEnd().Statements;
        }

        List<Statement>? finallyBody = null;
        if (Check(TokenType.Finally))
        {
            Consume(TokenType.Finally, "Expected 'finally'");
            Consume(TokenType.Colon, "Expected ':' after 'finally'");
            finallyBody = ParseSuiteAfterStatementEnd().Statements;
        }

        var tryStmt = new TryStmt(body, handlers, finallyBody, elseBody) { Line = line };
        tryStmt.HandlerNames.AddRange(handlerNames);
        return tryStmt;
    }

    /// <summary>
    /// One exception type in an except header: a name, or a dotted one for a class reached
    /// through its module (`except adafruit_irremote.IRNECRepeatException:`). The dots stay
    /// in the text -- VisitTry mangles the qualifier the way a `mod.X` expression does.
    /// </summary>
    private string ConsumeDottedExceptionType(string missingNameMessage)
    {
        string name = Consume(TokenType.Identifier, missingNameMessage).Value;
        while (Match(TokenType.Dot))
            name += "." + Consume(TokenType.Identifier,
                "Expected an exception type name after '.'").Value;
        return name;
    }

    private Statement ParseWithStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.With, "Expected 'with'");

        var items = new List<(Expression Ctx, string AsName)>();

        do
        {
            var ctx = ParseExpression();
            string asName = "";
            if (Match(TokenType.As))
            {
                asName = Consume(TokenType.Identifier, "Expected name after 'as'").Value;
            }

            items.Add((ctx, asName));
        } while (Match(TokenType.Comma));

        Consume(TokenType.Colon, "Expected ':' after 'with' header");
        Statement body = ParseSuiteAfterStatementEnd();

        for (int i = items.Count - 1; i >= 0; --i)
        {
            var ws = new WithStmt(items[i].Ctx, items[i].AsName, body) { Line = line };
            body = ws;
        }

        return body;
    }

    private Statement ParseAssertStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.Assert, "Expected 'assert'");
        var cond = ParseExpression();
        string message = "";
        if (Match(TokenType.Comma))
        {
            if (Check(TokenType.String))
            {
                message = Advance().Value;
            }
            else
            {
                ParseExpression();
            }
        }

        ConsumeStatementEnd();
        return new AssertStmt(cond, message) { Line = line };
    }

    // Parses a single dotted module name with an optional `as` alias (the `import`
    // keyword is already consumed). Shared by single and comma-separated imports.
    private ImportStmt ParseModuleImportSpec()
    {
        string modName = Consume(TokenType.Identifier, "Expected module name").Value;
        while (Match(TokenType.Dot))
            modName += "." + Consume(TokenType.Identifier, "Expected part name").Value;

        var stmt = new ImportStmt(modName, new List<string>(), 0);
        if (Match(TokenType.As))
            stmt.ModuleAlias = Consume(TokenType.Identifier, "Expected alias name after 'as'").Value;
        return stmt;
    }

    private ImportStmt ParseImportStatement()
    {
        // The line the import is WRITTEN on. Import diagnostics used to carry no location at
        // all and were printed against the entry file's line 1, which is where a reader was
        // sent for an import that lives in another file entirely.
        int importLine = Peek().Line;

        if (Match(TokenType.Import))
        {
            var first = ParseModuleImportSpec();
            first.Line = importLine;
            // `import a, b, c`: queue the additional modules for the caller to drain.
            while (Match(TokenType.Comma))
            {
                var extra = ParseModuleImportSpec();
                extra.Line = importLine;
                pendingImports.Enqueue(extra);
            }
            return first;
        }

        Consume(TokenType.From, "Expected 'from'");

        int relativeLevel = 0;
        while (Match(TokenType.Dot)) relativeLevel++;

        string modNameStr = "";
        if (Check(TokenType.Identifier))
        {
            modNameStr = Consume(TokenType.Identifier, "Expected module name").Value;
            while (Match(TokenType.Dot))
            {
                modNameStr += "." + Consume(TokenType.Identifier, "Expected part name").Value;
            }
        }
        else if (relativeLevel == 0)
        {
            Error("Expected module name in absolute import");
        }

        Consume(TokenType.Import, "Expected 'import'");

        var symbols = new List<string>();
        var symAliases = new Dictionary<string, string>();

        if (Match(TokenType.Star))
        {
            symbols.Add("*");
        }
        else
        {
            // PEP 328: symbol list may be wrapped in parentheses, allowing
            // multi-line imports.  The lexer already suppresses newlines while
            // parenDepth > 0, so no special newline handling is needed here.
            bool parenthesised = Match(TokenType.LParen);

            do
            {
                // A trailing comma before ')' is legal; stop when we see ')'.
                if (parenthesised && Check(TokenType.RParen)) break;

                var sym = Consume(TokenType.Identifier, "Expected symbol name");
                symbols.Add(sym.Value);
                if (Match(TokenType.As))
                {
                    var alias = Consume(TokenType.Identifier, "Expected alias name after 'as'");
                    symAliases[sym.Value] = alias.Value;
                }
            } while (Match(TokenType.Comma));

            if (parenthesised)
                Consume(TokenType.RParen, "Expected ')' to close parenthesised import list");
        }

        ConsumeStatementEnd();
        return new ImportStmt(modNameStr, symbols, relativeLevel) { Aliases = symAliases, Line = importLine };
    }

    private Statement ParseGlobalStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.Global, "Expected 'global'");
        var names = new List<string>();

        do
        {
            names.Add(Consume(TokenType.Identifier, "Expected variable name").Value);
        } while (Match(TokenType.Comma));

        ConsumeStatementEnd();
        return new GlobalStmt(names) { Line = line };
    }

    private Statement ParseNonlocalStatement()
    {
        int line = Peek().Line;
        // Kept for the refusal below: by the time the depth is known the whole statement has
        // been consumed, so Peek() is the newline and its column is a hardcoded 1.
        Token kw = Consume(TokenType.Nonlocal, "Expected 'nonlocal'");
        var names = new List<string>();

        do
        {
            names.Add(Consume(TokenType.Identifier, "Expected variable name").Value);
        } while (Match(TokenType.Comma));

        // `nonlocal` means "bind to a name in an ENCLOSING FUNCTION", so with no enclosing
        // function there is nothing it can mean, and CPython rejects it at parse time. Accepting
        // it was not harmless: inside an @inline body it aliased the name write-through to the
        // CALLER's variable of the same name, so a local assignment in the inlined function
        // silently overwrote the caller's own. `bump()` setting its `seed` to 99 left main's
        // `seed` reading 99 instead of 5, on a clean build.
        //
        // The nesting is what makes it legal: depth 2 is a def inside a def, which is the shape
        // the aliasing exists for and which keeps working.
        if (functionDepth < 2)
        {
            string shown = names[0];
            string where = functionDepth == 1 && enclosingFunctions.Count > 0
                ? $"'{enclosingFunctions[^1]}' is defined at module level, so there is no outer "
                  + "function for the name to come from"
                : "there is no function scope here at all";

            ErrorAt(kw, $"'nonlocal {shown}' has no enclosing function to bind to: {where}. "
                  + $"If '{shown}' is a module-level variable, the declaration that lets you "
                  + $"assign it is 'global {shown}'; if it is meant to be local, the line can go. "
                  + "`nonlocal` is for a def nested inside another def.");
        }

        ConsumeStatementEnd();
        return new NonlocalStmt(names) { Line = line };
    }

    private Statement ParseIfStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.If, "Expected 'if'");
        var condition = ParseExpression();
        Consume(TokenType.Colon, "Expected ':'");

        var thenBranch = ParseSuite();

        var elifBranches = new List<(Expression, Statement)>();
        while (Match(TokenType.Elif))
        {
            var elifCond = ParseExpression();
            Consume(TokenType.Colon, "Expected ':'");
            var elifBlock = ParseSuite();
            elifBranches.Add((elifCond, elifBlock));
        }

        Statement? elseBranch = null;
        if (Match(TokenType.Else))
        {
            Consume(TokenType.Colon, "Expected ':'");
            elseBranch = ParseSuite();
        }

        return new IfStmt(condition, thenBranch, elifBranches, elseBranch) { Line = line };
    }

    // PEP 695 `def f[T]` / `class Box[T]`; the Python front end says the same words (#521).
    private const string TypeParamsMessage =
        "PEP 695 type parameters are not supported: PyMCU has no generics, and the bracket opens a "
        + "scope of its own that a body would read its names from. Write the function over the concrete type";

    // Greater than zero while a `case` pattern is being read.
    private int casePatternDepth;

    private Expression ParseCasePattern()
    {
        casePatternDepth++;
        try { return ParseExpression(); }
        finally { casePatternDepth--; }
    }

    private Statement ParseMatchStatement()
    {
        Consume(TokenType.Match, "Expected 'match'");
        var target = ParseExpression();
        Consume(TokenType.Colon, "Expected ':'");
        Consume(TokenType.Newline, "Expected newline");

        if (!Match(TokenType.Indent)) IndentError("Expected indented block for match cases");

        var branches = new List<CaseBranch>();
        while (!Check(TokenType.Dedent) && !Check(TokenType.EndOfFile))
        {
            if (Match(TokenType.Newline)) continue;

            Consume(TokenType.Case, "Expected 'case'");

            Expression? pattern = null;
            string captureName = "";

            if (Check(TokenType.Identifier) && Peek().Value == "_")
            {
                Advance();
            }
            else if (Check(TokenType.Identifier) &&
                     (pos + 1 >= tokens.Count ||
                      (tokens[pos + 1].Type != TokenType.Dot && tokens[pos + 1].Type != TokenType.LParen)))
            {
                int lookahead = pos + 1;
                while (lookahead < tokens.Count && tokens[lookahead].Type == TokenType.Newline)
                    ++lookahead;
                bool nextIsOr = lookahead < tokens.Count && tokens[lookahead].Type == TokenType.Pipe;
                if (!nextIsOr)
                {
                    captureName = Peek().Value;
                    Advance();
                }
                else
                {
                    pattern = ParseCasePattern();
                }
            }
            else
            {
                pattern = ParseCasePattern();
            }

            if (Check(TokenType.As))
            {
                Advance();
                if (!Check(TokenType.Identifier))
                    throw new Exception("Expected identifier after 'as' in case pattern");
                captureName = Peek().Value;
                Advance();
            }

            Expression? guard = null;
            if (Check(TokenType.If))
            {
                Advance();
                guard = ParseExpression();
            }

            Consume(TokenType.Colon, "Expected ':'");

            // `case X: stmt` was the ONE place this parser already accepted a one-line body,
            // with its own handling that took a single statement and no `;` list. Sharing
            // ParseSuite makes every clause agree, and is why #250 is an inconsistency rather
            // than a language decision: the form was already here, in one branch.
            Block body = ParseSuite();

            branches.Add(new CaseBranch { Pattern = pattern, Guard = guard, CaptureName = captureName, Body = body });
        }

        if (!Match(TokenType.Dedent) && !Check(TokenType.EndOfFile))
        {
            IndentError("Unindent does not match any outer indentation level");
        }

        return new MatchStmt(target, branches);
    }

    // `[i + v for i, v in enumerate(base)]`: a comprehension binds ONE name, so the comma
    // dies on the next token as "Expected 'in'" -- and `in` is right there, one word away,
    // which makes that message doubly confusing when the identical target is accepted by a
    // plain `for` statement. Say which of the two accepts it.
    private void RejectComprehensionTupleTarget()
    {
        if (Check(TokenType.Comma))
            Error("a tuple target in a comprehension (`for i, v in ...`) is not supported; a "
                  + "comprehension binds a single name. The same target works in a `for` "
                  + "statement (`for i, v in enumerate(xs):`), so write the loop and fill a "
                  + "fixed-size array in it.");
    }

    /// Parses `for x in it [for y in it2] [if cond]` -- the tail of a generator expression,
    /// once the element expression and the `for` have been seen. The shapes a list
    /// comprehension takes are the shapes this takes, so the target and clause rules are the
    /// same ones. Returns the node UNSTAMPED: where its span starts depends on the enclosing
    /// parentheses, which only the caller has seen.
    private GeneratorExpr ParseGeneratorExpTail(Expression element)
    {
        Consume(TokenType.For, "Expected 'for'");
        var varTok = Consume(TokenType.Identifier, "Expected loop variable");
        RejectComprehensionTupleTarget();
        Consume(TokenType.In, "Expected 'in'");
        var iterable = ParseLogicalOr();

        string var2Name = "";
        Expression? iterable2 = null;
        if (Match(TokenType.For))
        {
            var var2Tok = Consume(TokenType.Identifier, "Expected loop variable");
            RejectComprehensionTupleTarget();
            Consume(TokenType.In, "Expected 'in'");
            iterable2 = ParseLogicalOr();
            var2Name = var2Tok.Value;
        }

        Expression? filter = null;
        if (Match(TokenType.If))
            filter = ParseLogicalOr();
        // CPython accepts any number of `if` clauses; the CPython-AST front end keeps the
        // comprehension rule of one, so the second one is refused here rather than falling
        // to "Expected ')'" against a token that is not a mistake.
        if (Check(TokenType.If))
            Error("a comprehension with more than one 'if' condition is not supported; "
                  + "combine them with `and`");

        return new GeneratorExpr(element, varTok.Value, iterable, var2Name, iterable2, filter);
    }

    // The `else` clause of a loop, or null when there is none. The clause runs only when the
    // loop finished WITHOUT a `break`; LoopElseDesugar lowers that, shared with the CPython-AST
    // front end so the two produce the same nodes.
    private Block? ParseLoopElse()
    {
        if (!Check(TokenType.Else)) return null;
        Advance();
        Consume(TokenType.Colon, "Expected ':' after 'else'");
        return ParseSuite();
    }

    private Statement ParseWhileStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.While, "Expected 'while'");
        var condition = ParseExpression();
        Consume(TokenType.Colon, "Expected ':'");
        var body = ParseSuite();
        var elseBlock = ParseLoopElse();
        return LoopElseDesugar.Attach(new WhileStmt(condition, body) { Line = line }, body, elseBlock, line);
    }

    /// How many redundant grouping parentheses sit between `in` and a `range(` call, or -1
    /// when what follows is not a parenthesised range.
    ///
    /// `for i in (range(n))` means exactly `for i in range(n)`: in Python those parentheses
    /// group, and CPython does not even record them in the AST. The bounded-loop form below is
    /// selected by peeking for a bare `range` identifier, so a single parenthesis sent the loop
    /// down the general-iterable path, whose own range handler only accepts a constant bound.
    /// `range(3)` therefore worked and `range(n)` did not, which is a difference the source
    /// does not have (PyMCU#224).
    ///
    /// Counted rather than peeled blindly, because a parenthesis after `in` is not always
    /// grouping: `for v in (1, 2)` is a TUPLE and must keep its parentheses. So this commits
    /// only when the closing parentheses sit immediately after the range call's own `)`, with
    /// nothing between them -- no comma, no operator. `(range(n), 3)` and `(range(n)) + xs`
    /// both fail that test and fall through to the general path, which is where they belong.
    private int RedundantParensBeforeRange()
    {
        int depth = 0;
        while (PeekAt(depth).Type == TokenType.LParen) depth++;
        if (depth == 0) return -1;

        if (PeekAt(depth).Type != TokenType.Identifier || PeekAt(depth).Value != "range") return -1;
        if (PeekAt(depth + 1).Type != TokenType.LParen) return -1;

        // Walk the range call's argument list to its matching ')'.
        int i = depth + 1, nest = 0;
        for (; ; i++)
        {
            var t = PeekAt(i);
            if (t.Type == TokenType.EndOfFile) return -1;
            if (t.Type is TokenType.LParen or TokenType.LBracket or TokenType.LBrace) nest++;
            else if (t.Type is TokenType.RParen or TokenType.RBracket or TokenType.RBrace)
            {
                nest--;
                if (nest == 0) break;
            }
        }

        // Exactly the parentheses we opened must close here, and the loop header must end.
        for (int k = 1; k <= depth; k++)
            if (PeekAt(i + k).Type != TokenType.RParen) return -1;
        return PeekAt(i + depth + 1).Type == TokenType.Colon ? depth : -1;
    }

    private Statement ParseForStatement()
    {
        int line = Peek().Line;
        Consume(TokenType.For, "Expected 'for'");
        var varTok = Consume(TokenType.Identifier, "Expected loop variable");

        string var2Name = "";
        if (Match(TokenType.Comma))
        {
            var2Name = Consume(TokenType.Identifier, "Expected second loop variable").Value;
        }

        Consume(TokenType.In, "Expected 'in'");

        int groupingParens = RedundantParensBeforeRange();
        if (groupingParens > 0)
            for (int k = 0; k < groupingParens; k++) Consume(TokenType.LParen, "Expected '('");

        if (Check(TokenType.Identifier) && Peek().Value == "range")
        {
            Consume(TokenType.Identifier, "Expected 'range'");
            Consume(TokenType.LParen, "Expected '('");

            // `for i in range(*t)`: a star-spliced argument cannot decompose into
            // start/stop/step at parse time -- the sequence it names lives behind a name.
            // Keep the call whole as the iterable and let the IR generator splice it, which
            // is what the CPython-AST front end produces for the same source.
            var rargs = new List<Expression>();
            bool rargsStar = false;
            do
            {
                if (Check(TokenType.Star))
                {
                    int starLine = Peek().Line;
                    Advance();
                    rargsStar = true;
                    rargs.Add(new StarArgExpr(ParseExpression()) { Line = starLine });
                }
                else if (Check(TokenType.DoubleStar))
                {
                    int starLine = Peek().Line;
                    Advance();
                    rargsStar = true;
                    rargs.Add(new DoubleStarArgExpr(ParseExpression()) { Line = starLine });
                }
                else
                {
                    // `!Check(RParen)` in the loop condition is the trailing comma, allowed
                    // the same way ParsePostfix allows it in a call; `range(,)` still fails
                    // because a leading comma finds nothing here (PyMCU#228).
                    if (rargs.Count == 0 && Check(TokenType.RParen)) break;
                    rargs.Add(ParseExpression());
                }
            } while (Match(TokenType.Comma) && !Check(TokenType.RParen));

            Consume(TokenType.RParen, "Expected ')'");
            if (groupingParens > 0)
                for (int k = 0; k < groupingParens; k++) Consume(TokenType.RParen, "Expected ')'");
            Consume(TokenType.Colon, "Expected ':'");
            var blockBody = ParseSuite();

            if (rargsStar)
            {
                var starIter = new ForStmt(varTok.Value,
                    new CallExpr(new VariableExpr("range"), rargs) { Line = line },
                    blockBody) { Var2Name = var2Name, Line = line };
                return LoopElseDesugar.Attach(starIter, blockBody, ParseLoopElse(), line);
            }

            Expression? start = null, stop = null, step = null;
            if (rargs.Count == 1)
            {
                stop = rargs[0];
            }
            else if (rargs.Count == 2)
            {
                start = rargs[0];
                stop = rargs[1];
            }
            else if (rargs.Count >= 3)
            {
                start = rargs[0];
                stop = rargs[1];
                step = rargs[2];
            }
            else
            {
                Error("for-in range() requires at least one argument.");
            }

            var stmt = new ForStmt(varTok.Value, start, stop, step, blockBody) { Var2Name = var2Name, Line = line };
            return LoopElseDesugar.Attach(stmt, blockBody, ParseLoopElse(), line);
        }

        var iterable = ParseExpression();
        Consume(TokenType.Colon, "Expected ':'");
        var ibody = ParseSuite();

        var iterStmt = new ForStmt(varTok.Value, iterable, ibody) { Var2Name = var2Name, Line = line };
        return LoopElseDesugar.Attach(iterStmt, ibody, ParseLoopElse(), line);
    }

    private Statement ParseSimpleStatement()
    {
        int line = Peek().Line;
        if (Check(TokenType.Return)) return ParseReturnStatement();

        if (Match(TokenType.Pass))
        {
            var passKw = Previous();
            ConsumeStatementEnd();
            return Located(new PassStmt(), passKw);
        }

        if (Match(TokenType.Break))
        {
            var kw = Previous();
            ConsumeStatementEnd();
            return Located(new BreakStmt() { Line = line }, kw);
        }

        if (Match(TokenType.Continue))
        {
            var kw = Previous();
            ConsumeStatementEnd();
            return Located(new ContinueStmt() { Line = line }, kw);
        }

        return ParseAssignmentOrDeclaration();
    }

    private Statement ParseAssignmentOrDeclaration()
    {
        int line = Peek().Line;
        var expr = ParseExpression();

        if (Check(TokenType.Comma))
        {
            // An unpack target may be a plain name or an attribute (#344). `self.column,
            // self.row = 0, 0` is two stores of two constants, which is what the author would
            // otherwise write on two lines, and it used to die two tokens later as "Expected
            // newline or end of block" -- a sentence about where the parser stopped. An
            // attribute target is carried as its dotted text, the same encoding the annotated
            // member declaration below already uses for `self._buf: uint8[N]`.
            if (expr is VariableExpr or MemberAccessExpr)
            {
                string FlattenTarget(Expression e)
                {
                    if (e is VariableExpr v) return v.Name;
                    var parts = new List<string>();
                    Expression cur = e;
                    while (cur is MemberAccessExpr m)
                    {
                        parts.Add(m.Member);
                        cur = m.Object;
                    }
                    if (cur is not VariableExpr root)
                        Error("an unpacking target must be a name or an attribute of one, "
                              + "such as `a, b = ...` or `self.a, self.b = ...`");
                    parts.Add(((VariableExpr)cur).Name);
                    parts.Reverse();
                    return string.Join(".", parts);
                }

                string ParseOneTarget()
                {
                    string n = Consume(TokenType.Identifier, "Expected variable name in tuple unpack").Value;
                    while (Check(TokenType.Dot))
                    {
                        Advance();
                        n += "." + Consume(TokenType.Identifier,
                            "Expected an attribute name after '.' in tuple unpack").Value;
                    }
                    return n;
                }

                var targets = new List<string> { FlattenTarget(expr) };
                int starredIndex = -1;
                while (Match(TokenType.Comma))
                {
                    if (Check(TokenType.Star))
                    {
                        Advance();
                        if (starredIndex != -1)
                            throw new Exception("Only one starred expression allowed in assignment");
                        var t = Consume(TokenType.Identifier, "Expected name after '*' in tuple unpack");
                        starredIndex = targets.Count;
                        targets.Add(t.Value);
                    }
                    else
                    {
                        targets.Add(ParseOneTarget());
                    }
                }

                Consume(TokenType.Equal, "Expected '=' in tuple unpack assignment");
                var rhsStart = Peek();
                var valueExpr = ParseCommaTupleTail(ParseExpression(), rhsStart);
                ConsumeStatementEnd();
                return new TupleUnpackStmt(targets, valueExpr, starredIndex) { Line = line };
            }

            // `word[i*2], crc[i*2], ... = struct.unpack(...)` (adafruit_sht31d). TupleUnpackStmt
            // only carries names, so an IndexExpr used to fall through and die two tokens later
            // as "Expected newline or end of block". Bind the RHS to one name (the shape
            // `t = struct.unpack(...)` already lowers) and store each t[k] into its target.
            if (expr is IndexExpr)
                return ParseIndexedUnpack(expr, line);

            // `(a, b), c = ...`: a nested target. Every unpack target here is one name, so
            // this dies two tokens later as "Expected newline or end of block", which names
            // nothing. Say what the shape is and how to write it flat.
            if (expr is TupleExpr or ListExpr)
                Error("a nested unpacking target such as `(a, b), c = ...` is not supported; "
                      + "each target must be a plain name. Unpack in two steps (`pair, c = ...` "
                      + "then `a, b = pair`), or assign each name from its own value.");
        }

        if (Match(TokenType.Colon))
        {
            // Allow a simple variable (x: T) or an instance-member array
            // declaration (self._buf: uint8[N]) used to reserve a per-instance
            // SRAM framebuffer. The member form is encoded as a dotted target
            // ("self._buf") and only supported for array annotations.
            string name;
            if (expr is VariableExpr varExpr)
            {
                name = varExpr.Name;
            }
            else if (expr is MemberAccessExpr memAnn && memAnn.Object is VariableExpr memObj)
            {
                name = memObj.Name + "." + memAnn.Member;
            }
            else
            {
                Error("Only simple variables or instance members can be annotated with types");
                name = "";
            }

            string type = ParseTypeAnnotation();
            var unionMembers = ConsumeLastUnionMembers();

            Expression? init = null;
            if (Match(TokenType.Equal))
            {
                init = ParseExpression();
            }

            ConsumeStatementEnd();

            // `self.f: Union[A, B]` / `self.f: Optional[X]` -- a declared union field
            // (RFC 0009 phase 2). The annotation text alone has already collapsed to
            // the payload type, so the member list must ride the AST node: an
            // AnnAssign keeps it, where the plain-assignment lowering below could not.
            if (type.Contains('[') || (unionMembers != null && name.Contains('.')))
            {
                return new AnnAssign(name, type, init) { Line = line, UnionMembers = unionMembers };
            }

            // `self.field: T = value` -- a scalar type annotation on an instance
            // member. The member's type is inferred from the assigned value (same as
            // a bare `self.field = value`), so accept the annotation and lower to a
            // plain member assignment. (Users naturally write the annotation; don't
            // make them delete it.)
            if (name.Contains('.'))
            {
                if (init == null)
                    Error("An annotated instance member needs an initial value, e.g. `self.x: int = 0`");
                return new AssignStmt(expr, init!) { Line = line, AnnotatedType = type };
            }

            return new VarDecl(name, type, init) { Line = line, UnionMembers = unionMembers };
        }

        if (Match(TokenType.Equal))
        {
            var rhsStart = Peek();
            var value = ParseExpression();
            if (Check(TokenType.Equal))
            {
                var targets = new List<Expression> { expr };
                var rhs = value;
                while (Match(TokenType.Equal))
                {
                    targets.Add(rhs);
                    rhsStart = Peek();
                    rhs = ParseExpression();
                }

                rhs = ParseCommaTupleTail(rhs, rhsStart);
                ConsumeStatementEnd();

                var block = new Block();
                var inner = targets[^1];
                string innerName = inner is VariableExpr ve ? ve.Name : "";

                block.Statements.Add(new AssignStmt(inner, rhs) { Line = line });

                if (!string.IsNullOrEmpty(innerName))
                {
                    for (int ci = targets.Count - 2; ci >= 0; --ci)
                    {
                        block.Statements.Add(new AssignStmt(targets[ci], new VariableExpr(innerName)) { Line = line });
                    }
                }

                return block;
            }

            // `fill = a, b, c` is `fill = (a, b, c)`. The same comma-tuple the
            // return and unpack paths already wrap. Adafruit framebuf writes
            // `fill = (color >> 16) & 255, (color >> 8) & 255, color & 255`
            // without parentheses around the whole RHS, and the parser stopped
            // at the first comma as "Expected newline or end of block".
            value = ParseCommaTupleTail(value, rhsStart);
            ConsumeStatementEnd();
            return new AssignStmt(expr, value) { Line = line };
        }

        // `a **= 2`. The binary `**` already compiles, so this is the spelling that was
        // missing, not the operator; it is rewritten into the expression that works rather
        // than given an AugOp of its own, which would need lowering everywhere AugAssign is
        // handled for no gain.
        if (Match(TokenType.DoubleStarEqual))
        {
            var powValue = ParseExpression();
            ConsumeStatementEnd();
            return new AssignStmt(expr, new BinaryExpr(expr, BinaryOp.Pow, powValue) { Line = line })
                { Line = line };
        }

        AugOp? augOp = null;
        if (Match(TokenType.PlusEqual)) augOp = AugOp.Add;
        else if (Match(TokenType.MinusEqual)) augOp = AugOp.Sub;
        else if (Match(TokenType.StarEqual)) augOp = AugOp.Mul;
        else if (Match(TokenType.SlashEqual)) augOp = AugOp.Div;
        else if (Match(TokenType.FloorDivEqual)) augOp = AugOp.FloorDiv;
        else if (Match(TokenType.PercentEqual)) augOp = AugOp.Mod;
        else if (Match(TokenType.AmpEqual)) augOp = AugOp.BitAnd;
        else if (Match(TokenType.PipeEqual)) augOp = AugOp.BitOr;
        else if (Match(TokenType.CaretEqual)) augOp = AugOp.BitXor;
        else if (Match(TokenType.LShiftEqual)) augOp = AugOp.LShift;
        else if (Match(TokenType.RShiftEqual)) augOp = AugOp.RShift;

        if (augOp.HasValue)
        {
            var value = ParseExpression();
            ConsumeStatementEnd();
            return new AugAssignStmt(expr, augOp.Value, value) { Line = line };
        }

        ConsumeStatementEnd();
        return new ExprStmt(expr) { Line = line };
    }

    private Expression ParseExpression()
    {
        if (Match(TokenType.Yield))
        {
            var yieldTok = Previous();

            // `yield from g()` delegates to another generator: every value g yields is
            // yielded again here. Marked on the node; AsyncTransform expands it.
            if (Match(TokenType.From))
            {
                // From the `y` to the end of `from`, MEASURED. Not the constant 10: `yield  from`
                // with extra spacing is valid Python and compiles here, and so is a tab between
                // the two words, so a written length would underline `yield  fro` and stop one
                // character inside the second keyword. Third time in this campaign that a
                // literal in a rule turned out to be the usual spelling in disguise.
                var fromTok = Previous();
                return Spanning(new YieldExpr(ParseExpression(), isDelegate: true),
                                yieldTok, fromTok);
            }

            // A bare `yield` suspends without producing a value, which the generator
            // lowering already handles (it publishes 0). Only the parser insisted on an
            // expression, and reported the absence as "Expected expression".
            if (Check(TokenType.Newline) || Check(TokenType.RParen) || Check(TokenType.Comma)
                || Check(TokenType.EndOfFile))
                return Located(new YieldExpr(null), yieldTok);

            var value = ParseExpression();
            // The keyword alone, and its length comes from the token rather than from a 5
            // written here. `yield` is one token with no interior space to stretch, so the two
            // spellings need two rules and only one of them could ever have carried a number.
            return Located(new YieldExpr(value), yieldTok);
        }

        var left = ParseLogicalOr();
        if (Match(TokenType.If))
        {
            var condition = ParseExpression();
            Consume(TokenType.Else, "Expected 'else' in ternary expression");
            var falseVal = ParseExpression();
            return new TernaryExpr(left, condition, falseVal);
        }

        return left;
    }

    /// Stamps a literal with the position of the token it was written as.
    ///
    /// This is the LEAF convention, the same one `VariableExpr` and string literals follow: a
    /// literal IS its token, so there is no decision to make about which part to show. The `0`
    /// in `a // 0` is at the `0`. Contrast Located() below, which positions a node built by
    /// combining others and therefore has to choose.
    private static T Leaf<T>(T node, Token t) where T : Expression
    {
        node.Line = t.Line;
        node.Column = t.Column;
        node.Length = t.Length;
        return node;
    }

    /// Stamps a binary expression with the position of its OPERATOR.
    ///
    /// This deliberately differs from how the leaf nodes are stamped, and the difference is not
    /// a bug in either. A `VariableExpr`, a literal or a string IS its token, so it is stamped
    /// at its own start (see Leaf above). A node built by combining others has no token of its
    /// own, so its position has to come from a decision about which part the reader should be
    /// shown. The decisions, all of them, so that two nodes stamped two ways never reads as a
    /// defect in one of them:
    ///
    ///   BinaryExpr        the OPERATOR       `a // 0` marks the `//`
    ///   UnaryExpr         the OPERATOR       `-1` marks the `-`, `not a` marks the `not`
    ///   FunctionDef       the `def` KEYWORD  not the decorator above it, and not the return
    ///                     annotation, which would read as "change this type".
    ///                     `async def` marks BOTH WORDS, from the `a` of `async` to the `f`
    ///                     of `def`: what is marked is the INTRODUCER of the construct, and
    ///                     for a coroutine the introducer is two words. Marking only the
    ///                     `def` started the underline in the middle of a compound keyword,
    ///                     and it also disagreed with CPython, which puts an AsyncFunctionDef
    ///                     at its `async`. The length is measured from the two tokens rather
    ///                     than assumed to be 9: `async   def` is valid Python and compiles.
    ///   BreakStmt         its own keyword    a keyword statement IS its token
    ///   ContinueStmt      its own keyword
    ///   RaiseStmt         its own keyword
    ///   MemberAccessExpr  the MEMBER NAME    `o.sep` marks `sep`, not `o`
    ///   SliceExpr         the FIRST COLON    `xs[0:2]` marks the `:`
    ///   ListCompExpr      the OPENING `[`    where the construct starts
    ///   YieldExpr         the KEYWORD        `yield`, or `yield from` as both words. NOT the
    ///                     whole expression, which is where this differs from TupleExpr and
    ///                     ListExpr: `yield from inner()` is eighteen characters and the call
    ///                     at the end of it is fine. What every message about one of these
    ///                     blames is the construct, not the value it would produce.
    ///
    ///                     The two spellings need two rules and only one of them has a number:
    ///                     a bare `yield` is one token and takes its own length, while
    ///                     `yield from` is measured across the two tokens because `yield  from`
    ///                     with extra spacing, or with a tab, is valid Python
    ///   ListExpr          THE WHOLE LIST     `[]` and `[1, 2]` in full, bracket to bracket,
    ///                     and `b"ab"` as the whole literal it was decoded from.
    ///
    ///                     Marked WHOLE while its neighbour ListCompExpr is marked at the
    ///                     bracket alone, and the difference is not an oversight. A
    ///                     comprehension has parts that get diagnostics of their own, the
    ///                     iterable and the filter and the element, so marking where the
    ///                     construct STARTS is the answer to "which node". A list literal's
    ///                     parts are its elements, and a diagnostic about an element already
    ///                     points at that element; what is left for the list itself is about
    ///                     the list as a whole, which is how `bytearray([])` reads.
    ///
    ///                     They are also separate node types in CPython, `List` against
    ///                     `ListComp`, so stamping one cannot disturb the other by accident.
    ///   TupleExpr         THE WHOLE TUPLE    a tuple starts where its TEXT starts, which is
    ///                     one rule and not two: the `(` when it is written with one because
    ///                     the `(` is then the first character, and the first element when it
    ///                     is not because then that is. It ends at the `)` or at the last
    ///                     element.
    ///
    ///                         a, b = (1, 2)        col 7, span 6, starts `(`
    ///                         a, b = 1, 2          col 7, span 4, starts `1`
    ///                         a, b = ((1, 2), 3)   col 7, span 11, the OUTER `(`
    ///                         a, b = f(), 2        col 7, span 6, starts `f`
    ///                         a, b = (1,<newline>  no span; both front ends withhold
    ///
    ///                     The `f(), 2` row is why the rule is about text and not about
    ///                     "a paren or a literal": the tuple begins at a call there, and a rule
    ///                     phrased over syntax would have had to grow a case for it.
    ///
    ///                     The only node marked WHOLE, because it is the only one with no
    ///                     keyword, operator or bracket standing for it: `a, b = (1,)` blames
    ///                     the tuple, all of it. Measured against CPython over eight spellings,
    ///                     so the two front ends carry the same answer rather than agreeing by
    ///                     luck on the one that gets written most
    ///   ClassDef          the `class` KEYWORD  the introducer, as for a `def`
    ///   Param             the parameter NAME   `buf: uint8[4]` marks `buf`, not the type it
    ///                     is annotated with: every diagnostic about a parameter names the
    ///                     parameter, and the annotation is what the reader is being asked to
    ///                     change, not what is wrong
    ///   CallExpr          not stamped; the diagnostic sites pass expr.Callee, which is a
    ///                     leaf and carries its own position
    ///
    /// Any future combining node needs its decision made and added to that list.
    ///
    /// A SECOND decision sits on top of this one and is easy to miss, because getting it wrong
    /// still produces a caret somewhere reasonable. Stamping says where a node IS; a diagnostic
    /// then has to choose WHICH node it is about, and that is rarely the whole expression:
    ///
    ///   "** operator: the exponent must be constant"   the exponent, expr.Right, not the `**`
    ///   "'in' requires a list"                         the container, expr.Right, not the `in`
    ///   "array index must be an integer"               expr.Index, not the array
    ///   "KeyError: 9 is not a key"                     the key, not the dict
    ///
    /// Pointing at the operator for all of those would be defensible, consistent and wrong, and
    /// it would pass review, because a caret somewhere reasonable is indistinguishable from a
    /// caret in the right place unless someone asks what the message is about. Ask that.
    ///
    /// The operator, not the start of the whole expression. The messages these nodes carry are
    /// about the operation ("integer division or modulo by zero", "unsupported operand type
    /// for +"), and in `b: uint8 = a // 0` the left operand is innocent: a caret under `a`
    /// names the wrong thing almost as confidently as a caret under the indent did. Clang and
    /// rustc both mark the operator for an operator diagnostic.
    ///
    /// The line is stamped too, not only the column. An expression can span lines, and a
    /// column taken from one line against a line number taken from another points at whatever
    /// happens to sit there. The diagnostic sites already prefer the node's own line when it
    /// has one, so stamping both is what keeps the pair consistent.
    private static T Located<T>(T node, Token at) where T : ASTNode
    {
        node.Line = at.Line;
        node.Column = at.Column;
        node.Length = at.Length;
        return node;
    }

    /// <summary>
    /// <c>word[i], crc[i] = rhs</c> is <c>t = rhs</c> then one indexed store
    /// from <c>t[k]</c> per target. TupleUnpackStmt only carries names, and
    /// <c>t = struct.unpack(...)</c> is the shape that already lowers.
    /// WORD FOR WORD the same temp as the CPython bridge (<c>__isubN</c>).
    /// </summary>
    private Statement ParseIndexedUnpack(Expression first, int line)
    {
        var targets = new List<Expression> { first };
        while (Match(TokenType.Comma))
        {
            if (Check(TokenType.Equal) || Check(TokenType.Newline)
                || Check(TokenType.Semicolon) || Check(TokenType.EndOfFile)
                || Check(TokenType.Dedent))
                break;
            if (Check(TokenType.Star))
                Error("starred unpacking into a subscript is not supported; unpack into names first");
            var t = ParseExpression();
            if (t is not (IndexExpr or VariableExpr or MemberAccessExpr))
                Error("an unpacking target must be a name, an attribute of one, or a subscript, "
                      + "such as `a, b = ...`, `self.a, self.b = ...`, or `word[i], crc[i] = ...`");
            targets.Add(t);
        }

        Consume(TokenType.Equal, "Expected '=' in tuple unpack assignment");
        var rhsStart = Peek();
        var valueExpr = ParseCommaTupleTail(ParseExpression(), rhsStart);
        ConsumeStatementEnd();

        int serial = indexedUnpackSerial++;
        string temp = $"__isub{serial}";
        var block = new Block { Line = line };
        block.Statements.Add(new AssignStmt(new VariableExpr(temp), valueExpr) { Line = line });
        for (int i = 0; i < targets.Count; i++)
        {
            var src = new IndexExpr(new VariableExpr(temp), new IntegerLiteral(i));
            block.Statements.Add(new AssignStmt(targets[i], src) { Line = line });
        }
        return block;
    }

    /// <summary>
    /// A bare comma after an already-parsed expression is a tuple: <c>x = 1, 2</c>
    /// is <c>x = (1, 2)</c>, and the same wrapping already existed on
    /// <c>return a, b</c> and <c>a, b = 1, 2</c>. The first token of the first
    /// element is the tuple's start, because an unparenthesized tuple has no
    /// bracket of its own to stamp.
    /// </summary>
    private Expression ParseCommaTupleTail(Expression first, Token start)
    {
        if (!Check(TokenType.Comma)) return first;
        var elems = new List<Expression> { first };
        while (Match(TokenType.Comma))
        {
            if (Check(TokenType.Newline) || Check(TokenType.Semicolon)
                || Check(TokenType.EndOfFile) || Check(TokenType.Dedent))
                break;
            elems.Add(ParseExpression());
        }
        // From the first element's first TOKEN, not from its stamp: an element is
        // stamped at the part a diagnostic blames, which for a BinaryExpr is the
        // operator and for a CallExpr is nothing at all. The tuple starts where the
        // text starts, so the text is what has to be measured.
        return Spanning(new TupleExpr(elems), start, Previous());
    }

    /// Stamps a node that IS its whole span, from one token to another inclusive.
    ///
    /// For a node with no sub-token worth preferring. A tuple is the case that forced it: there
    /// is no keyword and no operator, the node is the whole `(1, 2)`, and marking only the `(`
    /// would underline one character of a construct the message is about in full. Contrast
    /// Located(), which takes a node's position FROM one token because that token is the part
    /// being blamed.
    ///
    /// The length is dropped when the two tokens are on different lines. That is not caution,
    /// it is the only answer: the underline is drawn on one line, and a span measured across
    /// two marks whatever happens to sit under it. CPython's `end_col_offset` is unusable for
    /// the same reason, and the bridge drops the length in exactly this case, so the two front
    /// ends agree in both spellings rather than only in the easy one.
    private static T Spanning<T>(T node, Token first, Token last) where T : ASTNode
    {
        node.Line = first.Line;
        node.Column = first.Column;
        node.Length = last.Line == first.Line
            ? Math.Max(1, last.Column + last.Length - first.Column)
            : CompilerError.Unlocated;
        return node;
    }

    /// Re-stamps a coroutine over `async def`, both words, replacing the `def`-only stamp
    /// ParseFunction applied.
    ///
    /// The length is MEASURED from the two tokens, not written as 9. `async   def` is valid
    /// Python and compiles here, and a fixed 9 would have underlined `async   d`: one
    /// character into a keyword and stopping short of it. The spelling everyone writes is the
    /// one where the constant happens to be right, which is exactly why it would have survived.
    private static void StampAsyncIntroducer(FunctionDef fn, Token asyncTok, Token defTok)
    {
        fn.Line = asyncTok.Line;
        fn.Column = asyncTok.Column;
        // Only when both words are on one line. A backslash continuation between them would
        // make the span cross lines, and a length measured on one line and drawn on another
        // underlines whatever happens to sit there.
        fn.Length = defTok.Line == asyncTok.Line
            ? defTok.Column + defTok.Length - asyncTok.Column
            : asyncTok.Length;
    }

    private Expression ParseLogicalOr()
    {
        var left = ParseLogicalAnd();
        while (Match(TokenType.Or))
        {
            var opToken = Previous();
            var right = ParseLogicalAnd();
            left = Located(new BinaryExpr(left, BinaryOp.Or, right), opToken);
        }

        return left;
    }

    private Expression ParseLogicalAnd()
    {
        var left = ParseLogicalNot();
        while (Match(TokenType.And))
        {
            var opToken = Previous();
            var right = ParseLogicalNot();
            left = Located(new BinaryExpr(left, BinaryOp.And, right), opToken);
        }

        return left;
    }

    private Expression ParseLogicalNot()
    {
        if (Check(TokenType.Not) && PeekNext().Type != TokenType.In)
        {
            var op = Advance();
            var operand = ParseLogicalNot();
            return Located(new UnaryExpr(UnaryOp.Not, operand), op);
        }

        return ParseComparison();
    }

    private Expression ParseComparison()
    {
        var first = ParseBitwiseOr();

        // Collect a comparison chain so `a < b < c` becomes (a<b) and (b<c) — the
        // Python semantics — instead of the left-associative (a<b)<c. operands[i]
        // and ops[i] line up so the chain is operands[0] ops[0] operands[1] ...
        var ops = new List<BinaryOp>();
        var opTokens = new List<Token>();
        var operands = new List<Expression> { first };

        while (Check(TokenType.EqualEqual) || Check(TokenType.BangEqual) ||
               Check(TokenType.Less) || Check(TokenType.LessEqual) ||
               Check(TokenType.Greater) || Check(TokenType.GreaterEqual) ||
               Check(TokenType.In) || Check(TokenType.Is) ||
               (Check(TokenType.Not) && PeekNext().Type == TokenType.In))
        {
            BinaryOp op = BinaryOp.Equal;
            Token opTok = Peek();

            if (Check(TokenType.Not))
            {
                Advance();
                Consume(TokenType.In, "Expected 'in' after 'not'");
                op = BinaryOp.NotIn;
            }
            else if (Check(TokenType.Is))
            {
                Advance();
                if (Check(TokenType.Not))
                {
                    Advance();
                    op = BinaryOp.IsNot;
                }
                else
                {
                    op = BinaryOp.Is;
                }
            }
            else if (Check(TokenType.In))
            {
                Advance();
                op = BinaryOp.In;
            }
            else
            {
                var opToken = Advance();
                switch (opToken.Type)
                {
                    case TokenType.EqualEqual: op = BinaryOp.Equal; break;
                    case TokenType.BangEqual: op = BinaryOp.NotEqual; break;
                    case TokenType.Less: op = BinaryOp.Less; break;
                    case TokenType.LessEqual: op = BinaryOp.LessEq; break;
                    case TokenType.Greater: op = BinaryOp.Greater; break;
                    case TokenType.GreaterEqual: op = BinaryOp.GreaterEq; break;
                }
            }

            var right = ParseBitwiseOr();
            ops.Add(op);
            opTokens.Add(opTok);
            operands.Add(right);
        }

        if (ops.Count == 0) return first;
        if (ops.Count == 1)
            return Located(new BinaryExpr(operands[0], ops[0], operands[1]), opTokens[0]);

        // Chained: build ((o0 op0 o1) and (o1 op1 o2)) and ...  The shared middle
        // operands are reused as AST nodes; with side-effect-free operands (the
        // usual case) this matches Python's single-evaluation semantics closely.
        // Each comparison is stamped at its own operator. The `and` nodes joining them are
        // NOT: the user never wrote them, so they have no position, and inventing one would be
        // the same defect this stamping exists to remove.
        Expression chain = Located(new BinaryExpr(operands[0], ops[0], operands[1]), opTokens[0]);
        for (int i = 1; i < ops.Count; i++)
            chain = new BinaryExpr(chain, BinaryOp.And,
                Located(new BinaryExpr(operands[i], ops[i], operands[i + 1]), opTokens[i]));
        return chain;
    }

    private Expression ParseBitwiseOr()
    {
        var left = ParseBitwiseXor();
        while (Match(TokenType.Pipe))
        {
            var opToken = Previous();
            var right = ParseBitwiseXor();
            left = Located(new BinaryExpr(left, BinaryOp.BitOr, right), opToken);
        }

        return left;
    }

    private Expression ParseBitwiseXor()
    {
        var left = ParseBitwiseAnd();
        while (Match(TokenType.Caret))
        {
            var opToken = Previous();
            var right = ParseBitwiseAnd();
            left = Located(new BinaryExpr(left, BinaryOp.BitXor, right), opToken);
        }

        return left;
    }

    private Expression ParseBitwiseAnd()
    {
        var left = ParseShift();
        while (Match(TokenType.Ampersand))
        {
            var opToken = Previous();
            var right = ParseShift();
            left = Located(new BinaryExpr(left, BinaryOp.BitAnd, right), opToken);
        }

        return left;
    }

    private Expression ParseShift()
    {
        var left = ParseAdditive();
        while (Check(TokenType.LShift) || Check(TokenType.RShift))
        {
            var opToken = Advance();
            BinaryOp op = opToken.Type == TokenType.LShift ? BinaryOp.LShift : BinaryOp.RShift;
            var right = ParseAdditive();
            left = Located(new BinaryExpr(left, op, right), opToken);
        }

        return left;
    }

    private Expression ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (Check(TokenType.Plus) || Check(TokenType.Minus))
        {
            var opToken = Advance();
            BinaryOp op = opToken.Type == TokenType.Plus ? BinaryOp.Add : BinaryOp.Sub;
            var right = ParseMultiplicative();
            left = Located(new BinaryExpr(left, op, right), opToken);
        }

        return left;
    }

    private Expression ParseMultiplicative()
    {
        var left = ParsePower();
        while (Check(TokenType.Star) || Check(TokenType.Slash) ||
               Check(TokenType.FloorDiv) || Check(TokenType.Percent))
        {
            var opToken = Advance();
            BinaryOp op = BinaryOp.Mod;
            if (opToken.Type == TokenType.Star) op = BinaryOp.Mul;
            else if (opToken.Type == TokenType.Slash) op = BinaryOp.Div;
            else if (opToken.Type == TokenType.FloorDiv) op = BinaryOp.FloorDiv;

            var right = ParsePower();
            left = Located(new BinaryExpr(left, op, right), opToken);
        }

        return left;
    }

    private Expression ParsePower()
    {
        var left = ParseUnary();
        if (Check(TokenType.DoubleStar))
        {
            var opToken = Advance();
            var right = ParsePower();
            left = Located(new BinaryExpr(left, BinaryOp.Pow, right), opToken);
        }

        return left;
    }

    private Expression ParseUnary()
    {
        // `await <expr>` -- suspension point in a coroutine (`await` is a soft keyword).
        if (Check(TokenType.Identifier) && Peek().Value == "await" && PeekNext().Type != TokenType.Equal
            && PeekNext().Type != TokenType.Dot && PeekNext().Type != TokenType.LParen)
        {
            Advance(); // consume `await`
            return new AwaitExpr(ParseUnary());
        }

        if (Check(TokenType.Minus))
        {
            var op = Advance();
            return Located(new UnaryExpr(UnaryOp.Negate, ParseUnary()), op);
        }

        // Unary plus is not accepted. Falling through to ParsePrimary reported "Expected
        // expression" at the '+', which names nothing and reads as a missing operand rather
        // than an unsupported operator, especially next to unary minus, which works (#169).
        if (Check(TokenType.Plus))
            Error("unary '+' is not supported; it has no effect on a number, so write the "
                  + "operand on its own");

        if (Check(TokenType.Tilde))
        {
            var op = Advance();
            return Located(new UnaryExpr(UnaryOp.BitNot, ParseUnary()), op);
        }

        if (Check(TokenType.Not))
        {
            var op = Advance();
            return Located(new UnaryExpr(UnaryOp.Not, ParseUnary()), op);
        }

        return ParsePostfix();
    }

    private Expression ParsePostfix()
    {
        var expr = ParsePrimary();

        while (true)
        {
            if (Match(TokenType.LParen))
            {
                var callParen = Previous();
                var args = new List<Expression>();
                GeneratorExpr? genExpArg = null;
                while (Check(TokenType.Newline)) Advance();
                if (!Check(TokenType.RParen))
                {
                    do
                    {
                        while (Check(TokenType.Newline)) Advance();
                        if (Check(TokenType.RParen)) break;
                        if (Check(TokenType.Identifier) && pos + 1 < tokens.Count &&
                            tokens[pos + 1].Type == TokenType.Equal)
                        {
                            string name = Consume(TokenType.Identifier, "Expected argument name").Value;
                            Consume(TokenType.Equal, "Expected '='");
                            var value = ParseExpression();
                            args.Add(new KeywordArgExpr(name, value));
                        }
                        else if (Check(TokenType.Star))
                        {
                            // `f(*xs)`: the elements of a compile-time sequence, spliced in.
                            Advance();
                            args.Add(new StarArgExpr(ParseExpression()) { Line = Peek().Line });
                        }
                        else if (Check(TokenType.DoubleStar))
                        {
                            // `f(**d)`: the entries of a compile-time mapping, spliced in.
                            // Without this arm the parser walked off the end of the argument
                            // list and reported `Expected expression` against line 1 of the
                            // file, which is a comment the driver injects (#368).
                            Advance();
                            args.Add(new DoubleStarArgExpr(ParseExpression()) { Line = Peek().Line });
                        }
                        else
                        {
                            var arg = ParseExpression();
                            // `all(x for x in xs)`: a bare generator expression is legal
                            // Python only as a call's ONLY argument -- `f(a, x for x in xs)`
                            // and `f(x for x in xs, y)` are CPython SyntaxErrors, and so is
                            // the trailing comma on `f(x for x in xs,)`. The node it builds
                            // is refused in the IR generator for every callee but all(),
                            // any(), sum(), min() and max().
                            if (Check(TokenType.For))
                            {
                                if (args.Count != 0)
                                    Error("Generator expression must be parenthesized");
                                genExpArg = ParseGeneratorExpTail(arg);
                                args.Add(genExpArg);
                                if (Check(TokenType.Comma))
                                    Error("Generator expression must be parenthesized");
                                break;
                            }
                            args.Add(arg);
                        }
                    } while (Match(TokenType.Comma));

                    while (Check(TokenType.Newline)) Advance();
                }

                var callClose = Consume(TokenType.RParen, "Expected ')'");
                // CPython's GeneratorExp spans the parentheses around it -- for the
                // sole-argument spelling those ARE the call's own parens, so
                // `all(x for x in t)` marks `(x for x in t)`, which is what the bridge
                // reports.
                if (genExpArg != null) Spanning(genExpArg, callParen, callClose);
                expr = new CallExpr(expr, args);
            }
            else if (Match(TokenType.LBracket))
            {
                // Where the index starts, for the two-index refusal below: CPython puts the
                // Tuple node at its first element, so pointing at the comma would have the two
                // front ends naming different characters for the same program.
                int indexStart = pos;
                Expression? index;
                if (Check(TokenType.Colon))
                {
                    var colon = Advance();
                    Expression? stop = Check(TokenType.RBracket) || Check(TokenType.Colon) ? null : ParseExpression();
                    Expression? step = null;
                    if (Match(TokenType.Colon))
                    {
                        step = Check(TokenType.RBracket) ? null : ParseExpression();
                    }

                    index = Located(new SliceExpr(null, stop, step), colon);
                }
                else
                {
                    var first = ParseExpression();
                    if (Check(TokenType.Colon))
                    {
                        var colon = Advance();
                        Expression? stop = Check(TokenType.RBracket) || Check(TokenType.Colon)
                            ? null
                            : ParseExpression();
                        Expression? step = null;
                        if (Match(TokenType.Colon))
                        {
                            step = Check(TokenType.RBracket) ? null : ParseExpression();
                        }

                        index = Located(new SliceExpr(first, stop, step), colon);
                    }
                    else
                    {
                        index = first;
                    }
                }

                // `m[x, y]` (#352). The pair becomes ONE tuple index, which is what CPython
                // builds and what `__getitem__(self, key)` receives. It is READ here and JUDGED
                // in the IR generator, because whether it means anything depends on the class:
                // one that defines the dunder binds the pair at compile time, one that does not
                // keeps the refusal. The parser knows no classes, so it cannot decide that, and
                // deciding it here is what made a matrix library a SyntaxError.
                //
                // The Tuple is LOCATED AT ITS FIRST ELEMENT, which is where CPython stamps it,
                // so the refusal the IR may still raise names the same character in both front
                // ends -- the comma is where this parser happens to notice, not where the
                // reader's construct starts.
                if (Check(TokenType.Comma))
                {
                    var elements = new List<Expression> { index! };
                    while (Match(TokenType.Comma))
                    {
                        if (Check(TokenType.RBracket)) break;   // trailing comma, `m[x,]`
                        elements.Add(ParseExpression());
                    }
                    index = Located(new TupleExpr(elements), tokens[indexStart]);
                }

                Consume(TokenType.RBracket, "Expected ']'");
                expr = new IndexExpr(expr, index);
            }
            else if (Match(TokenType.Dot))
            {
                var member = Consume(TokenType.Identifier, "Expected member name");
                expr = Located(new MemberAccessExpr(expr, member.Value), member);
            }
            else
            {
                break;
            }
        }

        return expr;
    }

    private Expression ParsePrimary()
    {
        if (Match(TokenType.Lambda))
        {
            var lparams = new List<Param>();
            while (!Check(TokenType.Colon) && !Check(TokenType.EndOfFile))
            {
                string pname = Consume(TokenType.Identifier, "Expected parameter name").Value;
                string ptype = "uint8";
                int colonPos = pos;
                if (Match(TokenType.Colon))
                {
                    if (Check(TokenType.Identifier))
                    {
                        int next = pos + 1;
                        while (next < tokens.Count && tokens[next].Type == TokenType.LBracket)
                        {
                            next += 3;
                        }

                        if (next < tokens.Count &&
                            (tokens[next].Type == TokenType.Comma || tokens[next].Type == TokenType.Colon))
                        {
                            ptype = Advance().Value;
                            if (Check(TokenType.LBracket))
                            {
                                Advance();
                                ptype += "[" + Advance().Value + "]";
                                Consume(TokenType.RBracket, "Expected ']'");
                            }
                        }
                        else
                        {
                            pos = colonPos;
                        }
                    }
                    else
                    {
                        pos = colonPos;
                    }
                }

                lparams.Add(new Param(pname, ptype));
                if (!Match(TokenType.Comma)) break;
            }

            Consume(TokenType.Colon, "Expected ':' after lambda parameters");
            var body = ParseExpression();
            return new LambdaExpr(lparams, body);
        }

        if (Match(TokenType.True)) return Leaf(new BooleanLiteral(true), Previous());
        if (Match(TokenType.False)) return Leaf(new BooleanLiteral(false), Previous());
        if (Match(TokenType.None)) return Leaf(new NoneLiteral(), Previous());

        if (Match(TokenType.Identifier))
        {
            Token t = Previous();
            if (Check(TokenType.Walrus))
            {
                Advance();
                var val = ParseExpression();
                return new WalrusExpr(t.Value, val);
            }

            // Every bare-name expression in the language is built here, from a token that has
            // carried a line, a column and a length all along. Stamping them is what lets
            // "name 'x' is not defined" point at x rather than at column 1 of the statement.
            return new VariableExpr(t.Value) { Line = t.Line, Column = t.Column, Length = t.Length };
        }

        if (Match(TokenType.BytesLiteral))
        {
            Token bytesTok = Previous();
            string encoded = bytesTok.Value;
            var elems = new List<Expression>();
            if (!string.IsNullOrEmpty(encoded))
            {
                int start = 0;
                while (start <= encoded.Length)
                {
                    int comma = encoded.IndexOf(',', start);
                    if (comma == -1) comma = encoded.Length;
                    string tok = encoded.Substring(start, comma - start);
                    if (!string.IsNullOrEmpty(tok))
                    {
                        // Deliberately NOT Leaf(): these come from decoding one bytes literal's
                        // payload, so no element is a token the user wrote. There is nothing to
                        // point at but the whole b"..." , and the elements have no position.
                        elems.Add(new IntegerLiteral(int.Parse(tok)));
                    }

                    start = comma + 1;
                }
            }

            // The whole `b"..."`, which is what the comment above says is the only thing here
            // worth pointing at: the elements were decoded from its payload and are not tokens
            // the user wrote.
            return Located(new ListExpr(elems) { IsBytes = true }, bytesTok);
        }

        if (Match(TokenType.String))
        {
            // Python concatenates adjacent string literals: "a" "b" is one string, and
            // inside parentheses the pieces may sit on separate lines. Without this a
            // long message had to live on one 200-character line.
            // Stamped from the token for the same reason VariableExpr is: a string literal is
            // what an argument check is usually refusing, and `LCD(rs="PA0", en=..., d4=...)`
            // has six of them on one line. Adjacent pieces concatenate, so the span runs from
            // the first token to the end of the last.
            Token first = Previous();
            string joined = first.Value;
            Token last = first;
            while (Check(TokenType.String)) { last = Advance(); joined += last.Value; }

            // `"a" f"{x}b"` is a JoinedStr under CPython, not a str: once an f-string
            // joins the run the literal pieces become its text parts.
            if (Check(TokenType.FString))
            {
                var mixed = new List<FStringPart>();
                AppendFStringText(mixed, joined);
                AppendAdjacentFStringPieces(mixed);
                return new FStringExpr(mixed);
            }

            int span = last.Line == first.Line && last.Column >= first.Column
                ? (last.Column - first.Column) + last.Length
                : first.Length;
            return new StringLiteral(joined)
                { Line = first.Line, Column = first.Column, Length = span };
        }

        if (Match(TokenType.FString))
        {
            Token fstr = Previous();
            var parts = new List<FStringPart>();
            AppendFStringParts(parts, fstr);
            // Adjacent pieces concatenate: `f"a{x} " "b"` is one JoinedStr under CPython
            // (a raise message built that way is how the seesaw driver's chip-id raise is
            // spelled). The lexer suppresses the newlines between pieces inside parens.
            AppendAdjacentFStringPieces(parts);
            return new FStringExpr(parts);
        }

        // Append one f-string token's pieces -- literal text and replacement fields -- to
        // `parts`. Called for the token that opened the f-string and again for every FString
        // token in an adjacent-literal run, which is why it appends rather than returning.
        void AppendFStringParts(List<FStringPart> parts, Token fstr)
        {
            string raw = fstr.Value;

            // Everything wrong with an f-string is wrong inside the literal, and the parser has
            // already stepped past it, so Error() would put the caret on whatever follows.
            void FStringError(string message) =>
                throw new SyntaxError(message, fstr.Line, fstr.Column, fstr.Length);

            int i = 0;
            while (i < raw.Length)
            {
                // `{{` and `}}` are one literal brace each: the doubling is how Python writes
                // a brace that is not a replacement field. Neither was handled in any position,
                // and each position failed differently -- `f"{{{seed}}}"` reached the
                // sub-lexer, which read `{seed}` as a SET literal and answered "Expected '}'
                // after set literal", naming a construct that is not in the line. The other
                // three reported the single brace as unbalanced, which is exactly what the
                // doubling exists to prevent.
                //
                // Both are consumed by the literal-text branch rather than given a branch of
                // their own, so `f"{{}}"` stays ONE text part. Splitting it into two would
                // emit two uart_write_str calls where CPython's parser -- which the Python
                // front end reads, and which already gets all of this right -- emits one, and
                // the two front ends have to produce the same image.
                bool doubledBrace = (raw[i] == '{' || raw[i] == '}')
                                    && i + 1 < raw.Length && raw[i + 1] == raw[i];

                if (raw[i] == '{' && !doubledBrace)
                {
                    int j = i + 1;
                    while (j < raw.Length && raw[j] != '}') j++;
                    if (j >= raw.Length)
                        FStringError("Unterminated '{' in f-string. A literal brace is written "
                                     + "doubled: f\"{{\" prints one '{'");
                    string exprSrc = raw.Substring(i + 1, j - i - 1);

                    // A replacement field is `expression ['='] ['!' conversion] [':' spec]`, and
                    // the three markers are taken off the end in that order. Each search skips
                    // anything inside brackets or quotes, so {a[1:2]}, {f(x=1)} and {'a:b'} are
                    // read as the expressions they are.

                    // `{value:02x}` -> expr "value", spec "02x".
                    string fmtSpec = "";
                    int colon = ScanField(exprSrc, static (s, k) => s[k] == ':');
                    if (colon >= 0)
                    {
                        fmtSpec = exprSrc.Substring(colon + 1);
                        exprSrc = exprSrc.Substring(0, colon);
                    }

                    // A conversion asks for a different rendering of the value. PyMCU writes a
                    // value as text and has no second rendering to switch to, so accepting the
                    // spelling would mean ignoring it. Name it here: reaching the sub-lexer, a
                    // '!' with no '=' after it is reported as a broken '!=' instead.
                    int bang = ScanField(exprSrc, static (s, k) =>
                        s[k] == '!' && (k + 1 >= s.Length || s[k + 1] != '='));
                    if (bang >= 0)
                    {
                        FStringError($"f-string conversion "
                                     + $"'!{exprSrc.Substring(bang + 1).Trim()}' is not supported; "
                                     + "the value is written as text");
                    }

                    // Python's debug spelling: a trailing '=' asks for the expression as written
                    // and then its value, so `{seed=}` is the text `seed=` followed by the value
                    // and `{seed=:02x}` keeps the spec for the value half. The text is the field
                    // verbatim, spaces included, which is what `{seed = }` is asking for. '==',
                    // '!=', '<=' and '>=' are comparisons and stay in the expression.
                    int eq = ScanField(exprSrc, static (s, k) =>
                        s[k] == '='
                        && (k + 1 >= s.Length || s[k + 1] != '=')
                        && (k == 0 || (s[k - 1] != '=' && s[k - 1] != '!'
                                       && s[k - 1] != '<' && s[k - 1] != '>')));
                    if (eq >= 0)
                    {
                        if (exprSrc.Substring(eq + 1).Trim().Length != 0)
                            FStringError("Unexpected text after '=' in f-string");
                        AppendFStringText(parts, exprSrc);
                        exprSrc = exprSrc.Substring(0, eq);
                    }

                    var subLex = new Lexer(exprSrc.AsSpan());
                    var subTokens = subLex.Tokenize();
                    var subParser = new Parser(subTokens);
                    var innerExpr = subParser.ParseExpressionPublic();

                    parts.Add(new FStringPart { IsExpr = true, Expr = innerExpr, FormatSpec = fmtSpec });
                    i = j + 1;
                }
                else if (raw[i] == '}' && !doubledBrace)
                {
                    FStringError("Unexpected '}' in f-string. A literal brace is written "
                                 + "doubled: f\"}}\" prints one '}'");
                }
                else
                {
                    string text = "";
                    while (i < raw.Length)
                    {
                        if (raw[i] == '{' || raw[i] == '}')
                        {
                            // A doubled brace is one literal brace and the text carries on
                            // through it; a single one ends the run, for the field parser or
                            // the error above to take.
                            if (i + 1 >= raw.Length || raw[i + 1] != raw[i]) break;
                            text += raw[i];
                            i += 2;
                            continue;
                        }

                        if (raw[i] == (char)92 && i + 1 < raw.Length)
                        {
                            char esc = raw[i + 1];
                            switch (esc)
                            {
                                case 'n': text += (char)10; break;
                                case 't': text += (char)9; break;
                                case 'r': text += (char)13; break;
                                case '0': text += (char)0; break;
                                default:
                                    if (esc == (char)92) text += (char)92;
                                    else if (esc == (char)39) text += (char)39;
                                    else if (esc == (char)34) text += (char)34;
                                    else
                                    {
                                        text += (char)92;
                                        text += esc;
                                    }

                                    break;
                            }

                            i += 2;
                        }
                        else
                        {
                            text += raw[i++];
                        }
                    }

                    if (!string.IsNullOrEmpty(text))
                        AppendFStringText(parts, text);
                }
            }
        }

        // Literal text between fields: CPython's JoinedStr keeps ONE Constant per run of
        // literal text, so a run of plain literals -- or literal text where two f-strings
        // or literals meet -- folds into the trailing text part instead of adding another.
        void AppendFStringText(List<FStringPart> parts, string text)
        {
            if (text.Length == 0) return;
            if (parts.Count > 0 && !parts[^1].IsExpr)
                parts[^1].Text += text;
            else
                parts.Add(new FStringPart { IsExpr = false, Text = text });
        }

        // f".." joined to a run of "..." / f"..." pieces: implicit concatenation folds the
        // whole run into one JoinedStr under CPython. Newlines between the pieces inside
        // parens never reach the token stream (the lexer suppresses them).
        void AppendAdjacentFStringPieces(List<FStringPart> parts)
        {
            while (true)
            {
                if (Check(TokenType.String)) { AppendFStringText(parts, Advance().Value); continue; }
                if (Check(TokenType.FString)) { AppendFStringParts(parts, Advance()); continue; }
                return;
            }
        }

        if (Match(TokenType.Number))
        {
            Token t = Previous();
            string text = t.Value.Replace("_", "");

            int b = 10;
            int offset = 0;

            if (text.Length >= 2 && text[0] == '0')
            {
                char prefix = char.ToLowerInvariant(text[1]);
                if (prefix == 'x')
                {
                    b = 16;
                    offset = 2;
                }
                else if (prefix == 'b')
                {
                    b = 2;
                    offset = 2;
                }
                else if (prefix == 'o')
                {
                    b = 8;
                    offset = 2;
                }
            }

            try
            {
                if (b == 10 && (text.Contains('.') || text.Contains('e') || text.Contains('E')))
                {
                    double valD = double.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
                    return Leaf(new FloatLiteral(valD), t);
                }

                long val64 = Convert.ToInt64(text.Substring(offset), b);
                if (val64 > uint.MaxValue)
                    // Not Error(), which reports Peek(): the offending literal has already been
                    // consumed, so Peek() is whatever follows it and the caret landed on the
                    // `]` or the newline after the number rather than on the number.
                    throw new SyntaxError("Integer literal is too large: '" + t.Value + "'",
                                          t.Line, t.Column, t.Length);
                // 2^31..2^32-1 is a valid uint32 literal (e.g. 4000000000). The AST/IR
                // carry int, so store the 32-bit BIT PATTERN: backends emit constants
                // byte-wise, and the magnitude-based width sees 4 bytes either way.
                // (Compile-time folding of arithmetic ON such literals would see the
                // signed reading; runtime uint32 arithmetic is unaffected.)
                return Leaf(new IntegerLiteral(unchecked((int)(uint)val64))
                    { Unsigned = val64 > int.MaxValue }, t);
            }
            catch (OverflowException)
            {
                throw new SyntaxError("Integer literal is too large: '" + t.Value + "'",
                                      t.Line, t.Column, t.Length);
            }
            catch (FormatException)
            {
                throw new SyntaxError("Invalid integer literal: '" + t.Value + "'",
                                      t.Line, t.Column, t.Length);
            }

            return null!;
        }

        if (Match(TokenType.LParen))
        {
            var lparen = Previous();
            if (Check(TokenType.RParen))
            {
                Advance();
                return Spanning(new TupleExpr(new List<Expression>()), lparen, Previous());
            }

            var first = ParseExpression();
            // `(x for x in xs)` -- a generator expression. It has no value of its own: an
            // iterator needs a heap and the protocol to drive it, and neither exists here.
            // What does exist is the reductions -- all(), any(), sum(), min() and max()
            // unroll one when the iterable's length is known at compile time -- so the node
            // is kept and the IR generator refuses it anywhere else. Spanned over the parens,
            // which is where CPython puts a GeneratorExp.
            if (Check(TokenType.For))
            {
                var gen = ParseGeneratorExpTail(first);
                return Spanning(gen, lparen, Consume(TokenType.RParen, "Expected ')'"));
            }
            if (Check(TokenType.Comma))
            {
                var elems = new List<Expression> { first };
                while (Match(TokenType.Comma))
                {
                    if (Check(TokenType.RParen)) break;
                    elems.Add(ParseExpression());
                }

                Consume(TokenType.RParen, "Expected ')'");
                return Spanning(new TupleExpr(elems), lparen, Previous());
            }

            Consume(TokenType.RParen, "Expected ')'");
            return first;
        }

        if (Match(TokenType.LBrace))
        {
            // `{}` is an empty dict (Python); `{k: v, ...}` a dict; `{a, b, ...}` a set.
            if (Check(TokenType.RBrace))
            {
                Advance();
                return new DictExpr(new List<(Expression, Expression)>());
            }
            var firstItem = ParseExpression();
            if (Match(TokenType.Colon))
            {
                var entries = new List<(Expression, Expression)> { (firstItem, ParseExpression()) };
                if (Check(TokenType.For))
                    Error("dict comprehensions are not supported (a general hash map needs a heap); " +
                          "precompute a closed dict literal, or fill a pymcu.collections.FixedDict in a loop");
                while (Match(TokenType.Comma))
                {
                    if (Check(TokenType.RBrace)) break;   // trailing comma
                    var k = ParseExpression();
                    Consume(TokenType.Colon, "Expected ':' in dict literal");
                    entries.Add((k, ParseExpression()));
                }
                Consume(TokenType.RBrace, "Expected '}' after dict literal");
                return new DictExpr(entries);
            }
            if (Check(TokenType.For))
                Error("set comprehensions are not supported (a general hash set needs a heap); " +
                      "precompute a closed set literal, or use a fixed array");
            var selems = new List<Expression> { firstItem };
            while (Match(TokenType.Comma))
            {
                if (Check(TokenType.RBrace)) break;       // trailing comma
                selems.Add(ParseExpression());
            }
            Consume(TokenType.RBrace, "Expected '}' after set literal");
            return new SetExpr(selems);
        }

        if (Match(TokenType.LBracket))
        {
            // The construct's own opening bracket, kept for Located() below. A list
            // comprehension is a combining node: its position is the `[` that starts it,
            // which is also what CPython's col_offset gives, so the two front ends agree.
            Token openBracket = Previous();
            if (Check(TokenType.RBracket))
            {
                Advance();
                return Spanning(new ListExpr(new List<Expression>()), openBracket, Previous());
            }

            var first = ParseExpression();
            if (Match(TokenType.For))
            {
                var varTok = Consume(TokenType.Identifier, "Expected loop variable");
                RejectComprehensionTupleTarget();
                Consume(TokenType.In, "Expected 'in'");
                var iterable = ParseLogicalOr();

                string var2Name = "";
                Expression? iterable2 = null;
                if (Match(TokenType.For))
                {
                    var var2Tok = Consume(TokenType.Identifier, "Expected loop variable");
                    RejectComprehensionTupleTarget();
                    Consume(TokenType.In, "Expected 'in'");
                    iterable2 = ParseLogicalOr();
                    var2Name = var2Tok.Value;
                }

                Expression? filter = null;
                if (Match(TokenType.If))
                {
                    filter = ParseLogicalOr();
                }

                Consume(TokenType.RBracket, "Expected ']'");
                return Located(
                    new ListCompExpr(first, varTok.Value, iterable, var2Name, iterable2, filter),
                    openBracket);
            }

            var lelems = new List<Expression> { first };
            while (Match(TokenType.Comma))
            {
                // Trailing comma, the same guard the set literal above and the call and
                // parameter lists already have (#341). A list was the one bracketed
                // construct without it, so `[1, 2,]` asked for an expression and pointed at
                // the `]` -- and every formatter in the CircuitPython ecosystem writes that
                // comma on a collection it has split over several lines.
                if (Check(TokenType.RBracket)) break;
                lelems.Add(ParseExpression());
            }

            Consume(TokenType.RBracket, "Expected ']'");
            return Spanning(new ListExpr(lelems), openBracket, Previous());
        }

        if (AtEllipsis())
            Error("'...' is the Ellipsis literal, and PyMCU has no value for one. As a "
                  + "placeholder BODY it is accepted and means `pass`; in an expression -- "
                  + "assigned, passed, compared -- there is nothing for it to be.");

        // A `*rest` inside a `case [a, *rest]:` pattern: the pattern is read as an expression and
        // the star is where that stops. Say what it was, in the words the Python front end uses.
        if (casePatternDepth > 0 && Check(TokenType.Star))
            Error("a star pattern (`*rest`) in a sequence pattern is not supported: "
                  + "match the elements by position, or take the tail with a slice");

        Error("Expected expression");
        return null!;
    }
}