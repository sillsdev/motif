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
}
