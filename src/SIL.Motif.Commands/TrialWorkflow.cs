using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Commands;

/// <summary>A queued Trial.</summary>
/// <param name="Job">The queued Trial job.</param>
/// <param name="Affected">The Affected Set and the universe the Trial froze; null for a Trial that measures a list of its own.</param>
public sealed record TrialEnqueued(JobEnqueuedResponse Job, SIL.Motif.Contract.Responses.TrialAffected? Affected = null)
{
    /// <summary>Why FieldWorks will not parse this project with HermitCrab, from the current Baseline; null otherwise.</summary>
    public string? ParserWarning { get; init; }

    /// <summary>How many approved or gold words the Baseline reads no way and how to declare them; null when none.</summary>
    public string? OpenWordsNotice { get; init; }

    /// <summary>The line that tells the caller which universe the Trial parses and why; null when the Trial froze no set.</summary>
    public string? AffectedNote => Affected is null ? null
        : Affected.Universe == SIL.Motif.Contract.Responses.TrialUniverse.WholeCorpus
            ? $"affected: the whole corpus, {Affected.Count:N0} words ({Affected.WholeCorpusReason}{UnmarkableNote})" + CostNote
            : $"affected: {Affected.Count:N0} of {Affected.UniverseWords:N0} words ({Affected.Digest})" +
              (Affected.RepairedBaselineRows > 0 ? $"; parsed {Affected.RepairedBaselineRows:N0} words with no saved Baseline parse" : "") +
              (Affected.NoBaselineRow > 0 ? $"; {Affected.NoBaselineRow:N0} words are UNMEASURED (no saved Baseline parse)" : "") +
              (Affected.MaxWords is { Limited: true } maxWords ? $"; {maxWords.NotParsed:N0} not parsed (max-words {maxWords.Limit}; seed {maxWords.Seed}; limited — cannot authorize Apply)" : "") + CostNote;

    private string UnmarkableNote => (Affected?.WholeCorpusOperationId, Affected?.WholeCorpusDetail) switch
    {
        ({ Length: > 0 } opId, { Length: > 0 } detail) => $"; {opId}: {detail}",
        ({ Length: > 0 } opId, _) => $"; {opId}",
        (_, { Length: > 0 } detail) => $"; {detail}",
        _ => "",
    };

    private string CostNote => Affected?.ScreenCost is { } cost ? $". {cost.Line}" : "";
}

/// <summary>
/// Queues a Trial together with its Baseline Assessments: the Trial's words are assessed against the project's
/// current published Baseline first and those Assessment ids are bound to the job, giving the Trial a before side.
/// Without a usable Baseline no Trial starts, on any route.
/// </summary>
public static class TrialWorkflow
{
    /// <summary>Observes the flow as the before side starts.</summary>
    internal static readonly AsyncLocal<Action?> BeforeSideForTests = new();

