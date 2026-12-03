using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Responses;

/// <summary>What <c>proposal trial</c> answers: one JSON object, the summary, the written file's receipt, the check or the refreshed summary.</summary>
/// <param name="Json">The answer as compact JSON.</param>
/// <param name="Green">False when a check ran and its state is not green; the answer is still whole.</param>
[JsonConverter(typeof(ProposalTrialAnswerConverter))]
public sealed record ProposalTrialAnswer(string Json, bool Green = true);

/// <summary>Writes the answer as the JSON object it already holds.</summary>
public sealed class ProposalTrialAnswerConverter : JsonConverter<ProposalTrialAnswer>
{
    /// <inheritdoc />
    public override ProposalTrialAnswer Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException("A proposal trial answer is written, never read.");

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, ProposalTrialAnswer value, JsonSerializerOptions options) =>
        writer.WriteRawValue(value.Json);
}
