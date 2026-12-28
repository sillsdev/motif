using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Scripture;

namespace SIL.Motif.Commands;

/// <summary>
/// Which Sources a set of operations leaves Active with no path: the state in which every later Trial is refused with
/// <c>source.path-missing</c>. It works from the Sources as they stand and the operations' own values, writing nothing.
/// </summary>
internal static class SourcePathCheck
{
    /// <summary>Whether <paramref name="operation"/> can leave a Source without the path it needs.</summary>
    public static bool CanStrand(OperationEnvelope operation) => operation.Kind switch
    {
        ScriptureSourceOperationKinds.SetPath => Value(operation, "path").Length == 0,
        ScriptureSourceOperationKinds.SetStatus => Value(operation, "status") == ScriptureSourceFields.Active,
        _ => false,
    };

    /// <summary>Every Source item of every "Motif Sources" list, by the item's guid.</summary>
    public static IReadOnlyDictionary<Guid, SourceListEntry> Items(LcmCache cache) =>
        ScriptureSourceLookup.FindLists(cache).SelectMany(list => list.PossibilitiesOS)
            .Zip(SourceList.Read(cache), (item, entry) => (item.Guid, Entry: entry))
            .ToDictionary(pair => pair.Guid, pair => pair.Entry);

    /// <summary>
    /// <paramref name="before"/> with the Source operations applied in order. Applying one that is already in
    /// <paramref name="before"/> changes nothing.
    /// </summary>
    public static IReadOnlyDictionary<Guid, SourceListEntry> After(
        IReadOnlyDictionary<Guid, SourceListEntry> before, IEnumerable<OperationEnvelope> operations)
    {
        var after = new Dictionary<Guid, SourceListEntry>(before);
        foreach (var operation in operations)
        {
            if (operation.Kind == ScriptureSourceOperationKinds.Create)
            {
                if (SourceListFormat.TryParseKind(Value(operation, "kind"), out var kind))
                    after[operation.EntityId!.Value.ToGuid()] = new(Value(operation, "id"), Value(operation, "name"), kind,
                        "", "", null, null, SourceStatus.Active, Path: Value(operation, "path"));
                continue;
            }
            if (operation.Target is not { } target || !after.TryGetValue(target.ToGuid(), out var entry)) continue;
            if (operation.Kind == ScriptureSourceOperationKinds.SetPath)
                after[target.ToGuid()] = entry with { Path = Value(operation, "path") };
            else if (operation.Kind == ScriptureSourceOperationKinds.SetStatus &&
                     Enum.TryParse<SourceStatus>(Value(operation, "status"), ignoreCase: true, out var status))
                after[target.ToGuid()] = entry with { Status = status };
        }
        return after;
    }

    private static string Value(OperationEnvelope operation, string name) =>
        operation.After is { ValueKind: JsonValueKind.Object } after && after.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
}
