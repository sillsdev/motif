using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Projects;

namespace SIL.Motif.Contract.Jobs;

/// <summary>Requests the durable status of one job in one identified project workspace.</summary>
public sealed record JobStatusRequest
{
    [JsonConstructor]
    public JobStatusRequest(ProjectLocator project, string jobId)
    {
        Project = project ?? throw new ArgumentNullException(nameof(project));
        JobId = RequireJobId(jobId);
    }

    [JsonPropertyOrder(0)] public ProjectLocator Project { get; }
    [JsonPropertyOrder(1)] public string JobId { get; }

    private static string RequireJobId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A valid job id is required.", nameof(value));
        if (value!.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("A job id cannot contain control characters.", nameof(value));
        if (value.Length > 256)
            throw new ArgumentException("The job id exceeds its bound.", nameof(value));
        return value;
    }
}

/// <summary>Reports one durable job fact without implying a live project host or mutation.</summary>
public sealed record JobStatusResponse
{
    [JsonConstructor]
    public JobStatusResponse(string jobId, string projectKey, bool found, string? kind,
        JobStatus? status, int? attempt, string? updatedUtc, bool? cancellationRequested,
        JobFailureCategory? failureCategory, long? version, double? queueOrder = null)
    {
        JobId = RequireNonBlank(jobId, nameof(jobId));
        ProjectKey = RequireNonBlank(projectKey, nameof(projectKey));
        Found = found;
        Kind = kind;
        Status = status;
        Attempt = attempt;
        UpdatedUtc = updatedUtc;
        CancellationRequested = cancellationRequested;
        FailureCategory = failureCategory;
        Version = version;
        QueueOrder = queueOrder;
    }

    [JsonPropertyOrder(0)] public string JobId { get; }
    [JsonPropertyOrder(1)] public string ProjectKey { get; }
    [JsonPropertyOrder(2)] public bool Found { get; }
    [JsonPropertyOrder(3)] public string? Kind { get; }
    [JsonPropertyOrder(4)] public JobStatus? Status { get; }
    [JsonPropertyOrder(5)] public int? Attempt { get; }
    [JsonPropertyOrder(6)] public string? UpdatedUtc { get; }
    [JsonPropertyOrder(7)] public bool? CancellationRequested { get; }
    [JsonPropertyOrder(8)] public JobFailureCategory? FailureCategory { get; }
    [JsonPropertyOrder(9)] public long? Version { get; }

    /// <summary>This job's position in the single ordered run of work, when the caller asked for one.</summary>
    [JsonPropertyOrder(10)] public double? QueueOrder { get; }

    /// <summary>True when the runner that claimed this job stopped, so nothing works on it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [JsonPropertyOrder(15)] public bool ClaimLost { get; init; }

    /// <summary>Typed notes about this job beyond its status, so a script can act on them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(16)] public IReadOnlyList<JobWarning>? Warnings { get; init; }

    /// <summary>Seconds from the Trial command's start to its end, for a completed Trial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(17)] public double? TotalSeconds { get; init; }

    /// <summary>Where <see cref="TotalSeconds"/> went.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(18)] public IReadOnlyList<SIL.Motif.Contract.Responses.TrialPhase>? Phases { get; init; }

    /// <summary>Why a kept before side was refused and parsed again.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(19)] public string? BeforeParsedAgain { get; init; }

    /// <summary>Total non-overlapping seconds the Trial spent waiting for parser or small-lane slots.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(20)] public double? ParserWaitSeconds { get; init; }

    /// <summary>The last word-level progress published by a sequential Trial, if available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(11)] public TrialWordProgress? TrialProgress { get; init; }

    /// <summary>The stage a Parsimony job last published, if available.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(12)] public JobStageProgress? StageProgress { get; init; }

    /// <summary>The registered refusal code a failed job recorded, such as <c>job.parser-unavailable</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(13)] public string? FailureCode { get; init; }

    /// <summary>The sentence a failed job recorded to say why, naming what to do next.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(14)] public string? FailureDetail { get; init; }

