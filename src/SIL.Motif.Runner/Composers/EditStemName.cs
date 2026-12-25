using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Changes one stem name: renames it, moves it to another part of speech, and adds or removes regions
/// (<c>IMoStemName.RegionsOC</c>, each an <c>IFsFeatStruc</c> of closed feature values). The stem name's id, its users and
/// its other regions stay as they are.
/// </summary>
/// <param name="Target">Canonical id of the stem name.</param>
/// <param name="ExpectedName">A name the stem name must still carry, so a stem name that changed since the intent was written is refused.</param>
/// <param name="Name">The new name, or null to keep it.</param>
/// <param name="WritingSystem">The writing system of <paramref name="Name"/>; required with it.</param>
/// <param name="AddRegions">Regions to add, each a nonempty list of feature and value choices.</param>
/// <param name="RemoveRegions">Regions to remove, each named by its exact feature and value choices.</param>
/// <param name="OwnerPartOfSpeech">Optional new owning part of speech; existing users must stay under it.</param>
public sealed record EditStemNameIntent(CanonicalId Target, string ExpectedName, string? Name, string? WritingSystem,
    IReadOnlyList<IReadOnlyList<InflectionFeatureChoice>> AddRegions,
    IReadOnlyList<IReadOnlyList<InflectionFeatureChoice>> RemoveRegions,
    CanonicalId? OwnerPartOfSpeech = null);

/// <summary>Parses the closed JSON intent for editing a stem name.</summary>
public static class EditStemNameIntentParser
{
    private const string Construct = "EditStemName";

    /// <summary>Reads the guard, optional rename, optional owner move and the region lists.</summary>
    public static EditStemNameIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, Construct, "target", "expectedName", "name", "ws", "addRegions",
            "removeRegions", "ownerPartOfSpeech");
        var hasName = authored.TryGetProperty("name", out _);
        if (hasName != authored.TryGetProperty("ws", out _))
            throw new ContractParseException($"'{Construct}': give 'name' and 'ws' together to rename.");
        var hasOwner = authored.TryGetProperty("ownerPartOfSpeech", out _);
        var add = Regions(authored, "addRegions");
        var remove = Regions(authored, "removeRegions");
        if (!hasName && !hasOwner && add.Count == 0 && remove.Count == 0)
            throw new ContractParseException($"'{Construct}': give a new name (name and ws), ownerPartOfSpeech, addRegions or removeRegions.");
        return new(SoundSystemIntentParsing.Id(authored, "target"), SoundSystemIntentParsing.Text(authored, "expectedName"),
            hasName ? SoundSystemIntentParsing.Text(authored, "name") : null,
            hasName ? SoundSystemIntentParsing.Text(authored, "ws") : null, add, remove,
            hasOwner ? SoundSystemIntentParsing.Id(authored, "ownerPartOfSpeech") : null);
    }

    private static IReadOnlyList<IReadOnlyList<InflectionFeatureChoice>> Regions(JsonElement authored, string name)
    {
        if (!authored.TryGetProperty(name, out var regions)) return [];
        if (regions.ValueKind != JsonValueKind.Array)
            throw new ContractParseException($"'{Construct}': '{name}' must be an array of regions.");
        return regions.EnumerateArray().Select(region =>
        {
            SoundSystemIntentParsing.Object(region, $"{Construct}.{name}", "choices");
            return (IReadOnlyList<InflectionFeatureChoice>)SoundSystemIntentParsing.Array(region, "choices").Select(choice =>
            {
                SoundSystemIntentParsing.Object(choice, $"{Construct}.{name} choice", "feature", "value");
                return new InflectionFeatureChoice(SoundSystemIntentParsing.Id(choice, "feature"),
                    SoundSystemIntentParsing.Id(choice, "value"));
            }).ToArray();
        }).ToArray();
    }
}

/// <summary>Lowers a stem-name edit to region deletions, region creations and a rename, after the name guard.</summary>
public static class EditStemNameComposer
{
    private const string ConstructName = "EditStemName";

    /// <summary>Composes the edit without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditStemNameIntent intent, Func<CanonicalId>? mintId = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var stemName = Resolve(cache, intent.Target);
        StemNameUse.RequireName(stemName, intent.ExpectedName, intent.Target, ConstructName);
        var builder = new SoundSystemAuthoring.Builder(mintId, "Authored by the EditStemName composer.");

        var current = stemName.RegionsOC.Select(region => (Region: region, Key: Key(region))).ToArray();
        var removed = new List<IFsFeatStruc>();
        foreach (var region in intent.RemoveRegions)
        {
            var key = Key(region.Select(choice => (choice.Feature.ToGuid(), choice.Value.ToGuid())));
            var match = current.FirstOrDefault(item => item.Key is not null && item.Key == key);
            if (match.Region is null || removed.Contains(match.Region))
                throw Invalid(intent.Target, match.Region is null
                    ? $"no region of the stem name has exactly these choices to remove: {Describe(region)}."
                    : $"the region {Describe(region)} is named to remove twice.");
            removed.Add(match.Region);
        }

