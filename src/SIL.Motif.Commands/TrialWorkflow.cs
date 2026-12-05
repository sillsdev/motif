using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Commands;

/// <summary>How hard <see cref="TrialWorkflow.Enqueue(EnqueueTrialRequest, string, string?, BaselineMode, CancellationToken, Action, Action{string})"/> insists on a Baseline.</summary>
public enum BaselineMode
{
    /// <summary>A Baseline that cannot be assessed is reported and the Trial is queued without one.</summary>
    BestEffort,

    /// <summary>A Baseline that cannot be assessed ends the command before a job is queued.</summary>
    Required,
}

/// <summary>A queued Trial and, when it has no Baseline Assessments, why.</summary>
/// <param name="Job">The queued Trial job.</param>
/// <param name="BaselineWarning">Null when the Trial carries its Baseline; otherwise why it will have no Difference.</param>
/// <param name="Touched">The touched words a <c>--touched</c> Trial added; null when it did not ask.</param>
/// <param name="Siblings">The line saying which siblings a <c>--siblings</c> Trial added; null when it did not ask.</param>
public sealed record TrialEnqueued(JobEnqueuedResponse Job, string? BaselineWarning, TouchedWords? Touched = null, string? Siblings = null)
{
    /// <summary>Why the touched words that a word-list Trial adds by default were not added; null when they were, or were not asked for.</summary>
    public string? TouchedSkipped { get; init; }
}

