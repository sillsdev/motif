using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands;

/// <summary>
/// Names the entries a merge operation references, so a reader can check a merge's morph types and headwords
/// without a second query. Only a Proposal that holds a merge needs the project for it.
/// </summary>
internal static class ProposalEntryLabels
{
    /// <summary>The merge operations of <paramref name="detail"/>, which are the ones that reference entries.</summary>
    internal static IReadOnlyList<ProposalOperationView> Wanted(ProposalDetailProjection detail) =>
        [.. detail.Operations.Where(operation => operation.Kind == LexEntryMergeOperationKinds.Merge && operation.Target is not null)];

    /// <summary>Reads each merge operation's entries, by operation id; an entry the project lacks is marked <see cref="EntryLabel.Missing"/>.</summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<EntryLabel>> Read(LcmCache cache, ProposalDetailProjection detail) =>
        Wanted(detail).ToDictionary(operation => operation.OperationId, operation => Read(cache, operation), StringComparer.Ordinal);

    /// <summary>Returns <paramref name="detail"/> with each merge operation's entries, or with the reason none could be read.</summary>
    internal static ProposalDetailProjection Apply(ProposalDetailProjection detail,
        IReadOnlyDictionary<string, IReadOnlyList<EntryLabel>>? labels, string? unavailable) =>
        detail with
        {
            Operations = detail.Operations.Select(operation =>
                labels is not null && labels.TryGetValue(operation.OperationId, out var entries) ? operation with { Entries = entries }
                : unavailable is not null && Wanted(detail).Any(wanted => wanted.OperationId == operation.OperationId)
                    ? operation with { EntriesUnavailable = unavailable } : operation).ToArray(),
        };

    private static IReadOnlyList<EntryLabel> Read(LcmCache cache, ProposalOperationView operation)
    {
        var ids = new List<string> { operation.Target! };
        if (operation.AfterJson is { } after)
        {
            using var document = JsonDocument.Parse(after);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("into", out var into) && into.GetString() is { } survivor)
                ids.Add(survivor);
        }
        var labels = new List<EntryLabel>();
        foreach (var id in ids)
        {
            if (CanonicalId.TryParse(id, out var canonical) &&
                cache.ServiceLocator.ObjectRepository.TryGetObject(canonical.ToGuid(), out var found) && found is ILexEntry entry)
                labels.Add(new EntryLabel(id, entry.HeadWord?.Text,
                    entry.LexemeFormOA?.MorphTypeRA is { } type ? LexiconReader.Text(cache, type.Name) : null));
            else labels.Add(new EntryLabel(id, null, null, Missing: true));
        }
        return labels;
    }
}
