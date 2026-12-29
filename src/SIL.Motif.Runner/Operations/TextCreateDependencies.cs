using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Requires a text create or append to declare, directly or through other declared dependencies, every wordform create of
/// the same Proposal whose identity one of its occurrences names, and an append the create of its Text. Array position
/// never stands in for a dependency.
/// </summary>
internal static class TextCreateDependencies
{
    public static void Validate(IReadOnlyList<OperationEnvelope> operations) => Validate(operations, null);

    /// <summary>
    /// Checks only the bindings an added operation takes part in: an added text, or a text bound to an
    /// added wordform creation. Null checks every binding.
    /// </summary>
    public static void Validate(IReadOnlyList<OperationEnvelope> operations, IReadOnlyList<OperationEnvelope>? added)
    {
        var addedIds = added?.Select(operation => operation.OperationId).ToHashSet();
        var creates = operations
            .Where(operation => operation.EntityId is not null && operation.Kind is LangProjectWordformsOperationKinds.Create
                or LangProjectTextsOperationKinds.Create)
            .GroupBy(operation => operation.EntityId!.Value, CanonicalId.ByGuid)
            .ToDictionary(group => group.Key, group => group.First().OperationId, CanonicalId.ByGuid);
        if (creates.Count == 0) return;
        var byId = operations.GroupBy(operation => operation.OperationId).ToDictionary(group => group.Key, group => group.First());
        foreach (var operation in operations)
        {
            if (operation.After is not { } after) continue;
            IEnumerable<CanonicalId> bound;
            if (operation.Kind == LangProjectTextsOperationKinds.Create)
                bound = Words(LangProjectTextsCreatePayload.Parse(after).Paragraphs);
            else if (operation.Kind == LangProjectTextsAppendOperationKinds.Append)
                bound = Words(TextAppendPayload.Parse(after).Paragraphs)
                    .Concat(operation.Target is { } text ? [text] : []);
            else continue;
            var declared = Declared(operation, byId);
            foreach (var id in bound)
                if (creates.TryGetValue(id, out var creator) && !declared.Contains(creator) &&
                    (addedIds is null || addedIds.Contains(operation.OperationId) || addedIds.Contains(creator)))
                    throw new ContractParseException(
                        $"Operation '{operation.OperationId.Value}' names '{id.Value}', created by operation " +
                        $"'{creator.Value}', without declaring it in dependsOn; order is never inferred from position.");
        }
    }

    private static IEnumerable<CanonicalId> Words(IReadOnlyList<TextCreateParagraph> paragraphs) =>
        paragraphs.SelectMany(paragraph => paragraph.Segments).SelectMany(segment => segment.Words);

    private static HashSet<CanonicalId> Declared(OperationEnvelope operation, IReadOnlyDictionary<CanonicalId, OperationEnvelope> byId)
    {
        var seen = new HashSet<CanonicalId>();
        var pending = new Stack<OperationEnvelope>();
        pending.Push(operation);
        while (pending.Count > 0)
            foreach (var dependency in pending.Pop().DependsOn)
                if (seen.Add(dependency.OperationId) && byId.TryGetValue(dependency.OperationId, out var next))
                    pending.Push(next);
        return seen;
    }
}
