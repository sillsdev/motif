namespace SIL.Motif.Worker.Corpus.Ledger;

internal enum AmbiguityClass { Ambiguous, Single, Unmeasured }

/// <summary>The parsed types of one group, by how many Readings the live parse gave each; every tally is types with their token weight.</summary>
internal readonly record struct AmbiguityTally(Tally Parsed, Tally Ambiguous, Tally Single, Tally Unmeasured)
{
    public AmbiguityTally Add(AmbiguityClass kind, long weight) => (this with { Parsed = Parsed.Add(weight) }) with
    {
        Ambiguous = kind == AmbiguityClass.Ambiguous ? Ambiguous.Add(weight) : Ambiguous,
        Single = kind == AmbiguityClass.Single ? Single.Add(weight) : Single,
        Unmeasured = kind == AmbiguityClass.Unmeasured ? Unmeasured.Add(weight) : Unmeasured,
    };
}

/// <summary>Ambiguity over every type the live parse analysed, and the part of it in each state the scoreboard splits by.</summary>
internal sealed record AmbiguityReport(AmbiguityTally All, AmbiguityTally Expected, AmbiguityTally Unverified, AmbiguityTally OtherStates)
{
    public static AmbiguityReport Empty { get; } = new(default, default, default, default);
}

internal enum GoldOutcome { Right, PartlyRight, WrongOnly, NotParsed, Unmeasured }

/// <summary>The gold set by outcome: every type the ledger names expected Readings for lands in exactly one tally.</summary>
internal readonly record struct GoldTally(Tally Total, Tally Right, Tally PartlyRight, Tally WrongOnly, Tally NotParsed, Tally Unmeasured)
{
    public GoldTally Add(GoldOutcome outcome, long weight) => (this with { Total = Total.Add(weight) }) with
    {
        Right = outcome == GoldOutcome.Right ? Right.Add(weight) : Right,
        PartlyRight = outcome == GoldOutcome.PartlyRight ? PartlyRight.Add(weight) : PartlyRight,
        WrongOnly = outcome == GoldOutcome.WrongOnly ? WrongOnly.Add(weight) : WrongOnly,
        NotParsed = outcome == GoldOutcome.NotParsed ? NotParsed.Add(weight) : NotParsed,
        Unmeasured = outcome == GoldOutcome.Unmeasured ? Unmeasured.Add(weight) : Unmeasured,
    };
}

/// <summary>
/// Ambiguity and gold accuracy of one type from its live check. Both read the check already made: no second parse. A type whose Readings
/// were not read, or whose search stopped, is unmeasured and kept apart from every count, never folded into single or wrong.
/// </summary>
internal static class LedgerAccuracy
{
    /// <summary>Null when the type did not parse; otherwise whether its parse gave two or more Readings, exactly one, or an unknown number.</summary>
    public static AmbiguityClass? Ambiguity(TypeCheck? check)
    {
        if (check is not { ProvedPresent: true }) return null;
        return check.DistinctReadings switch
        {
            >= 2 => AmbiguityClass.Ambiguous,
            1 when check.ReadingsComplete => AmbiguityClass.Single,
            _ => AmbiguityClass.Unmeasured,
        };
    }

    public static AmbiguityReport AddAmbiguity(AmbiguityReport report, ReportState? state, AmbiguityClass kind, long weight) => report with
    {
        All = report.All.Add(kind, weight),
        Expected = state == ReportState.Expected ? report.Expected.Add(kind, weight) : report.Expected,
        Unverified = state == ReportState.Unverified ? report.Unverified.Add(kind, weight) : report.Unverified,
        OtherStates = state is ReportState.Expected or ReportState.Unverified ? report.OtherStates : report.OtherStates.Add(kind, weight),
    };

    /// <summary>
    /// Null when the ledger names no expected Reading for the type. Right: every expected Reading was produced. Partly right: some were. Wrong only:
    /// the parse produced Readings and none was expected. Not parsed: a finished search found no analysis. Unmeasured: the Readings are unknown.
    /// Readings the parse produced beyond the expected ones are ambiguity, not an error here.
    /// </summary>
    public static GoldOutcome? Gold(JoinedType type, TypeCheck? check)
    {
        var expected = type.Row?.ExpectedReadings.Select(item => ReadingProjection.SenseFree(item.Canonical)).ToHashSet(StringComparer.Ordinal);
        if (expected is null or { Count: 0 }) return null;
        if (check is not { Completeness: CheckCompleteness.Complete, ProducedReadings: { } produced }) return GoldOutcome.Unmeasured;
        if (produced.Count == 0) return GoldOutcome.NotParsed;
        var made = produced.Select(ReadingProjection.SenseFree).ToHashSet(StringComparer.Ordinal);
        var found = expected.Count(made.Contains);
        return found == expected.Count ? GoldOutcome.Right : found > 0 ? GoldOutcome.PartlyRight : GoldOutcome.WrongOnly;
    }
}
