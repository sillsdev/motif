using SIL.Motif.Host;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SIL.LCModel;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.WritingSystems;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Handoff;

/// <summary>Which project to hand off, where to publish it, and which saved evidence to include.</summary>
public sealed record HandoffRequest(
    string ProjectPath,
    string OutputDirectory,
    SelectionRequest Selection,
    bool Assess,
    string? InvocationId = null,
    WarningHandoffScope? WarningScope = null)
{
    /// <summary>The displayed one-word trace to keep with the Baseline recorded in its capture.</summary>
    public WordTraceResponse? SelectedTrace { get; init; }
}

/// <summary>The PanGloss finding that selected the words in a warning-scoped Handoff.</summary>
/// <param name="Message">The finding's message from PanGloss.</param>
/// <param name="Code">The parser's stable finding code, when present.</param>
/// <param name="State">The finding's word-attribution state.</param>
/// <param name="HasUnfollowedConnections">Whether some named connections could not be followed.</param>
public sealed record WarningHandoffScope(
    string Message, string? Code, WarningDisplayState State, bool HasUnfollowedConnections);

/// <summary>
/// Writes the core AI Handoff files (ADR 0009) by composing the commands that already exist:
/// <see cref="BaselineCaptureCommand"/> for a Baseline-only export, <see cref="AssessCommand"/> for a fresh
/// Assessment, or a selected retained invocation, which supplies its own Baseline, Selection, evidence, and
/// Assessment identities.
/// </summary>
/// <remarks>
/// <para>
/// The folder is never visible at its destination until <see cref="HandoffWriter.Publish"/> has
/// validated the complete listing: everything above is written into a sibling incoming directory first,
/// so a mid-run cancellation or PanGloss failure leaves no destination directory at all.
/// </para>
/// <para>
/// Progress is reported through the command-owned stages of <see cref="AssessmentStage"/>, which was
/// written for this run as much as for a bare Assessment. The nested <see cref="AssessCommand"/>'s own
/// stages are forwarded, minus its <see cref="AssessmentStage.Complete"/>: that is true of the Assessment
/// and false of the Handoff, which still has the grammar and the texts to write.
/// Reporting it would tell a caller the run had finished part way through, so this command swallows it and
/// reports its own once the folder is actually in place.
/// </para>
/// </remarks>
public static class HandoffCommand
{
    /// <summary>Writes a Handoff folder, resolving the managed root the real installation uses.</summary>
    public static CommandOutcome<HandoffCommandResponse> Handoff(
        HandoffRequest request, Action<AssessmentProgress>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        Handoff(request, RunnerOptions.ResolveRoot(), onProgress, cancellationToken);

    /// <summary>
    /// Writes a Handoff folder under an explicitly supplied managed root, with the parser the environment
    /// locates. The CLI calls the overload without a root; the window calls the one that also takes the
    /// parser; this one lets a test supply its own disposable root.
    /// </summary>
    public static CommandOutcome<HandoffCommandResponse> Handoff(
        HandoffRequest request, string managedRoot, Action<AssessmentProgress>? onProgress = null,
        CancellationToken cancellationToken = default) =>
        Handoff(request, managedRoot, PanGlossExecutable.TryLocate(), onProgress, cancellationToken);

    /// <summary>Writes a Handoff folder under an explicit managed root with an explicitly selected parser.</summary>
    /// <param name="request">The project and Selection to measure.</param>
    /// <param name="managedRoot">The root holding this project's managed workspace.</param>
    /// <param name="parserPath">The parser to run, or <see langword="null"/> when none is available.</param>
    /// <param name="onProgress">Receives Assessment progress, when supplied.</param>
    /// <param name="cancellationToken">Cancels the measurement.</param>
    public static CommandOutcome<HandoffCommandResponse> Handoff(
        HandoffRequest request, string managedRoot, string? parserPath,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken)
    {
        var ownership = WorkspaceOwnership.Bootstrap(managedRoot);
        using var invoker = new PanGlossInvoker(parserPath);
        var assessor = new LazyPanGlossAssessor(() => new PanGlossAssessor(
            new StatsCacheStore(ownership, Path.ChangeExtension(Path.GetFullPath(request.ProjectPath), ".motif.db")), invoker));
        return Run(request, managedRoot, assessor, invoker, onProgress, cancellationToken, parserPath);
    }

    /// <summary>
    /// Writes a Handoff folder against explicitly supplied collaborators — a fake Assessor and a fake
    /// invoker stand in for a real PanGloss in tests. Fresh Assessments and their automatic traces share
    /// one project admission; the invoker provides machine admission and process containment.
    /// </summary>
    internal static CommandOutcome<HandoffCommandResponse> Run(
        HandoffRequest request, string managedRoot, IAssessor assessor, IPanGlossInvoker invoker,
        Action<AssessmentProgress>? onProgress, CancellationToken cancellationToken, string? parserPath = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(assessor);
        ArgumentNullException.ThrowIfNull(invoker);

        if (request.Assess && request.Selection.Words.Count == 0 &&
            string.IsNullOrWhiteSpace(request.InvocationId))
            return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                "handoff.invocation-required", FailureReason.InvalidArgument,
                "Run assess first or pass the completed Assessment invocation id."));

