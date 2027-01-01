using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Cli.Rendering;

/// <summary>Shared terminal formatting helpers used by the CLI domain text renderers.</summary>
internal static class CliTextFormatting
{
    internal const int TextListLimit = 10;

    internal const int KindRowLimit = 20;

    // The parser's mark, worded so it says nothing about whether the split is right.
    internal const string SplitsListedEntry = "Splits a listed entry into its parts.";

    internal static void AppendTextListOverflow(StringBuilder text, int total, int shown)
    {
        if (total > shown) text.AppendLine($"  and {total - shown:N0} more; use --json for all");
    }

    internal static void RenderLimitedValues<T>(StringBuilder text, string label, IReadOnlyList<T> values,
        Func<T, string> format)
    {
        text.AppendLine(label + ": " + (values.Count == 0 ? "none" : string.Join(", ", values.Take(TextListLimit).Select(format))));
        AppendTextListOverflow(text, values.Count, TextListLimit);
    }

    internal static void AppendPageFooter(StringBuilder text, SIL.Motif.Contract.Responses.OutReceipt? written, string? nextCursor,
        string? nextStep, int shown, int total)
    {
        if (written is not null)
            text.AppendLine($"Wrote {written.Rows:N0} rows to {written.Path} ({written.Sha256}).");
        if (nextCursor is not null)
            text.AppendLine($"Showing {shown:N0} of {total:N0} rows. Next: {nextStep ?? "read with cursor " + nextCursor}");
    }

    internal static void AppendNextCursor(StringBuilder builder, string? cursor)
    {
        if (cursor is null) return;
        builder.Append("Next page: --cursor ");
        builder.AppendLine(cursor);
    }

    internal static string WithReceipt(string text, SIL.Motif.Contract.Responses.OutReceipt? written) => written is null ? text
        : text + (text.EndsWith('\n') ? "" : Environment.NewLine) + $"Wrote {written.Rows:N0} rows to {written.Path} ({written.Sha256}).{Environment.NewLine}";

    internal static string CountLabel(int? count, string singular, string plural) => count is { } value
        ? $"{value:N0} {(value == 1 ? singular : plural)}"
        : "unknown";

    internal static string CheckedInventory(int? lexemeCount, int? ruleCount) =>
        $"Checked {CountLabel(lexemeCount, "lexeme", "lexemes")} and {CountLabel(ruleCount, "rule", "rules")} (affix forms + compound rules + phonological rules)";

    internal static string FormatPercent(double? value) => value is { } percent
        ? percent.ToString("N0", CultureInfo.CurrentCulture) + "%"
        : "not recorded";

    internal static string ShortHash(string? value) => value is null ? "unknown" : value[..Math.Min(8, value.Length)] + "…";

    internal static void RenderEffectView(StringBuilder text, string label, EffectView effect)
    {
        text.AppendLine($"{label} {effect.Field} on {effect.CanonicalId}:");
        foreach (var change in effect.Changes.Take(TextListLimit))
            text.AppendLine($"      {change.Ws}: {change.Before ?? "(absent)"} → {change.After ?? "(absent)"}");
        AppendTextListOverflow(text, effect.Changes.Count, TextListLimit);
        RenderLimitedValues(text, "      operations", effect.OperationIds, id => id);
    }

    internal static string PopulationLine(WordPopulation population) =>
        $"{population.Name}, {population.Count:N0} word(s); source: {population.Source}";

    internal static string RenderLimitation(CompareLimitation item) => item.Code switch
    {
        CompareLimitation.ParserVersionDiffers => $"{item.Code} {item.Count} (PanGloss versions: {item.Detail ?? "unrecorded"})",
        CompareLimitation.TrialStale => $"{item.Code} {item.Count} (the Proposal changed after its Trial)",
        CompareLimitation.TrialSuperseded => $"{item.Code} {item.Count} (a newer Trial exists or the Proposal was superseded)",
        CompareLimitation.ApprovedUncounted => $"{item.Code} {item.Count} (approved analyses with no Reading identity or on words no Trial measured)",
        _ => item.Code + " " + item.Count,
    };
}
