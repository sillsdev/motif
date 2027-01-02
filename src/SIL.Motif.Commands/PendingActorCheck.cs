using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Config;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// What an agent may replace, fold away or remove in the pending changes: only what an agent staged, and, with the
/// project's setting, a removal of what has no recorded author.
/// </summary>
internal static class PendingActorCheck
{
    internal const string MemberAuthorsProperty = "memberAuthors";

    internal sealed record MemberAuthor(string? StagedBy, bool? StagedByAgent);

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
            var flags = records.Select(entry => StagedByAgentFlag(entry, operation)).ToArray();
            if (flags.Contains(JsonValueKind.False)) person.Add(operation.OperationId);
            else if (flags.Length == 0 || flags.Any(kind => kind != JsonValueKind.True)) unknown.Add(operation.OperationId);
        }
        return ([.. person], [.. unknown]);
    }

    internal static JsonValueKind StagedByAgentFlag(JsonElement entry, DraftOperation operation)
    {
        if (entry.ValueKind != JsonValueKind.Object) return JsonValueKind.Undefined;
        if (MemberAuthorEntry(entry, operation) is { } memberEntry)
            return memberEntry.TryGetProperty("stagedByAgent", out var memberFlag)
                ? memberFlag.ValueKind : JsonValueKind.Undefined;
        return entry.TryGetProperty("stagedByAgent", out var flag)
            ? flag.ValueKind : JsonValueKind.Undefined;
    }

    internal static MemberAuthor MemberAuthorOf(IReadOnlyList<JsonElement> provenance, DraftOperation operation)
    {
        var changeId = operation.Extensions is { } present ? PendingChanges.Property(present, "changeId") : null;
        var records = provenance.Where(entry => OperationIds(entry).Contains(operation.OperationId) ||
            changeId is not null && PendingChanges.Property(entry, "changeId") == changeId ||
            FoldedInto(entry, operation.EntityId)).ToArray();
        if (records.Length == 0) return new MemberAuthor(null, null);
        string? personBy = null, unknownBy = null, agentBy = null;
        var sawPerson = false;
        var sawUnknown = false;
        foreach (var entry in records)
        {
            var source = MemberAuthorEntry(entry, operation) ?? entry;
            var stagedBy = PendingChanges.Property(source, "stagedBy") ?? PendingChanges.Property(entry, "stagedBy");
            var flag = source.TryGetProperty("stagedByAgent", out var value)
                ? value.ValueKind : JsonValueKind.Undefined;
            if (flag == JsonValueKind.False) { sawPerson = true; personBy ??= stagedBy; }
            else if (flag == JsonValueKind.True) agentBy ??= stagedBy;
            else { sawUnknown = true; unknownBy ??= stagedBy; }
        }
        if (sawPerson) return new MemberAuthor(personBy, false);
        if (sawUnknown) return new MemberAuthor(unknownBy, null);
        return new MemberAuthor(agentBy, true);
    }

    internal static bool? CombinedStagedByAgent(IEnumerable<MemberAuthor> authors)
    {
        var sawAny = false;
        var sawUnknown = false;
        foreach (var author in authors)
        {
            sawAny = true;
            if (author.StagedByAgent == false) return false;
            if (author.StagedByAgent is null) sawUnknown = true;
        }
        return !sawAny || sawUnknown ? null : true;
    }

    internal static bool IsMemberAgentStaged(JsonElement entry, string? memberId)
    {
        if (entry.ValueKind != JsonValueKind.Object || NaturalClassMemberKey(memberId) is not { } memberKey)
            return false;
        if (!entry.TryGetProperty(MemberAuthorsProperty, out var map) || map.ValueKind != JsonValueKind.Object)
            return false;
        return map.TryGetProperty(memberKey, out var author) && author.ValueKind == JsonValueKind.Object &&
            author.TryGetProperty("stagedByAgent", out var flag) && flag.ValueKind == JsonValueKind.True;
    }

    internal static string? NaturalClassMemberKey(DraftOperation operation)
    {
        if (operation.Kind is not
            (PhNCSegmentsSegmentsOperationKinds.AddRefSegments or PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments))
            return null;
        if (!operation.After.TryGetValue("member", out var member) || member.ValueKind != JsonValueKind.String)
            return null;
        return NaturalClassMemberKey(member.GetString());
    }

    internal static string? NaturalClassMemberKey(string? memberId) =>
        CanonicalId.TryParse(memberId, out var id) ? id.ToGuid().ToString("D") : null;

    internal static JsonElement PruneRemovedMembers(
        JsonElement entry, IReadOnlyDictionary<string, DraftOperation> operationsById,
        IReadOnlySet<string> removedIds)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty(MemberAuthorsProperty, out var map) || map.ValueKind != JsonValueKind.Object)
            return entry;
        var recorded = OperationIds(entry);
        if (recorded.Length == 0 || !recorded.Any(removedIds.Contains)) return entry;
        var remaining = recorded.Where(id => !removedIds.Contains(id)).ToArray();
        if (remaining.Length == 0) return entry;
        var remainingMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in remaining)
            if (operationsById.TryGetValue(id, out var operation) && NaturalClassMemberKey(operation) is { } key)
                remainingMembers.Add(key);
        var updated = JsonNode.Parse(entry.GetRawText())!.AsObject();
        updated["operationIds"] = JsonSerializer.SerializeToNode(remaining);
        var keptMap = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        var keptAuthors = new List<MemberAuthor>();
        foreach (var property in map.EnumerateObject())
        {
            if (!remainingMembers.Contains(property.Name) || property.Value.ValueKind != JsonValueKind.Object)
                continue;
            keptMap[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            var flag = property.Value.TryGetProperty("stagedByAgent", out var value)
                ? value.ValueKind : JsonValueKind.Undefined;
            bool? byAgent = flag == JsonValueKind.True ? true : flag == JsonValueKind.False ? false : null;
            keptAuthors.Add(new MemberAuthor(PendingChanges.Property(property.Value, "stagedBy"), byAgent));
        }
        if (keptMap.Count == 0)
        {
            updated.Remove(MemberAuthorsProperty);
            updated.Remove("stagedByAgent");
        }
        else
        {
            var authorsNode = new JsonObject();
            foreach (var (key, value) in keptMap) authorsNode[key] = value;
            updated[MemberAuthorsProperty] = authorsNode;
            var combined = CombinedStagedByAgent(keptAuthors);
            if (combined is { } flagValue) updated["stagedByAgent"] = flagValue;
            else updated.Remove("stagedByAgent");
            if (combined == true)
            {
                var stager = keptAuthors.Select(author => author.StagedBy).FirstOrDefault(id => id is not null);
                if (stager is not null) updated["stagedBy"] = stager;
            }
        }
        return JsonSerializer.SerializeToElement(updated);
    }

    private static JsonElement? MemberAuthorEntry(JsonElement entry, DraftOperation operation)
    {
        if (NaturalClassMemberKey(operation) is not { } memberKey) return null;
        if (!entry.TryGetProperty(MemberAuthorsProperty, out var map) || map.ValueKind != JsonValueKind.Object)
            return null;
        return map.TryGetProperty(memberKey, out var author) && author.ValueKind == JsonValueKind.Object
            ? author : null;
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
