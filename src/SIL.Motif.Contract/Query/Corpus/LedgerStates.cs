namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>
/// The states a lane ledger records for a word type, written exactly so in its <c>state</c> column. This is the one
/// vocabulary: the coverage reader and the corpus word-list reader both take it from here.
/// </summary>
public static class LedgerStates
{
    /// <summary>The ledger states in documented order.</summary>
    public static IReadOnlyList<string> All { get; } = ["Expected", "Unverified", "Disposition", "Open", "Lost"];

    /// <summary>Whether text is a ledger state (exact case, as a ledger writes it).</summary>
    public static bool IsLedgerState(string text) => All.Contains(text, StringComparer.Ordinal);

    /// <summary>The parse states and ledger states a state column may hold, for refusals.</summary>
    public static string ValidList => "parse states " + string.Join(", ", CorpusParseStates.Approved, CorpusParseStates.Parsed, CorpusParseStates.Unparsed) +
        "; ledger states " + string.Join(", ", All);
}
