using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Queries;

/// <summary>Resolves the evidence set used by commands and pages.</summary>
public static class EvidenceSets
{
    /// <summary>Reads the project's current Baseline, Default Selection and matching measurements.</summary>
    public static CommandOutcome<EvidenceSet?> Current(MotifDatabase database, ProjectLocator project)
    {
        var resolved = ResolveCurrent(database, project, includeDefaultSelection: true);
        return resolved.Succeeded
            ? CommandOutcome<EvidenceSet?>.Success(resolved.Value!.Set)
            : CommandOutcome<EvidenceSet?>.Refused(resolved.Refusal!);
    }

    /// <summary>Names the Assessment and Baseline evidence produced by one Proposal Trial.</summary>
    public static CommandOutcome<EvidenceSet?> ForTrial(MotifDatabase database, ProjectLocator project,
        TrialRecord trial)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(trial);
        var job = new SIL.Motif.Worker.Jobs.JobRepository(database).GetHeader(trial.JobId);
        if (job is null || job.Kind != SIL.Motif.Worker.Jobs.TrialJobHandler.TrialKind ||
            job.ProjectKey != ProjectWorkspaceKey.Compute(project))
            throw new InvalidOperationException("A Trial evidence set must belong to the requested project.");
        if (trial.Freshness == TrialFreshness.ContentUnreadable)
            return CommandOutcome<EvidenceSet?>.Refused(
                Trials.ContentUnreadableRefusal(project.FullFwDataPath, trial.ProposalId));
        return CommandOutcome<EvidenceSet?>.Success(EvidenceSet.FromTrial(trial));
    }

    internal static CommandOutcome<EvidenceSet?> ForProposal(MotifDatabase database, ProjectLocator project,
        string? proposalId)
    {
        if (proposalId is null) return Current(database, project);
        var trial = Trials.LatestFor(database, project, proposalId);
        if (trial is null)
            return CommandOutcome<EvidenceSet?>.Refused(new Refusal("trial.none", FailureReason.NotFound,
                TrialAdvice.None(project.FullFwDataPath, proposalId)));
        return ForTrial(database, project, trial);
    }

    /// <summary>Reads only the Assessment ids of the project's current evidence set without loading word rows.</summary>
    internal static CommandOutcome<CurrentEvidenceIds?> CurrentIds(MotifDatabase database, ProjectLocator project)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ResolveCurrentIds(database, project, includeDefaultSelection: true, connection, transaction);
    }

    /// <summary>Resolves only the Assessment ids of the current evidence set, never loading word payloads.</summary>
    internal static CommandOutcome<CurrentEvidenceIds?> ResolveCurrentIds(MotifDatabase database,
        ProjectLocator project, bool includeDefaultSelection, SqliteConnection connection, SqliteTransaction transaction)
    {
        var current = new BaselineRepository(database).GetCurrentEvidence(connection, transaction, ProjectWorkspaceKey.Compute(project));
        var saved = includeDefaultSelection ? new NamedSelectionRepository(database).GetDefault(connection, transaction) : null;
        if (current is null || saved is null)
            return CommandOutcome<CurrentEvidenceIds?>.Success(null);
        var resolved = CurrentEvidenceQuery.ResolveSelection(current.Summary, saved);
        if (!resolved.Succeeded)
            return CommandOutcome<CurrentEvidenceIds?>.Refused(resolved.Refusal!);
        var selection = resolved.Value!;
        var tokenJson = JsonSerializer.Serialize(current.Baseline.Token, MotifJson.CreateOptions());
        var repository = new AssessmentRepository(database);
        var header = repository.FindLatestBaselineAssessmentHeader(connection, transaction,
            AssessmentKind.Coverage.ToStoredKind(), tokenJson, selection.Selection.Sha256, selection.Selection.Words);
        if (header is null)
            return CommandOutcome<CurrentEvidenceIds?>.Success(null);
        var measurementIds = new Dictionary<string, string>(StringComparer.Ordinal);
        if (header.Invocation?.InvocationId is { } invocationId &&
            repository.FindSameInvocationId(connection, transaction,
                AssessmentKind.Correctness.ToStoredKind(), tokenJson, invocationId) is { } correctnessId)
        {
            measurementIds[AssessmentKinds.Correctness] = correctnessId;
        }
        var replacementHeaders = repository.ReadReplacementHeaders(connection, transaction,
            AssessmentKind.Coverage.ToStoredKind(), tokenJson, header.AssessmentId);
        var replacementIds = AssessmentWordOverlay.ReplacementsFor(header, replacementHeaders)
            .Select(run => run.AssessmentId).ToArray();
        return CommandOutcome<CurrentEvidenceIds?>.Success(
            new CurrentEvidenceIds(header.AssessmentId, replacementIds, measurementIds));
    }

    /// <summary>Resolves current evidence and its supporting records for the current-evidence snapshot.</summary>
    /// <remarks>The matching run pointers are selected here so every caller follows one currentness rule.</remarks>
    internal static CommandOutcome<CurrentEvidenceResolution> ResolveCurrent(MotifDatabase database,
        ProjectLocator project, bool includeDefaultSelection, bool forOverview = false)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(project);
        using var connection = database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        return ResolveCurrent(database, project, includeDefaultSelection, connection, transaction, forOverview);
    }

    internal static CommandOutcome<CurrentEvidenceResolution> ResolveCurrent(MotifDatabase database,
        ProjectLocator project, bool includeDefaultSelection, SqliteConnection connection, SqliteTransaction transaction,
        bool forOverview = false)
    {
        var current = new BaselineRepository(database).GetCurrentEvidence(connection, transaction, ProjectWorkspaceKey.Compute(project));
        var saved = includeDefaultSelection ? new NamedSelectionRepository(database).GetDefault(connection, transaction) : null;
        ResolvedSelectionSnapshot? selection = null;
        AssessmentRecord? assessment = null;
        IReadOnlyList<AssessmentRecord> reruns = [];
        EvidenceSet? set = null;
        if (current is not null && saved is not null)
        {
            var resolved = CurrentEvidenceQuery.ResolveSelection(current.Summary, saved);
            if (!resolved.Succeeded)
                return CommandOutcome<CurrentEvidenceResolution>.Refused(resolved.Refusal!);
            selection = resolved.Value!;
            var tokenJson = JsonSerializer.Serialize(current.Baseline.Token, MotifJson.CreateOptions());
            var repository = new AssessmentRepository(database);
            var projection = forOverview
                ? AssessmentRepository.WordProjection.OverviewOnly
                : AssessmentRepository.WordProjection.Full;
            assessment = repository.FindLatestBaselineAssessment(connection, transaction, AssessmentKind.Coverage.ToStoredKind(), tokenJson,
                selection.Selection.Sha256, selection.Selection.Words, projection);
            string? correctnessAssessmentId = null;
            if (assessment is not null)
            {
                if (assessment.Invocation?.InvocationId is { } invocationId)
                {
                    string? SameInvocation(AssessmentKind kind) => repository.FindSameInvocationId(
                        connection, transaction, kind.ToStoredKind(), tokenJson, invocationId);
                    correctnessAssessmentId = SameInvocation(AssessmentKind.Correctness);
                }
                var replacementHeaders = repository.ReadReplacementHeaders(connection, transaction,
                    AssessmentKind.Coverage.ToStoredKind(), tokenJson, assessment.AssessmentId);
                reruns = AssessmentWordOverlay.ReplacementsFor(assessment, replacementHeaders)
                    .Select(header => repository.Get(connection, transaction, header.AssessmentId, projection)).ToArray();
                selection = selection with
                {
                    Selection = selection.Selection with { Provenance = assessment.Selection.Provenance },
                    OccurrencesByWord = MergeRecordedOccurrences(selection.OccurrencesByWord,
                        AssessmentWordOverlay.Apply(assessment.Words ?? [], reruns)),
                };
                var measurementIds = new Dictionary<string, string>(StringComparer.Ordinal);
                if (correctnessAssessmentId is not null)
                    measurementIds[AssessmentKinds.Correctness] = correctnessAssessmentId;
                var grammarCheckId = new GrammarCheckRepository(database).GetLatest(connection, transaction, tokenJson) is null
                    ? null
                    : tokenJson;
                var measuredWords = AssessmentEvidenceSet.Create(assessment, reruns).Words
                    .Select(word => word.Word).ToArray();
                set = EvidenceSet.FromProject(current.Baseline.Token, assessment.AssessmentId,
                    reruns.Select(run => run.AssessmentId).ToArray(), measurementIds, grammarCheckId, measuredWords);
            }
        }

        return CommandOutcome<CurrentEvidenceResolution>.Success(new CurrentEvidenceResolution(
            current, saved, selection, assessment, reruns, set));
    }

    private static IReadOnlyDictionary<string, int> MergeRecordedOccurrences(
        IReadOnlyDictionary<string, int> resolved, IReadOnlyList<AssessedWord>? words)
    {
        if (words is null) return resolved;
        var merged = resolved.ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        foreach (var word in words)
            if (word.OccurrenceCount is { } count) merged[word.Word] = count;
        return merged;
    }
}

/// <summary>The Assessment ids of a project's current evidence set, resolved without loading word payloads.</summary>
internal sealed record CurrentEvidenceIds(
    string RootAssessmentId,
    IReadOnlyList<string> ReplacementAssessmentIds,
    IReadOnlyDictionary<string, string> MeasurementIds);

/// <summary>Supporting records selected with one current evidence set.</summary>
/// <param name="Current">The project's captured Baseline and summary, when one exists.</param>
/// <param name="DefaultSelection">The saved Default Selection, when requested and present.</param>
/// <param name="Selection">The Default Selection resolved against the captured Text inventory.</param>
/// <param name="MatchingAssessment">The root Assessment named by <paramref name="Set"/>.</param>
/// <param name="Reruns">The replacement runs named by <paramref name="Set"/>.</param>
/// <param name="Set">The same set returned by <see cref="EvidenceSets.Current"/>.</param>
internal sealed record CurrentEvidenceResolution(
    CurrentBaselineEvidence? Current,
    NamedSelectionRecord? DefaultSelection,
    ResolvedSelectionSnapshot? Selection,
    AssessmentRecord? MatchingAssessment,
    IReadOnlyList<AssessmentRecord> Reruns,
    EvidenceSet? Set);
