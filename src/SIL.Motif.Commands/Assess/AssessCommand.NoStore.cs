using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host.Timing;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Projection;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Assess;

public static partial class AssessCommand
{
    private static CommandOutcome<AssessCommandResponse> RunNoStore(
        AssessRequest request,
        IAssessor assessor,
        IPanGlossInvoker invoker,
        Action<AssessmentProgress>? onProgress,
        CancellationToken cancellationToken,
        TrialLimits? frozenLimits,
        string? writingSystemId,
        string? limitParserPath,
        bool includeWordRows,
        bool followScopeCollect,
        string? scratchRoot)
    {
        using var noInvocations = PanGlossInvocationStore.BeginSuppressed();
        if (request.ReplaceAssessmentId is not null)
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessNoStoreIncompatible, FailureReason.InvalidArgument,
                "Cannot combine --no-store with --replaces: --no-store saves no Assessment."));
        if (request.Selection is null)
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                "selection.default-missing", FailureReason.Refused,
                "No-store mode reads no Motif store, so it has no saved Default Selection; " +
                "supply an explicit Selection."));
        if (request.Selection.RetryFailed || request.Selection.RetryWorkOver is not null ||
            request.Selection.RetrySourceAssessmentId is not null)
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessNoStoreIncompatible, FailureReason.InvalidArgument,
                "Cannot combine --no-store with --retry-failed, --retry-work-over or --retry-source-assessment: " +
                "--no-store reads no Motif store."));
        if (cancellationToken.IsCancellationRequested)
            return CommandOutcome<AssessCommandResponse>.Refused(Cancelled(request.ProjectPath));

        var located = ProjectStoreCommand.LocateProject(request.ProjectPath);
        if (!located.Succeeded)
            return CommandOutcome<AssessCommandResponse>.Refused(located.Refusal!);
        var project = located.Value!;

        if (request.PerWordLimitMs is <= 0)
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument,
                "A per-word time limit must be positive."));
        if (request.Collect is { Count: 0 })
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessCollectEmpty, FailureReason.InvalidArgument,
                "Name at least one collector, or leave collect unset for the default."));
        if (invoker.ExecutableMissing)
            return CommandOutcome<AssessCommandResponse>.Refused(
                cancellationToken.IsCancellationRequested
                    ? Cancelled(request.ProjectPath)
                    : ParserUnavailable(request.ProjectPath, PanGlossExecutable.NotFoundMessage, executableMissing: true));

        ProjectConfiguration projectConfiguration;
        AssessmentScopeConfiguration configured;
        IDisposable? noStoreSetting = null;
        try
        {
            projectConfiguration = new ProjectConfigurationReader().Read(project);
            var scopes = projectConfiguration.Scopes;
            configured = scopes.FirstOrDefault(declared => declared.Name == AssessmentScopeConfiguration.DefaultName)
                ?? scopes[0];
            noStoreSetting = ListedStemGuesses.Hold(project.FullFwDataPath);
        }
        catch (ProjectConfigurationException exception)
        {
            noStoreSetting?.Dispose();
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                "config.invalid", FailureReason.Refused, exception.Message,
                new Dictionary<string, string> { ["configPath"] = ProjectConfigurationReader.PathFor(project) }));
        }
        using var heldNoStoreSetting = noStoreSetting;

        MaxWordsLimit maxWords;
        if (request.MaxWords is not null)
        {
            try { maxWords = MaxWordsLimit.Parse(request.MaxWords); }
            catch (Exception exception) when (exception is FormatException or ArgumentException)
            {
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument,
                    $"--max-words must be a positive whole number or 'all', not '{request.MaxWords}'."));
            }
        }
        else
        {
            maxWords = projectConfiguration.EffectiveMaxWords;
        }

        var seconds = request.BudgetSeconds ?? SelectionParsingLimits.DefaultAssessBudgetSeconds;
        if (seconds is < 60 or > 4294967)
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessInvalidLimit, FailureReason.InvalidArgument,
                "The Assessment time limit must be between 60 and 4294967 seconds."));

        var ownsScratch = scratchRoot is null;
        var root = scratchRoot ?? MachineScope.UniqueScratch("motif-assess-no-store-");
        try
        {
            return RunNoStoreCore(request, project, projectConfiguration, configured, maxWords, seconds,
                assessor, onProgress, cancellationToken, frozenLimits, writingSystemId, limitParserPath,
                includeWordRows, followScopeCollect, root);
        }
        catch (OutOfMemoryException exception)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(
                AssessOutOfMemoryRefusal.From(request.ProjectPath, request.Selection.Words.Count, exception));
        }
        finally
        {
            if (ownsScratch) TryDeleteScratch(root);
        }
    }

    private static CommandOutcome<AssessCommandResponse> RunNoStoreCore(
        AssessRequest request,
        ProjectLocator project,
        ProjectConfiguration projectConfiguration,
        AssessmentScopeConfiguration configured,
        MaxWordsLimit maxWords,
        int budgetSeconds,
        IAssessor assessor,
        Action<AssessmentProgress>? onProgress,
        CancellationToken cancellationToken,
        TrialLimits? frozenLimits,
        string? writingSystemId,
        string? limitParserPath,
        bool includeWordRows,
        bool followScopeCollect,
        string scratchRoot)
    {
        var clock = TimingLanes.Current.Clock;
        var started = clock.GetTimestamp();
        using var slotLabel = PanGlossSlotWait.BeginUnlessLabelled("assess", project.FullFwDataPath);

        var limit = BudgetDurationForTests.Value ?? TimeSpan.FromSeconds(budgetSeconds);
        using var budget = new PausableBudget(limit, clock.GetElapsedTime(started));
        using var slotWaitBudget = PanGlossSlotWait.ObserveAdmissionWaits(budget.ObserveAdmissionWait);
        using var forcedBudget = BudgetStopForTests.Value?.Register(budget.Cancel);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        var callerToken = cancellationToken;
        cancellationToken = linked.Token;
        var done = 0;
        var total = request.Selection!.Words.Count;
        var secondPassLeft = -1;
        var originalProgress = onProgress;
        onProgress = progress =>
        {
            if (progress.Stage == AssessmentStage.Parsing && Volatile.Read(ref secondPassLeft) < 0)
            {
                Interlocked.Exchange(ref done, progress.Completed);
                if (progress.Total is { } count) Interlocked.Exchange(ref total, count);
            }
            originalProgress?.Invoke(progress);
        };

        Refusal Stop()
        {
            if (callerToken.IsCancellationRequested || !budget.IsCancellationRequested)
                return Cancelled(request.ProjectPath);
            var left = Volatile.Read(ref secondPassLeft);
            var completed = left < 0 ? Volatile.Read(ref done) : Math.Max(0, Volatile.Read(ref total) - left);
            var unfinished = Math.Max(0, Volatile.Read(ref total) - completed);
            var message = $"Parsing stopped at the time limit: {completed} words done, {unfinished} not done. No Assessment was saved.";
            return new Refusal(RefusalCodes.AssessmentStoppedByBudget, FailureReason.StoppedByBudget, message,
                new Dictionary<string, string>
                {
                    ["wordsDone"] = completed.ToString(CultureInfo.InvariantCulture),
                    ["wordsNotDone"] = unfinished.ToString(CultureInfo.InvariantCulture),
                });
        }

        var projectCopyDir = Path.Combine(scratchRoot, "project");
        var readStagingRoot = Path.Combine(scratchRoot, ".tmp-read");
        onProgress?.Invoke(new AssessmentProgress(
            AssessmentStage.Capturing, 0, null, "Reading a private scratch copy of the saved project..."));
        SavedProjectFilesCopy copy;
        try
        {
            copy = new SavedProjectFileCopier()
                .CopyAsync(project.FullFwDataPath, projectCopyDir, cancellationToken)
                .GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(Stop());
        }
        catch (SavedProjectChangedException exception)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                "baseline.source-incomplete", FailureReason.InvalidArgument, exception.Message,
                new Dictionary<string, string> { ["projectPath"] = request.ProjectPath }));
        }
        catch (ProjectWritingSystemsUnavailableException exception)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(
                ProjectStoreCommand.WritingSystemRefusal(exception.ForProject(project.FullFwDataPath), project.FullFwDataPath));
        }

        BaselineCaptureResponse baseline;
        SelectionComposition composition;
        WordPopulation population;
        AssessmentScope.Words scope;
        IReadOnlyList<string> parsedWords;
        WordBudgetSelection? budgetSelection;
        IReadOnlyList<string> notParsedWords;
        bool isLimitedRun;
        SelectionProjection fullProjection;
        SelectionDescriptor fullDescriptor;
        IReadOnlyList<AssessmentKind> collected;
        LowercasePass casing;
        string? noSecondPass = null;
        var budgetSeed = request.Seed ?? 0;
        int selectedWords;

        using (var preParseReader = BaselineReadCache.OpenFinished(copy.FwDataPath, readStagingRoot))
        {
            var cache = preParseReader.Cache;
            string projectIdentity;
            string semanticDigest;
            string bundleDigest;
            try
            {
                projectIdentity = cache.LangProject.Guid.ToString("D");
                semanticDigest = BaselineSemanticDigest.Compute(cache, cancellationToken);
                bundleDigest = BaselineCapturePublisher.DigestCapturedFiles(copy.FwDataPath, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return CommandOutcome<AssessCommandResponse>.Refused(Stop());
            }

            var capturedUtc = DateTimeOffset.UtcNow.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            var token = new BaselineToken(projectIdentity, semanticDigest,
                BaselineSemanticDigest.ProjectionVersion, capturedUtc, bundleDigest);
            var held = File.Exists(project.FullFwDataPath + ".lock");
            baseline = new BaselineCaptureResponse(token, project.FullFwDataPath, copy.SourceLastWriteUtc, held,
                ReusedExistingBytes: false);

            onProgress?.Invoke(new AssessmentProgress(
                AssessmentStage.SelectingWords, 0, null, "Composing the Selection..."));
            var tokenJson = JsonSerializer.Serialize(token, MotifJson.CreateOptions());
            var composed = SelectionComposer.Compose(cache, request.Selection, new NoStoreAssessmentRepository(),
                tokenJson, wordsAsSpelled: false);
            if (!composed.Succeeded)
                return CommandOutcome<AssessCommandResponse>.Refused(composed.Refusal!);
            composition = composed.Value!;
            fullProjection = composition.Projection;
            fullDescriptor = composition.Descriptor;
            selectedWords = composition.Selection.Words.Count;
            population = WordPopulation.ForAssess(null, selectedWords, composition.Projection.Provenance,
                composition.Descriptor.ExcludedTextIds);

            var collectPlan = AssessPlanner.ResolveCollect(
                request.Collect, configured.Collect, assessor.SupportedKinds.ToArray(), followScopeCollect);
            if (collectPlan.Collect is null)
            {
                var details = collectPlan.RefusalKind is { } kind
                    ? new Dictionary<string, string> { ["kind"] = kind }
                    : null;
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    collectPlan.RefusalCode!, FailureReason.Refused, collectPlan.RefusalMessage!, details));
            }
            collected = collectPlan.Collect;

            var limitPlan = AssessPlanner.PlanLimits(new AssessLimitInput(
                frozenLimits, request.PerWordLimitMs, request.PerWordParserWorkLimit,
                request.Selection.PerWordParserWorkLimit, null, configured.PerWordParserWorkLimit,
                ParserWorkLimitEstimator.TypicalMachineRate, HasBaseline: false, collected, limitParserPath,
                PanGlossAssessor.AssessorName, []));
            if (frozenLimits is null)
            {
                noSecondPass = ParseRunLimits.NoSecondPassReason(limitPlan.Limits,
                    projectConfiguration.SecondPassWorkLimit, limitPlan.ExplicitTime);
                limitPlan = limitPlan with
                {
                    Limits = ParseRunLimits.WithSecondPass(limitPlan.Limits, ParserWorkLimitEstimator.TypicalMachineRate,
                        projectConfiguration.SecondPassWorkLimit, limitPlan.ExplicitTime),
                };
            }
            var limits = limitPlan.Limits;
            casing = LowercasePass.ForCache(cache, writingSystemId, copy.FwDataPath);
            scope = new AssessmentScope.Words(composition.Selection.Words, collected,
                limits.PerWordLimit, limits.PerWordParserWorkLimit)
            {
                Casing = casing,
                SecondPass = limits.SecondPass,
            };
            parsedWords = scope.ParsedWords;

            Dictionary<string, IReadOnlyList<string>>? wordFormsByWord = null;
            if (!maxWords.IsAll)
            {
                foreach (var word in composition.Selection.Words)
                {
                    if (casing.LowercaseOf(word) is not { } lower) continue;
                    wordFormsByWord ??= new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
                    wordFormsByWord[word] = [word, lower];
                }
            }

            var budgetInput = new AssessBudgetInput();
            if (!maxWords.IsAll)
            {
                var rawExplicit = CollectRawExplicitWords(composition, projectConfiguration, project, namedSelections: null);
                IReadOnlyDictionary<string, long>? wordFrequencies = null;
                if (composition.Selection.Words.Count > maxWords.Count!.Value)
                {
                    var freqTextIds = composition.Descriptor.TextIds.Count > 0
                        ? composition.Descriptor.TextIds
                        : composition.Descriptor.AllWordforms
                            ? CountedTexts.All(cache).Select(t => t.Guid).ToArray()
                            : [];
                    if (freqTextIds.Count > 0)
                        wordFrequencies = TextOccurrenceReader.Read(cache, freqTextIds)
                            .OccurrencesByWord
                            .ToDictionary(pair => pair.Key, pair => (long)pair.Value, StringComparer.Ordinal);
                }
                budgetInput = new AssessBudgetInput(ExplicitWords: rawExplicit, Frequencies: wordFrequencies);
            }

            var budgetPlan = AssessPlanner.PlanBudget(
                composition.Selection.Words, maxWords, budgetSeed, budgetInput,
                partialReuse: null, wordFormsByWord, isRepair: false, hasReplacementId: false);
            if (budgetPlan.RefusalCode is not null)
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    budgetPlan.RefusalCode, FailureReason.InvalidArgument, budgetPlan.RefusalMessage!));

            budgetSelection = budgetPlan.Selection;
            notParsedWords = budgetPlan.NotParsedWords;
            isLimitedRun = budgetPlan.IsLimited;
            if (isLimitedRun)
            {
                composition = NarrowComposition(composition, budgetPlan.ActiveWords);
                scope = new AssessmentScope.Words(budgetPlan.ActiveWords, collected, limits.PerWordLimit,
                    limits.PerWordParserWorkLimit)
                {
                    Casing = casing,
                    SecondPass = limits.SecondPass,
                };
                parsedWords = scope.ParsedWords;
            }
        }

        IReadOnlyList<ProducedAssessment> produced;
        try
        {
            var latestWordProgress = new TrialWordProgress(0, parsedWords.Count, null);
            onProgress?.Invoke(new AssessmentProgress(
                AssessmentStage.Parsing, 0, parsedWords.Count, "Parsing the Selection...")
            { PerWordLimitMs = scope.PerWordLimit is { } wordLimit ? (int)wordLimit.TotalMilliseconds : null });
            using var batchBudgetWait = budget.CreateWaitScope();
            void ObserveBatchWait(bool waiting)
            {
                batchBudgetWait.Observe(waiting);
                if (onProgress is null) return;
                var wordProgress = latestWordProgress;
                onProgress(new AssessmentProgress(AssessmentStage.Parsing,
                    wordProgress.Completed, wordProgress.Total,
                    waiting ? "Waiting for parser capacity." : "Parser capacity wait ended.")
                {
                    CurrentWord = wordProgress.CurrentWord,
                    PerWordLimitMs = scope.PerWordLimit is { } wordLimit ? (int)wordLimit.TotalMilliseconds : null,
                    StoppedWords = wordProgress.StoppedWords,
                    SlowestWord = wordProgress.SlowestWord,
                });
            }
            var paceWarning = new ParseBudgetPaceWarning(
                limit, clock, budget.ActiveElapsed,
                retryCommand: "motif assess --no-store --max-seconds",
                excludedWait: () => budget.WaitElapsed);
            using var admissions = PanGlossSlotWait.CollectForWords(selectedWords);
            produced = assessor.ProduceAsync(scope, projectCopyDir, wordProgress =>
            {
                latestWordProgress = wordProgress;
                if (wordProgress.SecondPass)
                    Volatile.Write(ref secondPassLeft, wordProgress.Total - wordProgress.Completed);
                else
                    paceWarning.ObserveAndNotice(wordProgress.Completed, wordProgress.Total);
                onProgress?.Invoke(new AssessmentProgress(AssessmentStage.Parsing,
                    wordProgress.Completed, wordProgress.Total,
                    wordProgress.SecondPass
                        ? $"Second pass {wordProgress.Completed} of {wordProgress.Total} words"
                        : wordProgress.CurrentWord is { } word ? $"Parsing {word}" : "Reading word results...")
                {
                    CurrentWord = wordProgress.CurrentWord,
                    PerWordLimitMs = wordProgress.SecondPass ? wordProgress.PerWordLimitMs
                        : scope.PerWordLimit is { } wordLimit ? (int)wordLimit.TotalMilliseconds : null,
                    PerWordParserWorkLimit = wordProgress.PerWordParserWorkLimit,
                    StoppedWords = wordProgress.StoppedWords,
                    SlowestWord = wordProgress.SlowestWord,
                });
            }, ObserveBatchWait, cancellationToken).GetAwaiter().GetResult();
            admissions?.TellOverlap();
        }
        catch (OperationCanceledException)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(Stop());
        }
        catch (AssessorUnavailableException ex) when (ex.SlotsBusyDetail is not null)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(
                SlotsBusyRefusal.From(ex.SlotsBusyDetail, request.ProjectPath));
        }
        catch (AssessorUnavailableException ex)
        {
            var refusal = ex.MemoryKill is { } memoryKill
                ? ParserMemoryRefusal.From(request.ProjectPath, memoryKill)
                : ex.ParserRefusal is { } failure
                    ? ParserExecutionRefusal.From(RefusalCodes.AssessParserUnavailable, request.ProjectPath, failure)
                    : ParserUnavailable(request.ProjectPath, ex.Message, ex.ExecutableMissing);
            return CommandOutcome<AssessCommandResponse>.Refused(refusal);
        }
        catch (AssessorRefusalException ex)
        {
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessUnsupportedKind, FailureReason.Refused, ex.Message,
                new Dictionary<string, string> { ["kind"] = ex.Kind.ToString() }));
        }

        if (produced is null)
            return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessMeasurementsIncomplete, FailureReason.StoreInconsistent,
                "The Assessor returned no measurement collection."));

        var artifactLeases = produced.Select(item => item.ArtifactLease).OfType<AssessmentArtifactLease>().Distinct().ToArray();
        try
        {
            var expectedKinds = (scope.Collect.Count == 0 ? assessor.SupportedKinds.ToArray() : scope.Collect).ToArray();
            if (produced.Count != expectedKinds.Length ||
                produced.Select(item => item.Kind).Distinct().Count() != produced.Count ||
                expectedKinds.Except(produced.Select(item => item.Kind)).Any() ||
                produced.Select(item => item.Kind).Except(expectedKinds).Any())
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    RefusalCodes.AssessMeasurementsIncomplete, FailureReason.StoreInconsistent,
                    "The Assessor did not return exactly one measurement for every required kind."));
            if (cancellationToken.IsCancellationRequested)
                return CommandOutcome<AssessCommandResponse>.Refused(Stop());

            var scopeJson = ScopeCodec.Write(
                new StoredScope.Trial(ScopeQuery, scope.WordForms, scope.Collect, scope.PerWordLimit, scope.PerWordParserWorkLimit));
            var scopeDigest = AssessmentMaterial.Digest(scopeJson);
            var baselineTokenJson = JsonSerializer.Serialize(baseline.Token, MotifJson.CreateOptions());
            var savedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

            var pendingRecords = new List<NewAssessmentRecord>(produced.Count);
            AssessmentRaw? sharedRaw = null;
            IReadOnlyList<AssessedWord>? sharedRows = null;
            foreach (var item in produced)
            {
                IReadOnlyList<AssessedWord> itemRows;
                if (ReferenceEquals(item.Raw, sharedRaw))
                {
                    itemRows = sharedRows!;
                }
                else
                {
                    itemRows = AssessmentMaterial.From(item.Raw);
                    if (sharedRaw is null) { sharedRaw = item.Raw; sharedRows = itemRows; }
                }
                var record = AssessmentMaterial.ToWordRecord(item, assessmentId: CanonicalId.Mint("assessment/").Value,
                    proposalId: null, proposalIntentDigest: null, assessor.Name, scopeJson, scopeDigest, baselineTokenJson,
                    new AssessmentSubject.Words(composition.Selection, TokeniserName, TokeniserVersion), itemRows) with
                {
                    SavedUtc = savedUtc,
                };
                pendingRecords.Add(record);
            }
            produced = null!;
            sharedRaw = null;
            sharedRows = null;

            var invocations = pendingRecords.Select(record => record.RequireWordMaterial().Invocation).Distinct().ToArray();
            var invocationCandidates = invocations.OfType<BatchInvocationEvidence>().Distinct().ToArray();
            var invocation = invocationCandidates.Length == 1 ? invocationCandidates[0] : null;
            if (invocations.Any(item => item is null) || invocationCandidates.Length != 1 || invocation is null ||
                pendingRecords.Any(record => record.GrammarSourceSha256 != invocation.SourceBytesSha256))
                return CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                    RefusalCodes.AssessInvocationInconsistent, FailureReason.Refused,
                    "The collected Assessments do not share one non-null invocation evidence record " +
                    "and its source-byte digest."));

            var parseWordCount = (pendingRecords
                .FirstOrDefault(record => record.Kind == AssessmentKind.Coverage.ToStoredKind())
                ?? pendingRecords.FirstOrDefault())?.Words.Count ?? 0;
            var finalizing = new FinalizingProgress(onProgress, parseWordCount);
            finalizing.Report(0);
            var grammarWarnings = invocation.GrammarWarningLines is { Count: > 0 } warningLines ? warningLines : null;
            AssessmentWordResult[] words;
            string completionSummary;
            string correctnessStatus;

            using (var postBaselineReader = BaselineReadCache.OpenFinished(copy.FwDataPath, readStagingRoot))
            {
                var namingCache = postBaselineReader.Cache;
                var projectName = Path.GetFileNameWithoutExtension(project.FullFwDataPath);
                var judgments = WordJudgments.Read(namingCache, project, baseline.Token, parsedWords,
                    composition.Descriptor.TextIds, includeWordRows);
                var (wordContext, navigation, storedContext) = (judgments.Context, judgments.Navigation, judgments.Stored);
                try
                {
                    var enrichedBySource = new Dictionary<IReadOnlyList<AssessedWord>, IReadOnlyList<AssessedWord>>(ReferenceEqualityComparer.Instance);
                    for (var recordIndex = 0; recordIndex < pendingRecords.Count; recordIndex++)
                    {
                        var record = pendingRecords[recordIndex];
                        var sourceRows = record.RequireWordMaterial().Rows;
                        if (!enrichedBySource.TryGetValue(sourceRows, out var updatedRows))
                        {
                            var built = new AssessedWord[sourceRows.Count];
                            for (var i = 0; i < sourceRows.Count; i++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var word = sourceRows[i];
                                finalizing.FirstPassWordDone();
                                if (!includeWordRows) finalizing.SecondPassWordDone();
                                built[i] = judgments.Judge(word) with
                                {
                                    OccurrenceCount = wordContext.HasTextSelection
                                        ? wordContext.OccurrencesByWord.GetValueOrDefault(word.Word) : null,
                                };
                            }
                            updatedRows = built;
                            enrichedBySource[sourceRows] = updatedRows;
                        }
                        pendingRecords[recordIndex] = record with
                        {
                            Material = record.RequireWordMaterial() with { Rows = updatedRows },
                        };
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                }

                var coverageRecord = pendingRecords.FirstOrDefault(record => record.Kind == AssessmentKind.Coverage.ToStoredKind())
                    ?? pendingRecords.FirstOrDefault();
                var coverageWords = coverageRecord?.Words ?? [];
                if (includeWordRows)
                {
                    words = coverageWords.Select(AssessmentWordRows.FromRecorded).ToArray();
                    completionSummary = AssessmentWordRows.CompletionSummary(words);
                    if (words.Length > 0)
                    {
                        var closedCategories = ParserReadingReader.ClosedCategories(namingCache);
                        try
                        {
                            for (var i = 0; i < words.Length; i++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var word = words[i];
                                finalizing.SecondPassWordDone();
                                var readings = word.Morphology is null ? null
                                    : ParserReadingReader.Read(namingCache, projectName, word.Morphology, navigation.LinkFor, closedCategories);
                                var storedAnalyses = storedContext!.Analyses[word.Word];
                                var row = word with
                                {
                                    Readings = readings,
                                    TryWordLink = storedContext.WordLinks.GetValueOrDefault(word.Word),
                                    HasNoWordform = !storedContext.PresentWords.Contains(word.Word),
                                    WordWritingSystem = storedContext.WordWritingSystems.GetValueOrDefault(word.Word),
                                    ScriptSpelling = storedContext.ScriptSpellings.GetValueOrDefault(word.Word),
                                    ExpectedAnalysis = AssessmentWordRows.ExpectedAnalysis(storedAnalyses),
                                    StoredAnalyses = storedAnalyses,
                                    StoredAnalysesAvailable = true,
                                };
                                words[i] = row with { FixFirst = AssessmentWordRows.FixFirst(row), Comparison = CompareSemantics.Compare(row) };
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            return CommandOutcome<AssessCommandResponse>.Refused(Stop());
                        }
                    }
                    correctnessStatus = FormatCorrectnessStatus(words.Any(word => word.Correctness is not null),
                        words.Sum(word => word.Correctness?.Matched ?? 0),
                        words.Sum(word => word.Correctness?.Expected ?? 0),
                        words.Count(word => word.Correctness?.Status == "covered"),
                        words.Count(word => word.Correctness?.Status == "unmatched"),
                        words.Count(word => word.Correctness?.Unavailable.Count > 0 || word.Morphology?.InvalidShape == true),
                        words.Count(word => word.Correctness?.Expected == 0));
                }
                else
                {
                    words = Array.Empty<AssessmentWordResult>();
                    (completionSummary, correctnessStatus) = SummarizeRecordedWords(coverageWords);
                }
            }

            var notParsedRows = notParsedWords.Count == 0 ? Array.Empty<AssessmentWordResult>() : notParsedWords
                .Select(word => new AssessmentWordResult(
                    word, SIL.Motif.Contract.Query.Readings.ReadingStates.NotParsed,
                    IsIncomplete: false, "Not parsed (max-words limit)", null))
                .ToArray();
            var allWords = notParsedRows.Length == 0 ? words : [.. words, .. notParsedRows];
            if (notParsedRows.Length > 0)
            {
                completionSummary = includeWordRows
                    ? AssessmentWordRows.CompletionSummary(allWords)
                    : $"{SummarizeRecordedWords(pendingRecords.FirstOrDefault(record => record.Kind == AssessmentKind.Coverage.ToStoredKind())?.Words ?? []).CompletionSummary} {notParsedRows.Length} not parsed.";
                completionSummary += $" Limited run (max-words {maxWords.ToArgument()}; seed {budgetSeed}); nothing saved (--no-store).";
            }
            if (noSecondPass is not null)
                completionSummary = $"{completionSummary} {noSecondPass}".TrimStart();

            var response = new AssessCommandResponse(baseline,
                isLimitedRun ? fullProjection : composition.Projection,
                [],
                completionSummary + Environment.NewLine)
            {
                Words = allWords,
                PerWordTimeLimitMs = scope.PerWordLimit is { } timeLimit ? (long)timeLimit.TotalMilliseconds : null,
                PerWordParserWorkLimit = scope.PerWordParserWorkLimit,
                SecondPass = ReportSecondPass(scope.SecondPass, pendingRecords.Select(record =>
                    record.RequireWordMaterial().Invocation).FirstOrDefault()),
                SecondPassTime = BatchInvocationEvidence.SecondPassOf(
                    pendingRecords.Select(record => record.RequireWordMaterial().Invocation)),
                NoSecondPassReason = noSecondPass,
                CompletionSummary = completionSummary,
                GrammarWarnings = grammarWarnings,
                CorrectnessStatus = correctnessStatus,
                Measurements = [],
                InvocationId = string.Empty,
                SelectionDescriptor = isLimitedRun ? fullDescriptor : composition.Descriptor,
                Population = population,
                ParseLimit = budgetSelection?.ToReport(saved: false),
                NoStore = true,
            };
            onProgress?.Invoke(new AssessmentProgress(
                AssessmentStage.Complete, 0, 0, completionSummary));
            return cancellationToken.IsCancellationRequested
                ? CommandOutcome<AssessCommandResponse>.Refused(Stop())
                : CommandOutcome<AssessCommandResponse>.Success(response);
        }
        finally
        {
            foreach (var lease in artifactLeases) lease.Dispose();
        }
    }

    private static void TryDeleteScratch(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class EphemeralAssessorPaths(string runsRoot) : IAssessorCachePathResolver
    {
        public string? SharedArtifactDirectory => null;

        public string? ParseResumeDirectory => null;

        public string DirectoryFor(string invocationId)
        {
            if (string.IsNullOrWhiteSpace(invocationId) ||
                invocationId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
                throw new ArgumentException("An invocation id must be a safe ASCII letter, digit, hyphen or underscore segment.",
                    nameof(invocationId));
            Directory.CreateDirectory(runsRoot);
            return Path.Combine(runsRoot, invocationId);
        }

        public void ReleaseUnretainedSource(string sourceSha256) { }

        public void DiscardRunMarker(string directory) { }

        public void RecordSharedSourceOwner(string key) { }
    }

    private sealed class NoStoreAssessmentRepository : IAssessmentRepository
    {
        private static NotSupportedException NoStore() =>
            new("No Motif store is opened under --no-store.");

        public void Record(NewAssessmentRecord assessment) => throw NoStore();
        public void RecordBatch(IReadOnlyList<NewAssessmentRecord> assessments) => throw NoStore();
        public void RecordBatchForClaim(IReadOnlyList<NewAssessmentRecord> assessments, string jobId,
            string claimToken, string completionJson) => throw NoStore();
        public AssessmentRecord Get(string assessmentId) => throw NoStore();
        public IReadOnlyList<AssessmentRecord> ListByProposal(CanonicalId proposalId) => throw NoStore();
        public IReadOnlyList<AssessmentRecord> ListByProposalAndDigest(CanonicalId proposalId, string intentDigest) => throw NoStore();
        public IReadOnlyList<AssessmentRecord> ListByKind(string kind) => throw NoStore();
        public IReadOnlyList<AssessmentRecord> ListBaselineAssessments(string kind) => throw NoStore();
        public AssessmentRecord? FindLatestBaselineAssessment(string kind, string baselineToken,
            string selectionSha256, IReadOnlyList<string> selectionWords) => throw NoStore();
        public IReadOnlyList<AssessmentRecord> ReadBaselineAssessmentWords(string kind, string baselineToken,
            IReadOnlyList<string>? assessmentIds, IReadOnlyCollection<string> wordForms) => throw NoStore();
        public void PromoteToCurrent(string assessmentId) => throw NoStore();
        public AssessmentRecord? GetCurrent() => throw NoStore();
        public void DeleteByProposal(CanonicalId proposalId, string? exceptAssessmentId) => throw NoStore();
    }
}
