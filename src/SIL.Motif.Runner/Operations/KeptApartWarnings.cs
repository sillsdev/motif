using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;

namespace SIL.Motif.Runner.Operations;

/// <summary>
/// Adds a Dry Run warning for each entry merge that keeps equal-text forms apart, so the concise reply says what only the
/// detailed merge effect's <c>keptApart</c> preview listed. The warning opens with <see cref="DryRunWarningMarkers.KeptApart"/>.
/// </summary>
internal static class KeptApartWarnings
{
    internal static void Append(List<ExpectedEffect> effects)
    {
        foreach (var effect in effects.ToArray())
        {
            if (KeptApartPair.FromPreview(effect.Preview) is not { Count: > 0 } pairs) continue;
            var warning = $"{DryRunWarningMarkers.KeptApart}: {KeptApartPair.DescribeAll(pairs)}";
            effects.Add(new(CanonicalId.Parse(pairs[0].IntoEntry), ExpectedEffect.WarningField, new Dictionary<string, string>(),
                new Dictionary<string, string> { ["warning"] = warning },
                JsonSerializer.SerializeToElement(new { warning })));
        }
    }
}

/// <summary>Finds the form pairs an entry merge operation would keep apart, from the project as it stands.</summary>
public static class LexEntryMergeKeptApart
{
    /// <summary>The pairs the merge operation would keep apart; empty for any other operation or an unresolvable merge.</summary>
    public static IReadOnlyList<KeptApartPair> Find(LcmCache cache, OperationEnvelope operation)
    {
        if (operation.Kind != LexEntryMergeOperationKinds.Merge || operation.Target is not { } target || operation.After is not { } after)
            return [];
        var repository = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
        var into = LexEntryMergePayload.Parse(after).Into;
        if (!repository.TryGetObject(target.ToGuid(), out var mergedObject) || mergedObject is not ILexEntry merged ||
            !repository.TryGetObject(into.ToGuid(), out var survivorObject) || survivorObject is not ILexEntry survivor ||
            merged.Guid == survivor.Guid) return [];
        return new LexEntryMergeFormGuard(merged, survivor).KeptApart.Select(pair => new KeptApartPair(
            CanonicalId.FromGuid(merged.Guid).Value, merged.HeadWord?.Text, CanonicalId.FromGuid(survivor.Guid).Value,
            survivor.HeadWord?.Text, pair.Text, pair.Forms, pair.Differ)).ToArray();
    }
}
