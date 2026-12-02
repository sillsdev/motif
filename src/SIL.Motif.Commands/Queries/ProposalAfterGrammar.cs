using SIL.Motif.Projection;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>
/// The grammar a word is traced against "after" a Proposal: the latest Trial's copy while that Trial still describes
/// the Proposal as it is now, otherwise a scratch build of the Proposal on a copy of the current Baseline. Disposing it
/// deletes a scratch build; a Trial copy is never touched.
/// </summary>
internal sealed class ProposalAfterGrammar : IDisposable
{
    private readonly string? _scratchRoot;

    private ProposalAfterGrammar(string fwDataPath, string rootDirectory, BaselineToken baseline, string tracedAgainst,
        string builtFrom, string? scratchRoot)
    {
        FwDataPath = fwDataPath;
        RootDirectory = rootDirectory;
        Baseline = baseline;
        TracedAgainst = tracedAgainst;
        BuiltFrom = builtFrom;
        _scratchRoot = scratchRoot;
    }

    /// <summary>The saved project PanGloss reads.</summary>
    internal string FwDataPath { get; }

    /// <summary>The folder holding <see cref="FwDataPath"/>.</summary>
    internal string RootDirectory { get; }

    /// <summary>The Baseline the after state was made from.</summary>
    internal BaselineToken Baseline { get; }

    /// <summary>What a reader is told was traced, such as <c>after Proposal proposal/x</c>.</summary>
    internal string TracedAgainst { get; }

    /// <summary>How the grammar came to be: the Trial copy used, or the scratch build and why a Trial copy was not used.</summary>
    internal string BuiltFrom { get; }

    /// <summary>Whether this is a Trial's own copy rather than a scratch build.</summary>
    internal bool IsTrialCopy => _scratchRoot is null;

    /// <summary>
    /// True when a Trial of this freshness can still describe the Proposal's grammar state. Unknown is what freshness
    /// reports when it cannot hash the parser, with no other difference found, so the digest checks decide.
    /// </summary>
    internal static bool TrialCopyDescribesProposal(TrialFreshness freshness) =>
        freshness is TrialFreshness.Current or TrialFreshness.ParserChanged or TrialFreshness.Unknown;

    /// <summary>
    /// What the latest Trial left behind: its record, the prerequisite revisions it ran with (null when its job cannot
    /// be read), and the saved project in a Trial's copy folder, if one is kept.
    /// </summary>
    internal sealed record TrialCopyLookup(TrialRecord? Trial, IReadOnlyList<FrozenProposalRevision>? Prerequisites,
        Func<string, string?> ProjectFileOf);

    /// <summary>
    /// Why the Trial's copy cannot stand for the Proposal as it is now, in a form that follows "because"; null when
    /// the copy is usable. Freshness reports one reason only, so the Proposal digest, the Baseline and the
    /// prerequisites are each compared here.
    /// </summary>
    internal static string? WhyNotTrialCopy(TrialCopyLookup lookup, string intentDigest, BaselineToken current,
        IReadOnlyList<FrozenProposalRevision> prerequisites)
    {
        if (lookup.Trial is not { } trial) return "no Trial is recorded for it";
        if (!TrialCopyDescribesProposal(trial.Freshness))
            return $"its latest Trial {trial.JobId} is out of date ({trial.Freshness})";
        if (trial.IntentDigest != intentDigest)
            return $"its latest Trial {trial.JobId} measured an earlier version of the Proposal";
        if (!trial.Baseline.HasSameSemanticIdentity(current))
            return $"its latest Trial {trial.JobId} ran on an earlier Baseline";
        if (lookup.Prerequisites is null)
            return $"the prerequisites its latest Trial {trial.JobId} ran with cannot be read";
        if (!SamePrerequisites(lookup.Prerequisites, prerequisites))
            return $"its latest Trial {trial.JobId} ran with different prerequisites than the Proposal has now";
        return lookup.ProjectFileOf(trial.JobId) is null
            ? $"its latest Trial {trial.JobId} kept no copy (a Trial deletes its copy unless MOTIF_RETAIN_TRIAL_SCRATCH=1)"
            : null;
    }

    private static bool SamePrerequisites(IReadOnlyList<FrozenProposalRevision> recorded,
        IReadOnlyList<FrozenProposalRevision> now) =>
        recorded.Select(item => (item.ProposalId, item.IntentDigest)).Order().SequenceEqual(
            now.Select(item => (item.ProposalId, item.IntentDigest)).Order());

