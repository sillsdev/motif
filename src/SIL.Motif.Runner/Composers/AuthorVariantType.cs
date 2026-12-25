using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Creates an irregularly inflected variant type (<c>LexEntryInflType</c>) with optional slots and inflection features.</summary>
/// <param name="Name">Name of the variant type, unique among siblings in <paramref name="WritingSystem"/>.</param>
/// <param name="WritingSystem">Analysis writing system tag for text fields.</param>
/// <param name="Abbreviation">Optional short label.</param>
/// <param name="GlossPrepend">Optional gloss prefix.</param>
/// <param name="GlossAppend">Optional gloss suffix.</param>
/// <param name="Parent">Optional parent <c>LexEntryType</c> under the Variant Entry Types list (e.g. Irregularly Inflected Form).</param>
/// <param name="Slots">Optional inflectional affix slots this variant fills.</param>
/// <param name="Features">Optional closed inflection features carried by the variant type.</param>
public sealed record AuthorVariantTypeIntent(
    string Name,
    string WritingSystem,
    string? Abbreviation = null,
    string? GlossPrepend = null,
    string? GlossAppend = null,
    CanonicalId? Parent = null,
    IReadOnlyList<CanonicalId>? Slots = null,
    IReadOnlyList<InflectionFeatureChoice>? Features = null);

/// <summary>Parses the closed JSON intent for creating an irregularly inflected variant type.</summary>
public static class AuthorVariantTypeIntentParser
{
    private const string ConstructName = "AuthorVariantType";

    /// <summary>Reads the variant type's name, writing system, and optional labels, parent, slots and features.</summary>
    public static AuthorVariantTypeIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "name", "ws", "abbreviation",
            "glossPrepend", "glossAppend", "parent", "slots", "features");
        return new AuthorVariantTypeIntent(
            SoundSystemIntentParsing.Text(authored, "name"),
            SoundSystemIntentParsing.Text(authored, "ws"),
            authored.TryGetProperty("abbreviation", out _) ? SoundSystemIntentParsing.Text(authored, "abbreviation") : null,
            authored.TryGetProperty("glossPrepend", out _) ? SoundSystemIntentParsing.Text(authored, "glossPrepend") : null,
            authored.TryGetProperty("glossAppend", out _) ? SoundSystemIntentParsing.Text(authored, "glossAppend") : null,
            authored.TryGetProperty("parent", out _) ? SoundSystemIntentParsing.Id(authored, "parent") : null,
            authored.TryGetProperty("slots", out _) ? SoundSystemIntentParsing.Ids(authored, "slots", ordered: false) : null,
            VariantTypeAuthoring.ParseFeatures(authored, ConstructName));
    }
}

/// <summary>Lowers an <see cref="AuthorVariantTypeIntent"/> into a new <c>LexEntryInflType</c> with its labels, slots and features.</summary>
public static class AuthorVariantTypeComposer
{
    private const string ConstructName = "AuthorVariantType";
    private const string Rationale = "Authored by the AuthorVariantType composer.";

    /// <summary>Validates all references and builds the creation operations without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, AuthorVariantTypeIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        SoundSystemAuthoring.RequireName(intent.Name);
        var (ws, wsTag) = VariantTypeAuthoring.RequireWritingSystem(cache, intent.WritingSystem, ConstructName);
        var list = cache.LangProject.LexDbOA?.VariantEntryTypesOA ??
            throw new InvalidOperationException($"'{ConstructName}': the project has no Variant Entry Types list.");

        CanonicalId ownerId;
        IEnumerable<ICmPossibility> siblings;
        if (intent.Parent is { } parentRaw)
        {
            var parentId = LexicalFormAuthoring.Normalize(parentRaw);
            var parent = LexicalFormAuthoring.Resolve<ILexEntryType>(cache, parentId, ConstructName);
            if (!LexEntryInflTypeCreateHandler.IsUnder(parent, list))
                throw new InvalidOperationException(
                    $"'{ConstructName}': parent '{parentId.Value}' does not belong to the project's Variant Entry Types list.");
            ownerId = parentId;
            siblings = parent.SubPossibilitiesOS;
        }
        else
        {
            ownerId = CanonicalId.FromGuid(list.Guid);
            siblings = list.PossibilitiesOS;
        }

