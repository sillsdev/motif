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
        if (report.Delta is { } delta) return RenderDelta(report, delta);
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

    // One line per number any Apply row holds or lacks; a change that was not computed says why.
    private static string RenderDelta(GrammarProgressResponse report, GrammarProgressDelta delta)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"Change of {report.Project} over {delta.Applies} Applies ({report.Schema})\n");
        if (delta.Undos > 0)
            text.Append(CultureInfo.InvariantCulture, $"{delta.Undos} undo(s) in the same span: undone Applies are left out.\n");
        if (delta.Applies == 0) text.Append("No Apply is recorded from there on.\n");
        static string FormatValue(double? value, int? stopped, bool legacy = false) => value is not { } held
            ? "not measured"
            : held.ToString("0.######", CultureInfo.InvariantCulture)
                + (stopped is > 0 ? $" ({stopped} stopped)" : "")
                + (legacy ? " [older record, stopped words may be left out]" : "");
        foreach (var number in delta.Numbers.Where(number => delta.Applies > 0))
        {
            var legacy = number.LegacyShareExcludesStopped == true;
            // One held row that is also the newest is a value, not a move.
            text.Append(number.Name).Append(": ").Append(number.Applies == 0 ? "not measured"
                : number is { Applies: 1, Last: not null } ? FormatValue(number.Last, number.LastStoppedAtLimit, legacy)
                : $"{FormatValue(number.First, number.FirstStoppedAtLimit)} -> {FormatValue(number.Last, number.LastStoppedAtLimit)}");
            if (number.Applies >= 2 && legacy &&
                number.Reason?.Contains("older row", StringComparison.OrdinalIgnoreCase) != true)
                text.Append(" [older record, stopped words may be left out]");
            if (number.Change is { } change)
                text.Append(CultureInfo.InvariantCulture, $" ({change.ToString("+0.######;-0.######;0", CultureInfo.InvariantCulture)})");
            if (number.Comparability is { } comparability)
                text.Append(CultureInfo.InvariantCulture, $"  {comparability}: {number.Reason}");
            else if (number.Reason is { } why) text.Append("  ").Append(why);
            foreach (var (reason, count) in number.Missing ?? new Dictionary<string, int>())
                text.Append(CultureInfo.InvariantCulture, $"  missing {count}: {reason}");
            text.Append('\n');
        }
        if (report.Out is { } written)
            text.Append(CultureInfo.InvariantCulture, $"\nWrote {written.Rows} numbers to {written.Path} ({written.Sha256}).\n");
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

    internal static string RenderStructureDebt(GrammarStructureDebtResponse report)
    {
        var counts = report.Counts;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"Structure debt of {report.Project} ({report.Schema}): {counts.Entries:N0} entries, {counts.DistinctGlosses:N0} distinct glosses ({counts.EntriesPerGloss:0.###} entries/gloss), {counts.SharedGlosses:N0} shared glosses, {counts.OneMemberInflectionClasses:N0} one-member inflection classes, {counts.ClasslessEntries:N0} classless entries in class-restricted categories\n");
        if (report.SharedGlosses.Count > 0)
        {
            text.Append("\nShared glosses:\n");
            foreach (var item in report.SharedGlosses)
            {
                var members = string.Join(", ", item.Entries.Select(entry => $"{entry.Headword} ({entry.EntryId})"));
                var omitted = item.EntriesNotShown is { } left ? $" (+{left:N0} not shown)" : "";
                text.Append(CultureInfo.InvariantCulture, $"  '{item.Gloss}' ({item.EntryCount:N0} entries): {members}{omitted}\n");
            }
        }
        if (report.OneMemberClasses.Count > 0)
        {
            text.Append("\nOne-member inflection classes:\n");
            foreach (var item in report.OneMemberClasses)
                text.Append(CultureInfo.InvariantCulture,
                    $"  {item.ClassName} ({item.ClassId}) [{item.Category}]: {item.Headword} ({item.EntryId})\n");
        }
        if (report.ClasslessEntries.Count > 0)
        {
            text.Append("\nClassless entries in class-restricted categories:\n");
            foreach (var item in report.ClasslessEntries)
                text.Append(CultureInfo.InvariantCulture,
                    $"  {item.Headword} ({item.EntryId}) [{item.Category}]: {item.RestrictedAffixes:N0} restricted affixes\n");
        }
        if (report.Out is { } written)
            text.Append(CultureInfo.InvariantCulture, $"\nWrote {written.Rows} items to {written.Path} ({written.Sha256}).\n");
        var shown = report.SharedGlosses.Count + report.OneMemberClasses.Count + report.ClasslessEntries.Count;
        if (report.ItemsTotal is { } total && report.NextCursor is not null)
            text.Append(CultureInfo.InvariantCulture, $"\nShowing {shown} of {total} items. Next: {report.NextStep}\n");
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
