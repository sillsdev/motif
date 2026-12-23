using System.Globalization;
using System.Text.RegularExpressions;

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

    /// <summary>The setting's text, such as <c>5</c> or <c>10 or 1%</c>.</summary>
    public override string ToString() => Percent is { } percent
        ? string.Create(CultureInfo.InvariantCulture, $"{Count} or {percent}%")
        : Count.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The checks of the Parsimony summary and the limit each one starts with.</summary>
public static partial class ParsimonyWarningLimits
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

    /// <summary>Reads one <c>[parsimony] limits</c> entry, such as <c>P-env-duplicate=3</c> or <c>P-statement-unused=5 or 20%</c>.</summary>
    public static bool TryParse(string text, out string measureId, out ParsimonyWarningLimit limit)
    {
        ArgumentNullException.ThrowIfNull(text);
        measureId = string.Empty;
        limit = new(0);
        var match = Setting().Match(text);
        if (!match.Success || !Defaults.ContainsKey(match.Groups["id"].Value) ||
            !long.TryParse(match.Groups["count"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            return false;
        int? percent = null;
        if (match.Groups["percent"].Success)
        {
            if (!int.TryParse(match.Groups["percent"].Value, NumberStyles.None, CultureInfo.InvariantCulture,
                    out var value) || value > 100) return false;
            percent = value;
        }
        measureId = match.Groups["id"].Value;
        limit = new(count, percent);
        return true;
    }

    [GeneratedRegex(@"^\s*(?<id>[A-Za-z0-9-]+)\s*=\s*(?<count>[0-9]+)(?:\s+or\s+(?<percent>[0-9]+)%)?\s*$")]
    private static partial Regex Setting();
}
