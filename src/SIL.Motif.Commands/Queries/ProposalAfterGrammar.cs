using SIL.Motif.Host;
using SIL.Motif.Projection;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Commands.Review;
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
    private readonly AfterGrammarCache.Entry? _cached;

    private ProposalAfterGrammar(string fwDataPath, string rootDirectory, BaselineToken baseline, string tracedAgainst,
        string builtFrom, string? scratchRoot, AfterGrammarCache.Entry? cached = null)
    {
        _cached = cached;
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
    internal bool IsTrialCopy => _scratchRoot is null && _cached is null;

    /// <summary>Whether this build was read from the cache rather than made by this call.</summary>
    internal bool IsCacheHit { get; private init; }

    /// <summary>The Trial job whose copy this is, or null for a scratch build.</summary>
    internal string? TrialJobId { get; private init; }

    /// <summary>
    /// True when a Trial can still describe the Proposal's grammar state: it completed, and every reason freshness
    /// reports is about the parser alone. A Baseline, Proposal or prerequisite change shows as its own reason, even
    /// beside a parser change, so none can hide behind another.
    /// </summary>
    internal static bool TrialCopyDescribesProposal(TrialRecord trial) =>
        trial.Freshness is not (TrialFreshness.Incomplete or TrialFreshness.None) &&
        (trial.FreshnessReasons ?? []).All(reason => reason is "parser-changed" or "parser-unavailable");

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
            jobId => TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(jobId)));

    /// <summary>Resolves the after grammar: a Trial copy that is current, else a scratch build.</summary>
    internal static CommandOutcome<ProposalAfterGrammar> Resolve(MotifDatabase database, ProjectLocator project,
        BaselineRecord? current, string proposalId, CancellationToken cancellationToken, Action<string>? notice = null,
        bool useCache = true, TrialCandidateDraft? keep = null) =>
        Resolve(database, current, project, proposalId, ReadLookup(database, project, proposalId), cancellationToken,
            notice: notice, useCache: useCache, keep: keep);

    internal static CommandOutcome<ProposalAfterGrammar> Resolve(MotifDatabase database, BaselineRecord? current,
        ProjectLocator project, string proposalId, TrialCopyLookup lookup, CancellationToken cancellationToken,
        AfterGrammarCaching? caching = null, Action<string>? notice = null, bool useCache = true,
        TrialCandidateDraft? keep = null)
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

        var because = WhyNotTrialCopy(lookup, IntentDigest.Compute(proposal), current.Token);
        if (because is null)
        {
            var trial = lookup.Trial!;
            var root = TrialScratchPath.ForJob(trial.JobId);
            return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(lookup.ProjectFileOf(trial.JobId)!, root,
                trial.Baseline, label, $"the Trial copy of Trial {trial.JobId}, which is current for this Proposal", null)
                { TrialJobId = trial.JobId });
        }

        var intentDigest = IntentDigest.Compute(proposal);
        caching ??= AfterGrammarCaching.Default;
        var cache = useCache
            ? AfterGrammarCache.ForBaseline(current.RootDirectory, caching.MaxBytes, caching.MaxEntries, caching.Clock)
            : null;
        string? key = null;
        cache?.SweepOrphans();
        if (cache is not null)
        {
            key = AfterGrammarCache.Key(intentDigest, prerequisites.Select(item => item.IntentDigest), current.Token,
                caching.ParserIdentity, caching.BuildIdentity);
            if (cache.TryGet(key) is { } hit)
            {
                progress($"Proposal {proposalId}: using its cached after grammar (key {key[..12]}).");
                return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(hit.ProjectFile,
                    Path.GetDirectoryName(hit.ProjectFile)!, current.Token, label,
                    $"a scratch build of the Proposal's current content applied to a copy of Baseline {current.Token.BundleDigest}, " +
                    $"kept from an earlier call; not the Trial copy, because {because}", null, hit) { IsCacheHit = true });
            }
        }

        var scratchRoot = keep?.Root ?? cache?.NewBuildDirectory() ??
            MachineScope.Scratch("SIL.Motif.TraceAfter", Guid.NewGuid().ToString("N"));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress($"Proposal {proposalId}: building its after grammar (copy, load, apply, save); " +
                (cache is null ? "not cached." : "cached for the next call."));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var (saved, dryRun) = Build(current, scratchRoot, proposal, prerequisites,
                keep is null ? "after-state trace copy" : "file copy", cancellationToken);
            progress($"Proposal {proposalId}: after grammar built in {clock.Elapsed.TotalSeconds:0.#} s.");
            var built = $"a scratch build of the Proposal's current content applied to a copy of Baseline {current.Token.BundleDigest}; " +
                $"not the Trial copy, because {because}";
            if (cache is not null && key is not null &&
                cache.Publish(key, scratchRoot, Path.GetRelativePath(scratchRoot, saved)) is { } entry)
                return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(entry.ProjectFile,
                    Path.GetDirectoryName(entry.ProjectFile)!, current.Token, label, built, null, entry));
            keep?.Built(current.Token, intentDigest, [.. prerequisites.Select(item => item.IntentDigest)], saved, dryRun);
            // A kept build is the caller's to delete.
            return CommandOutcome<ProposalAfterGrammar>.Success(new ProposalAfterGrammar(saved,
                Path.GetDirectoryName(saved)!, current.Token, label, built, keep is null ? scratchRoot : null));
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

    /// <summary>Builds the after state; returns its saved project file and Dry Run.</summary>
    private static (string Saved, SIL.Motif.Model.DryRun.DryRun DryRun) Build(BaselineRecord current, string scratchRoot, Contract.Model.Proposal proposal,
        IReadOnlyList<FrozenProposalRevision> prerequisites, string copyKind, CancellationToken cancellationToken)
    {
        var loader = new FwDataProjectLoader();
        var cache = new ScratchCacheFactory(loader).CreateFromFileCopy(current.FwDataPath, scratchRoot,
            coordinateProjectFile: false, cancellationToken);
        // A build the runner takes is its Dry Run too, so it names its scratch as the runner would.
        using var scratch = DryRunScratch.Adopt(cache, $"{copyKind} under {scratchRoot}");
        var applied = ProjectAppliedLog.ReadAll(scratch.PeekCache()).Select(entry => entry.ProposalId).ToArray();
        var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
            prerequisites.Select(item => item.Validate()).ToArray(), applied);
        var dryRun = ProposalDryRunner.Run(scratch, plan, cancellationToken: cancellationToken);
        loader.Save(cache);
        var saved = MachineScope.FullPath(cache.ProjectId.Path);
        // LibLCM writes a sibling .bak copy on Save; drop it before publishing or retaining the scratch folder.
        var backup = Path.ChangeExtension(saved, ".bak");
        try { if (File.Exists(backup)) File.Delete(backup); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (saved, dryRun);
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
        _cached?.Dispose();
    }

    private static void DeleteQuietly(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
