using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Composers;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Warns when a Proposal creates lexical entries from a licensed source and writes no Attribution tag for them, so an
/// import does not go live without the notice its licence requires. A source is licensed when the create operation's
/// citation source reads as an Attribution tag, <c>source@revision licence</c>, and its licence is not CC0 or public
/// domain (for example <c>CC0</c>, <c>CC0-1.0</c>, <c>Public Domain</c>, <c>PD</c>, <c>PDM</c>, or <c>Unlicense</c>).
/// An entry is tagged when the Proposal writes a tag for that source and revision into its Bibliography. It reads only
/// the operations, so finalize, which opens no project, says the same as a Dry Run. A warning stops nothing.
/// </summary>
public static class UnattributedImportWarnings
{
    private const int Examples = 5;

    private static readonly HashSet<string> AttributionFreeLicences = new(StringComparer.OrdinalIgnoreCase)
    {
        "CC0",
        "CC0 1.0",
        "CC0 1.0 Universal",
        "Public Domain",
        "Public Domain Dedication",
        "Public Domain Mark",
        "Public Domain Mark 1.0",
        "PD",
        "PDM",
        "PDM 1.0",
        "Unlicense",
        "The Unlicense",
    };

    /// <summary>The warning for <paramref name="operations"/>, or null when every such entry is tagged.</summary>
    public static string? Read(IReadOnlyList<OperationEnvelope> operations) => Find(operations)?.Warning;

    internal static void Append(IReadOnlyList<OperationEnvelope> operations, List<ExpectedEffect> effects)
    {
        if (Find(operations) is not { } found) return;
        effects.Add(new(found.First, ExpectedEffect.WarningField, new Dictionary<string, string>(),
            new Dictionary<string, string> { ["warning"] = found.Warning },
            JsonSerializer.SerializeToElement(new { warning = found.Warning, entries = found.Count, tags = found.Tags })));
    }

    private sealed record Finding(CanonicalId First, int Count, string[] Tags, string Warning);

    private static bool RequiresAttribution(string licence) =>
        !AttributionFreeLicences.Contains(NormalizeLicence(licence));

    private static string NormalizeLicence(string licence)
    {
        var buffer = new StringBuilder(licence.Length);
        var pendingSpace = false;
        foreach (var ch in licence.Trim())
        {
            if (char.IsWhiteSpace(ch) || ch is '-' or '_')
            {
                pendingSpace = buffer.Length > 0;
                continue;
            }
            if (pendingSpace)
            {
                buffer.Append(' ');
                pendingSpace = false;
            }
            buffer.Append(ch);
        }
        return buffer.ToString();
    }

    private static Finding? Find(IReadOnlyList<OperationEnvelope> operations)
    {
        var imported = new List<(CanonicalId Entry, AttributionTag Tag)>();
        foreach (var operation in operations)
            if (operation.Kind == LexDbEntriesOperationKinds.Create && operation.EntityId is { } entry &&
                OperationCitation.FromProvenance(operation.Provenance) is { } citation &&
                AttributionTag.TryParse(citation.Source.Normalize(NormalizationForm.FormD), out var tag) &&
                RequiresAttribution(tag.Licence))
                imported.Add((entry, tag));
        if (imported.Count == 0) return null;

        var written = new HashSet<(Guid Entry, string Source)>();
        foreach (var operation in operations)
        {
            if (operation.Kind is not (AttributionOperationKinds.AppendToBibliography or
                    AttributionOperationKinds.ReplaceInBibliography or
                    LexEntryBibliographyOperationKinds.SetBibliography) ||
                operation.Target is not { } target || operation.After is not { } after) continue;
            var property = operation.Kind == AttributionOperationKinds.ReplaceInBibliography ? "newText" : "text";
            if (!after.TryGetProperty(property, out var text) || text.ValueKind != JsonValueKind.String) continue;
            foreach (var part in text.GetString()!.Split([';', '\n', '\u2028']))
                if (AttributionTag.TryParse(part.Trim().Normalize(NormalizationForm.FormD), out var found))
                    written.Add((target.ToGuid(), found.Key));
        }

        var untagged = imported.Where(item => !written.Contains((item.Entry.ToGuid(), item.Tag.Key))).ToList();
        if (untagged.Count == 0) return null;
        var tags = untagged.GroupBy(item => item.Tag.Text, StringComparer.Ordinal)
            .Select(group => $"{group.Key}: {group.Count()}").ToArray();
        var warning = $"{untagged.Count} new entr{(untagged.Count == 1 ? "y cites" : "ies cite")} a source with a licence " +
            "and no Attribution tag for it is written (" + string.Join("; ", tags.Take(Examples)) +
            (tags.Length > Examples ? $"; and {tags.Length - Examples} more sources" : "") +
            "). Unless these entries need no tag, run compose-set-entry-attribution; on a finalized Proposal, reopen it first.";
        return new(untagged[0].Entry, untagged.Count, tags, warning);
    }
}
