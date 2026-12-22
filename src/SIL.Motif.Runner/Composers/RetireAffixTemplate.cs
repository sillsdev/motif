using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Retires one inflectional affix template.</summary>
/// <param name="Template">The template to delete.</param>
public sealed record RetireAffixTemplateIntent(CanonicalId Template);

/// <summary>Parses the closed JSON intent for retiring a template.</summary>
public static class RetireAffixTemplateIntentParser
{
    /// <summary>Reads the template; it is required.</summary>
    public static RetireAffixTemplateIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, "RetireAffixTemplate", "template");
        return new(SoundSystemIntentParsing.Id(authored, "template"));
    }
}

/// <summary>
/// Lowers a template retirement to one <see cref="AffixTemplateDeleteOperationKinds.DeleteAffixTemplates"/>. As in
/// FieldWorks, a template that still lists slots can be deleted: the slots and their affixes stay.
/// </summary>
public static class RetireAffixTemplateComposer
{
    private const string ConstructName = "RetireAffixTemplate";
    private const string Rationale = "Authored by the RetireAffixTemplate composer: the slots and affixes stay.";

    /// <summary>Composes the retirement without mutating the caller's project.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, RetireAffixTemplateIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var template = ReferenceFieldLowering.Resolve<IMoInflAffixTemplate>(cache, intent.Template, ConstructName);
        AffixTemplateUse.RequireUnused(template, intent.Template, ConstructName);
        return [new(CanonicalId.Mint(), AffixTemplateDeleteOperationKinds.DeleteAffixTemplates,
            target: intent.Template, after: JsonSerializer.SerializeToElement(new { }), rationale: Rationale)];
    }
}