        if (File.Exists(request.OutputDirectory) ||
            (Directory.Exists(request.OutputDirectory) &&
                Directory.EnumerateFileSystemEntries(request.OutputDirectory).Any()))
        {
            return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                "handoff.destination-exists", FailureReason.InvalidArgument,
                $"The destination '{Path.GetFileName(Path.TrimEndingDirectorySeparator(request.OutputDirectory))}' already exists and is not empty.",
                Fact(("outputDirectory", request.OutputDirectory))));
        }

        return ProjectStoreCommand.Run(request.ProjectPath, ResolveProductVersion(), (database, project) =>
        {
            if (cancellationToken.IsCancellationRequested)
                return CommandOutcome<HandoffCommandResponse>.Refused(Cancelled(request.ProjectPath));
            var parses = request.Assess && request.InvocationId is null && request.SelectedTrace is null;
            using var parseLease = parses ? ProjectParseLease.TryAcquire(database) : null;
            if (parses && parseLease is null)
                return CommandOutcome<HandoffCommandResponse>.Refused(ProjectParseLease.BusyRefusal());
            BaselineReadCache? sourceReader = null;
            try
            {
                BaselineCaptureResponse baseline;
                SelectionProjection selectionProjection;
                IReadOnlyList<HandoffWriter.AssessedWordStatistics>? assessedWords = null;
                string? statisticsAssessmentId = null;
                string? sourceOnlyAssessmentId = null;
                ObjectTimingNote? timingNote = null;
                var assessmentIds = new List<string>();
                string? exportedInvocationId = null;
                WordTraceResponse? handoffTrace = null;
                RetainedInvocationRecord? retained = null;
                StatsEvidenceReplay? replay = null;
                string? languageName = null;
                string? projectName = null;

                if (request.SelectedTrace is { } requestedTrace)
                {
                    if (request.Assess || request.InvocationId is not null || request.Selection.Words.Count != 1)
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-unavailable", FailureReason.InvalidArgument,
                            "A selected trace Handoff must contain only that trace and its captured Baseline."));

                    var traceOutcome = WordTraceQuery.LoadDiagnostic(requestedTrace.DiagnosticJson);
                    if (!traceOutcome.Succeeded || traceOutcome.Value is not { } selectedTrace)
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-unavailable", FailureReason.Refused,
                            traceOutcome.Refusal?.Message ?? "The selected trace diagnostic is unavailable."));
                    if (!StringComparer.Ordinal.Equals(selectedTrace.Word, request.Selection.Words[0]))
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-unavailable", FailureReason.InvalidArgument,
                            "The selected trace must name the one word in this Handoff."));

                    var captured = selectedTrace.HostCapture?.Baseline;
                    if (captured is null)
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-baseline-unavailable", FailureReason.Refused,
                            "The selected trace does not record the Baseline that produced it."));

                    try
                    {
                        var capturedPath = ResolveCapturedBaselinePath(managedRoot, captured.Token);
                        sourceReader = BaselineReadCache.Open(capturedPath);
                        if (!Guid.TryParse(captured.Token.ProjectIdentity, out var capturedProjectIdentity) ||
                            sourceReader.Cache.LangProject.Guid != capturedProjectIdentity)
                            throw new InvalidDataException("The selected trace Baseline belongs to another project.");
                        baseline = new BaselineCaptureResponse(captured.Token, capturedPath,
                            captured.SourceLastWriteUtc, false, true);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or
                        UnauthorizedAccessException or ArgumentException)
                    {
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-baseline-unavailable", FailureReason.Refused, exception.Message));
                    }

                    var composed = SelectionComposer.Compose(
                        sourceReader.Cache, request.Selection, new AssessmentRepository(database));
                    if (!composed.Succeeded)
                        return CommandOutcome<HandoffCommandResponse>.Refused(composed.Refusal!);
                    selectionProjection = composed.Value!.Projection;
                    languageName = LanguageNameOf(sourceReader.Cache);
                    projectName = sourceReader.Cache.ProjectId.Name;
                    handoffTrace = selectedTrace;
                }
                else if (request.Assess && request.InvocationId is not null)
                {
                    try
                    {
                        retained = new RetainedInvocationRepository(database).Get(request.InvocationId);
                    }
                    catch (KeyNotFoundException)
                    {
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.invocation-not-found", FailureReason.NotFound,
                            $"Retained invocation '{request.InvocationId}' was not found.",
                            Fact(("invocationId", request.InvocationId))));
                    }

                    var workspaceKey = ProjectWorkspaceKey.Compute(project);
                    if (!StringComparer.Ordinal.Equals(retained.ProjectKey, workspaceKey))
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.invocation-mismatch", FailureReason.Refused,
                            $"Retained invocation '{request.InvocationId}' belongs to another project.",
                            Fact(("invocationId", request.InvocationId))));

                    var sourceAssessment = retained.Assessments.FirstOrDefault(item =>
                        item.Kind.IsStoredKind(AssessmentKind.ParseTime));
                    var statisticsAssessment = retained.Assessments.FirstOrDefault(item =>
                        item.Kind.IsStoredKind(AssessmentKind.ObjectTiming));
                    if (sourceAssessment?.Invocation is null ||
                        string.IsNullOrWhiteSpace(sourceAssessment.Invocation.SourcePath) ||
                        string.IsNullOrWhiteSpace(sourceAssessment.Invocation.SourceBytesSha256))
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.source-unavailable", FailureReason.Refused,
                            $"Retained invocation '{request.InvocationId}' has no available source evidence.",
                            Fact(("invocationId", request.InvocationId))));

                    var sourceRefusal = ValidateRetainedSources(retained, request.InvocationId, cancellationToken);
                    if (sourceRefusal is not null)
                        return CommandOutcome<HandoffCommandResponse>.Refused(sourceRefusal);

                    timingNote = SkippedTimingNote(sourceAssessment.TimingEvidence);
                    if (statisticsAssessment is null && timingNote is not null)
                    {
                        sourceOnlyAssessmentId = sourceAssessment.AssessmentId;
                    }
                    else if (statisticsAssessment?.Invocation is null ||
                        string.IsNullOrWhiteSpace(statisticsAssessment.CachePath) ||
                        string.IsNullOrWhiteSpace(statisticsAssessment.CacheDigest))
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.statistics-unavailable", FailureReason.Refused,
                            $"Retained invocation '{request.InvocationId}' has no available statistics evidence.",
                            Fact(("invocationId", request.InvocationId))));

                    try
                    {
                        if (!File.Exists(retained.BaselineFwDataPath))
                            throw new FileNotFoundException(
                                "The retained Baseline source is not available.", retained.BaselineFwDataPath);
                        sourceReader = BaselineReadCache.Open(retained.BaselineFwDataPath);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or
                        UnauthorizedAccessException or ArgumentException)
                    {
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.source-unavailable", FailureReason.Refused, exception.Message,
                            Fact(("invocationId", request.InvocationId))));
                    }

                    Guid? missingTextId = null;
                    var retainedTextRepository = sourceReader.Cache.ServiceLocator.GetInstance<ITextRepository>();
                    foreach (var textId in retained.Selection.TextIds)
                    {
                        if (!retainedTextRepository.TryGetObject(textId, out _))
                        {
                            missingTextId = textId;
                            break;
                        }
                    }
                    if (missingTextId is not null)
                    {
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.text-not-found", FailureReason.InvalidArgument,
                            $"Text '{missingTextId:D}' is not present in the retained Baseline source.",
                            Fact(("textId", missingTextId.Value.ToString("D")))));
                    }

                    baseline = new BaselineCaptureResponse(
                        retained.BaselineToken, retained.BaselineFwDataPath,
                        retained.BaselineSourceLastWriteUtc, false, true);
                    selectionProjection = new SelectionProjection(
                        retained.Selection.ResolvedWords, retained.Selection.SourceCounts);
                    assessmentIds.AddRange(retained.Members.Select(member => member.AssessmentId));
                    exportedInvocationId = retained.InvocationId;
                    statisticsAssessmentId = statisticsAssessment?.AssessmentId;
                    languageName = LanguageNameOf(sourceReader.Cache);
                    projectName = sourceReader.Cache.ProjectId.Name;

                    var parseAssessment = retained.Assessments.FirstOrDefault(item =>
                        item.Kind.IsStoredKind(AssessmentKind.ParseTime));
                    if (parseAssessment is null)
                    {
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.statistics-unavailable", FailureReason.Refused,
                            $"Retained invocation '{request.InvocationId}' has no ParseTime Assessment.",
                            Fact(("invocationId", request.InvocationId))));
                    }
                    assessedWords = (parseAssessment.Words ?? []).Select(word =>
                        new HandoffWriter.AssessedWordStatistics(word.Word, word.Outcome, word.ElapsedMs, word.RawSignature, word.Morphology, word.ParserWork))
                        .ToList();
                }
                else if (request.Assess)
                {
                    var assessOutcome = AssessCommand.RunAdmitted(
                        new AssessRequest(request.ProjectPath, request.Selection), managedRoot,
                        assessor, invoker, ForwardExceptComplete(onProgress),
                        cancellationToken, parseLease!, parserPath);
                    if (!assessOutcome.Succeeded)
                    {
                        // The person cancelled a Handoff, not an Assessment; the nested code must not leak out.
                        var cancelled = cancellationToken.IsCancellationRequested
                            || assessOutcome.Refusal!.Reason == FailureReason.Cancelled;
                        return CommandOutcome<HandoffCommandResponse>.Refused(
                            cancelled ? Cancelled(request.ProjectPath) : assessOutcome.Refusal!);
                    }

                    baseline = assessOutcome.Value!.Baseline;
                    selectionProjection = assessOutcome.Value!.Selection;
                    assessmentIds.AddRange(assessOutcome.Value!.AssessmentIds);
                    statisticsAssessmentId = assessOutcome.Value.Measurements
                        .SingleOrDefault(item => item.Kind == AssessmentKind.ObjectTiming.ToStoredKind())?.AssessmentId;
                    timingNote = assessOutcome.Value.ObjectTimingNote is { State: ObjectTimingNote.Skipped } skipped
                        ? skipped : null;
                    if (statisticsAssessmentId is null && timingNote?.State == ObjectTimingNote.Skipped)
                        sourceOnlyAssessmentId = assessOutcome.Value.Measurements
                            .Single(item => item.Kind == AssessmentKind.ParseTime.ToStoredKind()).AssessmentId;
                    else if (statisticsAssessmentId is null)
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.statistics-unavailable", FailureReason.Refused,
                            "The Assessment returned no identified ObjectTiming measurement for this Handoff."));
                    assessedWords = assessOutcome.Value.Words
                        .Select(word => new HandoffWriter.AssessedWordStatistics(
                            word.Word, word.Outcome, word.ElapsedMs, word.RawSignature, word.Morphology, word.ParserWork))
                        .ToList();
                }
                else
                {
                    var baselineOutcome = BaselineCaptureCommand.Capture(
                        new BaselineCaptureRequest(request.ProjectPath), managedRoot);
                    if (!baselineOutcome.Succeeded)
                        return CommandOutcome<HandoffCommandResponse>.Refused(baselineOutcome.Refusal!);
                    baseline = baselineOutcome.Value!;

                    sourceReader = BaselineReadCache.Open(baseline.FwDataPath);
                    var composed = SelectionComposer.Compose(
                        sourceReader.Cache, request.Selection, new AssessmentRepository(database));
                    if (!composed.Succeeded)
                    {
                        if (request.Assess || request.WarningScope is null ||
                            !StringComparer.Ordinal.Equals(composed.Refusal?.Code, "selection.empty"))
                            return CommandOutcome<HandoffCommandResponse>.Refused(composed.Refusal!);
                        selectionProjection = new SelectionProjection([], []);
                    }
                    else
                    {
                        selectionProjection = composed.Value!.Projection;
                    }
                    languageName = LanguageNameOf(sourceReader.Cache);
                    projectName = sourceReader.Cache.ProjectId.Name;
                }

                var replayAssessmentId = statisticsAssessmentId ?? sourceOnlyAssessmentId;
                if (replayAssessmentId is not null)
                {
                    try
                    {
                        var recorded = new AssessmentRepository(database).Get(replayAssessmentId);
                        if (statisticsAssessmentId is null && recorded.Invocation is not null &&
                            recorded.Kind.IsStoredKind(AssessmentKind.ParseTime) &&
                            SkippedTimingNote(recorded.TimingEvidence) is { } skippedNote)
                        {
                            timingNote = skippedNote;
                            replay = StatsEvidenceReplay.CreateSourceOnly(recorded.Invocation, cancellationToken);
                        }
                        else
                        {
                            if (!recorded.Kind.IsStoredKind(AssessmentKind.ObjectTiming) || recorded.Invocation is null ||
                                recorded.CachePath is null || recorded.CacheDigest is null)
                                throw new InvalidDataException("The Handoff's ObjectTiming Assessment has no complete retained evidence.");
                            replay = StatsEvidenceReplay.Create(recorded.Invocation, recorded.CachePath, recorded.CacheDigest,
                                cancellationToken);
                        }
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or
                        UnauthorizedAccessException or ArgumentException or KeyNotFoundException)
                    {
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.statistics-unavailable", FailureReason.Refused, exception.Message,
                            Fact(("assessmentId", replayAssessmentId))));
                    }
                }
                using var replayLease = replay;
                var grammarPath = request.Assess ? replay!.GrammarPath : baseline.FwDataPath;
                if (request.Assess && request.InvocationId is null && request.Selection.Words.Count == 1)
                {
                    var word = request.Selection.Words[0];
                    ParserWorkLimit traceLimit;
                    try
                    {
                        traceLimit = ProjectWorkLimit.Effective(database, project);
                    }
                    catch (ProjectConfigurationException exception)
                    {
                        return CommandOutcome<HandoffCommandResponse>.Refused(
                            ProjectWorkLimit.InvalidConfiguration(project, exception));
                    }
                    var traceOutcome = new PanGlossTracer(invoker, traceLimit)
                        .TraceAsync(grammarPath, word, cancellationToken).GetAwaiter().GetResult();
                    if (traceOutcome is PanGlossTraceOutcome.Cancelled)
                        return CommandOutcome<HandoffCommandResponse>.Refused(Cancelled(request.ProjectPath));
                    if (traceOutcome.Document is not { } document)
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-unavailable", FailureReason.Refused,
                            $"The Handoff could not record a trace for '{word}': {traceOutcome.Message}"));

                    var loadedTrace = WordTraceQuery.LoadDiagnostic(document.RawJson);
                    if (!loadedTrace.Succeeded)
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-unavailable", FailureReason.Refused,
                            $"The Handoff could not read the trace for '{word}': {loadedTrace.Refusal!.Message}"));
                    var traceBaseline = new BaselineRepository(database)
                        .GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
                    if (traceBaseline is null || !Equals(traceBaseline.Token, baseline.Token))
                        return CommandOutcome<HandoffCommandResponse>.Refused(new Refusal(
                            "handoff.trace-baseline-unavailable", FailureReason.Refused,
                            "The Handoff could not attach the selected trace to its Assessment Baseline."));
                    handoffTrace = TraceDiagnosticCapture.Attach(loadedTrace.Value!, traceBaseline, project);
                }

                var writeRefusal = HandoffWriter.Publish(request.OutputDirectory, request.Assess, incoming =>
                {
                    sourceReader ??= BaselineReadCache.Open(grammarPath);
                    languageName ??= LanguageNameOf(sourceReader.Cache);
                    projectName ??= sourceReader.Cache.ProjectId.Name;
                    var textsRefusal = HandoffWriter.WriteTextsJson(
                        sourceReader.Cache, retained?.Selection.TextIds ?? request.Selection.TextIds, incoming,
                        out var sampleTextKey);
                    if (textsRefusal is not null) return textsRefusal;

                    HandoffWriter.WritePythonHelper(incoming);

                    Report(onProgress, AssessmentStage.ImportingGrammar, "Importing the grammar...");
                    var import = invoker.RunAsync(
                            new PanGlossRequest.Import(grammarPath, Path.Combine(incoming, HandoffWriter.GrammarFileName)),
                            "handoff:import:" + request.ProjectPath, cancellationToken)
                        .GetAwaiter().GetResult();
                    if (import is PanGlossOutcome.Cancelled) return Cancelled(request.ProjectPath);
                    if (import is not PanGlossOutcome.Completed)
                    {
                        return new Refusal("handoff.parser-unavailable", FailureReason.Refused, import.Message,
                            ParserNotFoundFact.Mark(Fact(("projectPath", request.ProjectPath)),
                                import is PanGlossOutcome.Unavailable { ExecutableMissing: true }));
                    }

                    if (request.Assess)
                        HandoffWriter.WriteAssessmentJson(incoming, assessedWords ?? [], handoffTrace);
                    else if (handoffTrace is not null)
                        HandoffWriter.WriteTraceJson(incoming, handoffTrace);

                    var sampleWord = handoffTrace?.Word ??
                        (selectionProjection.Words.Count > 0 ? selectionProjection.Words[0] : "word");
                    var openRequests = ReadOpenRequests(new RequestRepository(database));
                    if (openRequests.Length > 0) HandoffWriter.WriteRequestsJson(incoming, openRequests);
                    var handoffMarkdown = HandoffWriter.BuildHandoffMarkdown(
                        request.Assess, sampleTextKey ?? "text", sampleWord, handoffTrace is not null,
                        request.SelectedTrace is not null, request.WarningScope, openRequests.Length > 0, timingNote);
                    File.WriteAllText(Path.Combine(incoming, HandoffWriter.HandoffMarkdownFileName), OutputText.Nfc(handoffMarkdown));

                    return null;
                }, includeTrace: handoffTrace is not null);

                if (writeRefusal is not null)
                    return CommandOutcome<HandoffCommandResponse>.Refused(writeRefusal);

                Report(onProgress, AssessmentStage.Complete, "Handoff complete.");
                var files = HandoffWriter.ListFiles(request.OutputDirectory);
                var pastedHeader = HandoffWriter.BuildPastedHeader(
                    languageName ?? "the language", projectName ?? Path.GetFileNameWithoutExtension(request.ProjectPath));
                var handoffMarkdownContent = File.ReadAllText(
                    Path.Combine(request.OutputDirectory, HandoffWriter.HandoffMarkdownFileName));
                return CommandOutcome<HandoffCommandResponse>.Success(new HandoffCommandResponse(
                    request.OutputDirectory, baseline, selectionProjection, files, assessmentIds)
                {
                    InvocationId = exportedInvocationId,
                    PastedHeader = pastedHeader,
                    HandoffMarkdown = handoffMarkdownContent,
                });
            }
            catch (OperationCanceledException)
            {
                return CommandOutcome<HandoffCommandResponse>.Refused(Cancelled(request.ProjectPath));
            }
            finally
            {
                sourceReader?.Dispose();
            }
        });
    }

    private static string LanguageNameOf(LcmCache cache) =>
        WritingSystemInventoryReader.Read(cache).DefaultVernacular?.Name is { Length: > 0 } name
            ? name
            : "the language";

    private static ObjectTimingNote? SkippedTimingNote(AssessmentTimingEvidence? evidence) =>
        evidence is { StatisticsUnavailable: true, SkippedEstimatedRows: { } rows, SkippedRowBudget: > 0 } &&
        rows > evidence.SkippedRowBudget
            ? ObjectTimingPreflight.Skipped(rows, evidence.SkippedRowBudget.Value)
            : null;

    private static string ResolveCapturedBaselinePath(string managedRoot, BaselineToken token)
    {
        const string digestPrefix = "sha256:";
        if (!token.BundleDigest.StartsWith(digestPrefix, StringComparison.Ordinal))
            throw new InvalidDataException("The selected trace Baseline has no canonical bundle digest.");
        var directory = Path.Combine(managedRoot, "baselines", token.BundleDigest[digestPrefix.Length..]);
        if (!Directory.Exists(directory) ||
            (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new FileNotFoundException("The selected trace Baseline is no longer available.", directory);
        var fwDataFiles = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(path => StringComparer.OrdinalIgnoreCase.Equals(Path.GetExtension(path), ".fwdata"))
            .ToArray();
        if (fwDataFiles.Length != 1 ||
            (File.GetAttributes(fwDataFiles[0]) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("The selected trace Baseline has an invalid project file layout.");
        return fwDataFiles[0];
    }

    private static void Report(Action<AssessmentProgress>? onProgress, AssessmentStage stage, string message) =>
        onProgress?.Invoke(new AssessmentProgress(stage, 0, null, message));

    /// Passes the nested Assessment's own stages on, except the one that says it finished.
    private static Action<AssessmentProgress>? ForwardExceptComplete(Action<AssessmentProgress>? onProgress) =>
        onProgress is null
            ? null
            : progress =>
            {
                if (progress.Stage != AssessmentStage.Complete) onProgress(progress);
            };

    private static Refusal Cancelled(string projectPath) => new(
        "handoff.cancelled", FailureReason.Cancelled,
        "The Handoff run was cancelled; no destination directory was created.",
        Fact(("projectPath", projectPath)));

    private static Refusal? ValidateRetainedSources(
        RetainedInvocationRecord retained, string invocationId, CancellationToken cancellationToken)
    {
        foreach (var assessment in retained.Assessments)
        {
            var evidence = assessment.Invocation;
            if (evidence is null || string.IsNullOrWhiteSpace(evidence.SourcePath) ||
                string.IsNullOrWhiteSpace(evidence.SourceBytesSha256))
                return new Refusal(
                    "handoff.source-unavailable", FailureReason.Refused,
                    $"Retained invocation '{invocationId}' has no available source evidence.",
                    Fact(("invocationId", invocationId)));

            try
            {
                using var sourceLock = StatsCacheLock.AcquireForFile(evidence.SourcePath, cancellationToken);
                if (!File.Exists(evidence.SourcePath) ||
                    BatchInvocationEvidence.DigestFile(evidence.SourcePath) != evidence.SourceBytesSha256)
                    return new Refusal(
                        "handoff.source-unavailable", FailureReason.Refused,
                        $"Retained invocation '{invocationId}' has changed source evidence.",
                        Fact(("invocationId", invocationId)));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new Refusal(
                    "handoff.source-unavailable", FailureReason.Refused, exception.Message,
                    Fact(("invocationId", invocationId)));
            }
        }

        return null;
    }

    internal static RequestItem[] ReadOpenRequests(RequestRepository repository)
    {
        var requests = new List<RequestItem>();
        while (true)
        {
            var (page, total) = repository.List(RequestStatuses.Open, requests.Count, 200);
            requests.AddRange(page.Select(RequestCommands.Item));
            if (page.Count == 0 || requests.Count >= total) return [.. requests];
        }
    }

    private static string ResolveProductVersion() => MotifProductVersion.CurrentText;

    private static Dictionary<string, string> Fact(params (string Key, string Value)[] facts)
    {
        var dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in facts) dictionary[key] = value;
        return dictionary;
    }
}
