namespace SIL.Motif.Contract.Query;

/// <summary>One corpus word type: its spelling, parse state and how often it occurs.</summary>
/// <param name="Form">The spelling as the Text writes it.</param>
/// <param name="ParseState">approved, parsed or unparsed.</param>
/// <param name="Tokens">The occurrences in the Texts.</param>
public sealed record CorpusWord(string Form, string ParseState, int Tokens);

/// <summary>The parse-state strings shared by corpus word readers and ledgers.</summary>
public static class CorpusParseStates
{
    /// <summary>A parse a human approved.</summary>
    public const string Approved = "approved";

    /// <summary>A parse exists and none is approved.</summary>
    public const string Parsed = "parsed";

    /// <summary>No parse exists.</summary>
    public const string Unparsed = "unparsed";
}