        var name = intent.Name.Trim().Normalize(NormalizationForm.FormD);
        VariantTypeAuthoring.RequireUniqueName(siblings, ws, name, null, ConstructName);
        var slots = VariantTypeAuthoring.ValidateSlots(cache, intent.Slots, ConstructName);
        var features = VariantTypeAuthoring.ValidateFeatures(cache, intent.Features, ConstructName);

        var builder = new SoundSystemAuthoring.Builder(mintId, Rationale);
        var created = builder.Create(LexEntryInflTypeOperationKinds.Create, ownerId, new { });
        builder.Text(CmPossibilityNameOperationKinds.SetName, created, cache, ws, name);
        VariantTypeAuthoring.AddOptionalText(builder, cache, ws, wsTag, created,
            CmPossibilityAbbreviationOperationKinds.SetAbbreviation, intent.Abbreviation, "abbreviation", ConstructName);
        VariantTypeAuthoring.AddOptionalText(builder, cache, ws, wsTag, created,
            LexEntryInflTypeGlossPrependOperationKinds.SetGlossPrepend, intent.GlossPrepend, "glossPrepend", ConstructName);
        VariantTypeAuthoring.AddOptionalText(builder, cache, ws, wsTag, created,
            LexEntryInflTypeGlossAppendOperationKinds.SetGlossAppend, intent.GlossAppend, "glossAppend", ConstructName);

        foreach (var slotId in slots)
            builder.Add(LexEntryInflTypeSlotsOperationKinds.AddRefSlots, created, new { member = slotId.Value });

        if (features.Length > 0)
        {
            var featStrucId = builder.Create(LexEntryInflTypeOperationKinds.CreateInflFeats, created, new { });
            foreach (var choice in features)
                VariantTypeAuthoring.AddFeatureChoice(builder, featStrucId, choice);
        }

        return builder.Operations;
    }
}

/// <summary>Shared validation and lowering helpers for irregularly inflected variant type composers.</summary>
internal static class VariantTypeAuthoring
{
    internal static (int Ws, string WsTag) RequireWritingSystem(LcmCache cache, string tag, string constructName)
    {
        var ws = cache.WritingSystemFactory.GetWsFromStr(tag);
        if (string.IsNullOrWhiteSpace(tag) || ws == 0)
            throw new InvalidOperationException(
                $"'{constructName}': writing system tag '{tag}' is not known to this project.");
        return (ws, cache.WritingSystemFactory.GetStrFromWs(ws));
    }

    internal static void RequireUniqueName(
        IEnumerable<ICmPossibility> siblings, int ws, string normalizedName, Guid? excluding, string constructName)
    {
        var clash = siblings.FirstOrDefault(existing =>
            existing.Guid != excluding &&
            string.Equals(existing.Name.get_String(ws)?.Text?.Normalize(NormalizationForm.FormD),
                normalizedName, StringComparison.Ordinal));
        if (clash is not null)
            throw new InvalidOperationException(
                $"'{constructName}': variant type '{normalizedName}' already exists as '{CanonicalId.FromGuid(clash.Guid).Value}'.");
    }

    internal static CanonicalId[] ValidateSlots(LcmCache cache, IReadOnlyList<CanonicalId>? raw, string constructName)
    {
        if (raw is null || raw.Count == 0) return [];
        var normalized = raw.Select(LexicalFormAuthoring.Normalize)
            .OrderBy(id => id.Value, StringComparer.Ordinal).ToArray();
        if (normalized.Select(id => id.ToGuid()).Distinct().Count() != normalized.Length)
            throw new InvalidOperationException($"'{constructName}': 'slots' must not repeat an identity.");
        foreach (var slotId in normalized)
            _ = LexicalFormAuthoring.Resolve<IMoInflAffixSlot>(cache, slotId, constructName);
        return normalized;
    }

