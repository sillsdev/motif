using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Commands;

namespace SIL.Motif.Contract.Responses;

/// <summary>Why one command refused, in a form a caller can branch on.</summary>
/// <remarks>
/// A closed set, because a reason is a promise. A consumer that meets one it does not recognise falls
/// back to the class its exit code names, which is why the retry decision lives on the code and not here.
/// </remarks>
public enum FailureReason
{
    /// <summary>The invocation was malformed: an absent flag, or a value that is not what it claims.</summary>
    InvalidArgument,

    /// <summary>The request named something that is not there.</summary>
    NotFound,

    /// <summary>Well-formed, and refused: a failed precondition, a policy denial, or drift.</summary>
    Refused,

    /// <summary>The caller asked to stop; nothing was recorded.</summary>
    Cancelled,

    /// <summary>The Assessment exceeded its whole-run time limit.</summary>
    StoppedByBudget,

    /// <summary>Well-formed, and not attemptable now: a held lock, a busy store, a lease elsewhere.</summary>
    Busy,

    /// <summary>The store disagrees with itself. Not the caller's doing, and not fixed by retrying.</summary>
    StoreInconsistent,

    /// <summary>Motif itself failed. No check of the store found damage, and repeating the call is not expected to help.</summary>
    InternalError,
}

/// <summary>The single object a failed command emits under <c>--json</c>.</summary>
/// <remarks>
/// <see cref="Code"/> is optional, on construction and on the wire, because <see cref="Reason"/> alone is
/// enough to decide retry policy and exit code: a caller that only needs the closed class never has to
/// supply or read a code. A consumer that wants to branch more finely than the reason reads
/// <see cref="Code"/> when present and falls back to <see cref="Reason"/> when it is absent.
/// </remarks>
public sealed record FailureEnvelope
{
    [JsonConstructor]
    public FailureEnvelope(FailureReason reason, string message,
        IReadOnlyDictionary<string, string>? detail = null, string? code = null,
        ParserCompileDiagnostic? parserDiagnostic = null, string? next = null,
        string? jobId = null)
    {
        Reason = reason;
        Message = string.IsNullOrWhiteSpace(message)
            ? throw new ArgumentException("A failure message is required.", nameof(message))
            : message;
        Detail = detail;
        Code = code;
        ParserDiagnostic = parserDiagnostic;
        Next = next;
        JobId = !string.IsNullOrWhiteSpace(jobId) ? jobId
            : detail is not null && detail.TryGetValue("jobId", out var detailJobId) && !string.IsNullOrWhiteSpace(detailJobId)
                ? detailJobId
                : null;
    }

    /// <summary>Always false, so a reader that captured both streams can tell them apart.</summary>
    [JsonPropertyOrder(0)] public bool Ok => false;

    /// <summary>The refusal's stable code, when the command that produced it had one to give.</summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; }

    [JsonPropertyOrder(2)] public FailureReason Reason { get; }

    /// <summary>The same wording a human sees, unchanged.</summary>
    [JsonPropertyOrder(3)] public string Message { get; }

    /// <summary>What to do instead: the same steering sentence MCP returns, with any command written as a <c>motif</c> line.</summary>
    [JsonPropertyOrder(4)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Next { get; }

    /// <summary>The refusal's facts. A value under a key in <see cref="RefusalText.JsonDetailKeys"/> is JSON text and is written as that JSON (an array), whole.</summary>
    [JsonPropertyOrder(5)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(DetailConverter))]
    public IReadOnlyDictionary<string, string>? Detail { get; }

    /// <summary>Whether the caller can safely repeat the refused request unchanged without guessing whether a partial write happened.</summary>
    [JsonPropertyOrder(6)]
    public bool RetrySafe => IsRetrySafe(Reason);

    /// <summary>The durable job id associated with the refused operation, when one is known.</summary>
    [JsonPropertyOrder(7)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JobId { get; }

    /// <summary>Whether a failure with <paramref name="reason"/> is safe to repeat unchanged without guessing partial writes.</summary>
    public static bool IsRetrySafe(FailureReason reason) => reason == FailureReason.Busy;

    private sealed class DetailConverter : JsonConverter<IReadOnlyDictionary<string, string>>
    {
        public override IReadOnlyDictionary<string, string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("detail must be an object.");
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var key = reader.GetString()!;
                reader.Read();
                result[key] = reader.TokenType == JsonTokenType.String ? reader.GetString()! : JsonDocument.ParseValue(ref reader).RootElement.GetRawText();
            }
            return result;
        }

        private static JsonDocument? TryParse(string text)
        {
            try { return JsonDocument.Parse(text); }
            catch (JsonException) { return null; }
        }

        public override void Write(Utf8JsonWriter writer, IReadOnlyDictionary<string, string> value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            foreach (var (key, text) in value)
            {
                writer.WritePropertyName(key);
                var document = RefusalText.JsonDetailKeys.Contains(key) ? TryParse(text) : null;
                if (document is null) writer.WriteStringValue(text);
                else
                {
                    using (document) document.RootElement.WriteTo(writer);
                }
            }
            writer.WriteEndObject();
        }
    }

    /// <summary>Fatal grammar issues and raw parser output, retained for humans and machine readers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParserCompileDiagnostic? ParserDiagnostic { get; }

    /// <summary>The exit code of a waited Trial whose gate is <c>loss</c>; distinct from every <see cref="ExitCodeFor"/> value.</summary>
    public const int TrialLossExitCode = 6;

    /// <summary>The exit code of <c>guide check</c> when a <c>motif-query</c> block's count is outside its <c>expect</c>; distinct from every <see cref="ExitCodeFor"/> value and from <see cref="TrialLossExitCode"/>.</summary>
    public const int GuideCountMismatchExitCode = 7;

    /// <summary>The exit code of <c>jobs wait</c> when the job ended failed, interrupted or with an Assessment failure; its status is on stdout. Folds into the exit 0 a failed job used to get, so a lane need not grep the status.</summary>
    public const int JobFailedExitCode = 8;

    /// <summary>The exit code of <c>jobs wait</c> when the job ended cancelled; its status is on stdout. Folds into the exit 0 a cancelled job used to get.</summary>
    public const int JobCancelledExitCode = 9;

    /// <summary>The exit code of a waited Trial whose gate was completely measured and holds only for review or declaration; distinct from every <see cref="ExitCodeFor"/> value and from <see cref="TrialLossExitCode"/>.</summary>
    public const int TrialHeldExitCode = 10;

    /// <summary>The process exit code this reason maps to.</summary>
    /// <remarks>
    /// Kept beside the reason so the two cannot drift. The split that earns its keep is
    /// <see cref="FailureReason.Refused"/> against <see cref="FailureReason.Busy"/>: an agent must not
    /// retry a refusal, and must be free to retry a lock.
    /// </remarks>
    public static int ExitCodeFor(FailureReason reason) => reason switch
    {
        FailureReason.InvalidArgument => 1,
        FailureReason.NotFound => 2,
        FailureReason.Refused => 2,
        FailureReason.Cancelled => 2,
        FailureReason.StoppedByBudget => 5,
        FailureReason.Busy => 3,
        FailureReason.StoreInconsistent => 4,
        FailureReason.InternalError => 4,
        _ => 4,
    };
}
