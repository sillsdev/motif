using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Edits an existing irregularly inflected variant type's labels, slots and inflection features in place.</summary>
/// <param name="Target">Canonical id of the <c>LexEntryInflType</c> under the Variant Entry Types list.</param>
/// <param name="WritingSystem">Analysis writing system tag for <paramref name="ExpectedName"/> and any edited text fields.</param>
/// <param name="ExpectedName">Current name in <paramref name="WritingSystem"/>, guarding against stale edits.</param>
/// <param name="Name">New name, or null to keep it.</param>
/// <param name="Abbreviation">New abbreviation, empty string to clear, or null to keep it.</param>
/// <param name="GlossPrepend">New gloss prefix, empty string to clear, or null to keep it.</param>
/// <param name="GlossAppend">New gloss suffix, empty string to clear, or null to keep it.</param>
/// <param name="Slots">Exact replacement slot set (empty clears), or null to keep current slots.</param>
/// <param name="Features">Exact replacement closed feature set (empty clears specs), or null to keep current features.</param>
public sealed record EditVariantTypeIntent(
    CanonicalId Target,
    string WritingSystem,
    string ExpectedName,
    string? Name = null,
    string? Abbreviation = null,
    string? GlossPrepend = null,
    string? GlossAppend = null,
    IReadOnlyList<CanonicalId>? Slots = null,
    IReadOnlyList<InflectionFeatureChoice>? Features = null);

/// <summary>Parses the closed JSON intent for editing an irregularly inflected variant type.</summary>
public static class EditVariantTypeIntentParser
{
    private const string ConstructName = "EditVariantType";

    /// <summary>Reads the target, writing system, expected name, and at least one editable property.</summary>
    public static EditVariantTypeIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "ws", "expectedName",
            "name", "abbreviation", "glossPrepend", "glossAppend", "slots", "features");
        var hasName = authored.TryGetProperty("name", out _);
        var hasAbbreviation = authored.TryGetProperty("abbreviation", out _);
        var hasGlossPrepend = authored.TryGetProperty("glossPrepend", out _);
        var hasGlossAppend = authored.TryGetProperty("glossAppend", out _);
        var hasSlots = authored.TryGetProperty("slots", out _);
        var hasFeatures = authored.TryGetProperty("features", out _);
        if (!hasName && !hasAbbreviation && !hasGlossPrepend && !hasGlossAppend && !hasSlots && !hasFeatures)
            throw new ContractParseException(
                $"'{ConstructName}': give at least one of 'name', 'abbreviation', 'glossPrepend', 'glossAppend', 'slots' or 'features'.");
        return new EditVariantTypeIntent(
            SoundSystemIntentParsing.Id(authored, "target"),
            SoundSystemIntentParsing.Text(authored, "ws"),
            SoundSystemIntentParsing.Text(authored, "expectedName"),
            hasName ? SoundSystemIntentParsing.Text(authored, "name") : null,
            hasAbbreviation ? SoundSystemIntentParsing.Text(authored, "abbreviation") : null,
            hasGlossPrepend ? SoundSystemIntentParsing.Text(authored, "glossPrepend") : null,
            hasGlossAppend ? SoundSystemIntentParsing.Text(authored, "glossAppend") : null,
            hasSlots ? SoundSystemIntentParsing.Ids(authored, "slots", ordered: false) : null,
            VariantTypeAuthoring.ParseFeatures(authored, ConstructName));
    }
}

/// <summary>Lowers an <see cref="EditVariantTypeIntent"/> into minimal in-place updates on an existing <c>LexEntryInflType</c>.</summary>
public static class EditVariantTypeComposer
{
    private const string ConstructName = "EditVariantType";
    private const string Rationale = "Authored by the EditVariantType composer.";

