using System.Text;
using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using DryRunModel = SIL.Motif.Model.DryRun.DryRun;

namespace SIL.Motif.Commands;

/// <summary>
/// The verbs that put durable work in the queue and read back what became of it.
/// </summary>
/// <remarks>
/// Both open the paired database directly, like every other verb. Enqueueing returns as soon as the row
/// is committed rather than waiting for the work, because the runner that will do it is a different
/// process and may not even be started yet — the row is the whole message.
/// </remarks>
public static class JobCommands
{
    /// <summary>The durable kind a queued Baseline refresh carries.</summary>
    public const string BaselineRefreshKind = "baseline-refresh";

    /// <summary>The durable kind a queued Dry Run carries.</summary>
    public const string DryRunKind = "dry-run";

    /// <summary>The durable kind a queued Trial carries.</summary>
    public const string TrialKind = "trial";

    /// <summary>The default bound of a wait for a job before it reports the job still unfinished.</summary>
    public static TimeSpan DefaultWaitTimeout => Contention.Budgets.JobWaitDefaultTimeout;

    // A Dry Run or Trial measures the stored Baseline; one older than the saved project would test the old grammar.
    internal static Refusal? StaleBaselineRefusal(ProjectLocator project, BaselineRecord? baseline, string measure) =>
        baseline is not null && File.Exists(project.FullFwDataPath) &&
        File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks > baseline.SourceLastWriteUtc.UtcDateTime.Ticks
            ? new Refusal(RefusalCodes.ChangeRefreshRequired, FailureReason.Refused,
                $"The project was saved after its Baseline was captured, so a {measure} would test the grammar as it was. " +
                "Run `baseline capture` first, then try again.")
            : null;

    /// <summary>
    /// Freezes a Draft or finalized Proposal and its prerequisite closure before queueing a Dry Run.
    /// </summary>
    public static CommandOutcome<JobEnqueuedResponse> EnqueueDryRun(EnqueueDryRunRequest request) =>
        ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var repository = new ProposalRepository(database);
            ProposalRecord record;
            try
            {
                var id = ProposalCommands.NormalizeId(request.ProposalId);
                record = repository.Get(CanonicalId.Parse(id));
                if (record.DraftName is null) (record, _) = repository.GetFinalized(CanonicalId.Parse(id));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }

