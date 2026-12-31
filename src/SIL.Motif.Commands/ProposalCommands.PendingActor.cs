using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    // Stating a pending value again keeps it; any other drop or restore undoes the edit.
    private static Refusal? OverwriteRefusal(ProjectLocator project, string draftName, DraftDocument draft,
        IReadOnlyList<JsonElement> earlierProvenance, IReadOnlySet<string> replaced, IReadOnlyList<ComposeStep> steps,
        IReadOnlyList<(JsonElement Input, OperationEnvelope[] Added, IReadOnlyList<ComposedRelatedObject>? Related)> composed)
    {
        static string Write(string kind, string? target, JsonElement? after) =>
            $"{kind}\n{target}\n{(after is { } value ? CanonicalOrRaw(value) : "")}";
        var restated = composed.SelectMany(result => result.Added)
            .Select(operation => Write(operation.Kind, operation.Target?.Value, operation.After))
            .ToHashSet(StringComparer.Ordinal);
        var dropped = draft.Operations.Where(operation => replaced.Contains(operation.OperationId) &&
            !restated.Contains(Write(operation.Kind, operation.Target, JsonSerializer.SerializeToElement(operation.After))));
        var (persons, unknown) = PendingActorCheck.NotAgentStaged(earlierProvenance, dropped);
        var restored = steps.Zip(composed).Where(pair => RestoresRemovedMember(earlierProvenance, pair.First, pair.Second.Input))
            .Select(pair => pair.Second.Input.GetProperty("target").GetString()!);
        persons = [.. persons, .. restored];
        if (persons.Length + unknown.Length == 0) return null;
        if (PendingActorCheck.ReadSetting(project, out var mayRemoveUnknown) is { } invalid) return invalid;
        return new Refusal(RefusalCodes.AgentHumanOnly, FailureReason.Refused,
            PendingActorCheck.OverwriteMessage(persons, unknown, mayRemoveUnknown), Fact(("draftName", draftName)));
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