    private static TrialCopyLookup ReadLookup(MotifDatabase database, ProjectLocator project, string proposalId)
    {
        var trial = Trials.LatestFor(database, project, proposalId);
        IReadOnlyList<FrozenProposalRevision>? recorded = null;
        if (trial is not null &&
            Trials.SelectJob(database, ProjectWorkspaceKey.Compute(project), proposalId, trial.JobId) is { } job)
            recorded = TrialJobInput.Parse(job.InputJson).Prerequisites ?? [];
        return new TrialCopyLookup(trial, recorded, jobId => TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(jobId)));
    }

    /// <summary>Resolves the after grammar: a Trial copy that is current, else a scratch build.</summary>
    internal static CommandOutcome<ProposalAfterGrammar> Resolve(MotifDatabase database, ProjectLocator project,
        BaselineRecord? current, string proposalId, CancellationToken cancellationToken) =>
        Resolve(database, current, project, proposalId, ReadLookup(database, project, proposalId), cancellationToken);

    internal static CommandOutcome<ProposalAfterGrammar> Resolve(MotifDatabase database, BaselineRecord? current,
        ProjectLocator project, string proposalId, TrialCopyLookup lookup, CancellationToken cancellationToken)
    {
        if (current is null) return TracedGrammar.NoBaseline<ProposalAfterGrammar>(project.FullFwDataPath);
        var label = "after Proposal " + proposalId;
        string proposalJson;
        Contract.Model.Proposal proposal;
        IReadOnlyList<FrozenProposalRevision> prerequisites;
        try
        {
            var repository = new ProposalRepository(database);
            var normalized = ProposalCommands.NormalizeId(proposalId);
            var record = repository.Get(CanonicalId.Parse(normalized));
            if (record.DraftName is null) (record, _) = repository.GetFinalized(CanonicalId.Parse(normalized));
            proposalJson = JobCommands.CanonicalProposalJson(record);
            proposal = ProposalJsonParser.Parse(proposalJson);
            prerequisites = repository.FreezePrerequisites(proposal);
        }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException and not OperationCanceledException)
        {
            return CommandOutcome<ProposalAfterGrammar>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }

        var because = WhyNotTrialCopy(lookup, IntentDigest.Compute(proposal), current.Token, prerequisites);
        if (because is null)
        {
            var trial = lookup.Trial!;
            var root = TrialScratchPath.ForJob(trial.JobId);
            return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(lookup.ProjectFileOf(trial.JobId)!, root,
                trial.Baseline, label, $"the Trial copy of Trial {trial.JobId}, which is current for this Proposal", null));
        }

        var scratchRoot = Path.Combine(Path.GetTempPath(), "SIL.Motif.TraceAfter", Guid.NewGuid().ToString("N"));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loader = new FwDataProjectLoader();
            var cache = new ScratchCacheFactory(loader).CreateFromFileCopy(current.FwDataPath, scratchRoot,
                coordinateProjectFile: false, cancellationToken);
            using var scratch = DryRunScratch.Adopt(cache, $"after-state trace copy under {scratchRoot}");
            var applied = ProjectAppliedLog.ReadAll(scratch.PeekCache()).Select(entry => entry.ProposalId).ToArray();
            var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
                prerequisites.Select(item => item.Validate()).ToArray(), applied);
            ProposalDryRunner.Run(scratch, plan, cancellationToken: cancellationToken);
            loader.Save(cache);
            var saved = Path.GetFullPath(cache.ProjectId.Path);
            return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(saved,
                Path.GetDirectoryName(saved)!, current.Token, label,
                $"a scratch build of the Proposal's current content applied to a copy of Baseline {current.Token.BundleDigest}; " +
                $"not the Trial copy, because {because}", scratchRoot));
        }
        catch (ProposalRefusalException exception)
        {
            DeleteQuietly(scratchRoot);
            return Unavailable(proposalId, because, $"The Proposal does not apply to a copy of the Baseline ({exception.Code}): {exception.Message}");
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException)
        {
            DeleteQuietly(scratchRoot);
            return Unavailable(proposalId, because, exception.Message);
        }
        catch
        {
            DeleteQuietly(scratchRoot);
            throw;
        }
    }

    private static CommandOutcome<ProposalAfterGrammar> Unavailable(string proposalId, string because, string detail) =>
        CommandOutcome<ProposalAfterGrammar>.Refused(new Refusal(RefusalCodes.WordTraceAfterUnavailable,
            FailureReason.Refused,
            $"Motif could not build the grammar after Proposal {proposalId}, so it traced nothing and shows no Baseline " +
            $"evidence in its place. No Trial copy was used because {because}. {detail} " +
            "Fix the Proposal so that its Dry Run succeeds, then trace again.",
            new Dictionary<string, string> { ["proposalId"] = proposalId }));

    /// <inheritdoc />
    public void Dispose()
    {
        if (_scratchRoot is not null) DeleteQuietly(_scratchRoot);
    }

    private static void DeleteQuietly(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
