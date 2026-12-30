using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The words every "no Baseline yet" refusal ends with: the command that captures one. CLI and MCP get the same text
/// because it is built here, before either renders it.
/// </summary>
public static class BaselineAdvice
{
    /// <summary>The command that captures a Baseline.</summary>
    public const string CaptureCommand = "motif baseline capture --project <fwdata>";

    /// <summary><paramref name="lead"/>, then the capture command.</summary>
    /// <param name="lead">What the verb could not do, as a sentence that does not name the command.</param>
    /// <param name="_">The project; the advice is the same for every project.</param>
    public static string Missing(string lead, string _) => lead + " Run: " + CaptureCommand;

    /// <summary>
    /// Returns a retry-safe <see cref="RefusalCodes.BaselineBusy"/> refusal naming the active capture job when a
    /// <c>baseline-refresh</c> job is queued, waiting or running for <paramref name="project"/>; otherwise null.
    /// </summary>
    internal static Refusal? BusyIfCapturing(MotifDatabase database, ProjectLocator project)
    {
        if (ActiveRefreshJob(database, ProjectWorkspaceKey.Compute(project)) is not { } active)
            return null;
        var verb = active.Status == JobStatus.Running ? "running" : "queued";
        return new Refusal(
            RefusalCodes.BaselineBusy,
            FailureReason.Busy,
            $"A Baseline capture is currently {verb} (job {active.JobId}). Retry once it finishes.",
            new Dictionary<string, string>
            {
                ["jobId"] = active.JobId,
                ["jobStatus"] = JobStatusJson.ToWire(active.Status),
            });
    }

    /// <summary>
    /// Returns <see cref="BusyIfCapturing"/> when a <c>baseline-refresh</c> job is active, otherwise the standard
    /// missing-Baseline refusal with <paramref name="code"/>, <paramref name="reason"/> and <paramref name="lead"/>.
    /// </summary>
    internal static Refusal Unavailable(MotifDatabase database, ProjectLocator project, string code, string lead,
        FailureReason reason = FailureReason.Refused) =>
        BusyIfCapturing(database, project)
        ?? new Refusal(code, reason, Missing(lead, project.FullFwDataPath));

    internal static JobHeader? ActiveRefreshJob(MotifDatabase database, string workspaceKey)
    {
        var headers = new JobRepository(database).ListHeadersByProjectAndKind(workspaceKey, JobCommands.BaselineRefreshKind);
        return headers.LastOrDefault(header => header.Status == JobStatus.Running)
            ?? headers.LastOrDefault(header => header.Status is JobStatus.Queued
                or JobStatus.WaitingForBaseline or JobStatus.WaitingForProjectHost);
    }
}
