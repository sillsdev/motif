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
        Func<CanonicalId, BundlePlace?> locate) => From(operations, locate, Describe);

    /// <summary>The same, with the text each other operation is searched in given by <paramref name="describe"/>.</summary>
    internal static DeclaredRetargets From(IReadOnlyList<OperationEnvelope> operations,
        Func<CanonicalId, BundlePlace?> locate,
        Func<IEnumerable<OperationEnvelope>, IReadOnlyList<string>> describe)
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

        var mentioned = Mentioned(describe(operations.Where(operation => !IsRetarget(operation))),
            places.Values.SelectMany(entry => entry.Place.Bundles.Append(entry.Place.Analysis)).Select(id => id.Value));
        var result = new Dictionary<string, IReadOnlyDictionary<int, DeclaredRetarget>>(StringComparer.Ordinal);
        foreach (var (analysis, entry) in places)
        {
            if (!entry.Place.Bundles.Append(analysis).Any(id => mentioned.Contains(id.Value)))
                result[analysis.Value] = entry.Positions;
        }
        return new DeclaredRetargets(result);
    }

    // Which wanted ids occur anywhere in the texts, reading each text once however many are wanted.
    private static HashSet<string> Mentioned(IReadOnlyList<string> texts, IEnumerable<string> ids)
    {
        var wanted = new HashSet<string>(ids, StringComparer.Ordinal);
        var lengths = wanted.Select(id => id.Length).Distinct().ToArray();
        var lookup = wanted.GetAlternateLookup<ReadOnlySpan<char>>();
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (lengths.Length == 0) return found;
        foreach (var text in texts)
            foreach (var length in lengths)
                for (var start = 0; start + length <= text.Length; start++)
                    if (lookup.TryGetValue(text.AsSpan(start, length), out var id)) found.Add(id);
        return found;
    }

    // Each place an operation can name an id, as it stands: serializing whole operations takes seconds.
    private static IReadOnlyList<string> Describe(IEnumerable<OperationEnvelope> operations)
    {
        var texts = new List<string>();
        foreach (var operation in operations)
        {
            Add(operation.OperationId);
            Add(operation.EntityId);
            Add(operation.Target);
            Add(operation.StorageIdOverride);
            Add(operation.Placement?.After);
            Add(operation.Placement?.Before);
            foreach (var edge in operation.DependsOn) Add(edge.OperationId);
            if (operation.Rationale is { } rationale) texts.Add(rationale);
            if (operation.After is { } after) texts.Add(Text(after));
            if (operation.Extensions is { } extensions) texts.Add(Text(extensions));
            foreach (var item in operation.Provenance) texts.Add(Text(item));
        }
        return texts;

        void Add(CanonicalId? id)
        {
            if (id is not { } named) return;
            texts.Add(named.Value);
            // Another spelling of the same GUID names the same object.
            texts.Add(named.CanonicalSuffix);
        }
    }

    // An escaped character could hide an id, so such a value is written again the plain way.
    private static string Text(JsonElement element)
    {
        var raw = element.GetRawText();
        return raw.Contains('\\') ? JsonSerializer.Serialize(element) : raw;
    }

    private static bool IsRetarget(OperationEnvelope operation) =>
        operation.Kind == AllomorphRetargetOperationKinds.SetBundleMorph;

    private static string? Form(JsonElement after, string name) =>
        after.ValueKind == JsonValueKind.Object && after.TryGetProperty(name, out var value) &&
        CanonicalId.TryParse(value.GetString(), out var id) ? id.ToGuid().ToString("D") : null;
}
