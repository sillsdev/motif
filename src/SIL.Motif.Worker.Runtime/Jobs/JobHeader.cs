using SIL.Motif.Contract.Jobs;

namespace SIL.Motif.Worker.Jobs;

/// <summary>One job's identity and lifecycle facts with no payload text, so a project's jobs list without holding their documents.</summary>
/// <param name="JobId">The job id.</param>
/// <param name="ProjectKey">The project the job belongs to.</param>
/// <param name="Kind">The job kind.</param>
/// <param name="Status">The job's status.</param>
/// <param name="CreatedUtc">When the job was queued.</param>
/// <param name="UpdatedUtc">When the job last changed.</param>
/// <param name="DryRunPublished">Whether the job published its Dry Run.</param>
/// <param name="HasResult">Whether the job stored a result document.</param>
/// <param name="HasDryRun">Whether the job stored a Dry Run document.</param>
public sealed record JobHeader(string JobId, string ProjectKey, string Kind, JobStatus Status, string CreatedUtc,
    string UpdatedUtc, bool DryRunPublished, bool HasResult, bool HasDryRun);

/// <summary>A Trial job's header with the Proposal it measured and its sample kind, both read by SQLite from the stored input.</summary>
/// <param name="Header">The job's payload-free facts.</param>
/// <param name="ProposalId">The measured Proposal's id, or null when the stored input names none that can be read.</param>
/// <param name="Sample">The sample kind recorded when the Trial was queued; null for a Trial queued before it was recorded.</param>
public sealed record TrialJobListing(JobHeader Header, string? ProposalId, string? Sample)
{
    /// <summary>The job id.</summary>
    public string JobId => Header.JobId;

    /// <summary>The job's status.</summary>
    public JobStatus Status => Header.Status;
}
