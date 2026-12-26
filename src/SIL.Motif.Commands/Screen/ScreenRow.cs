namespace SIL.Motif.Commands.Screen;

/// <summary>The three answers a screen gives for a word type.</summary>
public static class ScreenOutcomes
{
    /// <summary>The grammar may parse the word; a parser can still find it has no reading.</summary>
    public const string Yes = "yes";

    /// <summary>The grammar cannot parse the word.</summary>
    public const string No = "no";

    /// <summary>The screen could not decide; the row says why.</summary>
    public const string Undecided = "undecided";

    /// <summary>Whether <paramref name="outcome"/> is one of the three.</summary>
    public static bool IsKnown(string? outcome) => outcome is Yes or No or Undecided;
}

/// <summary>The reasons the interim backend gives for an undecided word: the status its parse ended in.</summary>
public static class ScreenInterimReasons
{
    /// <summary>The parse stopped at the work limit, so readings may be missing.</summary>
    public const string Capped = "capped";

    /// <summary>The parse stopped at the word's memory limit, so readings may be missing.</summary>
    public const string MemoryCapped = "memory-capped";

    /// <summary>The parse stopped at the word timeout.</summary>
    public const string TimedOut = "timed-out";

    /// <summary>The parse hit both the work limit and the word timeout, so readings may be missing.</summary>
    public const string CappedAndTimedOut = "capped-and-timed-out";

    /// <summary>The grammar's characters cannot segment the word.</summary>
    public const string Unsegmentable = "unsegmentable";

    /// <summary>The batch wrote no answer for the word.</summary>
    public const string Failed = "failed";
}

/// <summary>One word type's screen result.</summary>
/// <param name="Index">The 0-based position of the word in the screened word list.</param>
/// <param name="Word">The word as screened.</param>
/// <param name="Outcome">One of <see cref="ScreenOutcomes"/>.</param>
/// <param name="Reason">The reason code, for an undecided word only.</param>
public sealed record ScreenRow(int Index, string Word, string Outcome, string? Reason);