    /// <summary>The page of <c>pangloss</c> runs the job made, present only when the read asked for invocations.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyOrder(17)] public PanGlossInvocationPage? PanGlossInvocations { get; init; }

    /// <summary>Words completed when a budget stopped this job.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WordsDone { get; init; }

    /// <summary>Words remaining when a budget stopped this job.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? WordsNotDone { get; init; }

    private static string RequireNonBlank(string? value, string parameterName) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("A nonblank value is required.", parameterName)
            : value!;
}

/// <summary>A typed note about a job's state: a stable code a script can match, and words for a person.</summary>
/// <param name="Code">A stable code such as <c>job.claim-lost</c>.</param>
/// <param name="Message">What it means and what to do, in one or two sentences.</param>
public sealed record JobWarning(string Code, string Message)
{
    /// <summary>The runner that claimed the job stopped, so nothing is working on it.</summary>
    public const string ClaimLostCode = "job.claim-lost";
}

/// <summary>One project's job as it appears in the single cross-project queue <c>jobs list --all</c> reports.</summary>
public sealed record JobQueueEntryResponse
{
    [JsonConstructor]
    public JobQueueEntryResponse(string jobId, string projectKey, string projectPath, string kind,
        JobStatus status, int attempt, string updatedUtc, double queueOrder)
    {
        JobId = jobId;
        ProjectKey = projectKey;
        ProjectPath = projectPath;
        Kind = kind;
        Status = status;
        Attempt = attempt;
        UpdatedUtc = updatedUtc;
        QueueOrder = queueOrder;
    }

    [JsonPropertyOrder(0)] public string JobId { get; }
    [JsonPropertyOrder(1)] public string ProjectKey { get; }
    [JsonPropertyOrder(2)] public string ProjectPath { get; }
    [JsonPropertyOrder(3)] public string Kind { get; }
    [JsonPropertyOrder(4)] public JobStatus Status { get; }
    [JsonPropertyOrder(5)] public int Attempt { get; }
    [JsonPropertyOrder(6)] public string UpdatedUtc { get; }
    [JsonPropertyOrder(7)] public double QueueOrder { get; }
}

/// <summary>
/// Every active job across every Known project, in <see cref="JobQueueEntryResponse.QueueOrder"/> order —
/// the same order <c>JobClaims.Claim</c> takes next, ties broken by job id exactly as the claim breaks them.
/// </summary>
public sealed record JobQueueListResponse
{
    [JsonConstructor]
    public JobQueueListResponse(IReadOnlyList<JobQueueEntryResponse> jobs,
        IReadOnlyList<UnreadableProject>? unreadable = null)
    {
        Jobs = jobs ?? throw new ArgumentNullException(nameof(jobs));
        Unreadable = unreadable is { Count: > 0 } ? unreadable : null;
    }

    [JsonPropertyOrder(0)] public IReadOnlyList<JobQueueEntryResponse> Jobs { get; }

    /// <summary>The Known projects whose store could not be read, so their jobs are missing from <see cref="Jobs"/>.</summary>
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<UnreadableProject>? Unreadable { get; }

    /// <summary>How many active jobs the queue holds, so a page that stops at the budget says how many it leaves.</summary>
    [JsonPropertyOrder(2)] public int Total { get; init; }

    /// <summary>The cursor for the next page, or null at the end.</summary>
    [JsonPropertyOrder(3)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextCursor { get; init; }
}

/// <summary>One Known project whose store a queue read could not open, and why.</summary>
/// <param name="Project">The project's FieldWorks data file.</param>
/// <param name="Unreadable">
/// Why: <c>store-busy</c> when another process held the store, <c>store-needs-upgrade</c> when <c>motif open</c> must
/// upgrade it first, else <c>store-unreadable</c>.
/// </param>
public sealed record UnreadableProject(string Project, string Unreadable)
{
    /// <summary>The reason for an older store that <c>motif open</c> upgrades.</summary>
    public const string NeedsUpgrade = "store-needs-upgrade";
}
