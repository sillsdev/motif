using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Host.Output;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;

using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// Runs a Proposal against its frozen published Baseline on a single-use scratch, opened and disposed
/// inside the project's lane, and publishes the resulting Dry Run without ever refreshing the Baseline.
/// </summary>
internal sealed class DryRunJobHandler
{
    private readonly BaselineRepository _baselines;
    private readonly ProposalRepository _proposals;
    private readonly ProjectLaneRegistry _lanes;
    private readonly Func<string, ProjectFreshnessTracker?> _freshnessTrackers;
    private readonly Func<string, CancellationToken, Task<(IReadOnlyCollection<Guid> AppliedProposalIds, DryRunScratch? Scratch)>> _openScratch;
    private readonly Func<DryRunScratch?, PrerequisiteExecutionPlan, CancellationToken, Task<DryRunModel>> _runDryRun;

    /// <summary>The token of the Baseline the job now running measures, set before its scratch is opened.</summary>
    internal BaselineToken? MeasuredToken { get; private set; }

    /// <param name="baselines">This project's published-Baseline store.</param>
    /// <param name="proposals">
    /// This project's Proposal store, used to resolve the requested Proposal's prerequisite
    /// closure (<see cref="ProposalRepository.PlanPrerequisites"/>) and to bind the completed
    /// Dry Run anchor when the Proposal and Baseline are still current.
    /// </param>
    /// <param name="lanes">Serializes Baseline-dependent work per project.</param>
    /// <param name="freshnessTrackers">Looks up a live observation to compare the Baseline against, if any.</param>
    /// <param name="openScratch">
    /// Opens the one scratch this Dry Run measures against and reads which Proposals are already
    /// applied in it — the Baseline-derived cache, not the live project — via
    /// <see cref="DryRunScratch.PeekCache"/>, so <see cref="ProposalRepository.PlanPrerequisites"/> knows
    /// which of the requested Proposal's prerequisites still need pre-applying. The scratch is returned
    /// so <paramref name="runDryRun"/> reuses this same open rather than opening a second one; it is
    /// disposed once <paramref name="runDryRun"/> returns. Nullable only so a test double that never
    /// touches a real cache can return none.
    /// </param>
    /// <param name="runDryRun">Runs the resolved plan against the scratch <paramref name="openScratch"/> opened.</param>
    internal DryRunJobHandler(BaselineRepository baselines, ProposalRepository proposals,
        ProjectLaneRegistry lanes, Func<string, ProjectFreshnessTracker?> freshnessTrackers,
        Func<string, CancellationToken, Task<(IReadOnlyCollection<Guid> AppliedProposalIds, DryRunScratch? Scratch)>> openScratch,
        Func<DryRunScratch?, PrerequisiteExecutionPlan, CancellationToken, Task<DryRunModel>> runDryRun)
    {
        _baselines = baselines ?? throw new ArgumentNullException(nameof(baselines));
        _proposals = proposals ?? throw new ArgumentNullException(nameof(proposals));
        _lanes = lanes ?? throw new ArgumentNullException(nameof(lanes));
        _freshnessTrackers = freshnessTrackers ?? throw new ArgumentNullException(nameof(freshnessTrackers));
        _openScratch = openScratch ?? throw new ArgumentNullException(nameof(openScratch));
        _runDryRun = runDryRun ?? throw new ArgumentNullException(nameof(runDryRun));
    }

    /// <summary>
    /// Runs one job the loop has already claimed. A terminal outcome is returned for the loop to finish
    /// with; a non-terminal parked row (no published Baseline, or a Baseline-dependent lane still busy)
    /// is left exactly there and this returns <c>null</c>, since <see cref="JobClaims.Claim"/> only ever
    /// reclaims a <c>queued</c> or lease-expired <c>running</c> row — nothing moves a parked row again.
    /// </summary>
    internal async Task<JobOutcome?> RunAsync(ClaimedJob claim, ProjectLocator project, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(claim);
        if (claim.Job.Status != JobStatus.Running)
            throw new InvalidOperationException("A Dry Run must already be claimed by a runner.");
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        if (!StringComparer.Ordinal.Equals(claim.Job.Kind, "dry-run") ||
            !StringComparer.Ordinal.Equals(claim.Job.ProjectKey, workspaceKey))
            throw new InvalidOperationException("The job does not address this project's Dry Run.");

        DryRunJobInput input;
        JobProposalContent content;
        try
        {
            input = DryRunJobInput.Parse(claim.Job.InputJson);
            content = input.Load(_proposals.Database);
        }
        catch (ProposalRefusalException exception)
        {
            return Refused(exception);
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException)
        {
            return new JobOutcome(JobStatus.Failed, JobFailureCategory.Semantic,
                JsonSerializer.Serialize(new { detail = exception.Message }));
        }

        var currentBaseline = input.SourceBaseline is null ? _baselines.GetCurrentPublished(workspaceKey) : null;
        if (input.SourceBaseline is null && currentBaseline is null)
        {
            claim.Transition(JobStatus.WaitingForBaseline);
            return null;
        }
        DryRunSourceBinding source;
        try
        {
            source = input.SourceBaseline ?? DryRunSourceBinding.Capture(currentBaseline!.Token,
                currentBaseline.RootDirectory, currentBaseline.FwDataPath);
            source.Validate();
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException)
        {
            return new JobOutcome(JobStatus.Failed, JobFailureCategory.Semantic,
                JsonSerializer.Serialize(new { detail = exception.Message }));
        }
        var token = source.Token;
        var fwDataPath = source.FwDataPath;
        var proposal = content.Proposal.Validate();
        if (TextDeletionSelections.Refusal(_proposals.Database, proposal.Operations) is { } selected)
            return Refused(selected.Code, selected.Reason, selected.Message, selected.Facts);
        var lane = _lanes.GetOrCreate(workspaceKey);

        // Reported while queued behind the lane; the lane's own dispatch resumes this directly into Running.
        claim.Transition(JobStatus.WaitingForBaseline);

        DryRunModel? dryRun = null;
        try
        {
            await lane.EnqueueAsync(ProjectWorkItem.DryRun(async (_, laneToken) =>
            {
                claim.Transition(JobStatus.Running);
                MeasuredToken = token;
                var (appliedProposalIds, scratch) = await _openScratch(fwDataPath, laneToken)
                    .ConfigureAwait(false);
                try
                {
                    var plan = content.BuildExecutionPlan(appliedProposalIds);
                    dryRun = await _runDryRun(scratch, plan, laneToken).ConfigureAwait(false);
                }
                finally
                {
                    scratch?.Dispose();
                }
            }), cancellationToken).ConfigureAwait(false);
        }
        catch (ProposalRefusalException exception)
        {
            return Refused(exception);
        }

        // The run already happened; cancellation now must still stop it from becoming durable.
        if (cancellationToken.IsCancellationRequested)
            return new JobOutcome(JobStatus.Cancelled, JobFailureCategory.Cancellation);

        var freshness = _freshnessTrackers(workspaceKey)?.Check(token) ?? BaselineFreshness.CurrentnessNotChecked;
        var publishedJson = BuildPublishedDryRunJson(dryRun!);
        claim.PublishDryRun(publishedJson);
        BindAnchorIfCurrent(claim.JobId, workspaceKey, proposal.ProposalId, dryRun!, token);
        var completionJson = JsonSerializer.Serialize(
            new DryRunJobCompletion(token, token.CapturedUtc, ToWire(freshness), source, dryRun!.IntentDigest),
            MotifJson.CreateOptions());
        return new JobOutcome(JobStatus.CompletedDryRunOnly, JobFailureCategory.None, completionJson);
    }