            var proposalJson = CanonicalProposalJson(record);
            var proposal = ProposalJsonParser.Parse(proposalJson);
            IReadOnlyList<FrozenProposalRevision> prerequisites;
            try
            {
                prerequisites = repository.FreezePrerequisites(proposal);
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }

            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var baseline = new BaselineRepository(database).GetCurrentPublished(workspaceKey);
            if (StaleBaselineRefusal(project, baseline, "Dry Run") is { } stale)
                return CommandOutcome<JobEnqueuedResponse>.Refused(stale);
            DryRunSourceBinding? source = null;
            try
            {
                if (baseline is not null)
                    source = DryRunSourceBinding.Capture(baseline.Token, baseline.RootDirectory, baseline.FwDataPath);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // The copy vanished after the check; the job then waits for a fresh capture.
            }
            var contents = prerequisites.Prepend(FrozenProposalRevision.Create(proposalJson)).ToArray();
            var prepared = contents.Select(content => ProposalContentStore.Prepare(database, content)).ToArray();
            void KeepContent()
            {
                foreach (var content in prepared) content.Keep();
            }
            KeepContent();
            var references = prepared.Select(content => content.Reference).ToArray();
            var input = new DryRunJobInput(DryRunJobInput.CurrentSchemaVersion, references[0], references[1..], source)
            { NoBackground = request.NoBackground };
            var jobs = new JobRepository(database);
            var inputJson = JsonSerializer.Serialize(input, MotifJson.CreateOptions());
            var created = request.Claim is { } claim
                ? jobs.CreateClaimed(workspaceKey, DryRunKind, inputJson, NowStamp(), claim, KeepContent)
                : jobs.Create(CanonicalId.Mint("job/").Value, workspaceKey, DryRunKind, inputJson, NowStamp(),
                    beforeInsert: KeepContent);
            return CommandOutcome<JobEnqueuedResponse>.Success(
                new JobEnqueuedResponse(created.JobId, DryRunKind, workspaceKey));
        });

    /// <summary>
    /// Loads one Proposal — a committed revision or an uncommitted Draft, either resolves — through
    /// <see cref="ProposalRepository.Get"/>, refusing before any row is queued when it is absent, then
    /// queues a Trial job and returns the job id that names it. The words it measures are the Affected Set and canary
    /// <see cref="TrialWorkflow"/> froze, so every front end tries a Proposal the same way.
    /// </summary>
    public static CommandOutcome<JobEnqueuedResponse> EnqueueTrial(EnqueueTrialRequest request,
        string? parserPath = null)
    {
        if (InvalidTrialWords(request) is { } invalid) return CommandOutcome<JobEnqueuedResponse>.Refused(invalid);
        using var prequeueCost = CostTally.Start();
        return WithReviewInputLease(request.WithPrequeueClock(), (leased, onPinned) => EnqueueTrialCaptured(leased, parserPath, null, onPinned));
    }

    private static CommandOutcome<JobEnqueuedResponse> EnqueueTrialCaptured(EnqueueTrialRequest request,
        string? parserPath, ProjectParseLease? admission, Action<IDisposable>? onPinned = null)
    {
        var frozen = CostTally.Time("proposal-validation", () => FreezeTrialProposal(request));
        if (!frozen.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(frozen.Refusal!);
        request = frozen.Value!;
        var words = CostTally.Time("words-resolve", () => ResolveTrialWords(request));
        if (!words.Succeeded) return CommandOutcome<JobEnqueuedResponse>.Refused(words.Refusal!);
        var captured = CostTally.Time("review-capture", () => ReviewTrialCapture.Capture(request, words.Value, parserPath, onPinned));
        return captured.Succeeded ? EnqueueTrialCore(captured.Value!, parserPath, null, admission)
            : CommandOutcome<JobEnqueuedResponse>.Refused(captured.Refusal!);
    }

    internal static CommandOutcome<JobEnqueuedResponse> EnqueueTrialAdmitted(EnqueueTrialRequest request,
        string? parserPath, ProjectParseLease? admission)
    {
        if (InvalidTrialWords(request) is { } invalid) return CommandOutcome<JobEnqueuedResponse>.Refused(invalid);
        if (request.ReviewInputs is not null)
            return WithReviewInputLease(request, (leased, _) => EnqueueTrialCore(leased, parserPath, null, admission));
        return WithReviewInputLease(request, (leased, onPinned) => EnqueueTrialCaptured(leased, parserPath, admission, onPinned));
    }

    internal static CommandOutcome<JobEnqueuedResponse> WithReviewInputLease(EnqueueTrialRequest request,
        Func<EnqueueTrialRequest, CommandOutcome<JobEnqueuedResponse>> action) =>
        WithReviewInputLease(request, (leased, _) => action(leased));

    internal static CommandOutcome<JobEnqueuedResponse> WithReviewInputLease(EnqueueTrialRequest request,
        Func<EnqueueTrialRequest, Action<IDisposable>, CommandOutcome<JobEnqueuedResponse>> action)
    {
        if (request.ReviewLeaseHeld)
        {
            var nestedPins = new List<IDisposable>();
            try { return action(request, pin => { lock (nestedPins) nestedPins.Add(pin); }); }
            finally { DisposePins(nestedPins); }
        }
        return ProjectStoreCommand.RunShared(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            using var lease = ReviewInputArtifacts.Acquire(database.FullPath);
            var pins = new List<IDisposable>();
            try
            {
                if (request.ReviewInputs is { } existing &&
                    !string.IsNullOrWhiteSpace(existing.Sha256) &&
                    ReviewInputCatalog.IsHexDigest(existing.Sha256))
                    pins.Add(ReviewInputArtifacts.PinInFlight(database.FullPath, existing.Sha256));
                return action(request with { ReviewLeaseHeld = true }, pin => { lock (pins) pins.Add(pin); });
            }
            finally
            {
                DisposePins(pins);
                try { ReviewInputArtifacts.SweepUnderLease(database); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                    InvalidOperationException or JsonException or Microsoft.Data.Sqlite.SqliteException or ArgumentException or
                    ContractParseException) { }
            }
        });
    }

    private static void DisposePins(List<IDisposable> pins)
    {
        IDisposable[] snapshot;
        lock (pins)
        {
            snapshot = pins.ToArray();
            pins.Clear();
        }
        for (var index = snapshot.Length - 1; index >= 0; index--)
            snapshot[index].Dispose();
    }

    // The CLI's time before the job exists, less the before-side parse and its slot wait.
    private static IReadOnlyList<TrialPhase>? CliPhases(EnqueueTrialRequest request)
    {
        if (request.PrequeueStartedTimestamp == 0) return null;
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(request.PrequeueStartedTimestamp).TotalSeconds;
        var beforeWait = request.BeforeSlotWaitSeconds ?? 0;
        var stages = new Dictionary<string, double>(StringComparer.Ordinal);
        if (request.PrequeueStores is { } stores)
            stages["store-open"] = Math.Round(stores.OpenSeconds, 3);
        if (request.PrequeueCost is { } cost)
            foreach (var (stage, seconds) in cost.SnapshotStages())
                stages[stage] = seconds;
        var detail = request.PrequeueStores?.Describe();
        if (request.PrequeueCost is { } prequeueCost)
            detail = detail is null ? prequeueCost.Describe() : detail + "; " + prequeueCost.Describe();
        var prequeue = new TrialPhase(TrialPhaseNames.CliPrequeue,
            Math.Round(Math.Max(0, elapsed - (request.BeforeParsePhase?.Seconds ?? 0) - beforeWait), 3))
            {
                Detail = detail,
                ProjectLoads = request.PrequeueCost?.ProjectLoads,
                Stages = stages.Count == 0 ? null : stages,
            };
        var waitPhase = beforeWait > 0
            ? new TrialPhase(TrialPhaseNames.ParserSlotWait, Math.Round(beforeWait, 3)) { Note = "before" }
            : null;
        TrialPhase?[] timed = [prequeue, request.BeforeParsePhase, request.BeforeSecondPassPhase, waitPhase];
        return timed.OfType<TrialPhase>().ToArray();
    }

    internal static CommandOutcome<JobEnqueuedResponse> EnqueueStoppedTrial(EnqueueTrialRequest request,
        string? parserPath, Refusal stop) => EnqueueTrialCore(request, parserPath, stop);

    private static CommandOutcome<JobEnqueuedResponse> EnqueueTrialCore(EnqueueTrialRequest request,
        string? parserPath, Refusal? stop, ProjectParseLease? admission = null)
    {
        if ((InvalidTrialWords(request) ?? InvalidTrialBudget(request)) is { } invalid)
            return CommandOutcome<JobEnqueuedResponse>.Refused(invalid);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var repository = new ProposalRepository(database);
            ProposalRecord record;
            try
            {
                record = LoadTrialProposal(repository, request.ProposalId);
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }

            if (record.DraftName is not null && request.ExpectedDraftRevision is { } expectedRevision &&
                DraftRevision.Compute(record.ProposalJson) != expectedRevision)
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                    "draft.revision-conflict", FailureReason.Refused,
                    "The Draft changed after it was checked. Reload it before queueing a Trial.",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["draftName"] = record.DraftName }));

            if (request.ReviewInputs is not null && (request.ReviewProposal is not { } capturedProposal ||
                capturedProposal.DraftName != record.DraftName || capturedProposal.ProposalJson != record.ProposalJson ||
                capturedProposal.IntentDigest != record.IntentDigest))
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                    RefusalCodes.TrialReviewInputUnavailable, FailureReason.Refused,
                    "The Proposal changed after its review inputs were captured. Queue the Trial again."));

            var jobs = new JobRepository(database);
            var jobId = request.Claim?.JobId ?? CanonicalId.Mint("job/").Value;
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            if (StaleBaselineRefusal(project, new BaselineRepository(database).GetCurrentPublished(workspaceKey), "Trial")
                is { } staleBaseline)
                return CommandOutcome<JobEnqueuedResponse>.Refused(staleBaseline);
            if (request.ReviewInputs is { } reviewInputs)
            {
                try
                {
                    if (ReviewInputArtifacts.Read(database, reviewInputs).Baseline !=
                        new BaselineRepository(database).GetCurrentPublished(workspaceKey)?.Token)
                        return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                            RefusalCodes.TrialReviewBaselineChanged, FailureReason.Refused,
                            "The Baseline changed after the review inputs were captured. Queue the Trial again."));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(
                        RefusalCodes.TrialReviewInputUnavailable, FailureReason.Refused, exception.Message));
                }
            }
            var proposalJson = CanonicalProposalJson(record);
            var proposal = ProposalJsonParser.Parse(proposalJson);
            IReadOnlyList<FrozenProposalRevision> prerequisites;
            try
            {
                prerequisites = repository.FreezePrerequisites(proposal);
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }
            // One spelling for job input, scope, Selection and the Trial's own word list, as an Assess stores it.
            var words = request.Words
                ?.Select(word => word.Normalize(System.Text.NormalizationForm.FormD))
                .Distinct(StringComparer.Ordinal).ToArray();
            // A Trial of the default Selection measures the words it holds now, whatever the default becomes.
            var frozen = request.FrozenSelection;
            if (words is null && !request.AllWords && request.ReviewInputs is null)
            {
                if (ResolveFrozenDefault(database, project) is { } resolvedDefault)
                {
                    // Declared words are measured whatever Text holds them, even an excluded one.
                    words = AddDeclaredWords(request, resolvedDefault.Words);
                    frozen = resolvedDefault.Frozen;
                }
                else if (UnresolvedExclusionRefusal(database) is { } unresolved)
                    return CommandOutcome<JobEnqueuedResponse>.Refused(unresolved);
            }
            var wordList = words is not null && words.Sum(word => (long)Encoding.UTF8.GetByteCount(word) + 4) > 65536
                ? JobWordLists.Store(database, words) : null;
            var canaryList = request.CanaryWords is { Count: > 0 } canaryWords ? JobWordLists.Store(database, canaryWords) : null;
            var contents = prerequisites.Prepend(FrozenProposalRevision.Create(proposalJson)).ToArray();
            var prepared = contents.Select(content => ProposalContentStore.Prepare(database, content)).ToArray();
            void KeepContent()
            {
                foreach (var content in prepared) content.Keep();
            }
            KeepContent();
            var references = prepared.Select(content => content.Reference).ToArray();
            var input = new TrialJobInput(references[0], null, wordList is null ? words : null, request.AllWords, references[1..],
                request.Limits ?? ResolveTrialLimits(database, project, null, parserPath)?.Limits,
                request.BaselineAssessmentIds, request.NegativeWords, WordList: wordList,
                ReviewInputs: request.ReviewInputs, ReviewBaselines: request.ReviewBaselines,
                ReviewBeforeStopCode: request.ReviewBeforeStopCode,
                ReviewBeforePartial: request.ReviewBeforePartial is { Count: > 0 } partial
                    ? TrialReviewEvidence.StoreBefore(database, partial) : null,
                ReviewRevision: record.DraftName is null ? IntentDigest.Compute(proposal) : null,
                ReviewCounterSemantics: request.ReviewInputs is null ? null : SIL.Motif.Host.PanGloss.PanGlossInterfaceVersions.StatsCounterSemanticsVersion)
                {
                    CliPhases = CliPhases(request),
                    DefaultSelection = frozen,
                    ExpectedLosses = request.ExpectedLosses?.ToArray(),
                    ExpectedGoldDoubled = request.ExpectedGoldDoubled?.ToArray(),
                    ExpectedCapped = request.ExpectedCapped?.ToArray(),
                    ExpectedGain = request.ExpectedGain?.ToArray(),
                    ExpectedOpen = request.ExpectedOpen?.ToArray(),
                    ExpectedWork = request.ExpectedWork,
                    ExpectedLostReadings = request.ExpectedLostReadings?.ToArray(),
                    NoBackground = request.NoBackground,
                    BudgetSeconds = request.BudgetSeconds,
                    Sample = request.Affected is not null ? TrialSampleKind.Affected : TrialSampleKind.Stratified,
                    Affected = request.Affected,
                    Canary = request.Canary,
                    Build = TrialBuildCheck.Running(parserPath),
                    CanaryList = canaryList,
                    ExportRevision = record.DraftName is null ? record.IntentDigest : DraftRevision.Compute(record.ProposalJson),
                    ReviewBeforeDispatches = request.ReviewBeforeDispatches?.Select(batch => batch with
                    {
                        WordList = JobWordLists.Store(database, batch.Words!),
                        Words = null,
                    }).ToArray(),
                };
            var inputJson = JsonSerializer.Serialize(input, MotifJson.CreateOptions());
            var stamped = JobParserPin.Stamp(inputJson, parserPath);
            if (stop is null)
                return QueueTrial(jobs, record, jobId, workspaceKey, stamped, request.BaselineAssessmentIds, admission,
                    request.Claim, KeepContent);
            var status = stop.Reason == FailureReason.StoppedByBudget ? JobStatus.StoppedByBudget :
                stop.Reason == FailureReason.Cancelled ? JobStatus.Cancelled : JobStatus.Failed;
            try
            {
                var stopped = jobs.RecordInterrupted(jobId, workspaceKey, TrialKind, stamped,
                    JsonSerializer.Serialize(new { code = stop.Code, message = stop.Message,
                        wordsDone = int.TryParse(stop.Facts?.GetValueOrDefault("wordsDone"), out var done) ? done : (int?)null,
                        wordsNotDone = int.TryParse(stop.Facts?.GetValueOrDefault("wordsNotDone"), out var notDone) ? notDone : (int?)null }),
                    NowStamp(), status, record.ProposalId, record.DraftName,
                    record.DraftName is null ? null : record.ProposalJson,
                    record.DraftName is null ? record.IntentDigest : null,
                    beforeInsert: KeepContent,
                    failureCategory: stop.Code switch
                    {
                        RefusalCodes.AssessParserKilled => JobFailureCategory.ParserKilled,
                        RefusalCodes.AssessOutOfMemory => JobFailureCategory.OutOfMemory,
                        _ => null,
                    });
                if (input.ReviewInputs is not null)
                {
                    TrialReviewLedger? ledger = null;
                    try { ledger = TrialReviewEvidence.BuildInterruptedLedger(database, stopped, Side.Before, stop.Code); }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        System.Diagnostics.Trace.TraceError("Could not build the interrupted Trial review ledger: {0}", exception.Message);
                    }
                    try
                    {
                        new SIL.Motif.Worker.Runtime.Review.TrialReviewPublisher(database).PublishAsync(
                            new SIL.Motif.Worker.Runtime.Review.ReviewPublishRequest(stopped.JobId), ledger, CancellationToken.None)
                            .GetAwaiter().GetResult();
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        System.Diagnostics.Trace.TraceError("Could not publish the interrupted Trial review: {0}", exception.Message);
                    }
                }
                return CommandOutcome<JobEnqueuedResponse>.Success(
                    new JobEnqueuedResponse(stopped.JobId, TrialKind, workspaceKey));
            }
            catch (TrialProposalGoneException)
            {
                return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(RefusalCodes.TrialProposalGone,
                    FailureReason.NotFound, "The Proposal changed while the Trial was being recorded."));
            }
        });
    }

    /// <summary>What is wrong with <paramref name="request"/> as far as can be told without a parser, else null.</summary>
    internal static Refusal? TrialRequestProblem(EnqueueTrialRequest request)
    {
        if ((InvalidTrialWords(request) ?? InvalidTrialBudget(request)) is { } invalid) return invalid;
        var stored = ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var record = LoadTrialProposal(new ProposalRepository(database), request.ProposalId);
                // A stored Draft loads as a record even when its content is no Proposal.
                ProposalJsonParser.Parse(CanonicalProposalJson(record));
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<string>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }
            ReadTrialLimitPolicy(database, project, null);
            return CommandOutcome<string>.Success(request.ProposalId);
        });
        return stored.Refusal ?? TrialWorkflow.ResolveExpectations(request).Refusal;
    }

    private static ProposalRecord LoadTrialProposal(ProposalRepository repository, string proposalId)
    {
        var id = CanonicalId.Parse(ProposalCommands.NormalizeId(proposalId));
        var record = repository.Get(id);
        if (record.DraftName is null) (record, _) = repository.GetFinalized(id);
        return record;
    }

    private static Refusal? InvalidTrialBudget(EnqueueTrialRequest request) =>
        request.BudgetSeconds is < 60 or > 4294967
            ? new Refusal(RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument,
                "The Assessment time limit must be between 60 and 4294967 seconds.")
            : null;

    internal static Refusal? InvalidTrialWords(EnqueueTrialRequest request)
    {
        if (request.Words?.Any(word => string.IsNullOrWhiteSpace(word) ||
                !string.Equals(word, word.Trim(), StringComparison.Ordinal)) == true)
            return new Refusal(RefusalCodes.JobInvalidWords, FailureReason.InvalidArgument,
                "Trial words must be nonblank and have no surrounding whitespace.");
        return null;
    }

    /// <summary>The digest of a word list: its distinct words in NFD, ordered, so the same list in any order matches.</summary>
    internal static string WordListDigest(IEnumerable<string> words) => "sha256:" + Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            words.Select(word => word.Normalize(System.Text.NormalizationForm.FormD)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)))));

    // The job is inserted only if the Proposal, or the Draft the Trial was read from, still exists in that write.
    internal static CommandOutcome<JobEnqueuedResponse> QueueTrial(JobRepository jobs, ProposalRecord record,
        string jobId, string workspaceKey, string stampedInput, IReadOnlyList<string>? requiredAssessments,
        ProjectParseLease? admission = null, InCommandClaim? claim = null, Action? beforeInsert = null)
    {
        try
        {
            var created = jobs.CreateTrial(jobId, workspaceKey, stampedInput, NowStamp(), requiredAssessments,
                record.ProposalId, record.DraftName, admission,
                record.DraftName is null ? null : record.ProposalJson,
                record.DraftName is null ? record.IntentDigest : null, claim, beforeInsert);
            return CommandOutcome<JobEnqueuedResponse>.Success(
                new JobEnqueuedResponse(created.JobId, TrialKind, workspaceKey));
        }
        catch (TrialProposalGoneException)
        {
            return CommandOutcome<JobEnqueuedResponse>.Refused(new Refusal(RefusalCodes.TrialProposalGone,
                FailureReason.NotFound,
                "The Proposal was discarded, deleted or finalized while the Trial was being queued, so nothing was tried.",
                new Dictionary<string, string>(StringComparer.Ordinal) { ["proposalId"] = record.ProposalId.Value }));
        }
    }

    /// <summary>
    /// The limit policy a Trial or Assessment runs under. A saved Selection's own limit wins, except a limit equal to the
    /// built-in default, which every Selection saved without a limit carries and which therefore counts as unset: the
    /// scope's limit (which takes the project's <c>[parser] work-limit</c>) applies instead, keeping the Selection's time
    /// mode and budget. Throws <see cref="ProjectConfigurationException"/> for an invalid configuration file.
    /// </summary>
    internal static SelectionParsingLimits? ReadTrialLimitPolicy(MotifDatabase database, ProjectLocator project, string? scopeName)
    {
        var limits = new NamedSelectionRepository(database).GetDefault()?.Limits;
        var scopes = new ProjectConfigurationReader().Read(project).Scopes;
        var scope = scopes.FirstOrDefault(declared => declared.Name == (scopeName ?? AssessmentScopeConfiguration.DefaultName))
            ?? scopes[0];
        return SelectionLimitPolicy.FollowingProject(limits, scope.PerWordParserWorkLimit);
    }

    /// <summary>
    /// The limits a Trial runs under, resolved through <see cref="ParseRunLimits.ForRun"/> as Assess resolves them, so
    /// Baseline and Trial stop a word at the same cap. Null when the project has no limit policy.
    /// </summary>
    internal static Assess.BeforeAssessmentReuse.AdoptedSafetyNet? ResolveTrialLimits(MotifDatabase database,
        ProjectLocator project, string? scopeName, string? parserPath)
    {
        parserPath ??= SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate();
        var policy = ReadTrialLimitPolicy(database, project, scopeName);
        if (policy is null) return null;
        var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        var rate = ParseRunLimits.ReadRate(new AssessmentRepository(database));
        var configuration = new ProjectConfigurationReader().Read(project);
        var scopes = configuration.Scopes;
        var scope = scopes.FirstOrDefault(declared => declared.Name == (scopeName ?? AssessmentScopeConfiguration.DefaultName))
            ?? scopes[0];
        var parsedCollect = scope.Collect
            .Select(name => Enum.TryParse<AssessmentKind>(name, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
                ? (AssessmentKind?)parsed : null)
            .ToArray();
        var collect = parsedCollect.All(kind => kind is not null) ? parsedCollect.Select(kind => kind!.Value).ToArray() : null;
        var adopted = collect is null
            ? ParseRunLimits.ForRun(database, rate, baseline?.Token, policy, parserPath)
            : ParseRunLimits.ForRun(database, rate, baseline?.Token, policy, parserPath,
                Assess.BeforeAssessmentReuse.PrimaryKind(collect), collect);
        var explicitTime = policy.TimeMode == SelectionTimeLimitMode.Explicit;
        var reason = ParseRunLimits.NoSecondPassReason(adopted.Limits, configuration.SecondPassWorkLimit, explicitTime);
        return adopted with
        {
            Limits = ParseRunLimits.WithSecondPass(adopted.Limits, rate, configuration.SecondPassWorkLimit, explicitTime),
            Detail = reason is null ? adopted.Detail : adopted.Detail is null ? reason : $"{adopted.Detail} {reason}",
        };
    }

    /// <summary>
    /// Freezes the limits a Trial runs under with <see cref="ResolveTrialLimits"/>. A caller's limits are kept as given.
    /// </summary>
    internal static CommandOutcome<EnqueueTrialRequest> FreezeTrialLimitsForReuse(EnqueueTrialRequest request, string? parserPath)
    {
        if (request.Limits is not null) return CommandOutcome<EnqueueTrialRequest>.Success(request);
        parserPath ??= SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate();
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            // Without a parser the estimate is not frozen, so the call that has one can still resolve it.
            if (parserPath is null)
            {
                // A configuration the caller got wrong is refused all the same.
                ReadTrialLimitPolicy(database, project, null);
                return CommandOutcome<EnqueueTrialRequest>.Success(request);
            }
            var resolved = ResolveTrialLimits(database, project, null, parserPath);
            return CommandOutcome<EnqueueTrialRequest>.Success(resolved is null ? request
                : request with { Limits = resolved.Limits, AdoptedNetDetail = resolved.Detail });
        });
    }

    internal static CommandOutcome<EnqueueTrialRequest> FreezeTrialProposal(EnqueueTrialRequest request)
    {
        if (request.ReviewProposal is not null) return CommandOutcome<EnqueueTrialRequest>.Success(request);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                var id = CanonicalId.Parse(ProposalCommands.NormalizeId(request.ProposalId));
                var record = repository.Get(id);
                if (record.DraftName is null) (record, _) = repository.GetFinalized(id);
                return CommandOutcome<EnqueueTrialRequest>.Success(request with { ReviewProposal = record });
            }
            catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<EnqueueTrialRequest>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }
        });
    }

    /// <summary>The frozen default words plus the declared words, each listed once.</summary>
    private static string[] AddDeclaredWords(EnqueueTrialRequest request, IEnumerable<string> defaultWords)
    {
        var declared = TrialDeclaredWords.Of(request.ExpectedLosses, request.ExpectedGoldDoubled, request.ExpectedCapped, request.ExpectedGain, request.ExpectedOpen,
            request.ExpectedLostReadings)
            .Select(word => word.Normalize(System.Text.NormalizationForm.FormD));
        return [.. TrialDeclaredWords.Merge(defaultWords, declared)];
    }

    /// <summary>
    /// The refusal when the default Selection keeps Texts out and the Trial cannot freeze its words: the scope query
    /// cannot tell which words belong to the excluded Texts, so it would measure them. Null when nothing is excluded.
    /// </summary>
    internal static Refusal? UnresolvedExclusionRefusal(MotifDatabase database) =>
        new NamedSelectionRepository(database).GetDefault() is { ExcludedTextIds.Count: > 0 }
            ? new Refusal(RefusalCodes.SelectionExcludedUnresolved, FailureReason.Refused,
                "The default Selection keeps Texts out, but no current Baseline gives the words of the Texts it keeps in " +
                "(or every Text is excluded), so the Trial cannot leave the excluded Texts' words out. " +
                "Next: run `baseline capture`, or change the exclusion with `selection set-default`.")
            : null;

    private sealed record FrozenHolder(FrozenDefaultSelection? Frozen);

    /// <summary>The default Selection as it stands now, frozen for a Trial; null when it names no word.</summary>
    internal static FrozenDefaultSelection? FreezeDefaultSelection(string fwDataPath, string productVersion) =>
        ProjectStoreCommand.Run(fwDataPath, productVersion, (database, project) =>
            CommandOutcome<FrozenHolder>.Success(new FrozenHolder(ResolveFrozenDefault(database, project)?.Frozen))).Value?.Frozen;

    internal static (FrozenDefaultSelection Frozen, string[] Words)? ResolveFrozenDefault(MotifDatabase database, ProjectLocator project)
    {
        var current = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
        var saved = new NamedSelectionRepository(database).GetDefault();
        if (current is null || saved is null ||
            CurrentEvidenceQuery.ResolveSelection(current.Summary, saved) is not { Succeeded: true, Value: { Selection.Words.Count: > 0 } resolved })
            return null;
        return (new FrozenDefaultSelection(resolved.ChosenTextIds, saved.ExcludedTextIds), [.. resolved.Selection.Words]);
    }

    /// <summary>The words a Trial request would measure: the Affected Set and canary the workflow froze, or the words an internal caller named; null means the Default Selection.</summary>
    internal static CommandOutcome<IReadOnlyList<string>?> ResolveTrialWords(EnqueueTrialRequest request) =>
        InvalidTrialWords(request) is { } invalid
            ? CommandOutcome<IReadOnlyList<string>?>.Refused(invalid)
            : CommandOutcome<IReadOnlyList<string>?>.Success(request.Words);

    /// <summary>
    /// Polls one Dry Run job until it reaches a terminal state, binds the published anchor onto the
    /// Proposal exactly as the in-process verb used to (so <c>apply</c> keeps working), and returns it.
    /// A job still not terminal when <see cref="WaitForDryRunRequest.Timeout"/> elapses is reported as its
    /// own distinct refusal rather than as though the Dry Run had failed.
    /// </summary>
    public static CommandOutcome<DryRunProjection> WaitForDryRun(
        WaitForDryRunRequest request, CancellationToken cancellationToken = default,
        bool cancelOnTimeout = false, Action? wakeRunner = null, Action<string>? reportStall = null,
        bool wakeImmediately = false, IProgress<JobStatusResponse>? progress = null)
    {
        var waited = JobWait.WaitAsync(request.FwDataPath, request.JobId, progress, cancellationToken,
            request.Timeout, request.ProductVersion, cancelOnTimeout, wakeRunner, reportStall: reportStall,
            waitForTerminal: request.WaitForTerminal, expectedKind: DryRunKind, expectedProposal: request.ProposalId,
            wakeImmediately: wakeImmediately, startsJob: true)
            .GetAwaiter().GetResult();
        if (!waited.Succeeded) return CommandOutcome<DryRunProjection>.Refused(waited.Refusal!);

        // The runner may still hold the store's write lock when the job ends, so reading the result waits that out.
        return JobWait.RunStoreWithinAsync(() => ReadDryRunResult(request), request.JobId, request.Timeout,
            cancellationToken, startsJob: true)
            .GetAwaiter().GetResult();
    }

    private static CommandOutcome<DryRunProjection> ReadDryRunResult(WaitForDryRunRequest request) =>
        ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var job = new JobRepository(database).Get(request.JobId);
            if (job is null) return CommandOutcome<DryRunProjection>.Refused(JobNotFound(request.JobId));
            if (job.Status != JobStatus.CompletedDryRunOnly || job.DryRunJson is null)
            {
                if (job.Status == JobStatus.Failed && ReadDryRunRefusal(job) is { } refusal)
                    return CommandOutcome<DryRunProjection>.Refused(refusal);
                var failureReason = job.Status == JobStatus.Failed
                    ? FailureField(job.ResultJson, "message") ?? FailureField(job.ResultJson, "detail") : null;
                return CommandOutcome<DryRunProjection>.Refused(new Refusal(
                    "job.dry-run-incomplete", FailureReason.Refused,
                    "Dry Run job '" + request.JobId + "' finished as " + JobStatusJson.ToWire(job.Status) +
                    " rather than completing" + (failureReason is null ? "." : ": " + failureReason.TrimEnd('.') + "."),
                    Fact(("jobId", request.JobId), ("status", JobStatusJson.ToWire(job.Status)))));
            }

            try
            {
                var repository = new ProposalRepository(database);
                var id = ProposalCommands.NormalizeId(request.ProposalId);
                var canonicalId = CanonicalId.Parse(id);
                var dryRunInput = DryRunJobInput.Parse(job.InputJson);
                if (CanonicalId.Parse(dryRunInput.Proposal.ProposalId) != canonicalId)
                    throw new InvalidDataException("The Dry Run job belongs to another Proposal.");
                // A result whose content is no longer stored is answered from its effects alone.
                SIL.Motif.Contract.Model.Proposal? proposal = null;
                try { proposal = dryRunInput.Load(database).Proposal.Validate(); }
                catch (ProposalContentUnavailableException) { }
                var dryRun = ParsePublishedDryRun(job.DryRunJson);

                var completion = DryRunJobCompletion.Parse(job.ResultJson
                    ?? throw new InvalidDataException("The Dry Run has no source binding."));
                if (completion.ContentDigest != dryRun.IntentDigest)
                    throw new InvalidDataException("The Dry Run content differs from its source binding.");
                var record = repository.Get(canonicalId);
                var currentDigest = IntentDigest.Compute(ProposalJsonParser.Parse(CanonicalProposalJson(record)));
                var current = IsDryRunEvidenceCurrent(database, job.ProjectKey, currentDigest,
                    dryRun.IntentDigest, completion.BaselineToken);
                if (current) repository.SetAnchor(canonicalId, JsonSerializer.Serialize(dryRun.Anchor));

                return CommandOutcome<DryRunProjection>.Success(DryRunProjectionBuilder.Build(id, dryRun, proposal, ComposerVerbNames.Of) with
                {
                    Baseline = completion.BaselineToken,
                    EvidenceCurrent = current,
                    GuideSections = ProposalGuideSections.Read(database, project, id),
                    Reaffirmations = ProposalGuideSections.Reaffirmations(database, id),
                });
            }
            catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException or InvalidDataException)
            {
                return CommandOutcome<DryRunProjection>.Refused(ProposalCommands.ProposalLoadRefusal(exception));
            }
        });

    /// <summary>
    /// Polls one job until it reaches a terminal state and returns its status. A budget stop is a refusal
    /// so a waiting command reports the same failure as a direct Assessment.
    /// </summary>
    public static CommandOutcome<JobStatusResponse> WaitForJob(
        WaitForJobRequest request, Action? wakeRunner = null, Action<string>? reportStall = null,
        CancellationToken cancellationToken = default, string? trialProposal = null, bool wakeImmediately = false,
        bool startsJob = true)
    {
        var result = JobWait.WaitAsync(request.FwDataPath, request.JobId, null, cancellationToken,
            request.Timeout, request.ProductVersion, wakeRunner: wakeRunner, reportStall: reportStall,
            waitForTerminal: request.WaitForTerminal, expectedKind: trialProposal is null ? null : TrialKind,
            expectedProposal: trialProposal, wakeImmediately: wakeImmediately, startsJob: startsJob)
            .GetAwaiter().GetResult();
        if (result.Value is not { Status: JobStatus.StoppedByBudget } stopped) return result;
        return CommandOutcome<JobStatusResponse>.Refused(new Refusal(RefusalCodes.AssessmentStoppedByBudget,
            FailureReason.StoppedByBudget, stopped.FailureDetail ?? "Parsing stopped at the time limit.",
            new Dictionary<string, string> { ["jobId"] = stopped.JobId,
                ["wordsDone"] = (stopped.WordsDone ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["wordsNotDone"] = (stopped.WordsNotDone ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture) }));
    }

    /// <summary>Waits for a queued job to reach a terminal state.</summary>
    public static CommandOutcome<JobStatusResponse> Wait(JobsWaitRequest request,
        CancellationToken cancellationToken = default, Action? wakeRunner = null) =>
        WaitForJob(new WaitForJobRequest(request.FwDataPath, request.JobId, request.ProductVersion, request.Timeout,
            request.WaitForTerminal), wakeRunner, cancellationToken: cancellationToken,
            wakeImmediately: request.WaitForTerminal, startsJob: false);

    /// <summary>Reports what the durable store currently says about one job.</summary>
    public static CommandOutcome<JobStatusResponse> Show(ShowJobRequest request) =>
        Contention.RunStoreOutcome(Contention.Budgets.StoreRetry, () => ReadShow(request));

    /// <summary><see cref="Show"/>, refused unless the job is a Trial or Dry Run of this project's Proposal.</summary>
    public static CommandOutcome<JobStatusResponse> ShowForProposal(ShowJobRequest request, string kind,
        string proposalId) =>
        Contention.RunStoreOutcome(Contention.Budgets.StoreRetry,
            () => ReadStatus(request, validateOwner: true, kind, proposalId, trackExecution: false));

    private static CommandOutcome<JobStatusResponse> ReadShow(ShowJobRequest request) =>
        ReadStatus(request, validateOwner: false, expectedKind: null, expectedProposal: null, trackExecution: false);

    internal static CommandOutcome<JobStatusResponse> ShowForWait(ShowJobRequest request, string? expectedKind,
        string? expectedProposal, bool trackExecution)
    {
        TestPoints.JobWaitRead.Value?.Invoke();
        return ReadStatus(request, validateOwner: true, expectedKind, expectedProposal, trackExecution);
    }

    private static CommandOutcome<JobStatusResponse> ReadStatus(ShowJobRequest request, bool validateOwner,
        string? expectedKind, string? expectedProposal, bool trackExecution)
    {
        if (string.IsNullOrWhiteSpace(request.JobId))
            return CommandOutcome<JobStatusResponse>.Refused(JobIdRequired());

        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<JobStatusResponse>.Refused(JobNotFound(request.JobId)),
            (database, project) =>
        {
            PanGlossInvocationPage? invocations = null;
            if (request.Invocations)
            {
                if (ReadPaging.Offset(request.Cursor, out var invocationOffset) is { } invalidCursor)
                    return CommandOutcome<JobStatusResponse>.Refused(invalidCursor);
                if (request.Limit is { } asked && !ResultPaging.IsValid(invocationOffset, asked))
                    return CommandOutcome<JobStatusResponse>.Refused(ReadPaging.InvalidLimit());
                if (!PanGlossInvocationStore.IsForeign(request.JobId, ProjectWorkspaceKey.Compute(project)))
                    invocations = PanGlossInvocationStore.Read(request.JobId, invocationOffset, request.Limit);
                if (request.JobId == PanGlossInvocationStore.Unscoped)
                    return CommandOutcome<JobStatusResponse>.Success(new JobStatusResponse(request.JobId,
                        ProjectWorkspaceKey.Compute(project), false, null, null, null, null, null, null, null)
                    { PanGlossInvocations = invocations ?? new PanGlossInvocationPage(request.JobId, 0, [], null) });
            }
            var entry = new JobRepository(database).GetWithQueueOrder(request.JobId);
            if (entry is null) return CommandOutcome<JobStatusResponse>.Refused(JobNotFound(request.JobId));
            // A job that has run no PanGloss yet answers with an empty page.
            if (request.Invocations) invocations ??= new PanGlossInvocationPage(request.JobId, 0, [], null);

            var job = entry.Value.Job;
            if (validateOwner && (job.ProjectKey != ProjectWorkspaceKey.Compute(project) ||
                (expectedKind is not null && job.Kind != expectedKind) ||
                (expectedProposal is not null && !JobNamesProposal(job, expectedProposal))))
                return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                    RefusalCodes.JobWaitIdentityMismatch, FailureReason.InvalidArgument,
                    "The job does not match the project, job kind or Proposal requested for this wait."));
            if (trackExecution && !JobClaims.TracksExecution(job.Kind))
                return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                    RefusalCodes.JobWaitKindUnsupported, FailureReason.InvalidArgument,
                    "Terminal wait supports only Dry Run and Trial jobs."));
            var (trialProgress, stageProgress) = DecodeProgress(JobCleanupProgress.PublicProgress(job.ProgressJson));
            if (JobStateMachine.IsTerminal(job.Status) && stageProgress?.Stage == "waiting-for-parser-slot")
                stageProgress = null;
            var abandoned = InCommandClaim.IsAbandoned(database, job);
            var lost = !abandoned && HasLostItsClaim(job);
            var shown = abandoned ? JobStatus.Interrupted
                : lost && !trackExecution ? StatusAfterRecovery(job, new BaselineRepository(database)) : job.Status;
            var times = job.Kind == TrialKind ? TrialTimes.Of(job) : null;
            return CommandOutcome<JobStatusResponse>.Success(new JobStatusResponse(job.JobId, job.ProjectKey, true,
                job.Kind, shown, job.Attempt, job.UpdatedUtc, job.CancellationRequested, job.FailureCategory,
                job.Version, entry.Value.QueueOrder)
            {
                TotalSeconds = times?.TotalSeconds,
                Phases = times?.Phases,
                ParserWaitSeconds = times?.ParserWaitSeconds,
                BeforeParsedAgain = times?.BeforeParsedAgain,
                TrialProgress = trialProgress,
                StageProgress = stageProgress,
                FailureCode = FailureCodeOf(job),
                FailureDetail = FailureCodeOf(job) is null &&
                    job.Status is not (JobStatus.Failed or JobStatus.CompletedWithAssessmentFailure) ? null :
                    FailureField(job.ResultJson, "message") ?? FailureField(job.ResultJson, "detail"),
                WordsDone = int.TryParse(FailureField(job.ResultJson, "wordsDone"), out var done) ? done : null,
                WordsNotDone = int.TryParse(FailureField(job.ResultJson, "wordsNotDone"), out var notDone) ? notDone : null,
                ClaimLost = lost,
                Warnings = lost ? [ClaimLostWarning(job.Status, shown)] : null,
                PanGlossInvocations = invocations,
            });
        });
    }

    private static bool JobNamesProposal(JobRecord job, string supplied)
    {
        try
        {
            return job.Kind is TrialKind or DryRunKind &&
                ProposalRevisionReference.ProposalIdOf(job.InputJson) == ProposalCommands.NormalizeId(supplied);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static Refusal? ReadDryRunRefusal(JobRecord job)
    {
        if (FailureCodeOf(job) is not { } code || job.ResultJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(job.ResultJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("reason", out var reason) ||
                !Enum.TryParse<FailureReason>(reason.GetString(), out var parsedReason) ||
                !Enum.IsDefined(parsedReason) || !root.TryGetProperty("message", out var message) ||
                string.IsNullOrWhiteSpace(message.GetString())) return null;
            var facts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (root.TryGetProperty("facts", out var values) && values.ValueKind == JsonValueKind.Object)
                foreach (var item in values.EnumerateObject())
                    if (item.Value.ValueKind == JsonValueKind.String) facts[item.Name] = item.Value.GetString()!;
            return new Refusal(code, parsedReason, message.GetString()!, facts);
        }
        catch (JsonException) { return null; }
        catch (InvalidOperationException) { return null; }
    }

    private static string? FailureCodeOf(JobRecord job) =>
        job.Status is JobStatus.Failed or JobStatus.StoppedByBudget && FailureField(job.ResultJson, "code") is { } code &&
        (code == RefusalCodes.JobParserUnavailable || RefusalCatalog.Specs.ContainsKey(code)) ? code : null;

    /// <summary>A string a failed job's result records under <paramref name="name"/>, if any.</summary>
    private static string? FailureField(string? resultJson, string name)
    {
        if (resultJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty(name, out var value)
                ? value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // A claimed job whose lease ran out has no runner renewing it; a parked status is then stale, not a wait.
    private static bool HasLostItsClaim(JobRecord job) =>
        job.ClaimToken is not null && !JobStateMachine.IsTerminal(job.Status) && job.Status != JobStatus.Queued &&
        !job.IsHeldAt(JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));

    // The next runner's sweep requeues a parked job once what it waited for exists; show that, not a stale wait.
    private static JobStatus StatusAfterRecovery(JobRecord job, BaselineRepository baselines) => job.Status switch
    {
        JobStatus.WaitingForProjectHost => JobStatus.Queued,
        JobStatus.WaitingForBaseline when job.Kind is "dry-run" or "trial" &&
            baselines.GetCurrent(job.ProjectKey) is not null => JobStatus.Queued,
        _ => job.Status,
    };

    private static JobWarning ClaimLostWarning(JobStatus stored, JobStatus shown) => new(JobWarning.ClaimLostCode,
        "The runner that claimed this job stopped, so nothing is working on it" +
        (shown != stored ? $"; it was left at {JobStatusJson.ToWire(stored)} and the next runner puts it back in the queue" : "") +
        ". Run any Motif command that queues work, or start SIL.Motif.Worker, to restart a runner.");

    private static (TrialWordProgress? TrialProgress, JobStageProgress? StageProgress) DecodeProgress(
        string? progressJson)
    {
        if (progressJson is null) return (null, null);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(progressJson);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Stored job progress JSON is malformed.", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            EnsureUniqueProperties(root);
            if (root.ValueKind != JsonValueKind.Object)
                throw InvalidProgress("the root must be an object");

            var properties = root.EnumerateObject().ToDictionary(item => item.Name, item => item.Value,
                StringComparer.Ordinal);
            var stageFields = new HashSet<string>(StringComparer.Ordinal)
                { "Stage", "Step", "Steps", "Detail" };
            var wordFields = new HashSet<string>(StringComparer.Ordinal)
                { "Completed", "Total", "CurrentWord", "StoppedWords", "SlowestWord", "PerWordLimitMs", "SecondPass", "PerWordParserWorkLimit" };
            var hasStageFields = properties.Keys.Any(stageFields.Contains);
            var hasWordFields = properties.Keys.Any(wordFields.Contains);
            if (hasStageFields == hasWordFields)
                throw InvalidProgress("the object must match exactly one supported progress shape");

            var allowedFields = hasStageFields ? stageFields : wordFields;
            if (properties.Keys.Any(name => !allowedFields.Contains(name)))
                throw InvalidProgress("the object contains an unsupported progress field");

            if (hasStageFields)
            {
                var stage = ReadRequiredString(properties, "Stage");
                var step = ReadRequiredInt32(properties, "Step");
                var steps = ReadRequiredInt32(properties, "Steps");
                var detail = properties.TryGetValue("Detail", out var detailElement)
                    ? ReadNullableString(detailElement, "Detail") : null;
                if (string.IsNullOrWhiteSpace(stage) || step < 1 || steps < step)
                    throw InvalidProgress("the stage position is incoherent");
                return (null, new JobStageProgress(stage, step, steps, detail));
            }

            var completed = ReadRequiredInt32(properties, "Completed");
            var total = ReadRequiredInt32(properties, "Total");
            string? currentWord = properties.TryGetValue("CurrentWord", out var currentWordElement)
                ? ReadNullableString(currentWordElement, "CurrentWord") : null;
            if (completed < 0 || total < 0 || completed > total)
                throw InvalidProgress("the word counts are incoherent");
            ValidateWordProgressOptions(properties);
            try
            {
                var trial = JsonSerializer.Deserialize<TrialWordProgress>(progressJson, MotifJson.CreateOptions())
                    ?? throw InvalidProgress("the word progress is empty");
                return (trial with { CurrentWord = currentWord }, null);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException("Stored word progress has an invalid shape.", exception);
            }
        }
    }

    private static void ValidateWordProgressOptions(IReadOnlyDictionary<string, JsonElement> properties)
    {
        if (properties.TryGetValue("StoppedWords", out var stoppedWords))
        {
            if (stoppedWords.ValueKind != JsonValueKind.Array)
                throw InvalidProgress("StoppedWords must be an array");
            foreach (var stopped in stoppedWords.EnumerateArray())
            {
                EnsureUniqueProperties(stopped);
                if (stopped.ValueKind != JsonValueKind.Object)
                    throw InvalidProgress("a stopped word must be an object");
                var fields = stopped.EnumerateObject().ToDictionary(item => item.Name, item => item.Value,
                    StringComparer.Ordinal);
                if (fields.Keys.Any(name => name is not ("Word" or "Reason" or "ElapsedMs" or "ParserWork")))
                    throw InvalidProgress("a stopped word contains an unsupported field");
                _ = ReadRequiredString(fields, "Word");
                _ = ReadRequiredString(fields, "Reason");
                _ = ReadRequiredDouble(fields, "ElapsedMs");
                ValidateParserWork(fields);
            }
        }

        if (properties.TryGetValue("SlowestWord", out var slowest) && slowest.ValueKind != JsonValueKind.Null)
        {
            EnsureUniqueProperties(slowest);
            if (slowest.ValueKind != JsonValueKind.Object)
                throw InvalidProgress("SlowestWord must be an object or null");
            var fields = slowest.EnumerateObject().ToDictionary(item => item.Name, item => item.Value,
                StringComparer.Ordinal);
            if (fields.Keys.Any(name => name is not ("Word" or "ElapsedMs" or "ParserWork")))
                throw InvalidProgress("SlowestWord contains an unsupported field");
            _ = ReadRequiredString(fields, "Word");
            _ = ReadRequiredDouble(fields, "ElapsedMs");
            ValidateParserWork(fields);
        }

        if (properties.TryGetValue("PerWordLimitMs", out var limit) && limit.ValueKind != JsonValueKind.Null &&
            (limit.ValueKind != JsonValueKind.Number || !limit.TryGetInt32(out var milliseconds) || milliseconds <= 0))
            throw InvalidProgress("PerWordLimitMs must be a positive integer or null");
    }

    private static void ValidateParserWork(IReadOnlyDictionary<string, JsonElement> fields)
    {
        if (fields.TryGetValue("ParserWork", out var steps) && steps.ValueKind != JsonValueKind.Null &&
            (steps.ValueKind != JsonValueKind.Number || !steps.TryGetInt64(out var count) || count < 0))
            throw InvalidProgress("ParserWork must be a nonnegative integer or null");
    }

    private static string ReadRequiredString(IReadOnlyDictionary<string, JsonElement> properties, string name)
    {
        if (!properties.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.String)
            throw InvalidProgress(name + " must be a string");
        return value.GetString()!;
    }

    private static string? ReadNullableString(JsonElement value, string name) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => throw InvalidProgress(name + " must be a string or null"),
    };

    private static int ReadRequiredInt32(IReadOnlyDictionary<string, JsonElement> properties, string name)
    {
        if (!properties.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var result))
            throw InvalidProgress(name + " must be a 32-bit integer");
        return result;
    }

    private static double ReadRequiredDouble(IReadOnlyDictionary<string, JsonElement> properties, string name)
    {
        if (!properties.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out var result) ||
            !double.IsFinite(result) || result < 0)
            throw InvalidProgress(name + " must be a finite nonnegative number");
        return result;
    }

    private static void EnsureUniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw InvalidProgress("the object repeats field " + property.Name);
                EnsureUniqueProperties(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) EnsureUniqueProperties(item);
        }
    }

    private static InvalidDataException InvalidProgress(string reason) =>
        new("Stored job progress is invalid: " + reason + ".");

    /// <summary>
    /// The Assessments one job produced — the lookup an agent needs when it holds a Trial's job id and
    /// nothing else, having enqueued several without waiting on any of them. Reads the ids a completed
    /// Trial recorded on its own outcome and looks each one up, rather than re-deriving them from the job's
    /// input.
    /// </summary>
    public static CommandOutcome<JobAssessmentsResponse> Assessments(JobAssessmentsRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.JobId))
            return CommandOutcome<JobAssessmentsResponse>.Refused(JobIdRequired());

        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<JobAssessmentsResponse>.Refused(JobNotFound(request.JobId)),
            (database, project) =>
        {
            var job = new JobRepository(database).Get(request.JobId);
            if (job is null) return CommandOutcome<JobAssessmentsResponse>.Refused(JobNotFound(request.JobId));

            var assessmentIds = TryReadAssessmentIds(job.ResultJson);
            if (assessmentIds is null)
            {
                return CommandOutcome<JobAssessmentsResponse>.Refused(new Refusal(
                    "job.no-assessments", FailureReason.Refused,
                    "Job '" + request.JobId + "' recorded no Assessments" +
                    (JobStateMachine.IsTerminal(job.Status)
                        ? "."
                        : "; it is still " + JobStatusJson.ToWire(job.Status) + "."),
                    Fact(("jobId", request.JobId))));
            }

            var repository = new AssessmentRepository(database);
            JobAssessmentSummary[] summaries;
            try
            {
                summaries = assessmentIds
                    .Select(id => repository.GetHeader(id) ?? throw new KeyNotFoundException("The Assessment does not exist."))
                    .Select(record => new JobAssessmentSummary(
                        record.AssessmentId, record.Assessor, record.Kind, record.SavedUtc))
                    .ToArray();
            }
            catch (KeyNotFoundException exception)
            {
                return CommandOutcome<JobAssessmentsResponse>.Refused(new Refusal(
                    "job.assessments-inconsistent", FailureReason.StoreInconsistent,
                    "The job recorded an Assessment that is missing from the project store: " + exception.Message,
                    Fact(("jobId", request.JobId))));
            }
            return CommandOutcome<JobAssessmentsResponse>.Success(
                new JobAssessmentsResponse(request.JobId, summaries));
        });
    }

    // Reads the "assessmentIds" array a completed Trial's own ResultJson carries; null for anything else.
    private static IReadOnlyList<string>? TryReadAssessmentIds(string? resultJson)
    {
        if (resultJson is null) return null;
        try
        {
            using var document = JsonDocument.Parse(resultJson);
            if (!document.RootElement.TryGetProperty("assessmentIds", out var array) ||
                array.ValueKind != JsonValueKind.Array)
                return null;
            return array.EnumerateArray().Select(element => element.GetString()!).ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Cancels one job. A job still queued (or parked waiting for a Baseline or the project host) is
    /// moved straight to <c>cancelled</c> — nothing is running it, so no runner is needed. A running job
    /// only has its cancellation flag set; the runner that holds it reads the flag on its own heartbeat
    /// and cancels the handler's token from there, landing in the same terminal state.
    /// </summary>
    public static CommandOutcome<JobStatusResponse> Cancel(CancelJobRequest request) => CancelForWait(request, default);

    internal static CommandOutcome<JobStatusResponse> CancelForWait(CancelJobRequest request, CancellationToken deadline)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var jobs = new JobRepository(database);
            var current = jobs.Get(request.JobId);
            if (current is null) return CommandOutcome<JobStatusResponse>.Refused(JobNotFound(request.JobId));
            if (JobStateMachine.IsTerminal(current.Status))
            {
                return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                    "job.already-finished", FailureReason.Refused,
                    "Job '" + request.JobId + "' already finished as " + JobStatusJson.ToWire(current.Status) +
                    "; there is nothing to cancel.",
                    Fact(("jobId", request.JobId), ("status", JobStatusJson.ToWire(current.Status)))));
            }

            var changed = jobs.CancelActive(request.JobId, deadline);
            if (JobStateMachine.IsTerminal(changed.Status) && changed.Status != JobStatus.Cancelled)
                return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                    "job.already-finished", FailureReason.Refused,
                    "Job '" + request.JobId + "' already finished as " + JobStatusJson.ToWire(changed.Status) +
                    "; there is nothing to cancel.",
                    Fact(("jobId", request.JobId), ("status", JobStatusJson.ToWire(changed.Status)))));

            if (changed.Kind == TrialKind && changed.Status == JobStatus.Cancelled &&
                TrialJobInput.Parse(changed.InputJson).ReviewInputs is not null)
            {
                TrialReviewLedger? ledger = null;
                try
                {
                    ledger = TrialReviewEvidence.BuildInterruptedLedger(database, changed, Side.After, "cancelled");
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceError("Could not build the cancelled Trial review ledger: {0}", exception.Message);
                }
                try
                {
                    new SIL.Motif.Worker.Runtime.Review.TrialReviewPublisher(database).PublishAsync(
                        new SIL.Motif.Worker.Runtime.Review.ReviewPublishRequest(changed.JobId), ledger, deadline)
                        .GetAwaiter().GetResult();
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceError("Could not publish the cancelled Trial review: {0}", exception.Message);
                }
            }

            return CommandOutcome<JobStatusResponse>.Success(new JobStatusResponse(changed.JobId, changed.ProjectKey,
                true, changed.Kind, changed.Status, changed.Attempt, changed.UpdatedUtc,
                changed.CancellationRequested, changed.FailureCategory, changed.Version));
        }, ownershipPatience: deadline.CanBeCanceled ? TimeSpan.Zero : null);
    }

    /// <summary>Starts a fresh attempt of a terminal job's lineage, claimable exactly like a new job.</summary>
    public static CommandOutcome<JobStatusResponse> Requeue(RequeueJobRequest request)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var jobs = new JobRepository(database);
            var current = jobs.Get(request.JobId);
            if (current is null) return CommandOutcome<JobStatusResponse>.Refused(JobNotFound(request.JobId));
            if (!JobStateMachine.IsTerminal(current.Status))
            {
                return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                    "job.not-finished", FailureReason.Refused,
                    "Job '" + request.JobId + "' is still " + JobStatusJson.ToWire(current.Status) +
                    "; only a finished job can be requeued.",
                    Fact(("jobId", request.JobId), ("status", JobStatusJson.ToWire(current.Status)))));
            }

            var retried = jobs.Retry(request.JobId, current.Version);
            return CommandOutcome<JobStatusResponse>.Success(new JobStatusResponse(retried.JobId, retried.ProjectKey,
                true, retried.Kind, retried.Status, retried.Attempt, retried.UpdatedUtc,
                retried.CancellationRequested, retried.FailureCategory, retried.Version));
        });
    }

    /// <summary>Every active job across every Known project, in the order <see cref="JobClaims.Claim"/> takes it.</summary>
    public static CommandOutcome<JobQueueListResponse> ListAll(ListActiveJobsRequest request)
    {
        var whole = ReadWholeQueue(request.ProductVersion);
        if (!whole.Succeeded) return whole;
        var all = whole.Value!;
        if (!TryQueueStart(all.Jobs, request.Cursor, out var start))
            return CommandOutcome<JobQueueListResponse>.Refused(ReadPaging.InvalidCursor());
        return ReadPaging.FitAt(request.Limit, start, (offset, rows) =>
        {
            var page = all.Jobs.Skip(offset).Take(rows).ToArray();
            return new JobQueueListResponse(page, all.Unreadable)
                { Total = all.Jobs.Count, NextCursor = offset + page.Length < all.Jobs.Count ? QueueCursor(page[^1]) : null };
        });
    }

    /// <summary>A cursor naming a page's last row by claim order, so a leaving job skips none.</summary>
    private static string QueueCursor(JobQueueEntryResponse last) =>
        System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("q" + last.QueueOrder.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "|" + last.JobId))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The first row after the one the cursor names; false for a cursor not issued here.</summary>
    private static bool TryQueueStart(IReadOnlyList<JobQueueEntryResponse> jobs, string? cursor, out int start)
    {
        start = 0;
        if (string.IsNullOrEmpty(cursor)) return true;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
            var text = System.Text.Encoding.UTF8.GetString(System.Convert.FromBase64String(padded));
            var bar = text.IndexOf('|');
            if (text.Length < 4 || text[0] != 'q' || bar < 2 ||
                !double.TryParse(text.AsSpan(1, bar - 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var order))
                return false;
            var jobId = text[(bar + 1)..];
            start = jobs.Count;
            for (var index = 0; index < jobs.Count; index++)
            {
                var compared = jobs[index].QueueOrder.CompareTo(order);
                if (compared == 0) compared = string.CompareOrdinal(jobs[index].JobId, jobId);
                if (compared <= 0) continue;
                start = index;
                break;
            }
            return true;
        }
        catch (System.FormatException)
        {
            return false;
        }
    }

    /// <summary>Every active job in claim order, whole; the blocker of one job needs the queue up to it.</summary>
    internal static CommandOutcome<JobQueueListResponse> ReadWholeQueue(string productVersion)
    {
        var (entries, unreadable, storesRead) = ReadGlobalActiveQueueWithSkipped();
        if (storesRead == 0 && unreadable.Any(project => project.Unreadable == StoreBusyReason))
            return CommandOutcome<JobQueueListResponse>.Refused(new Refusal(RefusalCodes.ProjectBusy,
                FailureReason.Busy, "Every project store was busy, so no queue could be read. Try again in a moment.",
                Fact(("projects", string.Join(", ", unreadable.Select(project => project.Project))))));
        return CommandOutcome<JobQueueListResponse>.Success(new JobQueueListResponse(entries.Select(entry =>
            new JobQueueEntryResponse(entry.Job.JobId, entry.Job.ProjectKey, entry.Project.FullFwDataPath,
                entry.Job.Kind, entry.Job.Status, entry.Job.Attempt, entry.Job.UpdatedUtc, entry.QueueOrder))
            .ToArray(), unreadable));
    }

    /// <summary>
    /// Repositions one job in the single global queue by writing its own <c>QueueOrder</c> alone — one
    /// row, in this job's own project database, every time. A neighbour's row is never touched: it usually
    /// lives in a different project's database, and no transaction spans two SQLite files, so a write that
    /// depended on a neighbour's row too could half-complete and reorder a job nobody asked to move.
    /// </summary>
    /// <remarks>
    /// <c>--before</c>'s ordinary case is a midpoint between the named job and its global predecessor. A
    /// predecessor tied with it has no midpoint — but a tie means their relative order was already
    /// arbitrary (decided only by <c>JobId</c>, nothing the caller chose), so landing the mover just below
    /// the target, ahead of the whole tied run, satisfies "before target" without needing to touch the
    /// predecessor's row at all.
    /// </remarks>
    public static CommandOutcome<JobStatusResponse> Move(MoveJobRequest request)
    {
        if (request.Target.Kind == JobMoveKind.Before &&
            string.Equals(request.Target.BeforeJobId, request.JobId, StringComparison.Ordinal))
        {
            return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                "job.invalid-move", FailureReason.InvalidArgument, "A job cannot be moved before itself.",
                Fact(("jobId", request.JobId))));
        }

        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var jobs = new JobRepository(database);
            var mover = jobs.GetWithQueueOrder(request.JobId);
            if (mover is null) return CommandOutcome<JobStatusResponse>.Refused(JobNotFound(request.JobId));
            if (JobStateMachine.IsTerminal(mover.Value.Job.Status))
            {
                return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                    "job.already-finished", FailureReason.Refused,
                    "Job '" + request.JobId + "' already finished; a terminal job's position cannot be changed.",
                    Fact(("jobId", request.JobId))));
            }

            var others = ReadGlobalActiveQueue(request.ProductVersion)
                .Where(entry => !string.Equals(entry.Job.JobId, request.JobId, StringComparison.Ordinal)).ToArray();

            double newOrder;
            switch (request.Target.Kind)
            {
                case JobMoveKind.ToTop:
                    newOrder = others.Length == 0 ? mover.Value.QueueOrder : others[0].QueueOrder - 1.0;
                    break;
                case JobMoveKind.ToBottom:
                    newOrder = others.Length == 0 ? mover.Value.QueueOrder : others[^1].QueueOrder + 1.0;
                    break;
                default:
                    var targetIndex = Array.FindIndex(others,
                        entry => string.Equals(entry.Job.JobId, request.Target.BeforeJobId, StringComparison.Ordinal));
                    if (targetIndex < 0)
                    {
                        return CommandOutcome<JobStatusResponse>.Refused(new Refusal(
                            "job.move-target-not-found", FailureReason.NotFound,
                            "No active job '" + request.Target.BeforeJobId + "' is recorded to move before.",
                            Fact(("jobId", request.Target.BeforeJobId))));
                    }
                    newOrder = QueueOrderBefore(others, targetIndex);
                    break;
            }

            var moved = jobs.SetQueueOrder(request.JobId, newOrder, mover.Value.Job.Version, NowStamp());
            return CommandOutcome<JobStatusResponse>.Success(new JobStatusResponse(moved.JobId, moved.ProjectKey,
                true, moved.Kind, moved.Status, moved.Attempt, moved.UpdatedUtc, moved.CancellationRequested,
                moved.FailureCategory, moved.Version, newOrder));
        });
    }

    /// A tie has no midpoint; landing just below the target puts the mover ahead of the whole tied run.
    private static double QueueOrderBefore(IReadOnlyList<GlobalQueueEntry> others, int targetIndex)
    {
        var target = others[targetIndex];
        if (targetIndex == 0) return target.QueueOrder - 1.0;

        var predecessor = others[targetIndex - 1];
        return predecessor.QueueOrder < target.QueueOrder
            ? (predecessor.QueueOrder + target.QueueOrder) / 2.0
            : target.QueueOrder - 0.5;
    }

    /// Every active job in every reachable Known project, in global QueueOrder-then-JobId order.
    private static IReadOnlyList<GlobalQueueEntry> ReadGlobalActiveQueue(string productVersion) =>
        ReadGlobalActiveQueueWithSkipped().Entries;

    private const string StoreBusyReason = "store-busy";

    private static (IReadOnlyList<GlobalQueueEntry> Entries, IReadOnlyList<UnreadableProject> Unreadable, int StoresRead)
        ReadGlobalActiveQueueWithSkipped()
    {
        var entries = new List<GlobalQueueEntry>();
        var unreadable = new List<UnreadableProject>();
        var read = 0;
        foreach (var known in KnownProjectRegistry.ListExisting(RunnerOptions.ResolveRoot()))
        {
            if (!File.Exists(known.FullFwDataPath)) continue;
            var locator = new ProjectLocator(known.FullFwDataPath, Path.GetFileNameWithoutExtension(known.FullFwDataPath));
            try
            {
                var path = ProjectDatabaseCatalog.DatabasePathFor(locator);
                if (!MotifDatabase.Exists(path, locator)) continue;
                var found = new List<GlobalQueueEntry>();
                Contention.RunStore(Contention.Budgets.StoreRetry, () =>
                {
                    found.Clear();
                    using var database = MotifDatabase.OpenExistingReadOnly(path, locator);
                    foreach (var entry in new JobRepository(database).ListActiveByQueueOrder(known.WorkspaceKey))
                        found.Add(new GlobalQueueEntry(known, entry.Job, entry.QueueOrder));
                });
                entries.AddRange(found);
                read++;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                // One unreadable project must not hide every other project's queue, but it is named, not dropped.
                unreadable.Add(new UnreadableProject(known.FullFwDataPath,
                    SqliteConnections.IsBusyInChain(exception) ? StoreBusyReason
                    : exception is MotifStoreVersionException { Upgradable: true } ? UnreadableProject.NeedsUpgrade
                    : "store-unreadable"));
            }
        }
        return (entries.OrderBy(entry => entry.QueueOrder).ThenBy(entry => entry.Job.JobId, StringComparer.Ordinal)
            .ToArray(), unreadable, read);
    }

    private static Version ParseProductVersion(string productVersion) =>
        MotifProductVersion.CompatibilityVersion(productVersion);

    private static string NowStamp() => JobTimestamp.FormatUtc(DateTimeOffset.UtcNow);

    /// <summary>Returns the immutable revision or the canonical semantic content of a Draft.</summary>
    public static string CanonicalProposalJson(ProposalRecord record) => DraftDocument.CanonicalProposalJson(record);

    internal static Refusal JobNotFound(string jobId) =>
        new("job.not-found", FailureReason.NotFound,
            "No job '" + jobId + "' is recorded for this project.", Fact(("jobId", jobId)));

    private static Refusal JobIdRequired() =>
        new("job.invalid-id", FailureReason.InvalidArgument, "A job id is required.");

    private static Dictionary<string, string> Fact(params (string Key, string? Value)[] entries)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is not null) facts[key] = value;
        }
        return facts;
    }

    /// <summary>One active job read while assembling the cross-project queue view.</summary>
    private readonly record struct GlobalQueueEntry(KnownProjectRecord Project, JobRecord Job, double QueueOrder);

    // Reads a published Dry Run's JSON back into the model the renderer takes.
    internal static DryRunModel ParsePublishedDryRun(string dryRunJson)
    {
        var published = DryRunJobHandler.ParsePublishedDryRunEnvelope(dryRunJson);
        return new DryRunModel(
            published.IntentDigest,
            published.BaselineNote,
            ParseExpectedEffects(published.ExpectedEffects),
            published.EffectDigest,
            published.Anchor);
    }

    /// <summary>Checks whether saved Dry Run content and Baseline evidence are current.</summary>
    /// <param name="database">The project's Motif store.</param>
    /// <param name="projectKey">The project identity recorded by the job.</param>
    /// <param name="currentIntentDigest">The current Proposal content digest, if available.</param>
    /// <param name="evidenceIntentDigest">The Proposal content digest recorded by the Dry Run.</param>
    /// <param name="evidenceBaseline">The Baseline measured by the Dry Run.</param>
    /// <returns>Whether both the Proposal content and the Baseline evidence still match.</returns>
    internal static bool IsDryRunEvidenceCurrent(MotifDatabase database, string projectKey,
        string? currentIntentDigest, string evidenceIntentDigest, BaselineToken evidenceBaseline) =>
        string.Equals(currentIntentDigest, evidenceIntentDigest, StringComparison.Ordinal) &&
        new BaselineRepository(database).IsCurrentEvidence(projectKey, evidenceBaseline);

    private static IReadOnlyList<ExpectedEffect> ParseExpectedEffects(JsonElement array)
    {
        var effects = new List<ExpectedEffect>();
        foreach (var element in array.EnumerateArray())
        {
            effects.Add(new ExpectedEffect(
                CanonicalId.Parse(element.GetProperty("canonicalId").GetString()!),
                element.GetProperty("field").GetString()!,
                ReadAlternatives(element.GetProperty("before")),
                ReadAlternatives(element.GetProperty("after")),
                element.TryGetProperty("preview", out var preview) ? preview.Clone() : null));
        }
        return effects;
    }

    private static IReadOnlyDictionary<string, string> ReadAlternatives(JsonElement alternatives)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in alternatives.EnumerateObject())
            map[property.Name] = property.Value.GetString() ?? "";
        return map;
    }
}

/// <summary>Which end of the global queue <c>jobs move</c> targets.</summary>
public enum JobMoveKind
{
    ToTop,
    ToBottom,
    Before
}

/// <summary>One <c>jobs move</c> invocation's destination: an end of the queue, or immediately before a named job.</summary>
public readonly record struct JobMoveTarget(JobMoveKind Kind, string? BeforeJobId)
{
    public static JobMoveTarget ToTop() => new(JobMoveKind.ToTop, null);
    public static JobMoveTarget ToBottom() => new(JobMoveKind.ToBottom, null);
    public static JobMoveTarget Before(string jobId) => new(JobMoveKind.Before, jobId);
}
