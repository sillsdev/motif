using System.Text.Json;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Config;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// What an agent may replace, fold away or remove in the pending changes: only what an agent staged, and, with the
/// project's setting, a removal of what has no recorded author.
/// </summary>
internal static class PendingActorCheck
{
    /// <summary>The ids of the operations no agent is recorded as staging, split by whether a person is.</summary>
    internal static (string[] Person, string[] Unknown) NotAgentStaged(
        IReadOnlyList<JsonElement> provenance, IEnumerable<DraftOperation> operations)
    {
        var person = new List<string>();
        var unknown = new List<string>();
        foreach (var operation in operations)
        {
            var changeId = operation.Extensions is { } present ? PendingChanges.Property(present, "changeId") : null;
            var records = provenance.Where(entry => OperationIds(entry).Contains(operation.OperationId) ||
                changeId is not null && PendingChanges.Property(entry, "changeId") == changeId ||
                FoldedInto(entry, operation.EntityId)).ToArray();
            var flags = records.Select(entry => entry.TryGetProperty("stagedByAgent", out var flag)
                ? flag.ValueKind : JsonValueKind.Undefined).ToArray();
            if (flags.Contains(JsonValueKind.False)) person.Add(operation.OperationId);
            else if (flags.Length == 0 || flags.Any(kind => kind != JsonValueKind.True)) unknown.Add(operation.OperationId);
        }
        return ([.. person], [.. unknown]);
    }

    /// <summary>Reads whether this project lets an agent remove what has no recorded author.</summary>
    internal static Refusal? ReadSetting(ProjectLocator project, out bool mayRemoveUnknown)
    {
        mayRemoveUnknown = false;
        try { mayRemoveUnknown = new ProjectConfigurationReader().Read(project).MayRemoveUnknownAuthor; }
        catch (ProjectConfigurationException exception)
        {
            return new Refusal("config.invalid", FailureReason.Refused, exception.Message,
                new Dictionary<string, string> { ["configPath"] = ProjectConfigurationReader.PathFor(project) });
        }
        return null;
    }

    /// <summary>The refusal for an agent removing what it did not stage.</summary>
    internal static string RemovalMessage(string noun, string[] person, string[] unknown, bool mayRemoveUnknown) =>
        $"An agent removes only {noun} an agent staged, and nothing was removed. " + Authors(person, unknown) +
        "Ask the person to remove " + Them(person, unknown) +
        (unknown.Length > 0 && !mayRemoveUnknown
            ? $", or to set {RefusalFactNames.MayRemoveUnknownAuthorSetting} = true in the project's .motif.toml so an agent may remove {noun} with no known author."
            : ".");

    /// <summary>The refusal for an agent whose edit would undo or overwrite one it did not stage.</summary>
    internal static string OverwriteMessage(string[] person, string[] unknown, bool mayRemoveUnknown) =>
        "An agent does not undo or overwrite a person's pending edit, or one with no recorded author, and nothing was " +
        "staged. " + Authors(person, unknown) + "Ask the person to make this change, or to remove " + Them(person, unknown) +
        (unknown.Length == 0 ? "."
            : mayRemoveUnknown ? ". One with no known author may first be removed with 'remove-operations' or 'remove-pending-change'."
            : $", or to set {RefusalFactNames.MayRemoveUnknownAuthorSetting} = true in the project's .motif.toml so an agent may remove one with no known author first.");

    /// <summary>The note that a removal used the setting, written before the removal is saved.</summary>
    internal static string GrantNote(string noun, string[] ids) =>
        $"An agent used {RefusalFactNames.MayRemoveUnknownAuthorSetting} = true, removing " +
        $"{ids.Length} unknown-author {noun}(s): {string.Join(", ", ids)}.";

    internal static string Bounded(IReadOnlyList<string> ids) =>
        string.Join(", ", ids.Take(10)) + (ids.Count > 10 ? $" and {ids.Count - 10} more" : "");

    private static string Authors(string[] person, string[] unknown) =>
        (person.Length > 0 ? $"Staged by a person: {Bounded(person)}. " : "") +
        (unknown.Length > 0 ? $"No known author: {Bounded(unknown)}. " : "");

    private static string Them(string[] person, string[] unknown) => person.Length + unknown.Length == 1 ? "it" : "them";

    private static string[] OperationIds(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("operationIds", out var ids) &&
        ids.ValueKind == JsonValueKind.Array
            ? [.. ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!)]
            : [];

    // An edit that only took back pending writes leaves no operation: its record stays with the object it edited.
    private static bool FoldedInto(JsonElement entry, string? entityId) =>
        entityId is not null && entry.ValueKind == JsonValueKind.Object && OperationIds(entry).Length == 0 &&
        entry.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String &&
        CanonicalId.TryParse(target.GetString(), out var edited) &&
        CanonicalId.TryParse(entityId, out var created) && CanonicalId.ByGuid.Equals(edited, created);
}
