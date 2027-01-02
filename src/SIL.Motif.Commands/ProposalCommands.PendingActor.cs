using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    // Stating a pending edit again keeps it; any other drop, restore or added move undoes it.
    private static Refusal? OverwriteRefusal(ProjectLocator project, string draftName, DraftDocument draft,
        IReadOnlyList<JsonElement> earlierProvenance, IReadOnlySet<string> replaced, IReadOnlyList<ComposeStep> steps,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added, IReadOnlyList<ComposedRelatedObject>? Related)> composed)
    {
        var added = composed.SelectMany(result => result.Added).Select(ToDraftOperation).ToArray();
        var restated = added.Select(WhatItWrites).ToHashSet(StringComparer.Ordinal);
        var dropped = draft.Operations
            .Where(operation => replaced.Contains(operation.OperationId) && !restated.Contains(WhatItWrites(operation)))
            .Concat(ReorderedMoves(draft, replaced, added))
            .Distinct();
        var (persons, unknown) = PendingActorCheck.NotAgentStaged(earlierProvenance, dropped);
        var restored = steps.Zip(composed).Where(pair => RestoresRemovedMember(earlierProvenance, pair.First, pair.Second.Input))
            .Select(pair => pair.Second.Input.GetProperty("target").GetString()!);
        persons = [.. persons, .. restored];
        if (persons.Length + unknown.Length == 0) return null;
        if (PendingActorCheck.ReadSetting(project, out var mayRemoveUnknown) is { } invalid) return invalid;
        return new Refusal(RefusalCodes.AgentHumanOnly, FailureReason.Refused,
            PendingActorCheck.OverwriteMessage(persons, unknown, mayRemoveUnknown), Fact(("draftName", draftName)));
    }

    // Every field counts unless named here, so a field added later is compared.
    private static string WhatItWrites(DraftOperation operation)
    {
        var fields = JsonSerializer.SerializeToNode(operation)!.AsObject();
        // Minted again by every compose.
        fields.Remove(nameof(DraftOperation.OperationId));
        // Holds those minted ids.
        fields.Remove(nameof(DraftOperation.DependsOn));
        // Pending-list bookkeeping, added when staged.
        fields.Remove(nameof(DraftOperation.Extensions));
        // Who cited what, not what is written.
        fields.Remove(nameof(DraftOperation.Provenance));
        return CanonicalOrRaw(JsonSerializer.SerializeToElement(fields));
    }

    // Moves of one sequence make one order: another move, or one fewer, changes what each pending move meant.
    private static IEnumerable<DraftOperation> ReorderedMoves(
        DraftDocument draft, IReadOnlySet<string> replaced, IReadOnlyList<DraftOperation> added)
    {
        static bool Moves(DraftOperation operation) =>
            operation.Kind[(operation.Kind.LastIndexOf('/') + 1)..].StartsWith("move", StringComparison.Ordinal);
        static (string, string?) Sequence(DraftOperation operation) => (operation.Kind, operation.Target);
        var requested = added.Where(Moves).ToLookup(Sequence, WhatItWrites);
        foreach (var pending in draft.Operations.Where(Moves).GroupBy(Sequence))
        {
            var touched = requested.Contains(pending.Key) ||
                pending.Any(operation => replaced.Contains(operation.OperationId));
            if (touched && !requested[pending.Key].ToHashSet(StringComparer.Ordinal).SetEquals(pending.Select(WhatItWrites)))
                foreach (var operation in pending) yield return operation;
        }
    }

    // A natural class this Draft creates loses a member by dropping its pending write, so only the record says so.
    private static bool RestoresRemovedMember(
        IReadOnlyList<JsonElement> provenance, ComposeStep step, JsonElement input)
    {
        if (step.Verb != "compose-edit-natural-class" || input.ValueKind != JsonValueKind.Object) return false;
        static HashSet<string> Members(JsonElement from, string name) =>
            from.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(item => item.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : [];
        var added = Members(input, "members");
        added.ExceptWith(Members(input, "expectedMembers"));
        return provenance.Any(entry =>
        {
            if (IsAgentStaged(entry) || !ReplacesComposerIntent(entry, step.Composer,
                    PendingChanges.Property(input, "target"))) return false;
            var taken = Members(entry.GetProperty("input"), "expectedMembers");
            taken.ExceptWith(Members(entry.GetProperty("input"), "members"));
            return taken.Overlaps(added);
        });
    }

    internal sealed record PreservedProvenanceDetails(
        string? ChangeId,
        string? Kind,
        string? Word,
        string? DisplayReading,
        string? StagedBy,
        int? ExpandedFrom,
        string? Target,
        string[]? Guides,
        string? Label);

    internal static Dictionary<string, Queue<DraftOperation>> GroupReplacedByWhat(
        IEnumerable<DraftOperation> operations)
    {
        var grouped = new Dictionary<string, Queue<DraftOperation>>(StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            var key = WhatItWrites(operation);
            if (!grouped.TryGetValue(key, out var queue))
                grouped[key] = queue = new Queue<DraftOperation>();
            queue.Enqueue(operation);
        }
        return grouped;
    }

    internal static DraftOperation? TakeMatchingPrior(
        Dictionary<string, Queue<DraftOperation>> grouped, DraftOperation operation)
    {
        var key = WhatItWrites(operation);
        if (!grouped.TryGetValue(key, out var queue) || queue.Count == 0) return null;
        return queue.Dequeue();
    }

    /// <summary>
    /// Merges citations and Guide references when an agent restates a person's pending edit without changing its value.
    /// Keeps the replaced record's citation, Guide references (and <see cref="OperationGuideRefs.Person"/> author),
    /// extensions, and other provenance entries; when both carry a citation or Guide sections, both are kept without
    /// duplicates.
    /// </summary>
    internal static void MergePendingMetadata(
        DraftOperation target,
        IReadOnlyList<JsonElement> replacedProvenance,
        JsonElement? replacedExtensions,
        OperationCitation? incomingCitation,
        OperationGuideRefs? incomingGuides)
    {
        var existingCitation = OperationCitation.FromProvenance(replacedProvenance);
        var existingGuides = OperationGuideRefs.FromProvenance(replacedProvenance);
        var merged = new List<JsonElement>(replacedProvenance.Count + 2);
        foreach (var entry in replacedProvenance)
        {
            if (IsProvenanceType(entry, OperationCitation.ProvenanceType) ||
                IsProvenanceType(entry, OperationGuideRefs.ProvenanceType))
                continue;
            merged.Add(entry);
        }
        foreach (var entry in target.Provenance)
        {
            if (IsProvenanceType(entry, OperationCitation.ProvenanceType) ||
                IsProvenanceType(entry, OperationGuideRefs.ProvenanceType))
                continue;
            if (!merged.Any(item => JsonElement.DeepEquals(item, entry)))
                merged.Add(entry);
        }
        target.Provenance = merged;
        target.Cite(MergeCitations(existingCitation, incomingCitation));
        target.CiteGuides(MergeGuideRefs(existingGuides, incomingGuides));
        if (replacedExtensions is not null)
            target.Extensions = replacedExtensions;
    }

    internal static OperationCitation? MergeCitations(OperationCitation? existing, OperationCitation? incoming)
    {
        if (incoming is null) return existing;
        if (existing is null) return incoming;
        if (existing == incoming) return existing;
        if (string.Equals(existing.Source, incoming.Source, StringComparison.Ordinal))
        {
            if (incoming.Locator is null) return existing;
            if (existing.Locator is null) return incoming;
            var mergedLocator = JoinUniqueParts(existing.Locator, incoming.Locator);
            if (mergedLocator.Length <= OperationCitation.MaxLocatorLength)
                return OperationCitation.Create(existing.Source, mergedLocator);
        }
        var mergedSource = JoinUniqueParts(existing.ToString(), incoming.ToString());
        if (mergedSource.Length <= OperationCitation.MaxSourceLength)
            return OperationCitation.Create(mergedSource);
        return existing;
    }

    internal static OperationGuideRefs? MergeGuideRefs(OperationGuideRefs? existing, OperationGuideRefs? incoming)
    {
        if (incoming is null) return existing;
        if (existing is null) return incoming;
        var by = existing.By == OperationGuideRefs.Person || incoming.By == OperationGuideRefs.Person
            ? OperationGuideRefs.Person : incoming.By;
        var sections = new List<Guid>(existing.Sections);
        foreach (var section in incoming.Sections)
            if (!sections.Contains(section)) sections.Add(section);
        return new OperationGuideRefs(by, sections);
    }

    internal static PreservedProvenanceDetails? ExtractPreservedProvenance(
        IEnumerable<JsonElement> provenanceEntries, Func<JsonElement, bool> matches)
    {
        string? changeId = null, kind = null, word = null, displayReading = null,
            stagedBy = null, target = null, label = null;
        int? expandedFrom = null;
        List<string>? guides = null;
        var matched = false;
        foreach (var entry in provenanceEntries)
        {
            if (!matches(entry)) continue;
            matched = true;
            changeId ??= PendingChanges.Property(entry, "changeId");
            kind ??= PendingChanges.Property(entry, "kind");
            word ??= PendingChanges.Property(entry, "word");
            displayReading ??= PendingChanges.Property(entry, "displayReading");
            stagedBy ??= PendingChanges.Property(entry, "stagedBy");
            if (expandedFrom is null && entry.TryGetProperty("expandedFrom", out var from) &&
                from.ValueKind == JsonValueKind.Number && from.TryGetInt32(out var fromIndex))
                expandedFrom = fromIndex;
            target ??= PendingChanges.Property(entry, "target");
            label ??= PendingChanges.Property(entry, "label");
            if (entry.TryGetProperty("guides", out var guideList) && guideList.ValueKind == JsonValueKind.Array)
            {
                guides ??= [];
                foreach (var item in guideList.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { } id &&
                        !guides.Contains(id, StringComparer.OrdinalIgnoreCase))
                        guides.Add(id);
            }
        }
        return matched
            ? new PreservedProvenanceDetails(changeId, kind, word, displayReading, stagedBy,
                expandedFrom, target, guides is { Count: > 0 } ? guides.ToArray() : null, label)
            : null;
    }

    internal static string[]? MergeGuideIdLists(IReadOnlyList<string>? existing, IReadOnlyList<Guid>? incoming)
    {
        var merged = new List<string>();
        if (existing is not null)
            foreach (var id in existing)
                if (!merged.Contains(id, StringComparer.OrdinalIgnoreCase))
                    merged.Add(id);
        if (incoming is not null)
            foreach (var section in incoming)
            {
                var id = section.ToString("D");
                if (!merged.Contains(id, StringComparer.OrdinalIgnoreCase))
                    merged.Add(id);
            }
        return merged.Count > 0 ? merged.ToArray() : null;
    }

    private static string JoinUniqueParts(string first, string second)
    {
        var parts = new List<string>();
        foreach (var raw in first.Split("; ", StringSplitOptions.RemoveEmptyEntries)
            .Concat(second.Split("; ", StringSplitOptions.RemoveEmptyEntries)))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length > 0 && !parts.Contains(trimmed, StringComparer.Ordinal))
                parts.Add(trimmed);
        }
        return string.Join("; ", parts);
    }

    private static bool IsProvenanceType(JsonElement entry, string type) =>
        entry.ValueKind == JsonValueKind.Object &&
        entry.TryGetProperty("type", out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.GetString() == type;
}