    /// <summary>
    /// Queues <paramref name="request"/> with its Baseline Assessments. A request that already names
    /// <see cref="EnqueueTrialRequest.BaselineAssessmentIds"/> is queued as it stands.
    /// </summary>
    /// <param name="request">The Trial to queue; words are derived from the Proposal when it names none.</param>
    /// <param name="managedRoot">The root holding the project's managed workspace.</param>
    /// <param name="parserPath">The parser to assess with, or <see langword="null"/> to locate one.</param>
    /// <param name="cancellationToken">Cancels the Baseline measurement.</param>
    /// <param name="onAdmitted">Called once the Trial holds its parse admission, so a caller can start the runner meanwhile.</param>
    /// <param name="onProgress">Told when the Trial queues behind another parse of the project, so the caller can show the wait.</param>
    public static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request, string managedRoot,
        string? parserPath, CancellationToken cancellationToken, Action? onAdmitted = null,
        Action<string>? onProgress = null) =>
        Enqueue(request, managedRoot, parserPath, cancellationToken, requireExplicitRefresh: false, onAdmitted, onProgress);

    internal static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request, string managedRoot,
        string? parserPath, CancellationToken cancellationToken, bool requireExplicitRefresh,
        Action? onAdmitted = null, Action<string>? onProgress = null)
    {
        if (TrialAffectedFreeze.ScopeOf(request) is { Succeeded: false } badScope)
            return CommandOutcome<TrialEnqueued>.Refused(badScope.Refusal!);
        using var prequeueCost = CostTally.Start(mergeIntoOuter: true);
        return EnqueueWithUpdateGate(() => TrialBaselines.WithAdmission(request = request.WithPrequeueClock(), (admission, waitedMs) =>
        {
            using var sharedBaselineRead = SIL.Motif.Host.Baselines.BaselineReadScope.Begin();
            // Located once: limits resolved without the parser cannot follow an earlier run's time limit.
            var parser = parserPath ?? SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate();
            if (request.BaselineAssessmentIds is null)
            {
                CommandOutcome<BaselineCaptureResponse> baseline;
                try
                {
                    baseline = CostTally.Time("baseline-ensure", () => TrialBaselines.EnsureCurrentBaseline(request, managedRoot, requireExplicitRefresh,
                        cancellationToken));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return CommandOutcome<TrialEnqueued>.Refused(new Refusal(RefusalCodes.AssessmentCancelled,
                        FailureReason.Cancelled, "The Trial was cancelled while it captured a Baseline. Run it again."));
                }
                if (!baseline.Succeeded)
                {
                    var refusal = baseline.Refusal!;
                    // Skip reopening the store when capture failed because it was busy or cancelled.
                    if (refusal.Reason is FailureReason.Busy or FailureReason.Cancelled)
                        return CommandOutcome<TrialEnqueued>.Refused(refusal);
                    // What the caller can put right in the request is refused first.
                    return CommandOutcome<TrialEnqueued>.Refused(JobCommands.TrialRequestProblem(request) ??
                        TrialBaselines.NotStarted(refusal, request.FwDataPath, capturing: true));
                }
            }
            // The Baseline and the queue for this project's parse do not use up the wait for a parser slot.
            using var beforeWait = SIL.Motif.Host.PanGloss.PanGlossSlotWait.BeginRenewingDeadline(
                "trial before-assess", request.FwDataPath);
            if (TrialDeclarationCheck.Check(request, parser, cancellationToken) is { } badLines)
                return CommandOutcome<TrialEnqueued>.Refused(badLines);
            if (request.ExpectedLosses is { } losses)
                request = request with { ExpectedLosses = Assess.WordListFile.WithoutInlineReasons(losses) };
            BeforeSideForTests.Value?.Invoke();
            var expectations = ResolveExpectations(request);
            if (!expectations.Succeeded) return CommandOutcome<TrialEnqueued>.Refused(expectations.Refusal!);
            request = expectations.Value!;
            // The words are the Affected Set, computed once the Baseline is current.
            TrialAffectedFreeze.BaselineRowRepair? repair = request.BaselineAssessmentIds is not null ? null
                : (words, limits, screened) => CostTally.Time("baseline-row-repair", () =>
                    TrialBaselines.MeasureMissingRows(request, words, managedRoot, parser, limits,
                        admission, screened, requireExplicitRefresh, cancellationToken));
            var frozen = CostTally.Time("affected-freeze", () =>
                TrialAffectedFreeze.Freeze(request, admission, parser, cancellationToken, repair, onProgress));
            if (!frozen.Succeeded) return CommandOutcome<TrialEnqueued>.Refused(frozen.Refusal!);
            request = frozen.Value!;
            var resolved = JobCommands.ResolveTrialWords(request);
            if (!resolved.Succeeded) return CommandOutcome<TrialEnqueued>.Refused(resolved.Refusal!);
            if (resolved.Value is null && !request.AllWords &&
                request.BaselineAssessmentIds is null && TrialBaselines.RequireDefault(request) is { } missing)
                return CommandOutcome<TrialEnqueued>.Refused(missing);
            var enqueued = EnqueueCore(request,
                (words, limits, writingSystem, onPartial, earlier, onDispatched) =>
                    TrialBaselines.Assess(request.FwDataPath, words, managedRoot, parser, cancellationToken,
                        limits, admission, writingSystem, onPartial, earlier, onDispatched, requireExplicitRefresh,
                        request.NoBackground, includeWordRows: false, budgetSeconds: request.BudgetSeconds),
                parser, admission, cancellationToken, onProgress);
            if (waitedMs is { } waited && enqueued.Succeeded)
                enqueued = CommandOutcome<TrialEnqueued>.Success(enqueued.Value! with { Job = enqueued.Value.Job with { WaitedMs = waited } });
            return request.Affected is null || !enqueued.Succeeded ? enqueued
                : CommandOutcome<TrialEnqueued>.Success(enqueued.Value! with { Affected = request.Affected });
        }, onAdmitted, onProgress, cancellationToken));
    }

    /// <summary>As the public overload, with the Baseline measurement supplied by the caller.</summary>
    internal static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request,
        Func<IReadOnlyList<string>, CommandOutcome<AssessCommandResponse>> assess,
        string? expectedParserPath = null, CancellationToken cancellationToken = default) =>
        Enqueue(request, (words, _) => assess(words), expectedParserPath, cancellationToken: cancellationToken);

    /// <summary>Runs the update-gated workflow while carrying the frozen limits through the before measurement.</summary>
    internal static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request,
        Func<IReadOnlyList<string>, TrialLimits?, CommandOutcome<AssessCommandResponse>> assess,
        string? expectedParserPath = null, ProjectParseLease? admission = null, CancellationToken cancellationToken = default) =>
        EnqueueWithUpdateGate(() => EnqueueCore(request, (words, limits, _, _, _, _) => assess(words, limits),
            expectedParserPath, admission, cancellationToken));

    private static CommandOutcome<TrialEnqueued> EnqueueWithUpdateGate(Func<CommandOutcome<TrialEnqueued>> enqueue)
    {
        // The lease covers the assess step too, because it runs the installed PanGloss binary an update replaces.
        using var lease = MotifUpdateGate.TryAcquire();
        if (lease is null)
            return CommandOutcome<TrialEnqueued>.Refused(new Refusal(RefusalCodes.TrialUpdateInProgress,
                FailureReason.Busy, "Motif is installing an update. Try the Trial again in a moment."));
        // A command's Trial may sit behind another long one, so it waits as the queued job does; an MCP call does not.
        using var patience = PanGlossSlotWait.Waiter == PanGlossWaiter.Command ? PanGlossSlotWait.WaitAsJob() : null;
        return enqueue();
    }

    private static CommandOutcome<TrialEnqueued> EnqueueCore(EnqueueTrialRequest request,
        TrialBaselines.BeforeAssessor assess,
        string? expectedParserPath, ProjectParseLease? admission, CancellationToken cancellationToken,
        Action<string>? onProgress = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var openWords = new System.Runtime.CompilerServices.StrongBox<string?>();
        request = request with { OpenWords = openWords };
        var queued = TrialBaselines.EnqueueWithBaseline(request, assess, expectedParserPath, admission, cancellationToken, onProgress);
        if (!queued.Succeeded) return CommandOutcome<TrialEnqueued>.Refused(queued.Refusal!);
        return CommandOutcome<TrialEnqueued>.Success(new TrialEnqueued(queued.Value!)
        {
            ParserWarning = BaselineParserWarning(request.FwDataPath),
            OpenWordsNotice = openWords.Value,
        });
    }

    // The Baseline's stored summary names the parser, so the project is not opened for it.
    private static string? BaselineParserWarning(string fwDataPath) =>
        ProjectStoreCommand.ReadExisting(fwDataPath, CommandOutcome<BaselineParser>.Success(new BaselineParser(null)),
            (database, project) =>
            {
                try
                {
                    var evidence = new BaselineRepository(database)
                        .GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
                    return CommandOutcome<BaselineParser>.Success(new BaselineParser(
                        ActiveParserWarning.For(evidence?.Summary.ActiveParser, project.FullFwDataPath)));
                }
                catch (BaselineSummaryMissingException)
                {
                    return CommandOutcome<BaselineParser>.Success(new BaselineParser(null));
                }
            }).Value?.Warning;

    private sealed record BaselineParser(string? Warning);

    internal static CommandOutcome<EnqueueTrialRequest> ResolveExpectations(EnqueueTrialRequest request)
    {
        if (request.ExpectedLosses is not { Count: > 0 } &&
            request.ExpectedGoldDoubled is not { Count: > 0 } &&
            request.ExpectedCapped is not { Count: > 0 } &&
            request.ExpectedGain is not { Count: > 0 } &&
            request.ExpectedOpen is not { Count: > 0 } &&
            request.ExpectedLostReadings is not { Count: > 0 })
            return CommandOutcome<EnqueueTrialRequest>.Success(request);
        var scriptIndex = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ReadIndex(request.FwDataPath);
        if (!scriptIndex.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(scriptIndex.Refusal!);
        var index = scriptIndex.Value!;
        if (index.IsEmpty) return CommandOutcome<EnqueueTrialRequest>.Success(request);
        var rLoss = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, request.ExpectedLosses);
        if (!rLoss.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(rLoss.Refusal!);
        var rGold = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, request.ExpectedGoldDoubled);
        if (!rGold.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(rGold.Refusal!);
        var rCapped = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, request.ExpectedCapped);
        if (!rCapped.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(rCapped.Refusal!);
        var rGain = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, request.ExpectedGain);
        if (!rGain.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(rGain.Refusal!);
        var rOpen = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveWordLines(index, request.ExpectedOpen);
        if (!rOpen.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(rOpen.Refusal!);
        var rLost = SIL.Motif.Commands.Queries.ScriptSpellingLookup.ResolveLostReadingLines(index, request.ExpectedLostReadings);
        if (!rLost.Succeeded) return CommandOutcome<EnqueueTrialRequest>.Refused(rLost.Refusal!);
        return CommandOutcome<EnqueueTrialRequest>.Success(request with
        {
            ExpectedLosses = rLoss.Value,
            ExpectedGoldDoubled = rGold.Value,
            ExpectedCapped = rCapped.Value,
            ExpectedGain = rGain.Value,
            ExpectedLostReadings = rLost.Value,
            ExpectedOpen = rOpen.Value,
        });
    }
}
