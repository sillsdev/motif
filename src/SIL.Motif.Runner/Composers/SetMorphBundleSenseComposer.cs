using System.Globalization;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Sets or clears <c>WfiMorphBundle.SenseRA</c> on a stored <c>WfiAnalysis</c> morph.</summary>
/// <param name="Analysis">Canonical id of the <c>WfiAnalysis</c>.</param>
/// <param name="Index">0-based index into <c>WfiAnalysis.MorphBundlesOS</c>.</param>
/// <param name="Sense">Canonical id of the <c>LexSense</c> to set, or <c>null</c> to clear.</param>
public sealed record SetMorphBundleSenseIntent(CanonicalId Analysis, int Index, CanonicalId? Sense);

/// <summary>Parses the closed JSON intent for setting or clearing a morph bundle's sense link.</summary>
public static class SetMorphBundleSenseIntentParser
{
    private const string ConstructName = "SetMorphBundleSense";

    /// <summary>Reads <c>analysis</c>, <c>index</c>, and required nullable <c>sense</c>.</summary>
    public static SetMorphBundleSenseIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "analysis", "index", "sense");
        var analysis = SoundSystemIntentParsing.Id(authored, "analysis");
        if (!authored.TryGetProperty("index", out var indexElement) ||
            indexElement.ValueKind != JsonValueKind.Number ||
            !indexElement.TryGetInt32(out var index) ||
            index < 0)
            throw new ContractParseException($"'{ConstructName}': 'index' must be a non-negative integer.");
        if (!authored.TryGetProperty("sense", out var senseElement))
            throw new ContractParseException($"'{ConstructName}': 'sense' is required (id or null to clear).");
        CanonicalId? sense = senseElement.ValueKind == JsonValueKind.Null
            ? null
            : SoundSystemIntentParsing.Id(authored, "sense");
        return new SetMorphBundleSenseIntent(analysis, index, sense);
    }
}

/// <summary>Builds the operation setting or clearing <c>WfiMorphBundle.SenseRA</c>, if changed.</summary>
public static class SetMorphBundleSenseComposer
{
    private const string ConstructName = "SetMorphBundleSense";
    private const string Rationale =
        "Authored by the SetMorphBundleSense composer: links a morph bundle of a stored analysis to its " +
        "lexical sense for interlinear glossing without changing human approvals.";

    /// <summary>Builds the single write, or an empty list when the bundle already holds that sense.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, SetMorphBundleSenseIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);

        var repo = cache.ServiceLocator.ObjectRepository;
        if (!repo.TryGetObject(intent.Analysis.ToGuid(), out var found) ||
            found is null || !found.IsValidObject || found is not IWfiAnalysis analysis)
        {
            throw new MorphBundleSenseRefusal(
                RefusalCodes.MorphBundleInvalidTarget,
                FailureReason.InvalidArgument,
                $"'{ConstructName}': analysis '{intent.Analysis.Value}' does not exist in this project.",
                new Dictionary<string, string> { ["analysis"] = intent.Analysis.Value });
        }
        if (intent.Index < 0 || intent.Index >= analysis.MorphBundlesOS.Count)
        {
            throw new MorphBundleSenseRefusal(
                RefusalCodes.MorphBundleInvalidTarget,
                FailureReason.InvalidArgument,
                $"'{ConstructName}': morph index {intent.Index} is out of range for analysis " +
                $"'{intent.Analysis.Value}' (count {analysis.MorphBundlesOS.Count}).",
                new Dictionary<string, string>
                {
                    ["analysis"] = intent.Analysis.Value,
                    ["index"] = intent.Index.ToString(CultureInfo.InvariantCulture),
                });
        }

        var bundle = analysis.MorphBundlesOS[intent.Index];
        var sense = intent.Sense is { } senseId
            ? MorphBundleSenseValidation.ResolveAndValidate(
                cache, senseId, bundle.MorphRA, bundle.MsaRA, ConstructName)
            : null;

        if (bundle.SenseRA?.Guid == sense?.Guid) return [];

        return
        [
            new OperationEnvelope(
                operationId: CanonicalId.Mint(),
                kind: WfiMorphBundleSenseOperationKinds.Set,
                target: CanonicalId.FromGuid(bundle.Guid),
                after: JsonSerializer.SerializeToElement(new { sense = sense is null ? null : CanonicalId.FromGuid(sense.Guid).Value }),
                rationale: Rationale),
        ];
    }

    /// <summary>Computes the batch replacement key for a single analysis morph bundle slot.</summary>
    public static string? ReplacementKey(JsonElement authored) =>
        authored.ValueKind == JsonValueKind.Object &&
        authored.TryGetProperty("analysis", out var analysis) && analysis.ValueKind == JsonValueKind.String &&
        ObjectId.TryParse(analysis.GetString(), out var analysisId) &&
        authored.TryGetProperty("index", out var index) && index.ValueKind == JsonValueKind.Number &&
        index.TryGetInt32(out var value) && value >= 0
            ? analysisId.Value + "|" + value.ToString(CultureInfo.InvariantCulture)
            : null;
}
