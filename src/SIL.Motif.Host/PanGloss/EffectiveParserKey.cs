using System.Security.Cryptography;
using System.Text;

namespace SIL.Motif.Host.PanGloss;

/// <summary>How a recorded parser key compares with the current effective parser key.</summary>
public enum ParserFreshnessKind
{
    /// <summary>The recorded key matches the current effective parser key.</summary>
    Match,

    /// <summary>The executable bytes match, and only the listed-stem refusal setting differs.</summary>
    SettingOnlyChanged,

    /// <summary>The executable bytes differ from the current parser.</summary>
    ParserChanged,

    /// <summary>Either the current or recorded parser key is missing.</summary>
    Unavailable,
}

/// <summary>Outcome of comparing one or more recorded parser keys against an <see cref="EffectiveParserKey"/>.</summary>
public sealed record ParserFreshness(
    ParserFreshnessKind Kind,
    string? Code,
    string? Reason)
{
    /// <summary>Whether the recorded parser key(s) match this effective parser key.</summary>
    public bool IsCurrent => Kind == ParserFreshnessKind.Match;
}

/// <summary>
/// Effective parser identity combining executable bytes with the project's effective listed-stem refusal bit, plus the
/// single freshness comparison policy shared across reads, Trials, and reuse checks.
/// </summary>
public sealed record EffectiveParserKey(string Value, string ExecutableDigest, bool RefusesListedStemGuesses)
{
    private const string ParserChangedCode = "parser-changed";
    private const string ParserUnavailableCode = "parser-unavailable";

    /// <summary>
    /// Computes the effective key from an already-read executable digest and effective refusal bit.
    /// Produces the raw digest when refusal is off and <c>sha256:</c> over <c>digest + "\n" + SettingName</c> when on.
    /// </summary>
    public static EffectiveParserKey FromDigest(string executableDigest, bool refusesListedStemGuesses)
    {
        ArgumentNullException.ThrowIfNull(executableDigest);
        var value = refusesListedStemGuesses
            ? "sha256:" + Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(executableDigest + "\n" + ListedStemGuesses.SettingName)))
            : executableDigest;
        return new EffectiveParserKey(value, executableDigest, refusesListedStemGuesses);
    }

    /// <summary>Reads the executable digest and applies the configured refusal bit only when the grammar guesses roots.</summary>
    public static EffectiveParserKey Resolve(
        string parserPath,
        bool configuredRefuseListedStemGuesses,
        bool grammarGuessesRoots)
    {
        ArgumentNullException.ThrowIfNull(parserPath);
        return FromDigest(
            BatchInvocationEvidence.DigestFile(parserPath),
            configuredRefuseListedStemGuesses && grammarGuessesRoots);
    }

    /// <summary>Resolves the effective key for a project path and parser executable using the held project setting.</summary>
    public static EffectiveParserKey ForProject(string fwDataPath, string parserPath)
    {
        ArgumentNullException.ThrowIfNull(fwDataPath);
        ArgumentNullException.ThrowIfNull(parserPath);
        return FromDigest(
            BatchInvocationEvidence.DigestFile(parserPath),
            ListedStemGuesses.RefusedFor(fwDataPath));
    }

    /// <summary>Whether two parser keys name one executable and differ only in the listed-stem refusal setting.</summary>
    public static bool OnlySettingDiffers(string? first, string? second) =>
        first is not null && second is not null &&
        (first == FromDigest(second, true).Value || second == FromDigest(first, true).Value);

    /// <summary>Whether <paramref name="recordedKey"/> names the same executable bytes under either refusal setting.</summary>
    public bool MatchesExecutable(string? recordedKey) =>
        recordedKey is not null &&
        (recordedKey == ExecutableDigest || recordedKey == FromDigest(ExecutableDigest, true).Value);

    /// <summary>Compares one recorded parser key against this effective key.</summary>
    public ParserFreshness Compare(string? recordedKey)
    {
        if (string.IsNullOrWhiteSpace(recordedKey))
            return new ParserFreshness(ParserFreshnessKind.Unavailable, ParserUnavailableCode, null);
        if (string.Equals(recordedKey, Value, StringComparison.Ordinal))
            return new ParserFreshness(ParserFreshnessKind.Match, null, null);
        if (OnlySettingDiffers(recordedKey, Value))
            return new ParserFreshness(
                ParserFreshnessKind.SettingOnlyChanged,
                ListedStemGuesses.ChangedCode,
                ListedStemGuesses.ChangedReason);
        return new ParserFreshness(ParserFreshnessKind.ParserChanged, ParserChangedCode, null);
    }

    /// <summary>
    /// Compares every non-empty checkpoint parser digest from a Trial against this effective key, exempting an after
    /// checkpoint that differs only by the refusal setting when the before checkpoint matches, refusal is active, and
    /// <paramref name="trialResultJson"/> records that the candidate turned <c>GuessRoots</c> off.
    /// </summary>
    public ParserFreshness CompareTrialCheckpoints(
        IReadOnlyList<(bool IsAfter, string? ParserDigest)> checkpoints,
        string? trialResultJson)
    {
        ArgumentNullException.ThrowIfNull(checkpoints);
        var hasDigest = false;
        var beforeMatches = checkpoints.Any(pin =>
            !pin.IsAfter &&
            !string.IsNullOrWhiteSpace(pin.ParserDigest) &&
            string.Equals(pin.ParserDigest, Value, StringComparison.Ordinal));
        var candidateGuessRootsOff = false;
        var candidateChecked = false;
        var sawSettingOnly = false;
        var sawParserChanged = false;

        foreach (var (isAfter, parserDigest) in checkpoints)
        {
            if (string.IsNullOrWhiteSpace(parserDigest)) continue;
            hasDigest = true;
            var freshness = Compare(parserDigest);
            if (freshness.IsCurrent) continue;
            if (freshness.Kind == ParserFreshnessKind.SettingOnlyChanged)
            {
                if (RefusesListedStemGuesses && isAfter && beforeMatches)
                {
                    if (!candidateChecked)
                    {
                        candidateGuessRootsOff = ListedStemGuesses.CandidateTurnedGuessRootsOff(trialResultJson);
                        candidateChecked = true;
                    }
                    if (candidateGuessRootsOff) continue;
                }
                sawSettingOnly = true;
            }
            else
            {
                sawParserChanged = true;
            }
        }

        if (!hasDigest)
            return new ParserFreshness(ParserFreshnessKind.Unavailable, ParserUnavailableCode, null);
        if (sawParserChanged)
            return new ParserFreshness(ParserFreshnessKind.ParserChanged, ParserChangedCode, null);
        if (sawSettingOnly)
            return new ParserFreshness(
                ParserFreshnessKind.SettingOnlyChanged,
                ListedStemGuesses.ChangedCode,
                ListedStemGuesses.ChangedReason);
        return new ParserFreshness(ParserFreshnessKind.Match, null, null);
    }
}
