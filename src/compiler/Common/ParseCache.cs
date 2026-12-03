// SPDX-License-Identifier: MIT
using PyMCU.Frontend;

namespace PyMCU.Common;

/// <summary>
/// What reading a source text yields, kept across the runs of one compilation (see
/// WidthSeeds). Every run rebuilds the trees from the start, because the phases rewrite them
/// as they go, but the text the trees come from does not change between runs: the tokens of a
/// file, or the JSON the Python reader's translator printed for it, are the same every time.
/// Only the part that cannot be shared is redone -- the parse into a fresh tree.
/// </summary>
public class ParseCache
{
    private readonly Dictionary<string, IReadOnlyList<Token>> tokens = new();
    private readonly Dictionary<string, string> translated = new();

    /// The tokens of <paramref name="source"/>. A source that does not lex throws every time.
    public IReadOnlyList<Token> Tokenize(string source)
    {
        if (!tokens.TryGetValue(source, out var t))
            tokens[source] = t = new Lexer(source).Tokenize();
        return t;
    }

    /// What the translator printed for <paramref name="key"/>, running it only the first time.
    public string Translate(string key, Func<string> run)
    {
        if (!translated.TryGetValue(key, out var json))
            translated[key] = json = run();
        return json;
    }
}
