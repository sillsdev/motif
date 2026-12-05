using SIL.LCModel;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Host.Parser;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Store;
using SIL.Motif.Projection;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Affected;

/// <summary>What one computation of a Proposal's Affected Set made of the universe, for a read and for a Trial alike.</summary>
/// <param name="Set">The set.</param>
/// <param name="Universe">Every word of the Texts and the corpus, NFC.</param>
/// <param name="Screen">The screen's answer; null when the marks sent no query or the set is the whole corpus by another reason.</param>
/// <param name="MarksSent">The marked queries sent, once per side.</param>
/// <param name="TracedAgainst">The grammar the after side was read from.</param>
/// <param name="BuiltFrom">How that grammar was built.</param>
internal sealed record AffectedRun(AffectedSetResult Set, IReadOnlyList<UniverseWord> Universe, MarkedScreenRun? Screen, int MarksSent,
    string TracedAgainst, string BuiltFrom);

/// <summary>The one computation of an Affected Set: <c>query affected</c> reads it and a Trial freezes it.</summary>
internal static class AffectedRunner
{
    /// <summary>The reason the set is the whole corpus when no saved Baseline parse exists to vouch for any word's budget.</summary>
    internal const string BaselineRowsMissing = "baseline-rows-missing";

    /// <summary>The words of the project's declared corpus, in NFC through <see cref="AffectedSet.Universe"/>; none when it declares none.</summary>
    internal static CommandOutcome<IReadOnlyList<string>> CorpusOf(string projectPath)
    {
        if (!ProjectSources.Declares(projectPath)) return CommandOutcome<IReadOnlyList<string>>.Success([]);
        var declared = ProjectSources.Resolve(null, projectPath);
        if (!declared.Succeeded) return CommandOutcome<IReadOnlyList<string>>.Refused(declared.Refusal!);
        try
        {
            return CommandOutcome<IReadOnlyList<string>>.Success([.. CorpusWordList.LoadMany(
                CorpusWordList.SplitSources(declared.Value!.Path), new CorpusOptions(), out _).Words.Select(word => word.Form)]);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CorpusFormatException or ArgumentException)
        {
            return CommandOutcome<IReadOnlyList<string>>.Refused(new Refusal(RefusalCodes.QueryCorpusUnreadable, FailureReason.InvalidArgument, exception.Message));
        }
    }

    /// <summary>The kinds a Baseline parse is saved under, measured against the limits a Trial runs under: the frozen ones of a Trial, never re-resolved.</summary>
    internal static IReadOnlyDictionary<string, BaselineWordBudget> BaselineBudgetOf(MotifDatabase database,
        SIL.Motif.Contract.Baselines.BaselineToken token, TrialLimits? limits)
    {
        var repository = new AssessmentRepository(database);
        return BaselineBudget.Read(
            new[] { AssessmentKind.ParseTime, AssessmentKind.Correctness }.SelectMany(kind => repository.ListBaselineAssessments(kind.ToStoredKind())),
            limits is null ? null : new TrialBudget(limits.PerWordParserWorkLimit.Work, limits.PerWordLimit?.TotalMilliseconds),
            System.Text.Json.JsonSerializer.Serialize(token, SIL.Motif.Contract.MotifJson.CreateOptions()));
    }

    /// <summary>
    /// Computes the set of one Proposal against the current Baseline.
    /// </summary>
    /// <param name="database">The project store.</param>
    /// <param name="project">The project.</param>
    /// <param name="baseline">The current Baseline.</param>
    /// <param name="proposalId">The Proposal.</param>
    /// <param name="corpus">The words of the declared corpus sources.</param>
    /// <param name="cancellationToken">Cancels the screens.</param>
    /// <param name="limits">The per-word limits the budget rules measure against: a Trial passes its frozen ones.</param>
    /// <param name="parseLeaseHeld">True when the caller already holds the project's parse admission, as a queued Trial does.</param>
    /// <param name="requireBaselineRows">True makes a project with no saved Baseline parse at all the whole corpus, since no word's budget can then be vouched for.</param>
    internal static CommandOutcome<AffectedRun> Compute(MotifDatabase database, ProjectLocator project, BaselineRecord baseline,
        string proposalId, IReadOnlyList<string> corpus, TrialLimits? limits, bool parseLeaseHeld, bool requireBaselineRows,
        CancellationToken cancellationToken)
    {
        var resolved = ProposalAfterGrammar.Resolve(database, project, baseline, proposalId, cancellationToken);
        if (!resolved.Succeeded) return CommandOutcome<AffectedRun>.Refused(resolved.Refusal!);
        using var after = resolved.Value!;
        using var before = BaselineReadCache.Open(baseline.FwDataPath);
        using var afterCache = BaselineReadCache.Open(after.FwDataPath);
        var operations = OperationsOf(database, proposalId, before.Cache);
        if (!operations.Succeeded) return CommandOutcome<AffectedRun>.Refused(operations.Refusal!);
        var marks = AffectedMarks.Compute(operations.Value!, before.Cache, afterCache.Cache);
        var universe = AffectedSet.Universe(LcmWordformCorpus.ExtractForms(before.Cache), corpus);
        MarkedScreenRun? screen = null;
        if (marks.Queries.Any() && marks.Unmarkable.FirstOrDefault() is null)
        {
            using var parseLease = parseLeaseHeld ? null : ProjectParseLease.TryAcquireQueued(database, cancellationToken);
            if (!parseLeaseHeld && parseLease is null) return CommandOutcome<AffectedRun>.Refused(ProjectParseLease.BusyRefusal());
            var backend = AffectedSubject.Source();
            try
            {
                screen = backend.Screen(new MarkedScreenInput(baseline.FwDataPath, after.FwDataPath, marks,
                    [.. universe.Select(word => word.Form)], project.FullFwDataPath), _ => { }, cancellationToken);
            }
            finally { (backend as IDisposable)?.Dispose(); }
        }
        var budget = screen is null ? null : BaselineBudgetOf(database, baseline.Token, limits);
        var forced = requireBaselineRows && budget is { Count: 0 } && screen is { WholeCorpusReason: null } && universe.Count > 0
            ? BaselineRowsMissing : null;
        var set = AffectedSet.Compute(universe, marks, screen, budget, screen is null ? null : LowercasePass.ForCache(before.Cache).LowercaseOf, forced);
        return CommandOutcome<AffectedRun>.Success(new AffectedRun(set, universe, screen, marks.Queries.Count() * 2, after.TracedAgainst, after.BuiltFrom));
    }

    // Unapplied prerequisites first, then the Proposal, in run order.
    private static CommandOutcome<IReadOnlyList<OperationEnvelope>> OperationsOf(MotifDatabase database, string proposalId, LcmCache baseline)
    {
        try
        {
            var repository = new ProposalRepository(database);
            var normalized = ProposalCommands.NormalizeId(proposalId);
            var record = repository.Get(CanonicalId.Parse(normalized));
            if (record.DraftName is null) (record, _) = repository.GetFinalized(CanonicalId.Parse(normalized));
            var proposal = ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(record));
            var applied = ProjectAppliedLog.ReadAll(baseline).Select(entry => entry.ProposalId).ToArray();
            var plan = PrerequisiteExecutionPlan.CreateFromFrozen(proposal,
                repository.FreezePrerequisites(proposal).Select(item => item.Validate()).ToArray(), applied);
            return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Success(
                [.. plan.Prerequisites.SelectMany(item => item.Operations), .. plan.Requested.Operations]);
        }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException and not OperationCanceledException)
        {
            return CommandOutcome<IReadOnlyList<OperationEnvelope>>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
        }
    }
}