    private static JobOutcome Refused(ProposalRefusalException exception) =>
        Refused(exception.Code, exception.Reason, exception.Message, exception.Facts);

    private static JobOutcome Refused(string code, FailureReason reason, string message, object? facts) =>
        new(JobStatus.Failed, JobFailureCategory.Semantic,
            JsonSerializer.Serialize(new { code, reason = reason.ToString(), message, facts }));

    // Bind the anchor on completion so apply skips the Dry Run; leave edited, closed, or stale Proposals alone.
    private void BindAnchorIfCurrent(string jobId, string workspaceKey, SIL.Motif.Contract.Ids.CanonicalId proposalId,
        DryRunModel dryRun, BaselineToken token)
    {
        try
        {
            _proposals.SetAnchorIfCurrent(proposalId, dryRun.IntentDigest, JsonSerializer.Serialize(dryRun.Anchor),
                (connection, transaction) => _baselines.IsCurrentEvidence(connection, transaction, workspaceKey, token));
        }
        catch (Exception exception) when (exception is SqliteException or IOException)
        {
            try
            {
                InvocationOutput.Notice(NoticeKinds.Warning,
                    "warning: could not bind Dry Run anchor for job '" + jobId + "': " + exception.Message);
            }
            catch (IOException) { }
        }
    }

    /// <summary>The canonical published-Dry-Run wire shape, shared with <see cref="TrialJobHandler"/>.</summary>
    internal static string BuildPublishedDryRunJson(DryRunModel dryRun) =>
        JsonSerializer.Serialize(BuildPublishedDryRun(dryRun), MotifJson.CreateOptions());

    /// <summary>Reads a published Dry Run JSON envelope and anchor using the writer's declared names.</summary>
    internal static PublishedDryRun ParsePublishedDryRunEnvelope(string dryRunJson)
    {
        var published = JsonSerializer.Deserialize<PublishedDryRun>(dryRunJson, MotifJson.CreateOptions())
            ?? throw new JsonException("Published Dry Run is null.");
        if (published.IntentDigest is null || published.BaselineNote is null ||
            published.EffectDigest is null || published.Anchor is null ||
            published.ExpectedEffects.ValueKind != JsonValueKind.Array ||
            published.Anchor.IntentDigest is null || published.Anchor.FootprintDigest is null ||
            published.Anchor.EffectDigest is null)
            throw new JsonException("Published Dry Run is missing a required field.");
        // JsonSerializer ties JsonElement to its pooled document until cloned.
        return published with { ExpectedEffects = published.ExpectedEffects.Clone() };
    }

    private static PublishedDryRun BuildPublishedDryRun(DryRunModel dryRun)
    {
        using var document = JsonDocument.Parse(ExpectedEffectSetJsonWriter.WritePublishedJson(dryRun.ExpectedEffects));
        return new PublishedDryRun(dryRun.IntentDigest, dryRun.BaselineNote, document.RootElement.Clone(),
            dryRun.EffectDigest, dryRun.Anchor);
    }

    private static string ToWire(BaselineFreshness freshness) => freshness switch
    {
        BaselineFreshness.Current => "current",
        BaselineFreshness.KnownOld => "known-old",
        BaselineFreshness.CurrentnessNotChecked => "currentness-not-checked",
        _ => throw new ArgumentOutOfRangeException(nameof(freshness))
    };

    internal sealed record PublishedDryRun(
        [property: JsonPropertyName("intentDigest"), JsonRequired] string IntentDigest,
        [property: JsonPropertyName("baselineNote"), JsonRequired] string BaselineNote,
        [property: JsonPropertyName("expectedEffects"), JsonRequired] JsonElement ExpectedEffects,
        [property: JsonPropertyName("effectDigest"), JsonRequired] string EffectDigest,
        [property: JsonPropertyName("anchor"), JsonRequired] BoundDryRunAnchor Anchor);
}