    /// <summary>Diffs each requested field against the current variant type without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(
        LcmCache cache, EditVariantTypeIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (inflType, targetId, ws, wsTag, siblings) = Resolve(cache, intent);
        var currentName = inflType.Name.get_String(ws)?.Text ?? string.Empty;
        if (!VariantTypeAuthoring.Same(currentName, intent.ExpectedName))
            throw new InvalidOperationException(
                $"'{ConstructName}': variant type '{targetId.Value}' is named '{currentName}' in '{wsTag}', " +
                $"not the expected '{intent.ExpectedName}'.");
        if (intent.Name is null && intent.Abbreviation is null && intent.GlossPrepend is null &&
            intent.GlossAppend is null && intent.Slots is null && intent.Features is null)
            throw new InvalidOperationException(
                $"'{ConstructName}': give at least one of 'name', 'abbreviation', 'glossPrepend', 'glossAppend', 'slots' or 'features'.");

        var builder = new SoundSystemAuthoring.Builder(mintId, Rationale);
        if (intent.Name is { } rawName)
        {
            SoundSystemAuthoring.RequireName(rawName);
            var newName = rawName.Trim().Normalize(NormalizationForm.FormD);
            VariantTypeAuthoring.RequireUniqueName(siblings, ws, newName, inflType.Guid, ConstructName);
            if (!VariantTypeAuthoring.Same(currentName, newName))
                builder.Text(CmPossibilityNameOperationKinds.SetName, targetId, cache, ws, newName);
        }

        ApplyMultiText(builder, cache, ws, wsTag, targetId, inflType.Abbreviation, intent.Abbreviation,
            CmPossibilityAbbreviationOperationKinds.SetAbbreviation,
            CmPossibilityAbbreviationOperationKinds.ClearAbbreviation);
        ApplyMultiText(builder, cache, ws, wsTag, targetId, inflType.GlossPrepend, intent.GlossPrepend,
            LexEntryInflTypeGlossPrependOperationKinds.SetGlossPrepend,
            LexEntryInflTypeGlossPrependOperationKinds.ClearGlossPrepend);
        ApplyMultiText(builder, cache, ws, wsTag, targetId, inflType.GlossAppend, intent.GlossAppend,
            LexEntryInflTypeGlossAppendOperationKinds.SetGlossAppend,
            LexEntryInflTypeGlossAppendOperationKinds.ClearGlossAppend);

        if (intent.Slots is { } rawSlots)
        {
            var wanted = VariantTypeAuthoring.ValidateSlots(cache, rawSlots, ConstructName);
            var currentIds = inflType.SlotsRC.Select(item => item.Guid).ToHashSet();
            var wantedIds = wanted.Select(id => id.ToGuid()).ToHashSet();
            foreach (var remove in inflType.SlotsRC.Select(item => CanonicalId.FromGuid(item.Guid))
                         .Where(id => !wantedIds.Contains(id.ToGuid())).OrderBy(id => id.Value, StringComparer.Ordinal))
                builder.Add(LexEntryInflTypeSlotsOperationKinds.RemoveRefSlots, targetId, new { member = remove.Value });
            foreach (var add in wanted.Where(id => !currentIds.Contains(id.ToGuid())))
                builder.Add(LexEntryInflTypeSlotsOperationKinds.AddRefSlots, targetId, new { member = add.Value });
        }

