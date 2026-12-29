using System.Collections.Generic;
using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;

namespace SIL.Motif.Runner.Composers;

/// <summary>
/// Names one compound rule and the changes to make: its Disabled value (with the expected current one), the exact
/// exception feature sets of its members, and its result inflection class.
/// </summary>
/// <param name="Target">Canonical id of an existing endocentric or exocentric compound rule.</param>
/// <param name="ExpectedDisabled">The value the project must still hold when the Draft is composed; goes with <paramref name="Disabled"/>.</param>
/// <param name="Disabled">The explicit value to write for the rule's Disabled field.</param>
/// <param name="LeftExceptionFeatures">The exact exception feature set of the left member; an empty list clears it.</param>
/// <param name="RightExceptionFeatures">The exact exception feature set of the right member; an empty list clears it.</param>
/// <param name="ResultInflectionClass">The inflection class the compound takes.</param>
/// <param name="ClearResultInflectionClass">When true, removes the compound's inflection class.</param>
/// <param name="LeftPartOfSpeech">The part of speech the left member takes.</param>
/// <param name="RightPartOfSpeech">The part of speech the right member takes.</param>
/// <param name="InflectBeforeCompounding">Whether the non-head may take a non-final inflectional template before compounding (FieldWorks LT-22721).</param>
/// <param name="DeriveBeforeCompounding">Whether the non-head may take derivational affixes before compounding (sillsdev/machine#676).</param>
/// <param name="ExpectedMaxApps">The repeat count the project must still hold, 1 when none is set; goes with <paramref name="MaxApps"/>.</param>
/// <param name="MaxApps">How many times the rule may apply to one word; endocentric rules only.</param>
public sealed record EditCompoundRuleIntent(CanonicalId Target, bool? ExpectedDisabled, bool? Disabled,
    IReadOnlyList<CanonicalId>? LeftExceptionFeatures = null, IReadOnlyList<CanonicalId>? RightExceptionFeatures = null,
    CanonicalId? ResultInflectionClass = null, bool ClearResultInflectionClass = false,
    CanonicalId? LeftPartOfSpeech = null, CanonicalId? RightPartOfSpeech = null,
    bool? InflectBeforeCompounding = null, bool? DeriveBeforeCompounding = null,
    int? ExpectedMaxApps = null, int? MaxApps = null);

/// <summary>Parses the closed JSON intent for editing one compound rule.</summary>
public static class EditCompoundRuleIntentParser
{
    private const string ConstructName = "EditCompoundRule";

    internal const string NothingToChange = "give 'disabled' with 'expectedDisabled', 'leftExceptionFeatures', " +
        "'rightExceptionFeatures', 'resultInflectionClass', 'clearResultInflectionClass', " +
        "'leftPartOfSpeech', 'rightPartOfSpeech', 'inflectBeforeCompounding', 'deriveBeforeCompounding' or 'maxApps'.";

    /// <summary>Reads the target and the changes; any other property is refused, and so is an intent that changes nothing.</summary>
    public static EditCompoundRuleIntent Parse(JsonElement authored)
    {
        SoundSystemIntentParsing.Object(authored, ConstructName, "target", "expectedDisabled", "disabled",
            "leftExceptionFeatures", "rightExceptionFeatures", "resultInflectionClass", "clearResultInflectionClass",
            "leftPartOfSpeech", "rightPartOfSpeech", "inflectBeforeCompounding", "deriveBeforeCompounding",
            "expectedMaxApps", "maxApps");
        var hasExpected = authored.TryGetProperty("expectedDisabled", out _);
        var hasDisabled = authored.TryGetProperty("disabled", out _);
        if (hasExpected != hasDisabled)
            throw new ContractParseException($"'{ConstructName}': 'expectedDisabled' and 'disabled' go together.");
        var maxApps = OptionalInteger(authored, "maxApps");
        var expectedMaxApps = OptionalInteger(authored, "expectedMaxApps");
        if (expectedMaxApps is not null && maxApps is null)
            throw new ContractParseException($"'{ConstructName}': 'expectedMaxApps' goes with 'maxApps'.");
        var clear = false;
        if (authored.TryGetProperty("clearResultInflectionClass", out var clearValue))
        {
            if (clearValue.ValueKind != JsonValueKind.True)
                throw new ContractParseException($"'{ConstructName}': 'clearResultInflectionClass' must be true when supplied.");
            clear = true;
        }
        var resultClass = authored.TryGetProperty("resultInflectionClass", out _)
            ? SoundSystemIntentParsing.Id(authored, "resultInflectionClass") : (CanonicalId?)null;
        if (resultClass is not null && clear)
            throw new ContractParseException(
                $"'{ConstructName}': give 'resultInflectionClass' or 'clearResultInflectionClass', not both.");
        var intent = new EditCompoundRuleIntent(SoundSystemIntentParsing.Id(authored, "target"),
            hasExpected ? RequiredBoolean(authored, "expectedDisabled") : null,
            hasDisabled ? RequiredBoolean(authored, "disabled") : null,
            authored.TryGetProperty("leftExceptionFeatures", out _)
                ? SoundSystemIntentParsing.Ids(authored, "leftExceptionFeatures", ordered: false) : null,
            authored.TryGetProperty("rightExceptionFeatures", out _)
                ? SoundSystemIntentParsing.Ids(authored, "rightExceptionFeatures", ordered: false) : null,
            resultClass, clear,
            authored.TryGetProperty("leftPartOfSpeech", out _) ? SoundSystemIntentParsing.Id(authored, "leftPartOfSpeech") : null,
            authored.TryGetProperty("rightPartOfSpeech", out _) ? SoundSystemIntentParsing.Id(authored, "rightPartOfSpeech") : null,
            authored.TryGetProperty("inflectBeforeCompounding", out _) ? RequiredBoolean(authored, "inflectBeforeCompounding") : null,
            authored.TryGetProperty("deriveBeforeCompounding", out _) ? RequiredBoolean(authored, "deriveBeforeCompounding") : null,
            expectedMaxApps, maxApps);
        if (!HasChange(intent))
            throw new ContractParseException($"'{ConstructName}': {NothingToChange}");
        return intent;
    }

    internal static bool HasChange(EditCompoundRuleIntent intent) =>
        intent.Disabled is not null || intent.LeftExceptionFeatures is not null || intent.RightExceptionFeatures is not null
        || intent.ResultInflectionClass is not null || intent.ClearResultInflectionClass
        || intent.LeftPartOfSpeech is not null || intent.RightPartOfSpeech is not null
        || intent.InflectBeforeCompounding is not null || intent.DeriveBeforeCompounding is not null
        || intent.MaxApps is not null;

    private static int? OptionalInteger(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number : throw new ContractParseException($"'{ConstructName}': '{propertyName}' must be an integer.");
    }

    private static bool RequiredBoolean(JsonElement authored, string propertyName)
    {
        if (!authored.TryGetProperty(propertyName, out var value) ||
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new ContractParseException(
                $"'{ConstructName}': '{propertyName}' must be a Boolean.");
        return value.GetBoolean();
    }
}
