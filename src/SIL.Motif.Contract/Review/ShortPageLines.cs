using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Diagnostics;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Contract.Review;

/// <summary>Shared plain-words formatting and one-screen line capping for Trial and check summaries.</summary>
public static class ShortPageLines
{
    /// <summary>Maximum number of lines allowed on a one-screen summary page.</summary>
    public const int MostLines = 25;

    /// <summary>Formats an integer using invariant digits without group separators.</summary>
    public static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>Formats a word count with singular or plural noun.</summary>
    public static string Words(long words) => words == 1 ? "1 word" : Number(words) + " words";

    /// <summary>Formats running-word uses, stating missing counts as <c>uses unknown</c>.</summary>
    public static string Used(long? uses) => uses switch
    {
        null => "uses unknown",
        1 => "1 use",
        { } count => Number(count) + " uses",
    };

    /// <summary>Composes text to NFC and truncates by Unicode text elements when requested.</summary>
    public static string Cut(string text, int letters)
    {
        var composed = text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);
        if (letters == int.MaxValue) return composed;
        var elements = new StringInfo(composed);
        return elements.LengthInTextElements <= letters ? composed : elements.SubstringByTextElements(0, letters) + "...";
    }

    /// <summary>Caps change lines to fit within <see cref="MostLines"/>, folding overflow onto the last line.</summary>
    public static IReadOnlyList<string> OneScreen(IReadOnlyList<string> lines, int linesAlreadyTaken)
    {
        var room = Math.Max(1, MostLines - linesAlreadyTaken);
        if (lines.Count <= room) return lines;
        static string Short(string line)
        {
            var paren = line.IndexOf(").", StringComparison.Ordinal);
            if (paren >= 0) return line[..(paren + 1)];
            var sentenceEnd = line.IndexOf(". ", StringComparison.Ordinal);
            if (sentenceEnd >= 0) return line[..sentenceEnd];
            return line.EndsWith('.') ? line[..^1] : line;
        }
        var rest = lines.Skip(room - 1).Select(Short);
        return [.. lines.Take(room - 1), string.Join("; ", rest) + "."];
    }

    /// <summary>Builds informational approved-analysis match lines, keeping person and agent separate.</summary>
    public static IReadOnlyList<string> ApprovedMatchLines(ApprovedAnalysisSummary? summary, bool includeTopMismatches = true)
    {
        if (summary is null) return [];
        var lines = new List<string>(3);
        if (summary.Person is { TotalWords: > 0 } person)
            lines.Add(FormatAuthorityLine("person", person));
        if (summary.Agent is { TotalWords: > 0 } agent)
            lines.Add(FormatAuthorityLine("agent", agent));
        if (includeTopMismatches)
        {
            if (summary.Person is { MismatchedAfterWords: > 0, TopMismatches.Count: > 0 } personMismatches)
            {
                var top = string.Join(", ", personMismatches.TopMismatches.Take(3)
                    .Select(item => $"\"{Cut(item.Word, 24)}\" ({Used(item.Uses)})"));
                lines.Add($"Not as approved (top): {top}.");
            }
            else if (summary.Agent is { MismatchedAfterWords: > 0, TopMismatches.Count: > 0 } agentMismatches)
            {
                var top = string.Join(", ", agentMismatches.TopMismatches.Take(3)
                    .Select(item => $"\"{Cut(item.Word, 24)}\" ({Used(item.Uses)})"));
                lines.Add($"Not as approved (agent, top): {top}.");
            }
        }
        return lines;
    }

    private static string FormatAuthorityLine(string label, ApprovedAuthorityTotals totals)
    {
        var beforeMean = totals.BeforeMeanReadings is { } bm ? bm.ToString("0.00", CultureInfo.InvariantCulture) : "n/a";
        var afterMean = totals.AfterMeanReadings is { } am ? am.ToString("0.00", CultureInfo.InvariantCulture) : "n/a";
        return $"Approved ({label}): exact {Number(totals.BeforeExactMatched)}/{Number(totals.TotalWords)} -> " +
            $"{Number(totals.AfterExactMatched)}/{Number(totals.TotalWords)} " +
            $"(root {Number(totals.BeforeRootMatched)}/{Number(totals.TotalWords)} -> " +
            $"{Number(totals.AfterRootMatched)}/{Number(totals.TotalWords)}); " +
            $"{beforeMean} -> {afterMean} readings/word.";
    }

    /// <summary>Builds the advisory surface-echo gloss line for <c>grammar check</c> and <c>grammar progress</c>.</summary>
    public static string SurfaceEchoGrammarLine(SurfaceEchoSummary summary)
    {
        var excluded = summary.ExcludedCapitalizedStems > 0
            ? $" ({summary.ExcludedCapitalizedStems:N0} capitalized names excluded)"
            : string.Empty;
        var running = !summary.ReadingsAvailable || summary.EchoRunningWords is null || summary.TotalRunningWords is null
            ? "running words unknown (no saved readings)."
            : $"{summary.EchoRunningWords:N0} of {summary.TotalRunningWords:N0} running words have a reading with one.";
        return $"Surface-echo glosses (advisory): {summary.StemEchoSenses:N0} stem + {summary.AffixEchoSenses:N0} affix sense(s){excluded}; {running}";
    }

    /// <summary>Builds the informational newly-read echoing-word line for <c>check</c> and Trial pages, or null when zero.</summary>
    public static string? SurfaceEchoLine(SurfaceEchoSummary? summary)
    {
        if (summary?.NewlyReadEchoWords is not { } count || count <= 0)
            return null;
        return $"Surface-echo glosses (info): {Number(count)} newly read word(s) ({Used(summary.NewlyReadEchoUses)}) have a reading with an echoing gloss.";
    }

    /// <summary>Builds the informational <c>invalid_shape</c> summary line, or null when clean.</summary>
    public static string? UnsegmentableLine(UnsegmentableAuditSummary? summary)
    {
        if (summary is null || (summary.BeforeWordTypes == 0 && summary.AfterWordTypes == 0))
            return null;
        var topCauses = summary.Causes.Count == 0
            ? string.Empty
            : ": " + string.Join(", ", summary.Causes.Take(3).Select(c => $"\"{c.Label}\" ({Number(c.WordTypes)})"));
        return $"Unsegmentable (invalid_shape, info): {Number(summary.AfterWordTypes)} word(s) after " +
            $"({Number(summary.BeforeWordTypes)} before; {Used(summary.AfterUses)}){topCauses}.";
    }
}