    internal static InflectionFeatureChoice[] ValidateFeatures(
        LcmCache cache, IReadOnlyList<InflectionFeatureChoice>? raw, string constructName)
    {
        if (raw is null || raw.Count == 0) return [];
        var system = cache.LangProject.MsFeatureSystemOA ??
            throw new InvalidOperationException($"'{constructName}': the project has no morphosyntactic feature system.");
        var normalized = raw
            .Select(choice => new InflectionFeatureChoice(
                LexicalFormAuthoring.Normalize(choice.Feature),
                LexicalFormAuthoring.Normalize(choice.Value)))
            .OrderBy(choice => choice.Feature.Value, StringComparer.Ordinal)
            .ToArray();
        var seen = new HashSet<Guid>();
        foreach (var choice in normalized)
        {
            if (!seen.Add(choice.Feature.ToGuid()))
                throw new InvalidOperationException(
                    $"'{constructName}': feature '{choice.Feature.Value}' appears more than once.");
            var defn = LexicalFormAuthoring.Resolve<IFsFeatDefn>(cache, choice.Feature, constructName);
            if (defn is not IFsClosedFeature closedFeature || !system.FeaturesOC.Contains(closedFeature))
                throw new InvalidOperationException(
                    $"'{constructName}': '{choice.Feature.Value}' is not a closed feature of the project's morphosyntactic feature system.");
            var value = LexicalFormAuthoring.Resolve<IFsSymFeatVal>(cache, choice.Value, constructName);
            if (!closedFeature.ValuesOC.Contains(value))
                throw new InvalidOperationException(
                    $"'{constructName}': value '{choice.Value.Value}' does not belong to feature '{choice.Feature.Value}'.");
        }
        return normalized;
    }

    internal static IReadOnlyList<InflectionFeatureChoice>? ParseFeatures(JsonElement authored, string constructName)
    {
        if (!authored.TryGetProperty("features", out var array)) return null;
        if (array.ValueKind != JsonValueKind.Array)
            throw new ContractParseException($"'{constructName}': 'features' must be an array of {{feature, value}} objects.");
        var result = new List<InflectionFeatureChoice>();
        foreach (var item in array.EnumerateArray())
        {
            SoundSystemIntentParsing.Object(item, $"{constructName}.features", "feature", "value");
            result.Add(new InflectionFeatureChoice(
                SoundSystemIntentParsing.Id(item, "feature"),
                SoundSystemIntentParsing.Id(item, "value")));
        }
        return result;
    }

    internal static void AddOptionalText(
        SoundSystemAuthoring.Builder builder, LcmCache cache, int ws, string wsTag, CanonicalId target,
        string setKind, string? raw, string fieldName, string constructName)
    {
        if (raw is null) return;
        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"'{constructName}': '{fieldName}', when given, must not be blank.");
        _ = wsTag;
        builder.Text(setKind, target, cache, ws, raw.Trim().Normalize(NormalizationForm.FormD));
    }

    internal static void AddFeatureChoice(
        SoundSystemAuthoring.Builder builder, CanonicalId featStrucId, InflectionFeatureChoice choice)
    {
        var specId = builder.Create(FsFeatStrucFeatureSpecsOperationKinds.CreateFeatureSpecs, featStrucId, new { });
        builder.Add(FsFeatureSpecificationFeatureOperationKinds.SetFeature, specId, new { @ref = choice.Feature.Value });
        builder.Add(FsClosedValueValueOperationKinds.SetValue, specId, new { @ref = choice.Value.Value });
    }

    internal static bool Same(string left, string right) => string.Equals(
        left.Normalize(NormalizationForm.FormD), right.Normalize(NormalizationForm.FormD), StringComparison.Ordinal);
}
