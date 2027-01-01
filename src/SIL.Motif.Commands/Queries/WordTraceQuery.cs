using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Timing;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace SIL.Motif.Commands.Queries;

/// <summary>Runs a live trace or loads a saved trace without requiring a parser for the latter.</summary>
public static class WordTraceQuery
{
    /// <summary>Traces one word against an already verified, explicitly named grammar and parser.</summary>
    public static CommandOutcome<WordTraceResponse> QueryExact(string grammarPath, string word, string parserPath,
        CancellationToken cancellationToken = default, SIL.Motif.Contract.Assess.ParserWorkLimit? workLimit = null,
        TimeSpan? timeout = null, bool refuseListedStemGuesses = false)
    {
        using var invoker = new PanGlossInvoker(parserPath).WithListedStemRefusal(refuseListedStemGuesses);
        return QueryExact(grammarPath, word, new PanGlossTracer(invoker, workLimit), cancellationToken, timeout);
    }

    internal static CommandOutcome<WordTraceResponse> QueryExact(string grammarPath, string word, IPanGlossTracer tracer,
        CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(grammarPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(word);
        var outcome = tracer.TraceAsync(grammarPath, word, cancellationToken, timeout).GetAwaiter().GetResult();
        return Shape(outcome, new WordTraceRequest(grammarPath, word), 0);
    }

    public static CommandOutcome<WordTraceResponse> LoadDiagnostic(string json, int elapsedMs = 0, TraceHostCapture? current = null) =>
        WordTraceDiagnosticReader.Read(json, elapsedMs, current);

    /// <summary>Reads a saved trace file into the same response a live trace gives, with no project and no parser.</summary>
    public static CommandOutcome<WordTraceResponse> Load(WordTraceLoadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var memoryScope = SIL.Motif.Host.MemoryBudget.Doing("reading a saved trace");
        string json;
        try
        {
            json = File.ReadAllText(request.DiagnosticPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            return CommandOutcome<WordTraceResponse>.Refused(new Refusal(
                "wordtrace.diagnostic-unreadable", FailureReason.NotFound,
                $"Motif could not read the saved trace '{Path.GetFileName(request.DiagnosticPath)}'.",
                new Dictionary<string, string> { ["diagnosticPath"] = request.DiagnosticPath, ["exceptionDetail"] = exception.Message }));
        }
        return LoadDiagnostic(json);
    }

    public static CommandOutcome<WordTraceResponse> Query(
        WordTraceRequest request, CancellationToken cancellationToken = default)
    {
        return Query(request, PanGlossExecutable.TryLocate(), cancellationToken);
    }

    /// <summary>The response with the work limit the parser ran under, so a stop at it is explained.</summary>
    private static CommandOutcome<WordTraceResponse> Said(CommandOutcome<WordTraceResponse> outcome, ResolvedWorkLimit limit) =>
        outcome.Succeeded
            ? CommandOutcome<WordTraceResponse>.Success(outcome.Value! with { WorkLimitUsed = limit.Describe() })
            : outcome;

    /// <summary>Traces a word with an explicitly selected parser.</summary>
    /// <param name="request">The project and word to trace.</param>
    /// <param name="cancellationToken">Cancels the trace.</param>
    /// <param name="onProgress">Receives one "Tracing the word" report before the trace, on the cold and the warm
    /// path alike; neither path reports finer parser progress.</param>
    /// <param name="parserPath">The parser to run, or <see langword="null"/> when none is available.</param>
    /// <param name="notice">Hears the after-grammar build lines of an explain at a Proposal.</param>
    /// <remarks>Uses the project's resident session when <see cref="TryWordSessions.Enabled"/>, else one process per word.</remarks>
    public static CommandOutcome<WordTraceResponse> Query(
        WordTraceRequest request, string? parserPath, CancellationToken cancellationToken = default,
        Action<AssessmentProgress>? onProgress = null, Action<string>? notice = null) =>
        Query(request, parserPath, cancellationToken, onProgress, TryWordSessions.Enabled, notice);

    internal static CommandOutcome<WordTraceResponse> Query(
        WordTraceRequest request, string? parserPath, CancellationToken cancellationToken,
        Action<AssessmentProgress>? onProgress, bool warm, Action<string>? notice = null)
    {
        if (request.AtRefusal is { } atRefusal) return CommandOutcome<WordTraceResponse>.Refused(atRefusal);
        ResolvedWorkLimit limit;
        try
        {
            limit = ProjectWorkLimit.ForProject(request.ProjectPath, request.ProposalId);
        }
        catch (ProjectConfigurationException exception)
        {
            return CommandOutcome<WordTraceResponse>.Refused(ProjectWorkLimit.InvalidConfiguration(request.ProjectPath, exception));
        }
        using var setting = ListedStemGuesses.Hold(request.ProjectPath);
        using var invoker = new PanGlossInvoker(parserPath).ForProject(request.ProjectPath);
        if (!warm) return Said(Query(request, new PanGlossTracer(invoker, limit.Limit), cancellationToken, onProgress, notice: notice), limit);
        using var tracer = TryWordSessions.TracerFor(parserPath, invoker, limit.Limit);
        return Said(Query(request, tracer, cancellationToken, onProgress, notice: notice), limit);
    }

    internal static CommandOutcome<WordTraceResponse> Query(
        WordTraceRequest request, IPanGlossTracer tracer, CancellationToken cancellationToken,
        Action<AssessmentProgress>? onProgress = null, bool hostEvidence = true, Action<string>? notice = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(tracer);

        return ProjectStoreCommand.ReadExisting(request.ProjectPath, TracedGrammar.NoBaseline<WordTraceResponse>(request.ProjectPath), (database, project) =>
        {
            var leaseWait = Contention.AwaitParseLease(database, Contention.Budgets.ProjectParseQueued(), cancellationToken);
            if (leaseWait is ContentionWait<ProjectParseLease>.Refused busy)
                return CommandOutcome<WordTraceResponse>.Refused(busy.Refusal);
            using var parseLease = ((ContentionWait<ProjectParseLease>.Held)leaseWait).Lease;
            var workspaceKey = ProjectWorkspaceKey.Compute(project);
            var currentBaseline = new BaselineRepository(database).GetCurrentPublished(workspaceKey);
            var baseline = currentBaseline;
            ProposalAfterGrammar? after = null;
            if (request.ProposalId is { } proposalId)
            {
                if (!SIL.Motif.Contract.Ids.CanonicalId.TryParse(proposalId, out _))
                    return CommandOutcome<WordTraceResponse>.Refused(new Refusal("proposal.invalid-id",
                        FailureReason.InvalidArgument,
                        $"'{proposalId}' is not a Proposal id. Use the id motif_start_proposal or motif_proposals gave.",
                        new Dictionary<string, string> { ["proposalId"] = proposalId }));
                var resolved = ProposalAfterGrammar.Resolve(database, project, currentBaseline, proposalId, cancellationToken, notice);
                if (!resolved.Succeeded) return CommandOutcome<WordTraceResponse>.Refused(resolved.Refusal!);
                after = resolved.Value!;
                baseline = new BaselineRecord(workspaceKey, after.Baseline, after.RootDirectory, after.FwDataPath,
                    currentBaseline?.SourceLastWriteUtc ?? DateTimeOffset.MinValue,
                    currentBaseline?.PublishedUtc ?? DateTimeOffset.MinValue);
            }
            using var afterOwner = after;
            if (baseline is null)
            {
                return CommandOutcome<WordTraceResponse>.Refused(BaselineAdvice.Unavailable(database, project,
                    "wordtrace.no-baseline", "The project has no Baseline yet, so a word cannot be traced."));
            }

            using var scriptCopy = ScriptSpellingLookup.OpenIfNeeded(database, project, baseline.FwDataPath);
            var lookup = ScriptSpellingLookup.Resolve(scriptCopy, request.Word);
            if (lookup.Refusal is not null) return CommandOutcome<WordTraceResponse>.Refused(lookup.Refusal);
            var tracedWord = lookup.Word;
            onProgress?.Invoke(new AssessmentProgress(AssessmentStage.Parsing, 0, 1, $"Tracing {tracedWord}")
                { CurrentWord = tracedWord });
            // A Proposal's Trial copy is scratch, so it never gets a resident session.
            PanGlossTraceOutcome Trace(string word) => tracer is IWarmPanGlossTracer warm && request.ProposalId is null
                ? warm.TraceAsync(request.ProjectPath, TryWordSessions.TokenText(baseline.Token), baseline.FwDataPath,
                    word, cancellationToken).GetAwaiter().GetResult()
                : tracer.TraceAsync(baseline.FwDataPath, word, cancellationToken).GetAwaiter().GetResult();
            // The Baseline's own parse of the same word, shown beside a Proposal's after parse.
            PanGlossTraceOutcome TraceBefore(string word) => tracer is IWarmPanGlossTracer warm && currentBaseline is not null
                ? warm.TraceAsync(request.ProjectPath, TryWordSessions.TokenText(currentBaseline.Token),
                    currentBaseline.FwDataPath, word, cancellationToken).GetAwaiter().GetResult()
                : tracer.TraceAsync(currentBaseline!.FwDataPath, word, cancellationToken).GetAwaiter().GetResult();
            var clock = TimingLanes.Current.Clock;
            var started = clock.GetTimestamp();
            var outcome = Trace(tracedWord);
            var elapsedMs = (int)clock.GetElapsedTime(started).TotalMilliseconds;
            var result = Shape(outcome, request, elapsedMs);
            // FieldWorks' lowercase second pass: its own wordform, parsed even when this one parsed (ADR 0019).
            if (result.Succeeded)
            {
                var casingLookup = LowercasePass.TryForOwnCopyIfNeeded(baseline.FwDataPath, [tracedWord]);
                if (casingLookup is LowercasePassLookup.Unavailable unavailable)
                {
                    result = CommandOutcome<WordTraceResponse>.Success(result.Value! with
                    {
                        LowercaseFailure = $"Could not read the project's lowercase rules for '{tracedWord}': {unavailable.Reason}",
                    });
                }
                else if (casingLookup is LowercasePassLookup.Resolved resolvedCasing &&
                    resolvedCasing.Pass.LowercaseOf(tracedWord) is { } lower)
                {
                    started = clock.GetTimestamp();
                    var lowerOutcome = Trace(lower);
                    if (lowerOutcome is PanGlossTraceOutcome.Cancelled)
                        return Shape(lowerOutcome, request, 0);
                    var lowerResult = Shape(lowerOutcome, request, (int)clock.GetElapsedTime(started).TotalMilliseconds);
                    if (!lowerResult.Succeeded)
                        result = CommandOutcome<WordTraceResponse>.Success(result.Value! with
                        {
                            LowercaseFailure = $"The trace of the lowercase form '{lower}' failed: {lowerResult.Refusal!.Message}",
                        });
                    else
                        result = CommandOutcome<WordTraceResponse>.Success(result.Value! with
                        {
                            Lowercase = lowerResult.Value! with
                            {
                                ParserWork = lowerOutcome.ParserWork ?? lowerResult.Value.ParserWork,
                            },
                        });
                }
            }

            if (result.Succeeded && outcome.ParserWork is not null)
                result = CommandOutcome<WordTraceResponse>.Success(result.Value! with
                {
                    ParserWork = outcome.ParserWork ?? result.Value.ParserWork,
                });
            if (!result.Succeeded || after is null)
                return result.Succeeded ? CommandOutcome<WordTraceResponse>.Success(
                    TraceDiagnosticCapture.Attach(result.Value!, baseline, project, elapsedMs, hostEvidence, scriptCopy) with
                    {
                        ScriptSpelling = lookup.ScriptSpelling,
                    }) : result;
            var beforeOutcome = Shape(TraceBefore(tracedWord), request, 0);
            var before = beforeOutcome.Succeeded ? BeforeReading(beforeOutcome.Value!) : null;
            return CommandOutcome<WordTraceResponse>.Success(
                TraceDiagnosticCapture.Attach(result.Value!, baseline, project, elapsedMs, hostEvidence, scriptCopy,
                    after.TracedAgainst) with
                {
                    ScriptSpelling = lookup.ScriptSpelling,
                    Subject = new TraceSubject(after.TracedAgainst, after.BuiltFrom),
                    Before = before,
                });
        });
    }

    private static TraceBeforeReading BeforeReading(WordTraceResponse response) =>
        new("baseline", response.Parsed, response.Complete, response.StopReason,
            response.Reading.Analyses.Select(analysis => analysis.Signature ?? string.Join(" + ",
                analysis.Morphs.Select(morph => (morph.Form ?? morph.GuessedString ?? "?") +
                    (morph.Gloss is { Length: > 0 } gloss ? $" ({gloss})" : "")))).ToArray());

    private static CommandOutcome<WordTraceResponse> Shape(
        PanGlossTraceOutcome outcome, WordTraceRequest request, int elapsedMs)
    {
        return outcome switch
        {
            PanGlossTraceOutcome.Completed completed => LiveSuccess(
                completed.Document,
                completed.Word,
                completed.Tree,
                completed.Summary,
                complete: true,
                stopReason: null,
                completed.Details,
                elapsedMs),
            PanGlossTraceOutcome.Incomplete incomplete => LiveSuccess(
                incomplete.Document,
                incomplete.Word,
                incomplete.Tree,
                incomplete.Summary,
                complete: false,
                stopReason: incomplete.Reason,
                incomplete.Details,
                elapsedMs),
            PanGlossTraceOutcome.Cancelled => CommandOutcome<WordTraceResponse>.Refused(new Refusal(
                "wordtrace.cancelled", FailureReason.Cancelled, "The trace was cancelled.")),
            PanGlossTraceOutcome.Declined declined => CommandOutcome<WordTraceResponse>.Refused(
                declined.MemoryKill is { } memoryKill ? ParserMemoryRefusal.From(request.ProjectPath, memoryKill) :
                declined.ParserRefusal is { } failure
                    ? ParserExecutionRefusal.From(RefusalCodes.WordTraceParserRefused, request.ProjectPath, failure)
                    : new Refusal("wordtrace.parser-refused", FailureReason.Refused, declined.Detail,
                        parserDiagnostic: ParserCompileDiagnosticReader.Read(declined.Detail))),
            PanGlossTraceOutcome.Unavailable { SlotsBusy: true } busy => CommandOutcome<WordTraceResponse>.Refused(
                SlotsBusyRefusal.From(busy.Detail, request.ProjectPath)),
            PanGlossTraceOutcome.Unavailable unavailable => CommandOutcome<WordTraceResponse>.Refused(new Refusal(
                "wordtrace.parser-unavailable", FailureReason.Refused, unavailable.Detail,
                ParserNotFoundFact.Mark(null, unavailable.ExecutableMissing))),
            PanGlossTraceOutcome.Malformed malformed => CommandOutcome<WordTraceResponse>.Refused(new Refusal(
                "wordtrace.malformed-output", FailureReason.Refused, malformed.Detail)),
            _ => CommandOutcome<WordTraceResponse>.Refused(new Refusal(
                "wordtrace.parser-unavailable", FailureReason.Refused, outcome.Message)),
        };
    }

    private static CommandOutcome<WordTraceResponse> LiveSuccess(
        PanGlossTraceDiagnosticDocument? document,
        string word,
        PanGlossTraceNode? root,
        PanGlossTraceSummary? summary,
        bool complete,
        string? stopReason,
        PanGlossTraceDetails? details,
        int elapsedMs)
    {
        if (document is not null)
            return CommandOutcome<WordTraceResponse>.Success(
                TraceDiagnosticProjection.Build(document, complete, stopReason, elapsedMs));

        var response = new WordTraceResponse(
            word,
            false,
            complete,
            stopReason,
            summary?.StepCount ?? 0,
            summary?.DeepestRuleReached,
            elapsedMs,
            TraceReadingBuilder.Build(word,
                root is null ? new TraceStep("NoTrace", null, null, null, null, []) : ConvertTree(root), [], []))
        {
            ParserWork = details?.ParserWork,
            ParserElapsedMs = details is null ? null : details.ElapsedNs / 1_000_000.0,
            Guessed = details?.Guessed ?? false,
            SearchStatus = complete ? "complete" : "incomplete",
            InvalidShape = details?.InvalidShape ?? false,
        };
        return CommandOutcome<WordTraceResponse>.Success(response);
    }

    private static TraceStep ConvertTree(PanGlossTraceNode node) =>
        new(node.Type, node.Source, node.InputShape, node.OutputShape, node.FailureReason,
            node.Children.Select(ConvertTree).ToArray())
        {
            Subrule = node.Subrule,
            OutcomeStatus = node.OutcomeStatus,
            OutcomeEventType = node.OutcomeEventType,
            ContextualFailure = node.FailureContext,
            FailureRequired = node.FailureRequired,
            FailureActual = node.FailureActual,
            FailureEnvironment = node.FailureEnvironment,
            AttemptedMorphs = node.AttemptedMorphs.Select(morph => TraceReadingBuilder.ToMorph(morph)).ToArray(),
            FailureEvidence = node.FailureEvidence,
            EventEvidence = node.EventEvidence,
            SourceIdentityKind = node.SourceIdentityKind,
            SourceIdentityId = node.SourceIdentityId,
            SourceIdentityQuality = node.SourceIdentityQuality,
        };
}
