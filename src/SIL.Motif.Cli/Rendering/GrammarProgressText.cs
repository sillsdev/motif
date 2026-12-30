using System.Globalization;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Cli.Rendering;

/// <summary>The text of <c>grammar progress</c>: one block per measure with its headline, status and source.</summary>
internal static class GrammarProgressText
{
    internal static string Render(GrammarProgressResponse report)
    {
        if (report.Events is { } events) return RenderEvents(report, events);
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Grammar progress of {report.Project} ({report.Schema})\n");
        foreach (var measure in report.Measures)
        {
            text.Append(CultureInfo.InvariantCulture, $"\n{measure.Id}. {measure.Name} [{measure.Status}]");
            if (measure.AsOf.AgeSeconds is { } age) text.Append(CultureInfo.InvariantCulture, $" as of {measure.AsOf.Subject}, {Age(age)} old");
            text.Append('\n');
            if (measure.Value is { } value) text.Append("  ").Append(Headline(value)).Append('\n');
            if (measure.Reason is { } reason) text.Append("  ").Append(reason).Append('\n');
            text.Append("  Definition: ").Append(measure.Definition).Append('\n');
            text.Append("  Source: ").Append(measure.Source).Append('\n');
        }
        if (report.Out is { } written)
            text.Append(CultureInfo.InvariantCulture, $"\nWrote {written.Rows} measures to {written.Path} ({written.Sha256}).\n");
        if (report.MeasuresTotal is { } total && report.NextCursor is not null)
            text.Append(CultureInfo.InvariantCulture, $"\nShowing {report.Measures.Count} of {total} measures. Next: {report.NextStep}\n");
        return text.ToString().TrimEnd('\n');
    }

    // One line per event; the JSON holds every figure and why one is missing.
    private static string RenderEvents(GrammarProgressResponse report, IReadOnlyList<ProgressEvent> events)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Proposal events of {report.Project} ({report.Schema})\n");
        if (events.Count == 0) text.Append("No event is recorded from there on.\n");
        foreach (var row in events)
        {
            text.Append(CultureInfo.InvariantCulture, $"{row.Ts}  #{row.ProposalNumber} {row.Outcome} {row.ProposalId}");
            if (row.OperationCount is { } operations) text.Append(CultureInfo.InvariantCulture, $"  operations {operations}");
            if (row.TrialSecondsAtLeast is { } tried) text.Append(CultureInfo.InvariantCulture, $"  trials at least {tried:0.#} s");
            if (row.ApplySeconds is { } apply) text.Append(CultureInfo.InvariantCulture, $"  apply {apply:0.#} s");
            text.Append('\n');
        }
        if (report.Out is { } written)
            text.Append(CultureInfo.InvariantCulture, $"\nWrote {written.Rows} events to {written.Path} ({written.Sha256}).\n");
        if (report.NextCursor is not null)
            text.Append(CultureInfo.InvariantCulture,
                $"\nShowing {events.Count} of {report.EventsTotal} events. Next: {report.NextStep}\n");
        return text.ToString().TrimEnd('\n');
    }

    internal static string RenderDuplication(GrammarDuplicationResponse report)
    {
        var words = report.Words;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"Doubled words of {report.Project} ({report.Schema}): {words.Total:N0} doubled, {words.AccountedFor:N0} accounted for, {words.Unaccounted:N0} unaccounted; {words.PatternOnly:N0} pattern-only (information, not a warning); {words.Patterns:N0} applied patterns\n");
        if (report.Parse is { } parse) text.Append("  Reads the ").Append(parse).Append(".\n");
        if (words.Note is { } note) text.Append("  ").Append(note).Append('\n');
        foreach (var row in report.Patterns)
            text.Append(CultureInfo.InvariantCulture,
                $"\n{row.Name} [{row.Class}] {row.Id}: covers {row.Covers:N0}, excuses {row.Excuses:N0}, pattern-only {row.PatternOnly:N0}, one form but not the other {row.OneSided:N0}{(row.OneSidedShare is { } share ? $" ({share:P1})" : "")}");
        if (report.PatternsTotal is { } total && report.NextCursor is not null)
            text.Append(CultureInfo.InvariantCulture, $"\n\nShowing {report.Patterns.Count} of {total} patterns. Next: {report.NextStep}");
        return text.ToString().TrimEnd('\n');
    }

    private static string Age(long seconds) => seconds >= 86_400 ? $"{seconds / 86_400} days" : seconds >= 3_600 ? $"{seconds / 3_600} hours" : $"{seconds / 60} minutes";

    // The value's own statement when it has one, else its first few numbers.
    private static string Headline(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("statement", out var statement) && statement.GetString() is { } said)
        {
            var share = value.TryGetProperty("share", out var number) && number.ValueKind == JsonValueKind.Number ? $"{number.GetDouble():P1}: " : "";
            return share + said;
        }
        return value.GetRawText();
    }
}
