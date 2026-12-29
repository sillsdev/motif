using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SIL.Motif.Contract.Jobs;

/// <summary>Durable states for worker-owned long-running jobs.</summary>
[JsonConverter(typeof(JobStatusJsonConverter))]
public enum JobStatus
{
    Queued,
    WaitingForBaseline,
    WaitingForProjectHost,
    Running,
    Completed,
    CompletedDryRunOnly,
    CompletedWithAssessmentFailure,
    Failed,
    Cancelled,
    Interrupted,
    StoppedByBudget
}

/// <summary>Closed persisted categories used to decide whether recovery may retry a job.</summary>
[JsonConverter(typeof(JobFailureCategoryJsonConverter))]
public enum JobFailureCategory
{
    None,
    Infrastructure,
    ParserRefusal,
    Cancellation,
    Semantic,
    Unknown,
    ParserKilled,
    OutOfMemory,
    SlotsBusy
}

/// <summary>Canonical JSON/database spellings for the closed failure category set.</summary>
public static class JobFailureCategoryJson
{
    public static string ToWire(JobFailureCategory category) => category switch
    {
        JobFailureCategory.None => "none",
        JobFailureCategory.Infrastructure => "infrastructure",
        JobFailureCategory.ParserRefusal => "parser-refusal",
        JobFailureCategory.ParserKilled => "parser-killed",
        JobFailureCategory.OutOfMemory => "out-of-memory",
        JobFailureCategory.SlotsBusy => "slots-busy",
        JobFailureCategory.Cancellation => "cancellation",
        JobFailureCategory.Semantic => "semantic",
        JobFailureCategory.Unknown => "unknown",
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

    public static JobFailureCategory Parse(string value) => value switch
    {
        "none" => JobFailureCategory.None,
        "infrastructure" => JobFailureCategory.Infrastructure,
        "parser-refusal" => JobFailureCategory.ParserRefusal,
        "parser-killed" => JobFailureCategory.ParserKilled,
        "out-of-memory" => JobFailureCategory.OutOfMemory,
        "slots-busy" => JobFailureCategory.SlotsBusy,
        "cancellation" => JobFailureCategory.Cancellation,
        "semantic" => JobFailureCategory.Semantic,
        "unknown" => JobFailureCategory.Unknown,
        _ => throw new JsonException($"Unknown job failure category '{value}'.")
    };
}

/// <summary>Serializes failure categories as closed JSON strings.</summary>
public sealed class JobFailureCategoryJsonConverter : JsonConverter<JobFailureCategory>
{
    public override JobFailureCategory Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("Job failure category must be a JSON string.");
        return JobFailureCategoryJson.Parse(reader.GetString() ?? string.Empty);
    }

    public override void Write(Utf8JsonWriter writer, JobFailureCategory value, JsonSerializerOptions options) =>
        writer.WriteStringValue(JobFailureCategoryJson.ToWire(value));
}

/// <summary>Canonical JSON spellings for the closed job status set.</summary>
public static class JobStatusJson
{
    public static string ToWire(JobStatus status) => status switch
    {
        JobStatus.Queued => "queued",
        JobStatus.WaitingForBaseline => "waiting-for-baseline",
        JobStatus.WaitingForProjectHost => "waiting-for-project-host",
        JobStatus.Running => "running",
        JobStatus.Completed => "completed",
        JobStatus.CompletedDryRunOnly => "completed-dry-run-only",
        JobStatus.CompletedWithAssessmentFailure => "completed-with-assessment-failure",
        JobStatus.Failed => "failed",
        JobStatus.Cancelled => "cancelled",
        JobStatus.Interrupted => "interrupted",
        JobStatus.StoppedByBudget => "stopped-by-budget",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static JobStatus Parse(string value) => value switch
    {
        "queued" => JobStatus.Queued,
        "waiting-for-baseline" => JobStatus.WaitingForBaseline,
        "waiting-for-project-host" => JobStatus.WaitingForProjectHost,
        "running" => JobStatus.Running,
        "completed" => JobStatus.Completed,
        "completed-dry-run-only" => JobStatus.CompletedDryRunOnly,
        "completed-with-assessment-failure" => JobStatus.CompletedWithAssessmentFailure,
        "failed" => JobStatus.Failed,
        "cancelled" => JobStatus.Cancelled,
        "interrupted" => JobStatus.Interrupted,
        "stopped-by-budget" => JobStatus.StoppedByBudget,
        _ => throw new JsonException($"Unknown job status '{value}'.")
    };
}

/// <summary>Serializes the status contract as closed JSON strings, never enum integers.</summary>
public sealed class JobStatusJsonConverter : JsonConverter<JobStatus>
{
    public override JobStatus Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("Job status must be a JSON string.");
        return JobStatusJson.Parse(reader.GetString() ?? string.Empty);
    }

    public override void Write(Utf8JsonWriter writer, JobStatus value, JsonSerializerOptions options) =>
        writer.WriteStringValue(JobStatusJson.ToWire(value));
}

/// <summary>Checks that structured job documents are JSON objects or arrays; their size is not limited.</summary>
public static class JobJson
{
    // A waiting command reads the same job row again and again; its large documents are checked once.
    private const int RememberedLength = 65_536;
    private static readonly string?[] Valid = new string?[4];
    private static int _next;

    /// <summary>Documents this thread has parsed to check them, for work tests.</summary>
    [ThreadStatic] internal static int ParsedForTest;

    public static void ValidateStructured(string json, string fieldName)
    {
        if (json is null) throw new ArgumentNullException(nameof(json));
        if (json.Length >= RememberedLength)
            foreach (var valid in Valid)
                if (string.Equals(valid, json, StringComparison.Ordinal)) return;
        ParsedForTest++;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                throw new ArgumentException($"{fieldName} must be a JSON object or array.", fieldName);
            if (json.Length >= RememberedLength)
                Valid[(uint)Interlocked.Increment(ref _next) % (uint)Valid.Length] = json;
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"{fieldName} is not valid structured JSON.", fieldName, exception);
        }
    }
}

/// <summary>One durable worker attempt and its bounded workflow documents.</summary>
public sealed record JobRecord(
    string JobId,
    string ProjectKey,
    string Kind,
    JobStatus Status,
    int Attempt,
    string InputJson,
    string? ResultJson,
    string CreatedUtc,
    string UpdatedUtc,
    string? ProgressJson = null,
    string? LineageId = null,
    bool CancellationRequested = false,
    long Version = 0,
    bool DryRunPublished = false,
    string? DryRunJson = null,
    JobFailureCategory FailureCategory = JobFailureCategory.None,
    string? NotBeforeUtc = null,
    string? ArchivedUtc = null,
    string? OwnerId = null,
    string? ClaimToken = null,
    string? LeaseUntilUtc = null,
    string? HeartbeatUtc = null)
{
    public string LogicalJobId => LineageId ?? JobId;

    /// <summary>Whether this row is currently held by a runner whose lease has not run out.</summary>
    /// <remarks>
    /// Held is a fact about time, not about status: a running job whose lease expired is claimable, which
    /// is what lets a runner that stopped breathing have its work taken back rather than stranding it.
    /// </remarks>
    public bool IsHeldAt(string nowUtc) =>
        ClaimToken is not null && LeaseUntilUtc is not null &&
        string.CompareOrdinal(LeaseUntilUtc, nowUtc) > 0;
}
