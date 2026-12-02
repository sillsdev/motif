using SIL.Motif.Contract.Ids;

namespace SIL.Motif.Runner.DryRun;

/// <summary>One Baseline parse reading: the ids of the forms (allomorphs) it used, in order.</summary>
/// <param name="Forms">The form ids of the reading's morphs.</param>
public sealed record BaselineParsedReading(IReadOnlyList<CanonicalId> Forms);

/// <summary>One word of the Baseline parse and its readings.</summary>
/// <param name="Word">The word.</param>
/// <param name="Readings">Its readings.</param>
public sealed record BaselineParsedWord(string Word, IReadOnlyList<BaselineParsedReading> Readings);

/// <summary>
/// What a Dry Run knows of the Baseline's own parse: the readings of each word and which forms they used, or why that is not
/// known. A check that needs it says so in the Dry Run when it is unavailable.
/// </summary>
public sealed class BaselineParseUse
{
    private BaselineParseUse(IReadOnlyList<BaselineParsedWord>? words, string? unavailable, int skipped)
    {
        Words = words;
        Unavailable = unavailable;
        Skipped = skipped;
    }

    /// <summary>How many measured words had no stored readings and so could not be checked.</summary>
    public int Skipped { get; }

    /// <summary>The parsed words; null when the Baseline's parse is unavailable.</summary>
    public IReadOnlyList<BaselineParsedWord>? Words { get; }

    /// <summary>Why the parse is unavailable; null when it is there.</summary>
    public string? Unavailable { get; }

    /// <summary>The parse of the Baseline's measured words.</summary>
    /// <param name="words">The words with readings.</param>
    /// <param name="skipped">Measured words left out for lack of stored readings.</param>
    public static BaselineParseUse Of(IReadOnlyList<BaselineParsedWord> words, int skipped = 0) => new(words, null, skipped);

    /// <summary>No parse to read, and the plain reason.</summary>
    public static BaselineParseUse None(string reason) => new(null, reason, 0);
}