/// <summary>
/// Queues a Trial together with its Baseline Assessments: the Trial's words are assessed against the project's
/// current published Baseline first and those Assessment ids are bound to the job, giving the Trial a before side.
/// </summary>
public static class TrialWorkflow
{
    /// <summary>
    /// Queues <paramref name="request"/> with its Baseline Assessments. A request that already names
    /// <see cref="EnqueueTrialRequest.BaselineAssessmentIds"/> is queued as it stands.
    /// </summary>
    /// <param name="request">The Trial to queue; words are derived from the Proposal when it names none.</param>
    /// <param name="managedRoot">The root holding the project's managed workspace.</param>
    /// <param name="parserPath">The parser to assess with, or <see langword="null"/> to locate one.</param>
    /// <param name="mode">Whether a missing Baseline is a warning or a refusal.</param>
    /// <param name="cancellationToken">Cancels the Baseline measurement.</param>
    /// <param name="onAdmitted">Called once the Trial holds its parse admission, so a caller can start the runner meanwhile.</param>
    /// <param name="onProgress">Told when the Trial queues behind another parse of the project, so the caller can show the wait.</param>
    public static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request, string managedRoot,
        string? parserPath, BaselineMode mode, CancellationToken cancellationToken, Action? onAdmitted = null,
        Action<string>? onProgress = null) =>
        Enqueue(request, managedRoot, parserPath, mode, cancellationToken, requireExplicitRefresh: false, onAdmitted, onProgress);

    internal static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request, string managedRoot,
        string? parserPath, BaselineMode mode, CancellationToken cancellationToken, bool requireExplicitRefresh,
        Action? onAdmitted = null, Action<string>? onProgress = null) =>
        (TouchedNeedsWords(request) ?? SIL.Motif.Commands.Review.TrialSiblingResolver.Check(request)) is { } noWords
            ? CommandOutcome<TrialEnqueued>.Refused(noWords) :
        EnqueueWithUpdateGate(() => TrialBaselines.WithAdmission(request = request.WithPrequeueClock(), (admission, waitedMs) =>
        {
            TouchedWords? touched = null;
            string? touchedSkipped = null;
            if (request.Touched || TouchedByDefault(request))
            {
                var expanded = ExpandTouched(request);
                if (expanded.Succeeded) (request, touched) = (expanded.Value!.Request, expanded.Value.Touched);
                // A Trial that did not ask for touched words is not refused because they cannot be found.
                else if (request.Touched) return CommandOutcome<TrialEnqueued>.Refused(expanded.Refusal!);
                else if (expanded.Refusal!.Code != RefusalCodes.TrialTouchedNoObjects)
                    touchedSkipped = "touched: not added (" + expanded.Refusal.Message + ")";
            }
            string? siblings = null;
            if (request.Siblings is not null)
            {
                var sampled = ExpandSiblings(request);
                if (!sampled.Succeeded) return CommandOutcome<TrialEnqueued>.Refused(sampled.Refusal!);
                (request, siblings) = (sampled.Value!.Request, sampled.Value.Note);
            }
            var resolved = JobCommands.ResolveTrialWords(request);
            if (!resolved.Succeeded) return CommandOutcome<TrialEnqueued>.Refused(resolved.Refusal!);
            if (resolved.Value is null && !request.AllWords && mode == BaselineMode.Required &&
                request.BaselineAssessmentIds is null && TrialBaselines.RequireDefault(request) is { } missing)
                return CommandOutcome<TrialEnqueued>.Refused(missing);
            if (request.BaselineAssessmentIds is null)
            {
                var baseline = TrialBaselines.EnsureCurrentBaseline(request, managedRoot, requireExplicitRefresh);
                if (!baseline.Succeeded &&
                    (mode == BaselineMode.Required || baseline.Refusal!.Code == RefusalCodes.ChangeRefreshRequired))
                    return CommandOutcome<TrialEnqueued>.Refused(baseline.Refusal!);
            }
            var enqueued = EnqueueCore(request,
                (words, limits, writingSystem, onPartial, earlier, onDispatched) =>
                    TrialBaselines.Assess(request.FwDataPath, words, managedRoot, parserPath, cancellationToken,
                        limits, admission, writingSystem, onPartial, earlier, onDispatched, requireExplicitRefresh,
                        request.NoBackground),
                mode, parserPath ?? SIL.Motif.Host.Parser.PanGlossExecutable.TryLocate(), admission, cancellationToken);
            if (waitedMs is { } waited && enqueued.Succeeded)
                enqueued = CommandOutcome<TrialEnqueued>.Success(enqueued.Value! with { Job = enqueued.Value.Job with { WaitedMs = waited } });
            return (touched is null && siblings is null && touchedSkipped is null) || !enqueued.Succeeded ? enqueued
                : CommandOutcome<TrialEnqueued>.Success(enqueued.Value! with
                {
                    Job = enqueued.Value!.Job with { Touched = touched?.Report(), TouchedNotAddedReason = touchedSkipped },
                    Touched = touched, Siblings = siblings, TouchedSkipped = touchedSkipped,
                });
        }, onAdmitted, onProgress, cancellationToken));

    private sealed record ExpandedTrial(EnqueueTrialRequest Request, TouchedWords Touched);

    private sealed record SampledTrial(EnqueueTrialRequest Request, string Note);

    // The siblings join the caller's list after the touched words, so the caller's order stays first.
    private static CommandOutcome<SampledTrial> ExpandSiblings(EnqueueTrialRequest request)
    {
        var already = request.Words is null ? new HashSet<string>(StringComparer.Ordinal)
            : request.Words.Select(SIL.Motif.Commands.Review.TrialSiblingSampler.Key).ToHashSet(StringComparer.Ordinal);
        var sample = SIL.Motif.Commands.Review.TrialSiblingResolver.Resolve(request, already);
        if (!sample.Succeeded) return CommandOutcome<SampledTrial>.Refused(sample.Refusal!);
        var words = TrialTouchedWords.Merge(request.Words!, sample.Value!.Words);
        return CommandOutcome<SampledTrial>.Success(new SampledTrial(
            request with { Words = words, SiblingSample = sample.Value }, sample.Value.Describe()));
    }

    // A Trial that names its words checks the words its edits touch too, unless it says --no-touched.
    private static bool TouchedByDefault(EnqueueTrialRequest request) =>
        !request.NoTouched && request.Words is { Count: > 0 } && !request.AllWords &&
        !request.NoBaseSample && request.BaselineAssessmentIds is null;

    private static Refusal? TouchedNeedsWords(EnqueueTrialRequest request) =>
        request.Touched && request.NoTouched
            ? new Refusal(RefusalCodes.TrialTouchedContradiction, FailureReason.InvalidArgument,
                "--touched and --no-touched contradict each other. Next: leave one of them out.")
            : request.Touched && (request.Words is not { Count: > 0 } || request.AllWords)
            ? new Refusal(RefusalCodes.TrialTouchedNeedsWords, FailureReason.InvalidArgument,
                "--touched adds to a word list, and none was given. Next: pass --words <file>, or leave --touched out.")
            : null;

    // The touched words join the caller's own list, which keeps its order and comes first.
    private static CommandOutcome<ExpandedTrial> ExpandTouched(EnqueueTrialRequest request)
    {
        var touched = TrialTouchedWords.Resolve(request.FwDataPath, request.ProductVersion, request.ProposalId,
            request.Touched ? TrialTouchedWords.Cap : TrialTouchedWords.DefaultCap);
        if (!touched.Succeeded) return CommandOutcome<ExpandedTrial>.Refused(touched.Refusal!);
        var words = TrialTouchedWords.Merge(request.Words!, touched.Value!.Words);
        return CommandOutcome<ExpandedTrial>.Success(new ExpandedTrial(request with { Words = words }, touched.Value!));
    }

    /// <summary>As the public overload, with the Baseline measurement supplied by the caller.</summary>
    internal static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request,
        Func<IReadOnlyList<string>, CommandOutcome<AssessCommandResponse>> assess, BaselineMode mode,
        string? expectedParserPath = null, CancellationToken cancellationToken = default) =>
        Enqueue(request, (words, _) => assess(words), mode, expectedParserPath, cancellationToken: cancellationToken);

    /// <summary>Runs the update-gated workflow while carrying the frozen limits through the before measurement.</summary>
    internal static CommandOutcome<TrialEnqueued> Enqueue(EnqueueTrialRequest request,
        Func<IReadOnlyList<string>, TrialLimits?, CommandOutcome<AssessCommandResponse>> assess, BaselineMode mode,
        string? expectedParserPath = null, ProjectParseLease? admission = null, CancellationToken cancellationToken = default) =>
        EnqueueWithUpdateGate(() => EnqueueCore(request, (words, limits, _, _, _, _) => assess(words, limits), mode,
            expectedParserPath, admission, cancellationToken));

    private static CommandOutcome<TrialEnqueued> EnqueueWithUpdateGate(Func<CommandOutcome<TrialEnqueued>> enqueue)
    {
        // The lease covers the assess step too, because it runs the installed PanGloss binary an update replaces.
        using var lease = MotifUpdateGate.TryAcquire();
        if (lease is null)
            return CommandOutcome<TrialEnqueued>.Refused(new Refusal(RefusalCodes.TrialUpdateInProgress,
                FailureReason.Busy, "Motif is installing an update. Try the Trial again in a moment."));
        return enqueue();
    }

    private static CommandOutcome<TrialEnqueued> EnqueueCore(EnqueueTrialRequest request,
        TrialBaselines.BeforeAssessor assess, BaselineMode mode,
        string? expectedParserPath, ProjectParseLease? admission, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        string? warning = null;
        var failed = false;
        string? failure = null;
        CommandOutcome<JobEnqueuedResponse> queued;
        try
        {
            queued = TrialBaselines.EnqueueWithBaseline(request, (words, limits, writingSystem, onPartial, earlier, onDispatched) =>
            {
                try { return assess(words, limits, writingSystem, onPartial, earlier, onDispatched); }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failed = true;
                    failure = exception.Message;
                    throw;
                }
            }, mode == BaselineMode.BestEffort ? reason => warning ??= reason : null, expectedParserPath, admission, cancellationToken);
        }
        catch (Exception) when (failed && mode == BaselineMode.Required)
        {
            return CommandOutcome<TrialEnqueued>.Refused(Unavailable(failure!));
        }
        if (!queued.Succeeded) return CommandOutcome<TrialEnqueued>.Refused(queued.Refusal!);
        return CommandOutcome<TrialEnqueued>.Success(new TrialEnqueued(queued.Value!, warning));
    }

    private static Refusal Unavailable(string reason) => new(RefusalCodes.DifferenceNoBefore, FailureReason.Refused,
        "The Trial needs a Baseline Assessment to be compared with, and none could be taken: " + reason);
}