        if (intent.Features is { } rawFeatures)
        {
            var wanted = VariantTypeAuthoring.ValidateFeatures(cache, rawFeatures, ConstructName);
            var structure = inflType.InflFeatsOA;
            if (structure is null)
            {
                if (wanted.Length > 0)
                {
                    var featStrucId = builder.Create(LexEntryInflTypeOperationKinds.CreateInflFeats, targetId, new { });
                    foreach (var choice in wanted)
                        VariantTypeAuthoring.AddFeatureChoice(builder, featStrucId, choice);
                }
            }
            else
            {
                var featStrucId = CanonicalId.FromGuid(structure.Guid);
                var currentSpecs = structure.FeatureSpecsOC.ToArray();
                var wantedMap = wanted.ToDictionary(choice => choice.Feature.ToGuid(), choice => choice.Value.ToGuid());
                var keptFeatures = new HashSet<Guid>();
                foreach (var spec in currentSpecs.OrderBy(item => item.Guid))
                {
                    if (spec is IFsClosedValue closed && closed.FeatureRA is { } feat &&
                        wantedMap.TryGetValue(feat.Guid, out var wantedVal) && closed.ValueRA?.Guid == wantedVal)
                    {
                        keptFeatures.Add(feat.Guid);
                        continue;
                    }
                    builder.Add(FsFeatStrucFeatureSpecsOperationKinds.DeleteFeatureSpecs,
                        CanonicalId.FromGuid(spec.Guid), new { });
                }
                foreach (var choice in wanted.Where(item => !keptFeatures.Contains(item.Feature.ToGuid())))
                    VariantTypeAuthoring.AddFeatureChoice(builder, featStrucId, choice);
            }
        }

        return builder.Operations;
    }

    /// <summary>Returns the variant references and morph bundles that currently use this variant type.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, EditVariantTypeIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var (inflType, _, _, _, _) = Resolve(cache, intent);
        return inflType.ReferringObjects
            .Where(user => user is ILexEntryRef || user is IWfiMorphBundle bundle && bundle.InflTypeRA?.Guid == inflType.Guid)
            .Select(user => new ComposedRelatedObject(
                user.ClassName,
                CanonicalId.FromGuid(user.Guid).Value,
                user switch
                {
                    ILexEntryRef reference when reference.Owner is ILexEntry entry => entry.HeadWord.Text,
                    IWfiMorphBundle bundle when bundle.OwnerOfClass<IWfiWordform>() is { } wordform =>
                        wordform.Form.BestVernacularAlternative.Text,
                    _ => user.ShortName,
                }))
            .OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static (ILexEntryInflType InflType, CanonicalId Id, int Ws, string WsTag, IEnumerable<ICmPossibility> Siblings)
        Resolve(LcmCache cache, EditVariantTypeIntent intent)
    {
        var (ws, wsTag) = VariantTypeAuthoring.RequireWritingSystem(cache, intent.WritingSystem, ConstructName);
        var list = cache.LangProject.LexDbOA?.VariantEntryTypesOA ??
            throw new InvalidOperationException($"'{ConstructName}': the project has no Variant Entry Types list.");
        var targetId = LexicalFormAuthoring.Normalize(intent.Target);
        var raw = LexicalFormAuthoring.Resolve<ICmObject>(cache, targetId, ConstructName);
        if (raw is not ILexEntryInflType inflType)
            throw new InvalidOperationException(
                $"'{ConstructName}': '{targetId.Value}' is not an irregularly inflected variant type (LexEntryInflType).");
        if (!LexEntryInflTypeCreateHandler.IsUnder(inflType, list))
            throw new InvalidOperationException(
                $"'{ConstructName}': '{targetId.Value}' does not belong to the project's Variant Entry Types list.");
        IEnumerable<ICmPossibility> siblings = inflType.Owner switch
        {
            ICmPossibilityList owningList => owningList.PossibilitiesOS,
            ICmPossibility parent => parent.SubPossibilitiesOS,
            _ => [],
        };
        return (inflType, targetId, ws, wsTag, siblings);
    }

    private static void ApplyMultiText(
        SoundSystemAuthoring.Builder builder, LcmCache cache, int ws, string wsTag, CanonicalId targetId,
        SIL.LCModel.Core.KernelInterfaces.ITsMultiString accessor, string? raw, string setKind, string clearKind)
    {
        if (raw is null) return;
        var current = accessor.get_String(ws)?.Text ?? string.Empty;
        var next = raw.Trim().Normalize(NormalizationForm.FormD);
        if (VariantTypeAuthoring.Same(current, next)) return;
        if (next.Length == 0)
            builder.Add(clearKind, targetId, new { ws = wsTag });
        else
            builder.Text(setKind, targetId, cache, ws, next);
    }
}
