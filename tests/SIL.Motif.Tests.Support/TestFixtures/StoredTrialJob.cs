using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>
/// Stores the completed Trial job that made Assessments a test recorded straight into the store, with a clean
/// dropped-grammar check, because Apply judges an Assessment by the Trial that recorded it.
/// </summary>
internal static class StoredTrialJob
{
    public static void Record(string fwDataPath, string proposalId, params string[] assessmentIds) =>
        RecordAs(fwDataPath, proposalId, false, SIL.Motif.Contract.Jobs.JobStatus.Completed, assessmentIds);

    /// <summary>Stores a Trial of the given scope that reached <paramref name="status"/>, and returns its job id.</summary>
    public static string RecordAs(string fwDataPath, string proposalId, bool allWords,
        SIL.Motif.Contract.Jobs.JobStatus status, params string[] assessmentIds)
    {
        var full = Path.GetFullPath(fwDataPath);
        var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
        using var database = ProjectMotifDatabase.Open(fwDataPath);
        var proposal = new ProposalRepository(database).Get(CanonicalId.Parse(proposalId));
        var input = JsonSerializer.Serialize(new
        {
            proposal = StoredProposalRevision.Content(database, proposal.ProposalJson!),
            scope = (string?)null,
            words = new[] { "test" },
            allWords,
            baselineAssessmentIds = (IReadOnlyList<string>?)null,
            limits = (object?)null,
            build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
        }, MotifJson.CreateOptions());
        var key = ProjectWorkspaceKey.Compute(project);
        var jobs = new JobRepository(database);
        var created = jobs.Create("stored-trial-" + Guid.NewGuid().ToString("N"), key,
            "trial", input, DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"));
        if (status == SIL.Motif.Contract.Jobs.JobStatus.Queued) return created.JobId;
        var running = jobs.Transition(created.JobId, SIL.Motif.Contract.Jobs.JobStatus.Running);
        // Publish the Proposal's bound Dry Run on the Trial so PendingChangesWorkflow.Apply binds it from the Trial.
        if (LatestDryRunJson(jobs, key, proposalId) is { } dryRunJson)
            running = jobs.PublishDryRun(running.JobId, dryRunJson, running.Version);
        var completion = JsonSerializer.Serialize(new { baselineToken = new BaselineRepository(database).GetCurrent(key)?.Token,
            assessmentIds, allWords,
            droppedGrammar = new DroppedGrammar([], 0),
            build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()) }, MotifJson.CreateOptions());
        // A cancelled job that published a Dry Run accepts only this result.
        jobs.Transition(running.JobId, status, status == SIL.Motif.Contract.Jobs.JobStatus.Cancelled
            ? "{\"assessmentDisposition\":\"cancelled\"}" : completion);
        return created.JobId;
    }

    /// <summary>The newest published Dry Run JSON recorded for <paramref name="proposalId"/>, or null when none exists.</summary>
    public static string? LatestDryRunJson(JobRepository jobs, string projectKey, string proposalId)
    {
        foreach (var job in jobs.ListByProjectAndKind(projectKey, JobCommands.DryRunKind)
            .OrderByDescending(item => item.CreatedUtc, StringComparer.Ordinal)
            .ThenByDescending(item => item.JobId, StringComparer.Ordinal))
        {
            if (job.DryRunJson is null) continue;
            try
            {
                if (string.Equals(DryRunJobInput.ParseWithoutSourceCheck(job.InputJson).Proposal.ProposalId, proposalId, StringComparison.Ordinal))
                    return job.DryRunJson;
            }
            catch (Exception exception) when (exception is JsonException or InvalidDataException or FormatException or ArgumentException or InvalidOperationException) { }
        }
        return null;
    }
}
