using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Host.Assess;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Reads the allomorph replacements a Proposal's operations declare for approved analyses.</summary>
internal static class ProposalRetargets
{
    /// <summary>Where a bundle sits: its analysis, its morph position and every bundle of that analysis.</summary>
    internal sealed record BundlePlace(CanonicalId Analysis, int Index, IReadOnlyList<CanonicalId> Bundles);

    /// <summary>Whether the Proposal declares any replacement, so a project must be read to place it.</summary>
    internal static bool Declares(Proposal content) => content.Operations.Any(IsRetarget);

    /// <summary>The declared replacements read against a project, or null when the Proposal declares none.</summary>
    internal static DeclaredRetargets? Read(LcmCache cache, Proposal content)
    {
        if (!Declares(content)) return null;
        var bundles = cache.ServiceLocator.GetInstance<IWfiMorphBundleRepository>();
        return From(content.Operations, id =>
            bundles.TryGetObject(id.ToGuid(), out var bundle) && bundle.Owner is IWfiAnalysis analysis
                ? new BundlePlace(CanonicalId.FromGuid(analysis.Guid), analysis.MorphBundlesOS.IndexOf(bundle),
                    [.. analysis.MorphBundlesOS.Select(item => CanonicalId.FromGuid(item.Guid))])
                : null);
    }

    /// <summary>The declared replacements read against a Trial's Baseline file, or null when it cannot be read.</summary>
    internal static DeclaredRetargets? ReadBaseline(string? baselineFile, Proposal content)
    {
        if (!Declares(content) || baselineFile is null || !File.Exists(baselineFile)) return null;
        using var baseline = BaselineReadScope.Open(baselineFile);
        return Read(baseline.Cache, content);
    }

    /// <summary>
    /// The replacements by analysis. An analysis that any other operation names, directly or through one of its
    /// bundles, is left out.
    /// </summary>
    internal static DeclaredRetargets From(IReadOnlyList<OperationEnvelope> operations,
        Func<CanonicalId, BundlePlace?> locate)
    {
        var places = new Dictionary<CanonicalId, (BundlePlace Place, Dictionary<int, DeclaredRetarget> Positions)>();
        foreach (var operation in operations.Where(IsRetarget))
        {
            if (operation.Target is not { } bundle || locate(bundle) is not { } place ||
                operation.After is not { } after ||
                Form(after, "retiredForm") is not { } retired || Form(after, "replacement") is not { } replacement)
                continue;
            if (!places.TryGetValue(place.Analysis, out var entry)) places[place.Analysis] = entry = (place, []);
            entry.Positions[place.Index] = new DeclaredRetarget(retired, replacement);
        }

        var others = operations.Where(operation => !IsRetarget(operation))
            .Select(operation => JsonSerializer.Serialize(operation, SIL.Motif.Contract.MotifJson.CreateOptions()))
            .ToArray();
        var result = new Dictionary<string, IReadOnlyDictionary<int, DeclaredRetarget>>(StringComparer.Ordinal);
        foreach (var (analysis, entry) in places)
        {
            var own = entry.Place.Bundles.Append(analysis).ToArray();
            if (!others.Any(text => own.Any(id => text.Contains(id.Value, StringComparison.Ordinal))))
                result[analysis.Value] = entry.Positions;
        }
        return new DeclaredRetargets(result);
    }

    private static bool IsRetarget(OperationEnvelope operation) =>
        operation.Kind == AllomorphRetargetOperationKinds.SetBundleMorph;

    private static string? Form(JsonElement after, string name) =>
        after.ValueKind == JsonValueKind.Object && after.TryGetProperty(name, out var value) &&
        CanonicalId.TryParse(value.GetString(), out var id) ? id.ToGuid().ToString("D") : null;
}
