using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Review;

/// <summary>Why a Trial's gate is not green. The set is closed: every hold the gate reports is one of these.</summary>
[JsonConverter(typeof(StrictStringEnumConverter<TrialHoldKind>))]
public enum TrialHoldKind
{
    [JsonStringEnumMemberName("lost-words")] LostWords,
    [JsonStringEnumMemberName("unnamed-lost-words")] UnnamedLostWords,
    [JsonStringEnumMemberName("no-corpus-words")] NoCorpusWords,
    [JsonStringEnumMemberName("no-baseline-parse")] NoBaselineParse,
    [JsonStringEnumMemberName("max-words")] MaxWords,
    [JsonStringEnumMemberName("no-measured-words")] NoMeasuredWords,
    [JsonStringEnumMemberName("not-measured-cases")] NotMeasuredCases,
    [JsonStringEnumMemberName("run-interrupted")] RunInterrupted,
    [JsonStringEnumMemberName("changed-canary-words")] ChangedCanaryWords,
    [JsonStringEnumMemberName("stopped-words")] StoppedWords,
    [JsonStringEnumMemberName("stopped-cases")] StoppedCases,
    [JsonStringEnumMemberName("uncomparable-canary-words")] UncomparableCanaryWords,
    [JsonStringEnumMemberName("held-words")] HeldWords,
    [JsonStringEnumMemberName("doubled-words")] DoubledWords,
    [JsonStringEnumMemberName("split-listed-words")] SplitListedWords,
    [JsonStringEnumMemberName("unidentified-reading")] UnidentifiedReading,
    [JsonStringEnumMemberName("gate-policy")] GatePolicy,
    [JsonStringEnumMemberName("unjudged-open-words")] UnjudgedOpenWords,
    [JsonStringEnumMemberName("open-words")] OpenWords,
    [JsonStringEnumMemberName("parser-work")] ParserWork,
    [JsonStringEnumMemberName("dropped-grammar")] DroppedGrammar,
    [JsonStringEnumMemberName("unchecked-grammar")] UncheckedGrammar,
    [JsonStringEnumMemberName("lost-gold-readings")] LostGoldReadings,
}

/// <summary>One kind of hold on a Trial's gate, decided once by <see cref="TrialGateEvaluation"/>.</summary>
/// <param name="Kind">Which hold.</param>
/// <param name="Count">How many words, cases or findings it covers.</param>
/// <param name="Words">The first <see cref="TrialGateEvaluation.MaxNamedHeldWords"/> words in ordinal order; empty when the hold names none.</param>
/// <param name="Remedy">The command or step that clears it.</param>
/// <param name="Waiver">The declaration option that would cover it, or null when none does.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TrialHold(
    [property: JsonRequired] TrialHoldKind Kind,
    [property: JsonRequired] long Count,
    [property: JsonRequired] IReadOnlyList<string> Words,
    [property: JsonRequired] string Remedy,
    [property: JsonRequired]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Waiver) : IJsonOnDeserialized, IJsonOnSerializing
{
    /// <summary>A sample of the causes of the lost readings, for <see cref="TrialHoldKind.LostGoldReadings"/> alone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TrialLostCause>? Causes { get; init; }

    void IJsonOnDeserialized.OnDeserialized() => Validate();
    void IJsonOnSerializing.OnSerializing() => Validate();

    private void Validate()
    {
        if (!Enum.IsDefined(Kind) || Count is < 0 or > 9007199254740991L || Words is null ||
            Words.Any(item => item is null) || Remedy is null)
            throw new JsonException("Invalid TrialHold.");
    }
}