        AuthorStemNameComposer.ValidateRegions(cache, intent.AddRegions, ConstructName);
        var kept = current.Where(item => !removed.Contains(item.Region)).Select(item => item.Key).ToList();
        foreach (var region in intent.AddRegions)
        {
            var key = Key(region.Select(choice => (choice.Feature.ToGuid(), choice.Value.ToGuid())));
            if (kept.Contains(key))
                throw Invalid(intent.Target, $"the stem name already has a region with exactly these choices: {Describe(region)}.");
            kept.Add(key);
        }
        if (kept.Count == 0)
            throw Invalid(intent.Target, "the edit would leave the stem name with no region; add a region in the same call or delete the stem name instead.");

        AuthorStemNameComposer.AddRegions(builder, intent.Target, intent.AddRegions);
        foreach (var region in removed.OrderBy(item => item.Guid))
            builder.Add(StemNameDeleteOperationKinds.DeleteRegions, CanonicalId.FromGuid(region.Guid), new { expectedName = intent.ExpectedName });
        var targetCategory = stemName.Owner as IPartOfSpeech;
        var renameWs = intent.Name is null ? (int?)null : InflectionAuthoring.WritingSystem(cache, intent.WritingSystem!);
        var renameText = intent.Name is null ? null : InflectionAuthoring.Text(intent.Name, "name");
        if (intent.OwnerPartOfSpeech is { } ownerId)
        {
            targetCategory = InflectionReferences.Category(cache, ownerId, ConstructName);
            MoStemNameMoveHandler.Require(cache, stemName, targetCategory, intent.Target, ConstructName);
            foreach (var wsId in stemName.Name.AvailableWritingSystemIds)
            {
                if (renameWs == wsId) continue;
                var text = stemName.Name.get_String(wsId)?.Text;
                if (!string.IsNullOrEmpty(text))
                    InflectionAuthoring.UniqueName(targetCategory.StemNamesOC.Where(other => other != stemName),
                        item => item.Name.get_String(wsId)?.Text, text.Normalize(System.Text.NormalizationForm.FormD));
            }
        }
        if (renameText is not null && renameWs is { } ws)
        {
            if (targetCategory is not null)
                InflectionAuthoring.UniqueName(targetCategory.StemNamesOC.Where(other => other != stemName),
                    item => item.Name.get_String(ws)?.Text, renameText);
            builder.Text(MoStemNameNameOperationKinds.SetName, intent.Target, cache, ws, renameText);
        }
        if (intent.OwnerPartOfSpeech is not null && targetCategory is not null)
        {
            builder.Add(MoStemNameMoveOperationKinds.MoveToOwner, intent.Target, new
            {
                fromOwner = CanonicalId.FromGuid(stemName.Owner!.Guid).Value,
                toOwner = CanonicalId.FromGuid(targetCategory.Guid).Value,
                expectedName = renameText ?? intent.ExpectedName,
            });
        }
        return builder.Operations;
    }

    /// <summary>Returns the stem allomorphs, derivational affixes and stem names that use the stem name, which the edit reaches.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffectedUsers(LcmCache cache, EditStemNameIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        return StemNameUse.Users(Resolve(cache, intent.Target))
            .Select(user => new ComposedRelatedObject(user.Kind, user.Id, user.Text)).ToArray();
    }

    private static IMoStemName Resolve(LcmCache cache, CanonicalId id)
    {
        var stemName = InflectionReferences.StemName(cache, id, ConstructName);
        if (stemName.Owner is not IPartOfSpeech)
            throw new InvalidOperationException($"'{ConstructName}': '{id.Value}' is not a stem name of a part of speech.");
        return stemName;
    }

    /// <summary>A region's order-free identity, or null when it holds a non-closed spec.</summary>
    private static string? Key(IFsFeatStruc region)
    {
        var closed = region.FeatureSpecsOC.OfType<IFsClosedValue>()
            .Where(spec => spec.FeatureRA is not null && spec.ValueRA is not null).ToArray();
        return closed.Length != region.FeatureSpecsOC.Count || closed.Length == 0
            ? null : Key(closed.Select(spec => (spec.FeatureRA.Guid, spec.ValueRA.Guid)));
    }

    private static string Key(IEnumerable<(Guid Feature, Guid Value)> pairs) =>
        string.Join(",", pairs.Select(pair => $"{pair.Feature:D}={pair.Value:D}").Order(StringComparer.Ordinal));

    private static string Describe(IEnumerable<InflectionFeatureChoice> region) =>
        "[" + string.Join(", ", region.Select(choice => $"{choice.Feature.Value}={choice.Value.Value}")) + "]";

    private static InflectionReferenceRefusal Invalid(CanonicalId target, string reason) =>
        new(RefusalCodes.InflectionStemNameRegionInvalid, ConstructName, "stemName", target.Value, reason);
}
