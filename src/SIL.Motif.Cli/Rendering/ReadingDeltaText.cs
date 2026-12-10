using System.Globalization;
using System.Text;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Cli.Rendering;

internal static class ReadingDeltaText
{
    internal static string Render(ReadingDelta delta)
    {
        var counts = delta.Counts;
        var text = new StringBuilder();
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"Reading delta of Trial {delta.JobId}: {counts.Measured} forms measured, {counts.ParsedBefore} parsed before."));
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"Lost {counts.Lost}, gained {counts.Gained}, changed {counts.Changed}, doubled {counts.Doubled}; " +
            $"{counts.RetiredReadings} Readings retired, {counts.AddedReadings} added, {counts.SenseChanged} changed in sense only; " +
            $"{counts.Unmeasured} unmeasured."));
        if (counts.SenseChanged > 0)
            text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{counts.SenseChanged} Readings differ only in sense resolution (a sense became ambiguous or resolved); " +
                $"each is one sense change, neither retired nor added, and needs no manifest row ({counts.ReadingChanges} Reading changes in all)."));
        if (counts.EntryMerged > 0)
            text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{counts.EntryMerged} Readings remapped by entry merge: they equal an added Reading once the ids the merge recorded (entry, absorbed MSA and allomorph) are renamed, so they are no change; the remapped file lists each."));
        if (counts.RejectedNegatives > 0)
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{counts.RejectedNegatives} known non-words stopped parsing."));
        if (delta.GainTargets is { Count: > 0 } gainTargets)
            text.AppendLine("gain targets (declared with --expect-gain): " + string.Join(", ", gainTargets.Select(row => row.Word + " (" + row.Status + ")")));
        foreach (var group in delta.Classes)
        {
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{group.Class}: {group.Total}"));
            if (delta.Groups is not null) continue;
            foreach (var row in group.Rows)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {row.Word} ({row.CaseKey}): {row.BeforeCount} before, {row.AfterCount} after, " +
                    $"{row.Retired.Sum(item => item.Count)} retired, {row.Added.Sum(item => item.Count)} added" +
                    $"{(row.SenseChanged > 0 ? $", {row.SenseChanged} sense changes" : "")}"));
            if (group.NextCursor is { } next)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  more; use --cursor {next}."));
        }
        if (delta.Groups is { } groups)
        {
            text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"By {groups.By}: {groups.Total} groups, most tokens first"));
            foreach (var group in groups.Rows)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {group.Key}{(group.Label is null ? "" : " " + group.Label)}: {group.Retired} retired, {group.Added} added, {group.SenseChanged} sense changes, " +
                    $"{group.Words} words, {group.Tokens} tokens; e.g. {string.Join(", ", group.SampleWords)}"));
            if (groups.NextCursor is { } nextGroups)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  more groups; use --cursor {nextGroups}."));
        }
        foreach (var manifest in delta.Manifests)
            text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"Wrote {manifest.Path}: {manifest.Rows} rows, {manifest.Readings} Readings" +
                $"{(manifest.Rows == 0 ? "" : "; " + string.Join(", ", manifest.ByMechanism.Where(item => item.Rows > 0).Select(item => $"{item.Mechanism} {item.Rows}")))}."));
        foreach (var manifest in delta.Manifests)
            foreach (var group in manifest.EntryMergeGroups)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  entry-merge ({manifest.Kind}) {group.Change}: {group.Rows} rows, {group.Readings} Readings, {group.Words} words"));
        if (delta.Manifests.Any(manifest => manifest.EntryMergeGroups.Count > 0))
            text.AppendLine("entry-merge rows: the merge left duplicate senses on one MSA; merge the duplicate senses next to resolve them.");
        if (delta.Expectations is { } gate)
        {
            text.AppendLine("Expectations: " + gate.State + (gate.Reason is null ? "" : " - " + gate.Reason));
            foreach (var row in gate.Patterns ?? [])
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  pattern {row.Name} ({row.PatternId}, section {row.Section}): {row.Words} doubled words accepted, {row.New} new (covered {row.Before} before)" +
                    $"{(row.Grew ? " GREW" : "")}" +
                    $"{(row.Words > 0 ? " [" + string.Join(", ", row.Sample) + (row.Words > row.Sample.Count ? ", ..." : "") + "]" : "")}" +
                    $"{(row.ContestedCount > 0 ? $"; {row.ContestedCount} contested and still flagged [{string.Join(", ", row.Contested)}{(row.ContestedCount > row.Contested.Count ? ", ..." : "")}]" : "")}"));
            foreach (var row in gate.Mismatches)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture,
                    $"  {row.Kind} {row.Word}: {row.Unexpected.Sum(item => item.Count)} unexpected, {row.Missing.Sum(item => item.Count)} missing"));
            if (gate.MismatchedWords > gate.Mismatches.Count)
                text.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  {gate.MismatchedWords - gate.Mismatches.Count} more mismatches in the JSON."));
        }
        if (delta.Receipt is { } receipt)
            text.AppendLine($"Wrote receipt {receipt.Path} (digest {receipt.ReceiptDigest}, gate code {receipt.GateCodeDigest}).");
        foreach (var limitation in delta.Limitations) text.AppendLine("Limitation: " + limitation);
        return text.ToString();
    }
}
