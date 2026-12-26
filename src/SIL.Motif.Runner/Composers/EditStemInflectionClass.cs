using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>Changes one stem MSA's inflection class; null denotes no class, clearFeatures deletes MsFeatures.</summary>
public sealed record EditStemInflectionClassIntent(CanonicalId Target, CanonicalId? ExpectedInflectionClass,
    CanonicalId? InflectionClass, bool ClearFeatures = false);

/// <summary>Parses a closed stem class edit with required nullable expected and desired identities.</summary>
public static class EditStemInflectionClassIntentParser
{
    public static EditStemInflectionClassIntent Parse(JsonElement input)
    {
        SoundSystemIntentParsing.Object(input, "EditStemInflectionClass",
            "target", "expectedInflectionClass", "inflectionClass", "clearFeatures");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, "target")),
            NullableId(input, "expectedInflectionClass"), NullableId(input, "inflectionClass"),
            OptionalBoolean(input, "clearFeatures"));
    }

    private static CanonicalId? NullableId(JsonElement input, string field)
    {
        if (!input.TryGetProperty(field, out var value))
            throw new ContractParseException($"'{field}' is required and must be an identity or null.");
        return value.ValueKind == JsonValueKind.Null ? null
            : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(input, field));
    }

    private static bool OptionalBoolean(JsonElement input, string field)
    {
        if (!input.TryGetProperty(field, out var value)) return false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ContractParseException($"'{field}' must be a boolean.");
        return value.GetBoolean();
    }
}

/// <summary>Sets or clears a stem MSA's class using classes owned by its part of speech or an ancestor.</summary>
public static class EditStemInflectionClassComposer
{
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditStemInflectionClassIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var msa = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Target, "EditStemInflectionClass")
            as IMoStemMsa ?? throw new InvalidOperationException("The target must be a stem analysis.");
        var category = msa.PartOfSpeechRA
            ?? throw new InvalidOperationException("The stem analysis has no part of speech.");
        if (msa.InflectionClassRA?.Guid != intent.ExpectedInflectionClass?.ToGuid())
            throw new InvalidOperationException("The stem analysis's class differs from the expected inflection class.");
        if (intent.InflectionClass is { } desired)
        {
            var cls = LexicalFormAuthoring.Resolve<IMoInflClass>(cache, desired, "EditStemInflectionClass");
            if (!LexicalFormAuthoring.InCategoryOrAncestor(InflectionAuthoring.OwningCategory(cls), category))
                throw new InvalidOperationException("The class must belong to the part of speech or one of its ancestors.");
        }
        var target = LexicalFormAuthoring.Normalize(intent.Target);
        var operations = new List<OperationEnvelope>();
        if (intent.ExpectedInflectionClass?.ToGuid() != intent.InflectionClass?.ToGuid())
        {
            var kind = intent.InflectionClass is null
                ? MoStemMsaInflectionClassOperationKinds.ClearInflectionClass
                : MoStemMsaInflectionClassOperationKinds.SetInflectionClass;
            var after = intent.InflectionClass is { } clsId
                ? JsonSerializer.SerializeToElement(new { @ref = LexicalFormAuthoring.Normalize(clsId).Value })
                : JsonSerializer.SerializeToElement(new { });
            operations.Add(new(CanonicalId.Mint(), kind, target: target, after: after,
                rationale: "Authored by the EditStemInflectionClass composer."));
        }
        if (intent.ClearFeatures && msa.MsFeaturesOA is not null)
            operations.Add(new(CanonicalId.Mint(), MoStemMsaMsFeaturesOperationKinds.DeleteMsFeatures,
                target: target, after: JsonSerializer.SerializeToElement(new { }),
                rationale: "Authored by the EditStemInflectionClass composer."));
        return operations;
    }
}
