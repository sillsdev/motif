using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Deletes one stem name that nothing uses. FieldWorks path: Grammar, Category, Stem Names (<c>IPartOfSpeech.StemNamesOC</c>), select
/// the stem name, Delete; its regions go with it (<c>IMoStemName.RegionsOC</c> is owned).
/// </summary>
/// <param name="Target">Canonical id of the stem name.</param>
/// <param name="ExpectedName">A name the stem name must still carry, so the wrong stem name is never deleted.</param>
public sealed record DeleteStemNameIntent(CanonicalId Target, string ExpectedName);

/// <summary>Parses the closed JSON intent for deleting a stem name.</summary>
public static class DeleteStemNameIntentParser
{
    /// <summary>Reads the target and the expected name.</summary>
    public static DeleteStemNameIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "DeleteStemName", "target", "expectedName");
        return new(SoundSystemIntentParsing.Id(authored, "target"), SoundSystemIntentParsing.Text(authored, "expectedName"));
    }
}

/// <summary>
/// Builds the deletion after the name guard, and throws a coded failure naming the users while a stem
/// allomorph, a derivational affix or another stem name still refers to it, so nothing is cleared behind the linguist's back.
/// </summary>
public static class DeleteStemNameComposer
{
    private const string ConstructName = "DeleteStemName";

    /// <summary>Returns the deletion, or throws a coded refusal for a stale name or a stem name still in use.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, DeleteStemNameIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var stemName = Resolve(cache, intent.Target);
        StemNameUse.RequireName(stemName, intent.ExpectedName, intent.Target, ConstructName);
        StemNameUse.RequireUnused(stemName, intent.Target, ConstructName);
        return [new OperationEnvelope(CanonicalId.Mint(), StemNameDeleteOperationKinds.DeleteStemNames,
            target: intent.Target, after: JsonSerializer.SerializeToElement(new { expectedName = intent.ExpectedName }),
            rationale: "Authored by the DeleteStemName composer: no stem allomorph, affix or stem name uses it.")];
    }

    /// <summary>Names the stem name and its regions for review.</summary>
    public static IReadOnlyList<ComposedRelatedObject> ReadAffected(LcmCache cache, DeleteStemNameIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var stemName = Resolve(cache, intent.Target);
        return [new ComposedRelatedObject("stem-name", intent.Target.Value,
            $"{intent.ExpectedName}: deleted with its {stemName.RegionsOC.Count} region(s)")];
    }

    private static IMoStemName Resolve(LcmCache cache, CanonicalId id)
    {
        var stemName = InflectionReferences.StemName(cache, id, ConstructName);
        if (stemName.Owner is not IPartOfSpeech)
            throw new InvalidOperationException($"'{ConstructName}': '{id.Value}' is not a stem name of a part of speech.");
        return stemName;
    }
}
