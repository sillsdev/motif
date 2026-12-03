namespace SIL.Motif.Projection.Grammar;

/// <summary>How a natural class is spelled in a <c>phon</c> pattern.</summary>
public static class GrammarPatternToken
{
    /// <summary>The text of a class in a pattern: bare when the pattern parser reads it as one word, else in brackets.</summary>
    public static string Of(string text) =>
        text.Length > 0 && !text.Any(c => char.IsWhiteSpace(c) || c is '(' or ')' or '[' or ']' or '#' or '+' or '/' or '*') &&
        text != "_"
            ? text
            : "[" + text + "]";
}
