using SIL.Motif.Host.PanGloss;
using SIL.LCModel;
using SIL.Motif.Host;
using SIL.Motif.Projection;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Store;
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
    private readonly ProposedProject? _copy;

    private ProposalAfterGrammar(string fwDataPath, string rootDirectory, BaselineToken baseline, string tracedAgainst,
        string builtFrom, ProposedProject? copy)
    {
        FwDataPath = fwDataPath;
        RootDirectory = rootDirectory;
        Baseline = baseline;
        TracedAgainst = tracedAgainst;
        BuiltFrom = builtFrom;
        _copy = copy;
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

    /// <summary>
    /// Reads this grammar through a link: neither a finished Trial's copy nor a closed scratch build is written again.
    /// </summary>
    internal BaselineReadCache OpenRead() => BaselineReadCache.OpenFinished(FwDataPath,
        _copy?.LinkStagingRoot ?? BaselineScratchFactory.StagingRootFor(RootDirectory));

    /// <summary>Borrows the still-open scratch cache when available, avoiding a second load of the after grammar.</summary>
    internal (LcmCache Cache, IDisposable? Ownership) BorrowRead()
    {
        if (_copy is { IsOpen: true } open) return (open.Cache, null);
        var reader = OpenRead();
        return (reader.Cache, reader);
    }

    /// <summary>Releases any still-open scratch cache while keeping its saved project file on disk.</summary>
    internal void Close() => _copy?.Close();

    /// <summary>Whether this is a Trial's own copy rather than a scratch build.</summary>
    internal bool IsTrialCopy => _copy is null;

    /// <summary>The Trial job whose copy this is, or null for a scratch build.</summary>
    internal string? TrialJobId { get; private init; }

    /// <summary>The normalized Proposal id this grammar represents.</summary>
    internal string? ProposalId { get; private init; }

    /// <summary>The intent digest of the Proposal content this grammar represents.</summary>
    internal string? IntentDigest { get; private init; }

    /// <summary>
    /// True when a Trial can still describe the Proposal's grammar state: it completed, and every reason freshness
    /// reports is about the parser alone. A Baseline, Proposal or prerequisite change shows as its own reason, even
    /// beside a parser change, so none can hide behind another.
    /// </summary>
    internal static bool TrialCopyDescribesProposal(TrialRecord trial) =>
        trial.Freshness is not (TrialFreshness.Incomplete or TrialFreshness.None) &&
        (trial.FreshnessReasons ?? []).All(reason => reason is
            "parser-changed" or "parser-unavailable" or ListedStemGuesses.ChangedCode);

    /// <summary>
    /// What the latest Trial left behind: its record and the saved project in a Trial's copy folder, if one is kept.
    /// </summary>
    internal sealed record TrialCopyLookup(TrialRecord? Trial, Func<string, string?> ProjectFileOf);

    /// <summary>
    /// Why the Trial's copy cannot stand for the Proposal as it is now, in a form that follows "because"; null when
    /// the copy is usable. Freshness covers prerequisites and the parser; the Proposal digest and the Baseline are
    /// compared here too, because freshness cannot judge them when it cannot read the current ones.
    /// </summary>
    internal static string? WhyNotTrialCopy(TrialCopyLookup lookup, string intentDigest, BaselineToken current)
    {
        if (lookup.Trial is not { } trial) return "no Trial is recorded for it";
        if (!TrialCopyDescribesProposal(trial))
            return $"its latest Trial {trial.JobId} is out of date ({string.Join(", ", trial.FreshnessReasons ?? [trial.Freshness.ToString()])})";
        if (trial.IntentDigest != intentDigest)
            return $"its latest Trial {trial.JobId} measured an earlier version of the Proposal";
        if (!trial.Baseline.HasSameSemanticIdentity(current))
            return $"its latest Trial {trial.JobId} ran on an earlier Baseline";
        return lookup.ProjectFileOf(trial.JobId) is null
            ? $"its latest Trial {trial.JobId} kept no copy"
            : null;
    }

    private static TrialCopyLookup ReadLookup(MotifDatabase database, ProjectLocator project, string proposalId) =>
        new(Trials.LatestFor(database, project, proposalId),
            jobId => TrialScratchPath.ProjectFileForJob(jobId, ProjectWorkspaceKey.Compute(project)));

    /// <summary>Resolves the after grammar: a Trial copy that is current, else a scratch build.</summary>
    internal static CommandOutcome<ProposalAfterGrammar> Resolve(MotifDatabase database, ProjectLocator project,
        BaselineRecord? current, string proposalId, CancellationToken cancellationToken, Action<string>? notice = null,
        bool keepOpen = false) =>
        Resolve(database, current, project, proposalId, ReadLookup(database, project, proposalId), cancellationToken,
            notice, keepOpen);

    internal static CommandOutcome<ProposalAfterGrammar> Resolve(MotifDatabase database, BaselineRecord? current,
        ProjectLocator project, string proposalId, TrialCopyLookup lookup, CancellationToken cancellationToken,
        Action<string>? notice = null, bool keepOpen = false)
    {
        var progress = notice ?? (_ => { });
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

        var intentDigest = Contract.Canonicalization.IntentDigest.Compute(proposal);
        var because = WhyNotTrialCopy(lookup, intentDigest, current.Token);
        if (because is null)
        {
            var trial = lookup.Trial!;
            var root = TrialScratchPath.ForJob(trial.JobId);
            return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(lookup.ProjectFileOf(trial.JobId)!, root,
                trial.Baseline, label, $"the Trial copy of Trial {trial.JobId}, which is current for this Proposal", null)
                { TrialJobId = trial.JobId, ProposalId = ProposalCommands.NormalizeId(proposalId), IntentDigest = intentDigest });
        }

        ProposedProject? copy = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress($"Proposal {proposalId}: building its after grammar (copy, load, apply, save).");
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using (Host.PanGloss.AssessmentRunLock.AcquireForBaseline(current.FwDataPath))
                copy = ProposedProject.Open(current.FwDataPath, cancellationToken);
            copy.Apply(proposal, prerequisites, cancellationToken);
            if (!keepOpen) copy.Close();
            progress($"Proposal {proposalId}: after grammar built in {clock.Elapsed.TotalSeconds:0.#} s.");
            return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(copy.FwDataPath,
                copy.RootDirectory, current.Token, label,
                $"a scratch build of the Proposal's current content applied to a copy of Baseline {current.Token.BundleDigest}; " +
                $"not the Trial copy, because {because}", copy)
                { ProposalId = ProposalCommands.NormalizeId(proposalId), IntentDigest = intentDigest });
        }
        catch (ProposalRefusalException exception)
        {
            copy?.Dispose();
            return Unavailable(proposalId, because, $"The Proposal does not apply to a copy of the Baseline ({exception.Code}): {exception.Message}");
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or IOException
            or UnauthorizedAccessException)
        {
            copy?.Dispose();
            return Unavailable(proposalId, because, exception.Message);
        }
        catch
        {
            copy?.Dispose();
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
    public void Dispose() => _copy?.Dispose();
}
