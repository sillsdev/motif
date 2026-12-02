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

    /// <summary>Why a Trial copy was not used, in a form that follows "because".</summary>
    internal static string WhyNotTrialCopy(TrialRecord? trial) =>
        trial is null ? "no Trial is recorded for it"
        : !TrialCopyDescribesProposal(trial.Freshness) ? $"its latest Trial {trial.JobId} is out of date ({trial.Freshness})"
        : $"its latest Trial {trial.JobId} has no copy left or no longer matches the Proposal or the Baseline";

    /// <summary>Resolves the after grammar: a Trial copy that is current, else a scratch build.</summary>
    internal static CommandOutcome<ProposalAfterGrammar> Resolve(MotifDatabase database, ProjectLocator project,
        BaselineRecord? current, string proposalId, CancellationToken cancellationToken)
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

        var trial = Trials.LatestFor(database, project, proposalId);
        string? trialProject = null;
        if (trial is not null && TrialCopyDescribesProposal(trial.Freshness) &&
            trial.IntentDigest == IntentDigest.Compute(proposal) && trial.Baseline.HasSameSemanticIdentity(current.Token))
        {
            var root = TrialScratchPath.ForJob(trial.JobId);
            trialProject = TrialScratchPath.ProjectFile(root);
            if (trialProject is not null)
                return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(trialProject, root,
                    trial.Baseline, label, $"the Trial copy of Trial {trial.JobId}, which is current for this Proposal", null));
        }

        var because = WhyNotTrialCopy(trial);
        var scratchRoot = Path.Combine(Path.GetTempPath(), "SIL.Motif.TraceAfter", Guid.NewGuid().ToString("N"));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var loader = new FwDataProjectLoader();
            var cache = new ScratchCacheFactory(loader).CreateFromFileCopy(current.FwDataPath, scratchRoot);
            using var scratch = DryRunScratch.Adopt(cache, $"after-state trace copy under {scratchRoot}");
            var applied = ProjectAppliedLog.ReadAll(scratch.PeekCache()).Select(entry => entry.ProposalId).ToArray();
            var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
                prerequisites.Select(item => item.Validate()).ToArray(), applied);
            ProposalDryRunner.Run(scratch, plan);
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
            "Run `motif proposal trial` to make a Trial copy, or fix the Proposal and trace again.",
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
