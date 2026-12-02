using System.Text.Json;

namespace SIL.Motif.Contract.Model;

/// <summary>The composer that made one operation, and the pending change it belongs to when it has one.</summary>
/// <param name="Composer">The composer's recorded name, such as <c>AuthorPhoneme</c> or <c>RecordImport</c>.</param>
/// <param name="ChangeId">The pending change the operation belongs to; null when it has none.</param>
public sealed record OperationComposer(string Composer, string? ChangeId);

/// <summary>
/// Reads which composer made each operation from the composer provenance a Proposal keeps in its extensions. The
/// provenance stays in the stored Proposal after Apply, and it is no input to the intent digest's operation content or to
/// the effect digest.
/// </summary>
public static class OperationComposers
{
    /// <summary>The name that stands for a change no composer recorded, such as one from before composers were recorded.</summary>
    public const string Unknown = "unknown";

    /// <summary>
/// The composer of each operation the Proposal's provenance names, keyed by operation id; a later entry wins.
/// <paramref name="verbOf"/> turns a recorded name into the catalog verb, or null when it has none (then <see cref="Unknown"/>).
/// </summary>
    public static IReadOnlyDictionary<string, OperationComposer> Read(Proposal proposal,
        Func<string, string?>? verbOf = null)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var found = new Dictionary<string, OperationComposer>(StringComparer.Ordinal);
        if (proposal.Extensions is not { ValueKind: JsonValueKind.Object } extensions ||
            !extensions.TryGetProperty("composers", out var composers) || composers.ValueKind != JsonValueKind.Array)
            return found;
        foreach (var entry in composers.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object ||
                !entry.TryGetProperty("composer", out var name) || name.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(name.GetString()) ||
                !entry.TryGetProperty("operationIds", out var ids) || ids.ValueKind != JsonValueKind.Array)
                continue;
            var changeId = entry.TryGetProperty("changeId", out var change) && change.ValueKind == JsonValueKind.String
                ? change.GetString() : null;
            var recorded = name.GetString()!;
            var composer = new OperationComposer(verbOf is null ? recorded : verbOf(recorded) ?? Unknown, changeId);
            foreach (var id in ids.EnumerateArray())
                if (id.ValueKind == JsonValueKind.String) found[id.GetString()!] = composer;
        }
        return found;
    }
}
