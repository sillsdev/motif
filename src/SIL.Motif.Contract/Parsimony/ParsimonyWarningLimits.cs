namespace SIL.Motif.Contract.Parsimony;

/// <summary>
/// How many findings a check may have before the summary warns: more than <paramref name="Count"/>, or more than
/// <paramref name="Percent"/> per cent of what the check looked at, whichever is larger. It only warns, and it is
/// never a measure's Threshold, which is part of the digest a ruling is matched by.
/// </summary>
public sealed record ParsimonyWarningLimit(long Count, int? Percent = null)
{
    /// <summary>The number of findings allowed for a check that looked at <paramref name="checkedItems"/> items.</summary>
    public long For(long? checkedItems) =>
        Percent is { } percent && checkedItems is { } items ? Math.Max(Count, items * percent / 100) : Count;
}

/// <summary>The checks of the Parsimony summary and the limit each one starts with.</summary>
public static class ParsimonyWarningLimits
{
    /// <summary>Each summary check's measure id and starting limit; the keys are the checks a summary runs.</summary>
    public static IReadOnlyDictionary<string, ParsimonyWarningLimit> Defaults { get; } =
        new SortedDictionary<string, ParsimonyWarningLimit>(StringComparer.Ordinal)
        {
            ["P-adhoc-duplicate"] = new(0),
            ["P-allo-duplicate-form"] = new(10, 1),
            ["P-allo-repeated-form"] = new(5),
            ["P-entry-duplicate"] = new(10, 1),
            ["P-gloss-echoes-form"] = new(10, 1),
            ["P-msa-no-category"] = new(10, 1),
            ["P-statement-unused"] = new(5, 20),
            ["P-env-duplicate"] = new(3),
            ["P-env-literal-host"] = new(10, 10),
            ["P-feature-few-carriers"] = new(5),
            ["P-tag-polarity-majority"] = new(3),
            ["P-variant-same-shape"] = new(0),
            ["P-lexeme-near-duplicate"] = new(10, 1),
            ["R-allo-unconditioned"] = new(3, 5),
            ["P-allo-alternation-family"] = new(10, 5),
        };
}
