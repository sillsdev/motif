using System;
using System.Collections.Generic;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Sets the part of speech of one affix analysis (inflectional, derivational or unclassified); <c>null</c> for the
/// expected value denotes none today. A derivational analysis has two categories, so it also names <paramref name="Side"/>.
/// A stem analysis is set with <c>compose-set-stem-part-of-speech</c>, a compound rule's members with <c>compose-edit-compound-rule</c>.
/// </summary>
/// <param name="Target">Canonical id of the affix analysis.</param>
/// <param name="ExpectedPartOfSpeech">The category the analysis must still have, or null when it has none.</param>
/// <param name="PartOfSpeech">The category to set, or null to leave a derivational analysis's To category empty.</param>
/// <param name="Side"><c>from</c> (the category it attaches to) or <c>to</c> (the category it makes); only for a derivational analysis.</param>
public sealed record EditAffixPartOfSpeechIntent(CanonicalId Target, CanonicalId? ExpectedPartOfSpeech,
    CanonicalId? PartOfSpeech, string? Side = null);

/// <summary>Parses the closed JSON intent for editing an affix analysis's part of speech.</summary>
public static class EditAffixPartOfSpeechIntentParser
{
    private const string ConstructName = "EditAffixPartOfSpeech";

    /// <summary>Reads the target, the nullable expected and new values, and the optional side.</summary>
    public static EditAffixPartOfSpeechIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "expectedPartOfSpeech", "partOfSpeech", "side");
        if (!authored.TryGetProperty("expectedPartOfSpeech", out var expected))
            throw new ContractParseException($"'{ConstructName}': 'expectedPartOfSpeech' is required and must be an identity or null.");
        if (!authored.TryGetProperty("partOfSpeech", out var wanted))
            throw new ContractParseException($"'{ConstructName}': 'partOfSpeech' is required and must be an identity or null.");
        string? side = null;
        if (authored.TryGetProperty("side", out _))
        {
            side = SoundSystemIntentParsing.Text(authored, "side");
            if (side is not ("from" or "to"))
                throw new ContractParseException($"'{ConstructName}': 'side' must be 'from' or 'to'.");
        }
        if (wanted.ValueKind == JsonValueKind.Null && side != "to")
            throw new ContractParseException($"'{ConstructName}': only a derivational analysis's 'to' category can be left empty " +
                "(\"partOfSpeech\": null with \"side\": \"to\").");
        return new(LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "target")),
            expected.ValueKind == JsonValueKind.Null ? null
                : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "expectedPartOfSpeech")),
            wanted.ValueKind == JsonValueKind.Null ? null
                : LexicalFormAuthoring.Normalize(SoundSystemIntentParsing.Id(authored, "partOfSpeech")), side);
    }
}

/// <summary>
/// Builds the one part-of-speech write after the expected-value guard. What the change does to the
/// analysis's class, features or slots is no reason to stop: the Dry Run warning names them (<see cref="MsaCategoryChangeWarnings"/>).
/// </summary>
public static class EditAffixPartOfSpeechComposer
{
    private const string ConstructName = "EditAffixPartOfSpeech";

    /// <summary>Returns the write, no operation when the analysis already has the category, or throws on a refusal.</summary>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, EditAffixPartOfSpeechIntent intent)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(intent);
        var msa = LexicalFormAuthoring.Resolve<ICmObject>(cache, intent.Target, ConstructName);
        var category = intent.PartOfSpeech is { } named
            ? LexicalFormAuthoring.Resolve<IPartOfSpeech>(cache, named, ConstructName)
            : null;
        string kind;
        IPartOfSpeech? current;
        switch (msa)
        {
            case IMoStemMsa:
                throw new InvalidOperationException($"'{ConstructName}': '{intent.Target.Value}' is a stem analysis. " +
                    "Set a stem's category with compose-set-stem-part-of-speech, or a compound rule's member with compose-edit-compound-rule.");
            case IMoInflAffMsa infl:
                RequireNoSide(intent, "an inflectional");
                (kind, current) = (MoInflAffMsaPartOfSpeechOperationKinds.SetPartOfSpeech, infl.PartOfSpeechRA);
                break;
            case IMoUnclassifiedAffixMsa unclassified:
                RequireNoSide(intent, "an unclassified");
                (kind, current) = (MoUnclassifiedAffixMsaPartOfSpeechOperationKinds.SetPartOfSpeech, unclassified.PartOfSpeechRA);
                break;
            case IMoDerivAffMsa derivational:
                (kind, current) = intent.Side switch
                {
                    "from" => (MoDerivAffMsaFromPartOfSpeechOperationKinds.SetFromPartOfSpeech, derivational.FromPartOfSpeechRA),
                    "to" => (MoDerivAffMsaToPartOfSpeechOperationKinds.SetToPartOfSpeech, derivational.ToPartOfSpeechRA),
                    _ => throw new InvalidOperationException($"'{ConstructName}': '{intent.Target.Value}' is a derivational analysis, " +
                        "which has two categories; give 'side' as 'from' (the category it attaches to) or 'to' (the category it makes)."),
                };
                break;
            default:
                throw new InvalidOperationException(
                    $"'{ConstructName}': '{intent.Target.Value}' is not an affix analysis (it is a {msa.ClassName}).");
        }
        if (current?.Guid != intent.ExpectedPartOfSpeech?.ToGuid())
            throw new InvalidOperationException(
                $"'{ConstructName}': the analysis's part of speech is {(current is null ? "none" : CanonicalId.FromGuid(current.Guid).Value)}, " +
                $"not the expected {(intent.ExpectedPartOfSpeech is null ? "none" : intent.ExpectedPartOfSpeech.Value.Value)}.");
        if (current?.Guid == category?.Guid) return [];
        if (category is null)
        {
            // FieldWorks holds an empty To category (its MSA dialog offers it); the parser then keeps the base's category.
            if (msa is not IMoDerivAffMsa || intent.Side != "to")
                throw new InvalidOperationException($"'{ConstructName}': only a derivational analysis's 'to' category can be left empty.");
            return [new(CanonicalId.Mint(), MoDerivAffMsaToPartOfSpeechOperationKinds.ClearToPartOfSpeech, target: intent.Target,
                after: JsonSerializer.SerializeToElement(new { }),
                rationale: "Authored by the EditAffixPartOfSpeech composer: the affix makes no category of its own.")];
        }
        return [new(CanonicalId.Mint(), kind, target: intent.Target,
            after: JsonSerializer.SerializeToElement(new { @ref = intent.PartOfSpeech!.Value.Value }),
            rationale: "Authored by the EditAffixPartOfSpeech composer: the affix analysis takes the named part of speech.")];
    }

    private static void RequireNoSide(EditAffixPartOfSpeechIntent intent, string what)
    {
        if (intent.Side is not null)
            throw new InvalidOperationException($"'{ConstructName}': {what} analysis has one category; leave out 'side'.");
    }
}
