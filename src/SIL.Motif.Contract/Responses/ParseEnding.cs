namespace SIL.Motif.Contract.Responses;

/// <summary>
/// How one word's parse ended, read once from its stored outcome and the parser's evidence: finished, stopped at the
/// work, time or memory limit, or left without evidence to rely on. A word that returned readings before a limit
/// fired still counts as stopped.
/// </summary>
public readonly record struct ParseEnding
{
    /// <summary>The <see cref="StoppedBy"/> name of the deterministic analysis-attempt or search-work cap.</summary>
    public const string Work = "work-limit";

    /// <summary>The <see cref="StoppedBy"/> name of the parser's memory limit for the word.</summary>
    public const string Memory = "memory-limit";

    /// <summary>The <see cref="StoppedBy"/> name of the per-word wall-clock safety net; it depends on this computer's speed.</summary>
    public const string Time = "time-safety-net";

    /// <summary>The <see cref="StoppedBy"/> name for the work limit and the time safety net both firing inside one search.</summary>
    public const string Both = "both";

    /// <summary>
    /// The <see cref="StoppedBy"/> name of the parser's fixed depth for a compound's affixed member. No limit changes it.
    /// </summary>
    public const string Depth = "compound-depth";

    /// <summary>How a sentence names <see cref="Depth"/>.</summary>
    public const string DepthCause = "the parser's compound depth";

    /// <summary>Leading sentence shared by every compound-depth remedy.</summary>
    public const string DepthWayOutPrefix = "No limit changes a stop at the compound depth:";

    /// <summary>What can help a word stopped at <see cref="Depth"/>, which a larger limit cannot.</summary>
    public const string DepthWayOut = DepthWayOutPrefix +
        " turn off deriving before compounding or inflecting before compounding, or narrow the compounding rule" +
        " (either changes the grammar for all words), or declare an intended stop with --expect-capped.";

    /// <summary>Tailored compound-depth advice naming only the active before-compounding option(s) when known.</summary>
    public static string DepthWayOutFor(bool deriveOn, bool inflectOn, bool offerExpectCapped = true)
    {
        var turnOff = (deriveOn, inflectOn) switch
        {
            (true, false) => "turn off deriving before compounding",
            (false, true) => "turn off inflecting before compounding",
            _ => "turn off deriving before compounding or inflecting before compounding",
        };
        var tail = offerExpectCapped ? ", or declare an intended stop with --expect-capped." : ".";
        return $"{DepthWayOutPrefix} {turnOff}, or narrow the compounding rule (either changes the grammar for all words){tail}";
    }

    private ParseEnding(bool hitMemory, bool hitWork, bool hitTime, bool hasCompleteEvidence, bool hitDepth = false)
    {
        HitDepthLimit = hitDepth;
        HitMemoryLimit = hitMemory;
        HitWorkLimit = hitWork;
        HitTimeLimit = hitTime;
        HasCompleteEvidence = hasCompleteEvidence;
    }

    /// <summary>Whether the parser reached its memory limit for the word.</summary>
    public bool HitMemoryLimit { get; }

    /// <summary>Whether the work limit stopped the search; false for a memory stop, which the parser also reports as capped.</summary>
    public bool HitWorkLimit { get; }

    /// <summary>Whether the time safety net stopped the search.</summary>
    public bool HitTimeLimit { get; }

    /// <summary>
    /// Whether the search stopped at the compound depth. <see cref="HitWorkLimit"/> is then true too, as the parser
    /// reports the word capped, so every count and gate treats it as a capped word.
    /// </summary>
    public bool HitDepthLimit { get; }

    /// <summary>
    /// Whether the search finished and left evidence to rely on: analysed or not, with a readable shape and nothing
    /// the parser reported unavailable. An invalid or unevidenced word is not. The evidence's Refusal is not read.
    /// </summary>
    public bool HasCompleteEvidence { get; }

    /// <summary>Whether any limit stopped the search.</summary>
    /// <remarks>False does not mean the evidence is usable; <see cref="HasCompleteEvidence"/> answers that.</remarks>
    public bool Stopped => HitMemoryLimit || HitWorkLimit || HitTimeLimit;

    /// <summary>The limit that stopped the search, as written into Assess and Trial JSON, or null when none did.</summary>
    public string? StoppedBy => HitMemoryLimit ? Memory
        : HitDepthLimit ? Depth
        : HitWorkLimit && HitTimeLimit ? Both : HitWorkLimit ? Work : HitTimeLimit ? Time : null;

    /// <summary>Reads how a word's parse ended.</summary>
    /// <param name="outcome">The word's stored outcome, such as <c>capped</c> or <c>analysed</c>.</param>
    /// <param name="evidence">The parser's evidence for the word, when it returned any.</param>
    public static ParseEnding Of(string outcome, ParseWordEvidence? evidence)
    {
        var limits = Of(outcome, timedOut: evidence?.TimedOut == true, capped: evidence?.Capped == true);
        var complete = !limits.Stopped && outcome is "analysed" or "no-analysis" &&
            evidence is { InvalidShape: false, Unavailable.Count: 0 };
        return new(limits.HitMemoryLimit, limits.HitWorkLimit, limits.HitTimeLimit, complete,
            !limits.HitMemoryLimit && evidence?.DepthCapped == true);
    }

    /// <summary>
    /// Reads the limits from a stored outcome and the two evidence flags alone, for a row read without its evidence;
    /// <see cref="HasCompleteEvidence"/> is false.
    /// </summary>
    public static ParseEnding Of(string outcome, bool timedOut, bool capped)
    {
        var memory = outcome == "memory-capped";
        return new(memory, !memory && (capped || outcome == "capped"), timedOut || outcome == "timed-out", false);
    }
}
