using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Review;
using SIL.Motif.Host.Texts;
using SIL.LCModel.Core.WritingSystems;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsimony.SameShapes;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using ReviewWordRow = SIL.Motif.Contract.Review.WordRow;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Identifies the retained Trial evidence from which to publish a report.</summary>
/// <param name="JobId">The finished Trial job.</param>
/// <param name="ExpectedLosses">Lines declared now as intended losses, each a word or a word, TAB and analysis id; null when none.</param>
/// <param name="ExpectedGoldDoubled">Lines of word, TAB and reason declared now as intended second readings; null when none.</param>
/// <param name="ExpectedCapped">Words declared now as expected to stop on a parser budget; null when none.</param>
/// <param name="DeclaredBy">The identity making these declarations; needed when there are any.</param>
/// <param name="ExpectedOpen">Lines of word, TAB and reason declared now as words meant to stay without a reading; null when none.</param>
/// <param name="ExpectedWork">The reason declared now for parser work above the limit; null when none.</param>
/// <param name="ExpectedLostReadings">Lines of word-or-cause and reason declared now for lost readings; null when none.</param>
/// <param name="ExpectedSplitListed">The reason declared now for new second readings that split a listed word; null when none.</param>
/// <remarks>Each kind given replaces that kind on the newest report; the queued Trial's declarations always stand.</remarks>
public sealed record ReviewPublishRequest(string JobId, IReadOnlyList<string>? ExpectedLosses = null,
    IReadOnlyList<string>? ExpectedGoldDoubled = null, IReadOnlyList<string>? ExpectedCapped = null, string? DeclaredBy = null,
    IReadOnlyList<string>? ExpectedOpen = null, string? ExpectedWork = null,
    IReadOnlyList<string>? ExpectedLostReadings = null, string? ExpectedSplitListed = null);

/// <summary>Produces a frozen report from the exact input and evidence retained by one Trial.</summary>
public sealed class TrialReviewPublisher(MotifDatabase database)
{
    /// <summary>Runs between building a report and storing it, so a test can publish in that window.</summary>
    internal static readonly AsyncLocal<Action?> BeforeStoringForTests = new();

    private const string Algorithm = "review-v13";

    /// <summary>Lets a test publish as an earlier counting rule did.</summary>
    internal static readonly AsyncLocal<string?> AlgorithmForTests = new();

    /// <summary>When true, disables the fast declaration-only refresh path so parity tests can compare against a full publish.</summary>
    internal static readonly AsyncLocal<bool> DisableFastRefreshForTests = new();
    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Where the publication's time is recorded, when a caller states it.</summary>
    internal TrialPhaseLog? Phases { get; init; }

    /// <summary>The caller's own loads of the project, used in place of new ones.</summary>
    internal SharedProjectReads? Reads { get; init; }

    /// <summary>The Trial's candidate (after) project file when still live on disk, used for after-side diagnostics.</summary>
    internal string? CandidateFile { get; init; }

    /// <summary>Classifies the retained observations and atomically publishes their summary and detail.</summary>
    public Task<ReviewReportId> PublishAsync(ReviewPublishRequest request, CancellationToken ct = default) =>
        PublishAsync(request, ledger: null, ct);

    /// <summary>Classifies the given or retained observations and atomically publishes their summary and detail.</summary>
    public async Task<ReviewReportId> PublishAsync(ReviewPublishRequest request, TrialReviewLedger? ledger, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Another publication of this Trial while this one is being built means combining again from that one.
        for (var attempt = 1; ; attempt++)
        {
            try { return await BuildAndStoreAsync(request, ledger, ct).ConfigureAwait(false); }
            catch (ReviewReportMovedException) when (attempt < MaxAttempts)
            {
                // With nothing of its own to declare, this publication adds nothing to the one that was stored first.
                if (StoredBeside(request) is { } stored) return stored;
            }
        }
    }

    private const int MaxAttempts = 3;

    // Running words per requested form in the Trial's Baseline; null when unavailable.
    private (IReadOnlyDictionary<string, long>? Uses, string? DefaultWritingSystem) UsesByWord(string projectKey,
        string baselineSemanticDigest, IReadOnlySet<string> neededFormD)
    {
        try
        {
            if (new BaselineRepository(_database).GetCurrentEvidence(projectKey) is not { } evidence ||
                evidence.Baseline.Token.SemanticSnapshotDigest != baselineSemanticDigest || evidence.Summary.Texts.Count == 0)
                return default;
            return (evidence.Summary.TokensForWords(neededFormD), evidence.Summary.WritingSystems
                .FirstOrDefault(item => item.IsDefault && item.Kind == WritingSystemKind.Vernacular)?.Id);
        }
        // A missing count is said to be missing; it never stops a report.
        catch (Exception exception) when (exception is BaselineSummaryMissingException or System.Text.Json.JsonException) { return default; }
    }

    // The words each hold asks a person about.
    private static IEnumerable<(TrialHoldKind, IReadOnlyList<string>)> QuestionWords(ReportView report,
        IReadOnlyList<string> stopped)
    {
        foreach (var hold in report.Gate?.Holds ?? [])
        {
            var words = hold.Kind switch
            {
                TrialHoldKind.LostGoldReadings => report.Losses?.LostGoldReadings?.Where(group => group.Reason is null)
                    .SelectMany(group => group.Words).ToArray(),
                TrialHoldKind.LostWords => report.Gate!.UnexpectedLosses,
                TrialHoldKind.HeldWords => report.HeldWords,
                TrialHoldKind.DoubledWords => report.DoubledWords,
                TrialHoldKind.SplitListedWords => report.SplitListedWords,
                TrialHoldKind.OpenWords => report.OpenWords,
                TrialHoldKind.StoppedWords => stopped,
                _ => null,
            };
            if (words is { Count: > 0 }) yield return (hold.Kind, words);
        }
    }

    // The report another publication stored under the current counting rule, for a request that declares nothing.
    private ReviewReportId? StoredBeside(ReviewPublishRequest request)
    {
        if (request.ExpectedLosses is { Count: > 0 } || request.ExpectedGoldDoubled is { Count: > 0 } ||
            request.ExpectedCapped is { Count: > 0 } || request.ExpectedOpen is { Count: > 0 } ||
            request.ExpectedWork is not null || request.ExpectedSplitListed is not null)
            return null;
        var reports = new ReviewReportRepository(_database);
        if (reports.ReadLatestForTrial(request.JobId) is not { } latest) return null;
        var id = new ReviewReportId(latest.ReportId);
        return reports.ReadPins(id)?.AlgorithmVersion == (AlgorithmForTests.Value ?? Algorithm) ? id : null;
    }

    private async Task<ReviewReportId> BuildAndStoreAsync(ReviewPublishRequest request, TrialReviewLedger? ledger, CancellationToken ct,
        bool allowFastRefresh = true)
    {
        using var readingBuildsScope = ReadingSignature.TrackBuilds(out var readingBuilds);
        var reportWork = new ReviewReportWork();
        var previousWork = ReviewReportRepository.Work.Value;
        ReviewReportRepository.Work.Value = reportWork;
        try
        {
            return await BuildAndStoreCoreAsync(request, ledger, ct, allowFastRefresh, reportWork, readingBuilds).ConfigureAwait(false);
        }
        finally
        {
            ReviewReportRepository.Work.Value = previousWork;
            if (previousWork is not null)
            {
                previousWork.Rows += reportWork.Rows;
                previousWork.Statements += reportWork.Statements;
                previousWork.CasesRead += reportWork.CasesRead;
            }
        }
    }

    private async Task<ReviewReportId> BuildAndStoreCoreAsync(ReviewPublishRequest request, TrialReviewLedger? ledger, CancellationToken ct,
        bool allowFastRefresh, ReviewReportWork reportWork, System.Runtime.CompilerServices.StrongBox<long> readingBuilds)
    {
        var mark = System.Diagnostics.Stopwatch.GetTimestamp();
        void Timed(string phase)
        {
            Phases?.Add(phase, TrialPhaseLog.Since(mark));
            mark = System.Diagnostics.Stopwatch.GetTimestamp();
        }
        var job = new JobRepository(_database).Get(request.JobId) ?? throw new KeyNotFoundException("The Trial was not found.");
        if (!JobStateMachine.IsTerminal(job.Status)) throw new InvalidOperationException("The Trial has not finished.");
        var input = TrialJobInput.Parse(job.InputJson);
        var reference = input.ReviewInputs ?? throw new InvalidOperationException("The Trial did not capture review inputs.");
        var artifact = ReviewInputArtifacts.Read(_database, reference);
        var inputs = artifact.Inputs;
        var baseline = artifact.Baseline ?? throw new InvalidDataException("The Trial did not retain its Baseline identity.");
        var proposal = input.Load(_database).Proposal.Validate();
        if (inputs.ProjectKey != job.ProjectKey || inputs.ProposalId != proposal.ProposalId.Value)
            throw new InvalidDataException("The captured review scope does not match its Trial.");
        if (ledger is not null && (ledger.JobId != job.JobId || ledger.Inputs != reference))
            throw new InvalidDataException("The Trial review ledger does not match its job.");
        var reports = new ReviewReportRepository(_database);
        var combinedFrom = reports.ReadLatestForTrial(job.JobId)?.ReportId;
        var algorithm = AlgorithmForTests.Value ?? Algorithm;
        var afterAssessmentIds = AfterAssessments(job.ResultJson).Distinct(StringComparer.Ordinal).ToArray();
        var isDeltaIndexed = afterAssessmentIds.Length > 0;
        var priorManifest = ledger is null && combinedFrom is not null
            ? reports.ReadManifest(new ReviewReportId(combinedFrom)) : null;
        var priorMeta = priorManifest is { DetailAvailable: true, Provenance: not null }
            ? reports.ReadStoredCaseKeys(new ReviewReportId(combinedFrom!)) : default;
        var fastRefresh = allowFastRefresh
            && !DisableFastRefreshForTests.Value
            && ledger is null
            && combinedFrom is not null
            && priorManifest is { DetailAvailable: true, Provenance: not null }
            && priorMeta.IsDeltaIndexed
            && priorMeta.DetailAvailable
            && isDeltaIndexed
            && priorManifest.Summary.Pins.AlgorithmVersion == algorithm
            && priorManifest.Summary.Pins.TrialJobId == job.JobId
            && priorManifest.Summary.Pins.EvidenceManifestDigest == inputs.EvidenceManifestDigest
            && priorManifest.Summary.OpenWords is not null
            && priorManifest.Summary.Losses?.PartialLosses is not null
            && input.ReviewBeforeStopCode is null
            && input.ReviewBeforePartial is null
            && (artifact.BaselineFile is null || !File.Exists(artifact.BaselineFile))
            && !(inputs.DeclaredGate is not null &&
                 priorManifest.Summary.Gate?.Reason?.Contains("rejects every word", StringComparison.Ordinal) == true);
        var later = LaterDeclarations.Combine(priorManifest?.Summary.LaterDeclarations ?? (combinedFrom is not null
                ? reports.ReadManifest(new ReviewReportId(combinedFrom))?.Summary.LaterDeclarations ?? [] : []),
            input, request, inputs.Cases.Select(item => item.Word));
        var cappedWords = LaterDeclarations.Words((input.ExpectedCapped ?? [])
            .Concat(LaterDeclarations.Lines(later, TrialDeclarationKinds.ExpectedCapped)));
        var laterGoldWords = LaterDeclarations.Words(LaterDeclarations.Lines(later, TrialDeclarationKinds.GoldDoubled));
        var (openLines, openError) = CompetingParse.ParseWaivers(
            [.. input.ExpectedOpen ?? [], .. LaterDeclarations.Lines(later, TrialDeclarationKinds.Open)], "--expect-open");
        if (openError is not null) throw new TrialGoldDoubledWaiversUnreadableException("The Trial's open words are unreadable: " + openError);
        var declaredOpen = openLines.ToDictionary(item => item.Word, item => item.Reason, StringComparer.Ordinal);
        var unread = new SortedSet<string>(StringComparer.Ordinal);
        var unjudgedOpen = new SortedSet<string>(StringComparer.Ordinal);
        var openButRead = new SortedSet<string>(StringComparer.Ordinal);
        var completion = string.IsNullOrWhiteSpace(job.ResultJson) ? null : TrialJobHandler.TryParseCompletionReview(job.ResultJson);
        var beforeAssessmentIds = (input.BaselineAssessmentIds ?? []).Concat(input.ReviewBaselines?.SelectMany(part => part.AssessmentIds) ?? [])
            .Distinct(StringComparer.Ordinal).ToArray();
        var repository = new AssessmentRepository(_database);
        var assessments = repository;
        var (_, partitionsBefore) = TrialReviewEvidence.ResolvePartitions(input.ReviewBaselines,
            static p => p.WritingSystemId, static p => (IReadOnlyList<string>)p.AssessmentIds, beforeAssessmentIds);
        var (_, partitionsAfter) = TrialReviewEvidence.ResolvePartitions(completion?.ReviewAfter,
            static p => p.WritingSystemId, static p => (IReadOnlyList<string>)p.AssessmentIds, afterAssessmentIds);
        var parsimony = TrialReviewParsimony.Read(job);
        var excuses = new PatternExcuses(_database, job.ProjectKey, Reads);
        // Later lines excuse a word only when the evidence shows a planned removal.
        var (startLosses, startNamed) = AfterTrialLossDeclaration.AtStart(input.ExpectedLosses);
        // Only what the Trial was queued with names a lost lowercase form by the other spelling.
        var startKeys = startLosses.Concat(startNamed.Select(item => item.Word)).Select(word => word.Normalize(System.Text.NormalizationForm.FormC)).ToHashSet(StringComparer.Ordinal);
        var declaredAfter = AfterTrialLossDeclaration.Parse(LaterDeclarations.Lines(later, TrialDeclarationKinds.Loss));
        var retirement = new TrialRetirementEvidence(
            startLosses.Concat(startNamed.Concat(declaredAfter).Select(item => item.Word)));
        var partialLosses = new TrialPartialLossCounter();
        var requiredIncomplete = false;
        var unmeasuredCases = false;
        var provingSets = new HashSet<string>(StringComparer.Ordinal);
        var changedWords = new List<string>();
        var canaryWords = input.CanaryList is { } canaryList
            ? JobWordLists.Read(_database, canaryList).Select(word => word.Normalize(System.Text.NormalizationForm.FormD))
                .ToHashSet(StringComparer.Ordinal)
            : [];
        var changedCanary = new SortedSet<string>(StringComparer.Ordinal);
        var uncomparableCanary = new SortedSet<string>(StringComparer.Ordinal);
        var auditInput = input.Affected?.Audit;
        var checkAudit = auditInput is not null && (auditInput.NoScreenReason is null || auditInput.SetSize < auditInput.UniverseWords);
        var auditSetWords = checkAudit && input.AuditSetList is { } auditList
            ? JobWordLists.Read(_database, auditList)
                .Select(word => SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word.Trim()))
                .ToHashSet(StringComparer.Ordinal)
            : [];
        var auditUniverseWords = checkAudit
            ? (input.WordList is { } universeList ? JobWordLists.Read(_database, universeList) : input.Words)
                ?.Select(word => SIL.Motif.Contract.Dispositions.WordTypeKey.Of(word.Trim()))
                .ToHashSet(StringComparer.Ordinal)
            : null;
        var missedAuditWords = new SortedSet<string>(StringComparer.Ordinal);
        var required = inputs.DeclaredGate?.WordSets.Select(set => set.Id).ToHashSet(StringComparer.Ordinal);
        var explicitWords = new HashSet<string>(
            cappedWords.Concat(laterGoldWords).Concat(declaredOpen.Keys)
                .Concat((input.ExpectedGain ?? []).Select(line => line.Split('\t', 2)[0].Trim()))
                .Concat(startLosses)
                .Concat(startNamed.Concat(declaredAfter).Select(item => item.Word)),
            LaterDeclarations.SameWord);
        var explicitCaseKeys = new List<string>();
        // The classifier drops these assertions, so only the inputs say that the case has them.
        var unmatchableAssertionKeys = inputs.Cases
            .Where(item => item.Assertions.Count > 0 && string.IsNullOrWhiteSpace(item.WritingSystemId))
            .Select(item => item.CaseKey).ToHashSet(StringComparer.Ordinal);

        IReadOnlyList<ReviewPlannedCase> casesToProcess;
        Dictionary<string, TrialReviewObservation> before;
        Dictionary<string, TrialReviewObservation> after;
        ReviewSummaryAccumulator? accumulator = null;
        EntryMergeMap merges;
        DeclaredRetargets? retargets;
        bool hasWarnings = false;
        IReadOnlyList<ReviewSectionItem>? warningRows = null;
        Dictionary<(string? WritingSystemId, string Word), (ParserWorkSum.Side? Before, ParserWorkSum.Side? After)>? workPairs = null;
        ParserWorkChange? work = null;
        var negativeSets = new HashSet<string>(StringComparer.Ordinal);
        ReviewPlannedCase[]? subsetList = null;
        if (fastRefresh)
        {
            var subset = inputs.Cases.Where(item =>
                priorMeta.CaseKeys.Contains(item.CaseKey) ||
                explicitWords.Contains(item.Word) ||
                unmatchableAssertionKeys.Contains(item.CaseKey)).ToList();
            if (inputs.DeclaredGate is { WordSets.Count: > 0 } declaredGate)
            {
                // Include one non-subset case per declared set so unchanged sets still prove themselves without a full scan.
                var subsetKeysSoFar = subset.Select(item => item.CaseKey).ToHashSet(StringComparer.Ordinal);
                foreach (var pin in declaredGate.WordSets)
                {
                    var probe = inputs.Cases.FirstOrDefault(item =>
                        !subsetKeysSoFar.Contains(item.CaseKey) &&
                        item.Memberships.Any(m => m.SetId == pin.Id));
                    if (probe is not null && subsetKeysSoFar.Add(probe.CaseKey))
                        subset.Add(probe);
                }
            }
            subsetList = subset.ToArray();
        }
        if (fastRefresh)
        {
            casesToProcess = subsetList!;
            var subsetKeys = subsetList!.Select(item => item.CaseKey).ToHashSet(StringComparer.Ordinal);
            var beforeParts = (input.ReviewBaselines ?? []).Select(p => (p.WritingSystemId, (IReadOnlyList<string>?)p.CaseKeys, (IReadOnlyList<string>)p.AssessmentIds));
            var afterParts = (completion?.ReviewAfter ?? []).Select(p => (p.WritingSystemId, (IReadOnlyList<string>?)p.CaseKeys, (IReadOnlyList<string>)p.AssessmentIds));
            before = LoadSubsetObservations(repository, inputs, subsetKeys, beforeParts);
            after = LoadSubsetObservations(repository, inputs, subsetKeys, afterParts);
            merges = EntryMergeMap.From(completion?.ReviewEntryMerges ?? priorManifest!.Provenance?.EntryMerges ?? []);
            retargets = ProposalRetargets.ReadBaseline(artifact.BaselineFile, proposal);
            foreach (var openWord in priorManifest!.Summary.OpenWords!) unread.Add(openWord);
            foreach (var waivedLine in priorManifest.Summary.OpenWaivedWords ?? [])
            {
                var tab = waivedLine.IndexOf('\t');
                unread.Add(tab >= 0 ? waivedLine[..tab] : waivedLine);
            }
        }
        else
        {
            ledger ??= TrialReviewEvidence.BuildFromStore(_database, job.JobId) ?? throw new InvalidDataException("The Trial evidence is missing.");
            before = Index(ledger.Before);
            after = Index(ledger.After);
            retargets = ProposalRetargets.ReadBaseline(artifact.BaselineFile, proposal);
            merges = EntryMergeMap.From((string.IsNullOrWhiteSpace(job.ResultJson) ? null
                : completion?.ReviewEntryMerges) ?? ledger.EntryMerges ?? []);
            accumulator = new ReviewSummaryAccumulator(inputs.Sets, inputs.Cases);
            hasWarnings = ledger.BeforeWarnings is not null && ledger.AfterWarnings is not null;
            var warningDelta = hasWarnings ? ReviewFindingComparison.Compare(new ReviewFindingInputs(
                ledger.BeforeWarnings!.Select(ReviewDiagnosticIdentity.FromGrammarWarning).ToArray(),
                ledger.AfterWarnings!.Select(ReviewDiagnosticIdentity.FromGrammarWarning).ToArray(), null, null)) : null;
            if (warningDelta is not null || parsimony is not null)
                accumulator.SetFindings(new ReviewFindingDelta(warningDelta?.AddedWarnings ?? [], warningDelta?.RemovedWarnings ?? [],
                    parsimony?.Findings.Measures ?? [],
                    (warningDelta?.Limitations.Where(code => code != "parsimony-unavailable") ?? ["warnings-unavailable"])
                        .Concat(parsimony?.Findings.Limitations.Where(code => code != "parsimony-unavailable") ?? ["parsimony-unavailable"])
                        .Distinct(StringComparer.Ordinal).ToArray()));
            workPairs = ParserWorkSum.Pair(repository, partitionsBefore, partitionsAfter,
                inputs.Cases.Select(item => (item.WritingSystemId, item.Word)));
            work = ParserWorkSum.Of(workPairs.Select(pair => (pair.Key.Word, pair.Value.Before, pair.Value.After)));
            accumulator.SetWork(work);
            casesToProcess = inputs.Cases;
            warningRows = hasWarnings ? WarningRows(ledger.BeforeWarnings!, ledger.AfterWarnings!) : null;
        }
        var identity = new ReviewWordIdentity(inputs.Cases.Select(item => (item.Word, item.WritingSystemId)));
        var overlappingLosses = new HashSet<(string Word, string Reading)>();
        var named = new TrialGateEvidence(cappedWords,
            (input.ExpectedGain ?? []).Select(line => line.Split('\t', 2)[0].Trim()))
        { Merges = merges };
        var beforeLower = repository.ReadLowercaseMappingsByPartition(partitionsBefore);
        var afterLower = repository.ReadLowercaseMappingsByPartition(partitionsAfter);

        // A contradicted stored row is no measurement, so a gate word has no Before side.
        var takenOver = TakenOverOf(job.ResultJson);
        var wrongWords = (takenOver?.WrongBaselineWords ?? []).ToHashSet(StringComparer.Ordinal);
        // A word is judged by every form parsed for it, so a wrong row under any of them leaves it unmeasured.
        bool JudgedByAWrongRow(string caseKey, string? writingSystem, string word) =>
            wrongWords.Contains(word) ||
            artifact.BeforeExpansionForms?.TryGetValue(caseKey, out var expansion) == true && wrongWords.Contains(expansion) ||
            beforeLower.TryGetValue((writingSystem, word), out var lowerBefore) && lowerBefore.Any(wrongWords.Contains) ||
            afterLower.TryGetValue((writingSystem, word), out var lowerAfter) && lowerAfter.Any(wrongWords.Contains);
        var unmeasuredBefore = casesToProcess.Where(item =>
            JudgedByAWrongRow(item.CaseKey, item.WritingSystemId, item.Word) &&
            (explicitWords.Contains(item.Word) || item.Assertions.Count > 0 || item.Memberships.Any(member =>
                member.Role is "regression" or "negative" || required?.Contains(member.SetId) == true))).ToArray();
        foreach (var item in unmeasuredBefore) before.Remove(item.CaseKey);

        var extraFormsNeeded = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var item in casesToProcess)
        {
            var wsKey = item.WritingSystemId ?? "";
            void Need(string f)
            {
                if (!extraFormsNeeded.TryGetValue(wsKey, out var set)) extraFormsNeeded[wsKey] = set = new(StringComparer.Ordinal);
                set.Add(f);
            }
            if (artifact.BeforeExpansionForms?.TryGetValue(item.CaseKey, out var bf) == true) Need(bf);
            if (beforeLower.TryGetValue((item.WritingSystemId, item.Word), out var bl))
                foreach (var f in bl) Need(f);
            if (afterLower.TryGetValue((item.WritingSystemId, item.Word), out var al))
                foreach (var f in al) Need(f);
        }
        var extraBeforeWords = new Dictionary<(string? WritingSystemId, string Word), SIL.Motif.Host.Parser.AssessedWord>();
        var extraAfterWords = new Dictionary<(string? WritingSystemId, string Word), SIL.Motif.Host.Parser.AssessedWord>();
        TrialReviewEvidence.LoadPartitionWords(repository, partitionsBefore, ws => extraFormsNeeded.GetValueOrDefault(ws ?? ""), extraBeforeWords);
        TrialReviewEvidence.LoadPartitionWords(repository, partitionsAfter, ws => extraFormsNeeded.GetValueOrDefault(ws ?? ""), extraAfterWords);

        Timed(TrialPhaseNames.Load);

        HashSet<string> LowercaseForms(string caseKey, string? writingSystem, string word)
        {
            var oldRow = before.GetValueOrDefault(caseKey);
            var newRow = after.GetValueOrDefault(caseKey);
            var forms = new HashSet<string>(StringComparer.Ordinal);
            if (artifact.BeforeExpansionForms?.TryGetValue(caseKey, out var planned) == true) forms.Add(planned);
            forms.UnionWith(beforeLower.GetValueOrDefault((writingSystem, word)) ?? []);
            forms.UnionWith(afterLower.GetValueOrDefault((writingSystem, word)) ?? []);
            forms.UnionWith((oldRow?.ExpandedForms ?? []).Concat(newRow?.ExpandedForms ?? []).Select(form => form.Word));
            forms.Remove(word);
            return forms;
        }
        TrialReviewEvidence.LowercaseTwin[] Twins(string caseKey, string? writingSystem, string word)
        {
            var oldRow = before.GetValueOrDefault(caseKey);
            var newRow = after.GetValueOrDefault(caseKey);
            return LowercaseForms(caseKey, writingSystem, word).Select(form => TrialReviewEvidence.LowercaseTwin.Of(form,
                TrialReviewEvidence.Best(extraBeforeWords.GetValueOrDefault((writingSystem, form)), oldRow, form),
                TrialReviewEvidence.Best(extraAfterWords.GetValueOrDefault((writingSystem, form)), newRow, form))).ToArray();
        }
        TrialReviewObservation?[] Lowercased(ReviewCaseDelta item,
            Dictionary<(string? WritingSystemId, string Word), AssessedWord> extra,
            IReadOnlyDictionary<string, TrialReviewObservation> observations)
        {
            var forms = LowercaseForms(item.CaseKey, item.WritingSystemId, item.Word).Order(StringComparer.Ordinal).ToArray();
            // A lowercase form the word has and no run parsed says nothing.
            if (forms.Length == 0 && HasLowercaseForm(item.WritingSystemId, item.Word)) return [null];
            var own = observations.GetValueOrDefault(item.CaseKey);
            return forms.Select(form => TrialReviewEvidence.Best(extra.GetValueOrDefault((item.WritingSystemId, form)), own,
                form) is { } found ? new TrialReviewObservation(item.CaseKey, form, found.Outcome, found.Morphology) : null)
                .ToArray();
        }
        // A word that parses through its lowercase form has that form's readings to lose.
        (IReadOnlyList<ReadingRow>? Before, IReadOnlyList<ReadingRow>? After, bool Unmeasured,
            TrialReviewObservation? Stop) BothSides(ReviewCaseDelta item) =>
            LostReadingSides.Both(item.Assertions,
                before.GetValueOrDefault(item.CaseKey), Lowercased(item, extraBeforeWords, before),
                after.GetValueOrDefault(item.CaseKey), Lowercased(item, extraAfterWords, after));
        (IReadOnlyList<ReadingRow>?, IReadOnlyList<ReadingRow>?)? LostSides(ReviewCaseDelta item)
        {
            if (!WordTrialVerdict.MeantToParse(item)) return null;
            var sides = BothSides(item);
            return (sides.Before, sides.After);
        }
        // And that form's stop (or completed parse when rejected as written) to take over (#2619).
        ReviewCaseDelta WithStops(ReviewCaseDelta item)
        {
            var isNegativeOnly = ReviewCaseClassifier.IsNegativeOnly(item);
            var meantToParse = WordTrialVerdict.MeantToParse(item);
            var retargeted = Retargeted(retargets, merges, item.Assertions);
            ReviewCaseSideFacts Of(ReviewCaseSideFacts side, TrialReviewObservation? own,
                IReadOnlyList<TrialReviewObservation?> lowercase,
                IReadOnlyDictionary<string, ApprovedMorphology>? sideRetargeted)
            {
                if (meantToParse && LostReadingSides.StopOf(own, lowercase) is { } stopped)
                    return side with
                    {
                        Completion = stopped.Completion, Parsed = null, StopReasons = stopped.StopReasons,
                        Outcome = stopped.Outcome,
                        StopDetails = ReviewCaseClassifier.InvalidDetails(stopped.Morphology, stopped.Outcome),
                    };
                if (!isNegativeOnly && Rejected(own))
                {
                    var chosen = lowercase.FirstOrDefault(form => form?.Judged is { Analyses.Count: > 0 } && form.Completion == Completion.Complete)
                        ?? lowercase.FirstOrDefault(form => form is not null && form.Completion == Completion.Complete && !Rejected(form));
                    if (chosen?.Judged is not null)
                    {
                        var observed = ReviewCaseClassifier.Observe(chosen.Judged, chosen.Word);
                        return ReviewCaseClassifier.SideFacts(chosen.Judged, chosen.Outcome, observed,
                            item.Assertions, false, sideRetargeted);
                    }
                }
                return side;
            }
            var nextBefore = Of(item.Before, before.GetValueOrDefault(item.CaseKey), Lowercased(item, extraBeforeWords, before), null);
            var nextAfter = Of(item.After, after.GetValueOrDefault(item.CaseKey), Lowercased(item, extraAfterWords, after), retargeted);
            // A reading only the lowercase form had is not measured when that form's parse cannot say.
            if (meantToParse && BothSides(item) is { Unmeasured: true } open)
                nextAfter = nextAfter with
                {
                    Completion = open.Stop is { Completion: not Completion.Complete } stop ? stop.Completion : Completion.Unavailable,
                    Parsed = null, StopReasons = open.Stop?.StopReasons ?? [], Outcome = open.Stop?.Outcome,
                    StopDetails = open.Stop is { } shown
                        ? ReviewCaseClassifier.InvalidDetails(shown.Morphology, shown.Outcome) : null,
                };
            if (ReferenceEquals(nextBefore, item.Before) && ReferenceEquals(nextAfter, item.After)) return item;
            var limitations = item.Limitations;
            if (nextBefore.Completion == Completion.Complete || nextAfter.Completion == Completion.Complete)
                limitations = limitations.Where(limit =>
                    !(limit == "before-incomplete" && nextBefore.Completion == Completion.Complete) &&
                    !(limit == "after-incomplete" && nextAfter.Completion == Completion.Complete)).ToArray();
            return item with { Before = nextBefore, After = nextAfter, Limitations = limitations };
        }
        // A word's lowercase twin counts like the word itself.
        ReviewCaseDelta WithTwins(ReviewCaseDelta item)
        {
            if (!item.Memberships.Any(member => member.Role == "negative")) return item;
            var twins = Twins(item.CaseKey, item.WritingSystemId, item.Word);
            var negativeOnly = ReviewCaseClassifier.IsNegativeOnly(item);
            var beforeAny = item.Before.Parsed == true || twins.Any(twin => twin.ParsedBefore);
            var afterAny = item.After.Parsed == true || twins.Any(twin => twin.ParsedAfter);
            var afterMeasured = item.After.Parsed is not null && twins.All(twin => twin.AfterMeasured);
            // A never-form any spelling already parsed gains nothing when another spelling starts to.
            if (beforeAny)
            {
                if (!afterAny && afterMeasured)
                {
                    if (!negativeOnly)
                        return item with
                        {
                            NewlyAcceptedNegative = false,
                            NewlyRejectedNegative = false,
                            Flags = item.Flags.Where(flag => flag != ReviewFlagId.KnownNonwordsNowAccepted).ToArray(),
                        };
                    return item with
                    {
                        NewNoParse = false,
                        NewlyAcceptedNegative = false,
                        NewlyRejectedNegative = true,
                        Flags = item.Flags.Where(flag => flag is not (ReviewFlagId.KnownNonwordsNowAccepted or ReviewFlagId.NewWordFailures)).ToArray(),
                    };
                }
                if (afterAny)
                    return item with
                    {
                        NewlyAcceptedNegative = false,
                        NewlyRejectedNegative = false,
                        Flags = item.Flags.Where(flag => flag != ReviewFlagId.KnownNonwordsNowAccepted).ToArray(),
                        Limitations = [.. item.Limitations, ReviewCaseClassifier.LowercaseAcceptedBefore],
                    };
                return item with
                {
                    NewlyAcceptedNegative = false,
                    NewlyRejectedNegative = false,
                    Flags = item.Flags.Where(flag => flag != ReviewFlagId.KnownNonwordsNowAccepted).ToArray(),
                    Limitations = [.. item.Limitations, ReviewCaseClassifier.LowercaseUnmeasured],
                };
            }
            if (twins.Any(twin => twin.Accepted))
                return item with { NewlyAcceptedNegative = true,
                    Flags = item.Flags.Append(ReviewFlagId.KnownNonwordsNowAccepted).Distinct().ToArray() };
            return twins.Any(twin => !twin.Measured)
                ? item with { Limitations = [.. item.Limitations, ReviewCaseClassifier.LowercaseUnmeasured] } : item;
        }
        var accepted = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var unmeasuredForms = new SortedSet<string>(StringComparer.Ordinal);
        var casings = new Dictionary<string, LowercasePass>(StringComparer.Ordinal);
        // The expansion's own rule, so a missing lowercase row is told apart from a word that has no lowercase form.
        bool HasLowercaseForm(string? writingSystem, string word)
        {
            // A tag that names no writing system still cases by the root rule.
            var id = writingSystem ?? string.Empty;
            if (!casings.TryGetValue(id, out var casing))
                casings[id] = casing = LowercasePass.ForTag(writingSystem);
            return casing.LowercaseOf(word) is not null;
        }
        var materialCases = new List<ReviewCaseDelta>();
        var materialEstimateBytes = 0L;
        var measuredCount = 0;
        HashSet<string>? nonDefaultWords = null;
        string? nonDefaultBuiltFor = null;
        var changes = new TrialChangeCounter(
            needed => UsesByWord(job.ProjectKey, baseline.SemanticSnapshotDigest, needed), merges,
            (wordFormC, defaultWs) =>
            {
                if (!string.Equals(nonDefaultBuiltFor, defaultWs, StringComparison.Ordinal))
                {
                    nonDefaultWords = new HashSet<string>(StringComparer.Ordinal);
                    nonDefaultBuiltFor = defaultWs;
                    for (var i = 0; i < casesToProcess.Count; i++)
                    {
                        var candidate = casesToProcess[i];
                        if (candidate.WritingSystemId is { Length: > 0 } ws && ws != defaultWs)
                            nonDefaultWords.Add(candidate.Word.IsNormalized(NormalizationForm.FormC)
                                ? candidate.Word : candidate.Word.Normalize(NormalizationForm.FormC));
                    }
                }
                return nonDefaultWords!.Contains(wordFormC);
            });
        var parsedBeforeCount = 0;
        var goldParsedBeforeCount = 0;
        var unsegObservations = new List<UnsegmentableWord>();
        var approvedRows = new List<(string Word, IReadOnlyList<ReviewAssertion> Assertions, ParseWordEvidence? Before, ParseWordEvidence? After)>();
        var newlyReadAfter = new List<(string Word, ParseWordEvidence After)>();
        var diagnosticWordsNeeded = new HashSet<string>(StringComparer.Ordinal);
        var neverFiredTracker = !fastRefresh ? NeverFiredAllomorphTracker.ForProposal(proposal.Operations) : null;
        foreach (var rawItem in Classify(casesToProcess, before, after, retargets, merges, skipUnchangedReadings: isDeltaIndexed).Select(item => WithStops(WithTwins(item))))
        {
            var item = rawItem;
            ct.ThrowIfCancellationRequested();
            accumulator?.Add(item);
            if (item.Changed == true) changedWords.Add(item.Word);
            if (checkAudit && item.Changed == true &&
                IsAuditUniverseCase(item, auditUniverseWords) &&
                !auditSetWords.Contains(SIL.Motif.Contract.Dispositions.WordTypeKey.Of(item.Word.Trim())))
                missedAuditWords.Add(item.Word.Trim().Normalize(NormalizationForm.FormC));
            // A canary word the Baseline could not parse is not held: a gain there is no hold on its own.
            if (item.Changed != false && item.Before.Parsed == true &&
                canaryWords.Contains(item.Word.Normalize(System.Text.NormalizationForm.FormD)))
                (item.Changed == true ? changedCanary : uncomparableCanary).Add(item.Word);
            var isExplicit = explicitWords.Contains(item.Word) || unmatchableAssertionKeys.Contains(item.CaseKey);
            if (isExplicit) explicitCaseKeys.Add(item.CaseKey);
            var isMaterial = isExplicit || ReviewReportRepository.IsMaterialCase(item, null);
            var beforeObs = before.GetValueOrDefault(item.CaseKey);
            var afterObs = after.GetValueOrDefault(item.CaseKey);
            var sameCompleteNonEmpty = isDeltaIndexed && item.Readings is null && SameCompleteNonEmptyObservations(beforeObs, afterObs);
            if (isMaterial && item.Readings is null && ReadingsCaptured(beforeObs) && ReadingsCaptured(afterObs) &&
                (beforeObs?.Morphology is not null || afterObs?.Morphology is not null))
            {
                item = item with
                {
                    Readings = Readings(item.Assertions, beforeObs, Side.Before)
                        .Concat(Readings(item.Assertions, afterObs, Side.After)).ToArray(),
                };
            }
            if (isMaterial)
            {
                var readingsCount = !isDeltaIndexed || ReviewReportRepository.ShouldPersistReadingEvents(item)
                    ? item.Readings?.Count ?? 0 : 0;
                materialEstimateBytes = checked(materialEstimateBytes + 3_500L +
                    (long)item.Memberships.Count * 1_600L +
                    (long)item.ReadingLosses.Count * 1_600L +
                    (long)item.Assertions.Count * 1_600L +
                    (long)(item.Sources?.Count ?? 0) * 1_600L +
                    (long)readingsCount * 1_600L);
            }
            if (item.Before.Completion == Completion.Complete && item.After.Completion == Completion.Complete) measuredCount++;
            if (item.Before.Parsed == true)
            {
                parsedBeforeCount++;
                if (item.Assertions.Any(a => a.Approved) ||
                    item.Memberships.Any(m => required is null ? m.Role == "regression" : required.Contains(m.SetId)))
                    goldParsedBeforeCount++;
            }
            var beforeRejected = Rejected(beforeObs);
            var retired = LostReadingSides.Evidence(beforeObs, Lowercased(item, extraBeforeWords, before),
                afterObs, Lowercased(item, extraAfterWords, after));
            var unsegmentedBefore = ReviewCaseClassifier.InventoryRejected(retired.Before, item.Word);
            var unsegmentedAfter = ReviewCaseClassifier.InventoryRejected(retired.After, item.Word);
            if (!fastRefresh)
            {
                neverFiredTracker?.Observe(item.After.Completion, unsegmentedAfter, retired.After);
                var invalidBefore = retired.Before is { InvalidShape: true, Screened: false };
                var invalidAfter = retired.After is { InvalidShape: true, Screened: false };
                if (invalidBefore || invalidAfter)
                {
                    var pos = invalidAfter ? retired.After?.UnsegmentableAt : retired.Before?.UnsegmentableAt;
                    unsegObservations.Add(new UnsegmentableWord(item.Word, pos, invalidBefore, invalidAfter));
                    diagnosticWordsNeeded.Add(item.Word.IsNormalized(NormalizationForm.FormD) ? item.Word : item.Word.Normalize(NormalizationForm.FormD));
                }
                if (item.Assertions.Any(a => a.Approved && !a.WholeWordNegative && a.Eligible && a.Morphology is not null))
                {
                    approvedRows.Add((item.Word, item.Assertions, retired.Before, retired.After));
                    diagnosticWordsNeeded.Add(item.Word.IsNormalized(NormalizationForm.FormD) ? item.Word : item.Word.Normalize(NormalizationForm.FormD));
                }
                if (item.Before.Parsed == false && item.After.Parsed == true && retired.After is { Analyses.Count: > 0 } afterEv)
                {
                    newlyReadAfter.Add((item.Word, afterEv));
                    diagnosticWordsNeeded.Add(item.Word.IsNormalized(NormalizationForm.FormD) ? item.Word : item.Word.Normalize(NormalizationForm.FormD));
                }
            }
            var compareRetired = !sameCompleteNonEmpty && !unsegmentedAfter &&
                item.After.Completion == Completion.Complete &&
                (unsegmentedBefore || item.Before.Completion == Completion.Complete);
            var retiredBeforeReadings = compareRetired
                ? ReviewCaseClassifier.Observe(retired.Before, item.Word).Readings : null;
            var retiredAfterReadings = compareRetired
                ? ReviewCaseClassifier.Observe(retired.After, item.Word).Readings : null;
            var compared = WordComparisonEngine.CompareCase(new WordComparisonInput(
                item,
                named.RulesFor(required),
                sameCompleteNonEmpty ? null : LostSides(item),
                () => excuses.For(item.Word, item.CaseKey, afterObs?.Morphology),
                BeforeRejected: beforeRejected,
                RetiredBefore: retiredBeforeReadings,
                RetiredAfter: retiredAfterReadings));
            named.AddVerdict(item, compared.Verdict);
            // A word meant to parse that has no reading in either spelling; a lost reading is judged as a loss.
            var meantToParse = WordTrialVerdict.MeantToParse(item);
            var declaredAsOpen = declaredOpen.ContainsKey(item.Word.Normalize(System.Text.NormalizationForm.FormC));
            if (meantToParse || declaredAsOpen)
            {
                var spellings = Twins(item.CaseKey, item.WritingSystemId, item.Word);
                if (item.After.Parsed == true || spellings.Any(twin => twin.Accepted || twin.ParsedBefore && !twin.Lost))
                {
                    if (declaredAsOpen) openButRead.Add(item.Word);
                }
                else if (meantToParse && item.Before.Parsed != true && !spellings.Any(twin => twin.ParsedBefore))
                {
                    // An unfinished parse on either side leaves the word unjudged; only a declared budget stop excuses it.
                    if (item.After.Parsed is null)
                    {
                        if (!named.ExpectsCapped(item)) unjudgedOpen.Add(item.Word);
                    }
                    else if (item.After.Parsed == false)
                    {
                        if (item.Before.Parsed == false) unread.Add(item.Word);
                        else unjudgedOpen.Add(item.Word);
                    }
                }
            }
            retirement.Add(item, retired.Before, retired.After);
            if (!sameCompleteNonEmpty && changes.Add(item, retired.Before, retired.After, compared) is { } lossKind)
                item = item with { LossKind = lossKind };
            if (!isDeltaIndexed || isMaterial) materialCases.Add(item);
            if (!sameCompleteNonEmpty) partialLosses.Add(item, retired.Before, retired.After, compared.PartialPairing);
            var afterRejected = Rejected(afterObs);
            var rejectedBoth = beforeRejected && afterRejected;
            var negative = item.Memberships.Any(member => member.Role == "negative");
            var negativeOnly = ReviewCaseClassifier.IsNegativeOnly(item);
            // A rejected after side hides a loss, except on a negative-only word where losing a reading is the goal.
            var measured = (item.Before.Completion == Completion.Complete || beforeRejected) &&
                (item.After.Completion == Completion.Complete || rejectedBoth || negativeOnly && afterRejected);
            var twins = beforeRejected || negative ? Twins(item.CaseKey, item.WritingSystemId, item.Word) : [];
            // Rejected as written, a word's parse is its twin's, so a twin that stopped parsing is a lost word.
            if (beforeRejected && !negativeOnly)
                foreach (var twin in twins.Where(twin => twin.Measured && twin.Lost))
                    named.AddLostForm(startKeys.Contains(item.Word.Normalize(System.Text.NormalizationForm.FormC)) &&
                        !startKeys.Contains(twin.Form.Normalize(System.Text.NormalizationForm.FormC)) ? item.Word : twin.Form);
            bool TwinMeasured(TrialReviewEvidence.LowercaseTwin twin) =>
                twin.Measured || negativeOnly && twin.BeforeMeasured && twin.AfterRejected;
            var formUnmeasured = twins.Any(twin => !TwinMeasured(twin)) ||
                beforeRejected && twins.Length == 0 && HasLowercaseForm(item.WritingSystemId, item.Word);
            unmeasuredCases |= !measured || formUnmeasured;
            if (required is not null)
            {
                var declared = item.Memberships.Where(member => required.Contains(member.SetId)).Select(member => member.SetId).ToArray();
                // A declared budget stop of the form a word is judged through excuses it here too.
                var excused = WordTrialVerdict.MeantToParse(item) && named.ExcusesIncomplete(item, beforeRejected);
                if (excused || !rejectedBoth || twins.Any(twin => TwinMeasured(twin) && !twin.RejectedBoth))
                    provingSets.UnionWith(declared);
                if (declared.Length > 0 && !measured && !named.ExcusesIncomplete(item, beforeRejected) &&
                    !compared.UnchangedCircumfixProjectionFailure)
                    requiredIncomplete = true;
                if (declared.Length > 0 && formUnmeasured && !excused) unmeasuredForms.Add(item.Word);
            }
            if (item.NewNoParse || item.NewApprovedLoss)
                foreach (var loss in item.ReadingLosses) overlappingLosses.Add((identity.Of(item.Word, item.WritingSystemId), loss.ReadingIdentity));
            if (item.NewlyAcceptedNegative)
            {
                foreach (var membership in item.Memberships.Where(membership => membership.Role == "negative"))
                {
                    negativeSets.Add(membership.SetId);
                    if (required?.Contains(membership.SetId) != true) continue;
                    if (!accepted.TryGetValue(membership.SetId, out var words))
                        accepted[membership.SetId] = words = new SortedSet<string>(StringComparer.Ordinal);
                    words.Add(item.Word);
                }
            }
        }
        var facts = accumulator?.Snapshot();
        if (fastRefresh && inputs.DeclaredGate is { WordSets.Count: > 0 } declaredGateCheck &&
            declaredGateCheck.WordSets.Any(pin => !provingSets.Contains(pin.Id)))
            return await BuildAndStoreCoreAsync(request, ledger, ct, allowFastRefresh: false, reportWork, readingBuilds).ConfigureAwait(false);
        // Each later declaration, with who made it and when, is part of what the report was built from.
        var declaredLines = declaredAfter.Select(item => item.Line).Order(StringComparer.Ordinal).ToArray();
        Timed(TrialPhaseNames.Classify);
        string digest;
        using (var hashing = new HashingCountingStream())
        {
            JsonSerializer.Serialize(hashing, new { input = reference.Sha256, job.JobId,
                job.InputJson, job.ResultJson, parsimony = parsimony?.ResultDigest, algorithm },
                MotifJson.CreateOptions());
            foreach (var item in later.OrderBy(item => item.Kind, StringComparer.Ordinal))
                hashing.Write(System.Text.Encoding.UTF8.GetBytes("\n" + item.Kind + ":" + item.DeclaredBy + "\t" + item.DeclaredUtc +
                    "\n" + string.Join('\n', item.Lines)));
            // A refresh under other patterns is another report.
            foreach (var excused in named.PatternExcused)
                hashing.Write(System.Text.Encoding.UTF8.GetBytes("\npattern:" + excused.PatternId + "\t" + excused.WordCount +
                    "\n" + string.Join('\n', excused.Words)));
            if (excuses.Unavailable)
                hashing.Write(System.Text.Encoding.UTF8.GetBytes("\n" + AmbiguityPatternRule.PatternsUnavailable));
            digest = "sha256:" + Convert.ToHexStringLower(hashing.GetHashAndReset());
        }
        Timed(TrialPhaseNames.Digest);
        ReportPins pins;
        ReviewSummary summary;
        List<Limitation> limitations;
        FlagEvidence[] evidence;
        MeaningLossSummary? meaningLosses;
        ApprovedAnalysisSummary? approvedMatches = null;
        UnsegmentableAuditSummary? unsegmentableAudit = null;
        Contract.Diagnostics.SurfaceEchoSummary? surfaceEchoes = null;
        NeverFiredAllomorphsSummary? neverFiredAllomorphs = null;
        if (fastRefresh)
        {
            pins = priorManifest!.Summary.Pins;
            summary = priorManifest.Summary.Summary;
            evidence = [.. priorManifest.Summary.FlagEvidence];
            meaningLosses = priorManifest.Summary.MeaningLosses;
            approvedMatches = priorManifest.Summary.ApprovedMatches;
            unsegmentableAudit = priorManifest.Summary.Unsegmentable;
            surfaceEchoes = priorManifest.Summary.ChangeFacts?.SurfaceEchoes;
            neverFiredAllomorphs = priorManifest.Summary.ChangeFacts?.NeverFiredAllomorphs;
            limitations = priorManifest.Summary.Limitations
                .Where(item => item.Code is not (AmbiguityPatternRule.PatternsUnavailable or TrialGateEvaluation.HoldIdentityUnavailable))
                .ToList();
            var undecided = named.HoldUndecidedWords;
            if (undecided.Count > 0)
                limitations.Add(new Limitation(TrialGateEvaluation.HoldIdentityUnavailable, ["wordforms"],
                    TrialGateEvaluation.IdentityUnavailableReason(undecided), undecided));
            if (excuses.Unavailable)
                limitations.Add(new Limitation(AmbiguityPatternRule.PatternsUnavailable, ["wordforms"],
                    "The Baseline's ambiguity patterns or the project's opinions could not be read, so every double stays held.", []));
            summary = summary with { Incomplete = summary.Incomplete with { EvidenceGapCount = limitations.Count } };
        }
        else
        {
            var checkpoints = new[]
            {
                Checkpoint(assessments, Side.Before, beforeAssessmentIds, input, inputs.ScopeDigest),
                Checkpoint(assessments, Side.After, afterAssessmentIds, input, inputs.ScopeDigest),
            };
            var dryRun = ReadDryRun(job.JobId, job.DryRunJson, IntentDigest.Compute(proposal));
            meaningLosses = dryRun.Found is { } foundForMeanings
                ? ComputeMeaningLosses(job.ProjectKey, baseline.SemanticSnapshotDigest, artifact.BaselineFile,
                    foundForMeanings.ExpectedEffects, repository, beforeAssessmentIds, inputs, before, after,
                    extraBeforeWords, extraAfterWords, beforeLower, afterLower, artifact.BeforeExpansionForms)
                : null;
            var isCandidateCache = CandidateFile is { } candidatePath && File.Exists(candidatePath);
            var diagCachePath = isCandidateCache ? CandidateFile : artifact.BaselineFile;
            if (diagnosticWordsNeeded.Count > 0 || neverFiredTracker is not null)
            {
                var (diagUses, _) = diagnosticWordsNeeded.Count > 0
                    ? UsesByWord(job.ProjectKey, baseline.SemanticSnapshotDigest, diagnosticWordsNeeded)
                    : ((IReadOnlyDictionary<string, long>?)null, (string?)null);
                if (diagCachePath is not null && File.Exists(diagCachePath))
                {
                    try
                    {
                        using var diagScope = BaselineReadScope.Open(diagCachePath);
                        if (approvedRows.Count > 0)
                        {
                            var resolver = SurfaceEchoSweep.BuildEntryResolver(diagScope.Cache);
                            var approvedAcc = new ApprovedAnalysisAccumulator(
                                resolver, AnalysisMorphologyMatcher.Matches, ApprovedAuthorityTotals.ReportMismatchesKept);
                            foreach (var row in approvedRows)
                                approvedAcc.Add(row.Word, row.Assertions, row.Before, row.After);
                            approvedMatches = approvedAcc.Build(diagUses);
                        }
                        if (unsegObservations.Count > 0)
                        {
                            unsegmentableAudit = UnsegmentableAudit.Summarize(
                                SurfaceEchoSweep.ReadPhCodeGraphemes(diagScope.Cache), unsegObservations, diagUses);
                        }
                        if (newlyReadAfter.Count > 0)
                        {
                            var guidLookup = SurfaceEchoSweep.BuildGuidToEntryInfoLookup(diagScope.Cache);
                            var parsedByEntry = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                            var readingUses = new List<Contract.Diagnostics.SurfaceEchoReadingUse>(newlyReadAfter.Count);
                            foreach (var (word, ev) in newlyReadAfter)
                            {
                                var entryIds = SurfaceEchoSweep.EntryIdsOf(ev, guidLookup, out var stemEntryIds);
                                foreach (var eid in stemEntryIds)
                                {
                                    if (!parsedByEntry.TryGetValue(eid, out var set))
                                        parsedByEntry[eid] = set = new HashSet<string>(StringComparer.Ordinal);
                                    set.Add(word);
                                }
                                readingUses.Add(new Contract.Diagnostics.SurfaceEchoReadingUse(
                                    word, entryIds, SurfaceEchoSweep.LookupUses(diagUses, word), IsNewlyRead: true));
                            }
                            var (entries, senses) = SurfaceEchoSweep.ReadFacts(diagScope.Cache,
                                parsedByEntry.ToDictionary(p => p.Key, p => p.Value.ToList(), StringComparer.Ordinal));
                            var echoIndex = Contract.Diagnostics.SurfaceEchoDetector.BuildIndex(entries, senses);
                            surfaceEchoes = Contract.Diagnostics.SurfaceEchoDetector.Summarize(
                                echoIndex, readingUses, totalRunningWords: null, readingsAvailable: true, newlyReadOnly: true);
                        }
                        neverFiredAllomorphs = neverFiredTracker?.Build(diagScope.Cache, isCandidateCache);
                    }
                    catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        if (unsegObservations.Count > 0)
                            unsegmentableAudit = UnsegmentableAudit.Summarize([], unsegObservations, diagUses);
                        neverFiredAllomorphs = neverFiredTracker?.Build(cache: null);
                    }
                }
                else
                {
                    if (unsegObservations.Count > 0)
                        unsegmentableAudit = UnsegmentableAudit.Summarize([], unsegObservations, diagUses);
                    neverFiredAllomorphs = neverFiredTracker?.Build(cache: null);
                }
            }
            pins = new ReportPins(inputs.ProjectKey, inputs.ProposalId, null, IntentDigest.Compute(proposal), input.ReviewRevision,
                (input.Prerequisites ?? []).Select(item => new PrerequisitePin(item.ProposalId, item.IntentDigest)).ToArray(),
                job.JobId, baseline, new CandidatePin(job.JobId, ledger!.CandidateFileDigest, null), dryRun.Found?.Pin, checkpoints, inputs.Sets.Count,
                Digest(inputs.Sets), Digest(inputs.Cases.Select(item => item.Assertions)), new WarningCheckPins(null, null),
                parsimony?.Pins ?? [], inputs.EvidenceManifestDigest, algorithm);
            var parseCost = ParseCostBuilder.Build(work!, workPairs!,
                ParserWorkSum.WorkCap(repository, partitionsBefore), ParserWorkSum.WorkCap(repository, partitionsAfter));
            var parseReuse = input.ReviewBeforeReuse is not null || completion?.ReviewAfterReuse is not null
                ? new ParseReuseSummary(input.ReviewBeforeReuse, completion?.ReviewAfterReuse)
                : priorManifest?.Summary.Summary.ParseReuse;
            summary = BuildSummary(facts!, inputs, ledger, overlappingLosses.Count, negativeSets.Order(StringComparer.Ordinal).ToArray(), hasWarnings, warningRows)
                with { Gains = BuildGains(facts!, inputs, proposal.Operations, unmeasuredCases), SameShapes = BuildSameShapes(inputs, proposal.Operations), GdrSync = ClaimsTouched(ledger, changedWords, proposal.ProposalId.Value), ShadowedAlternates = ledger.ShadowedAlternates,
                    ParseCost = parseCost.PairedWords == 0 && parseCost.Rows.Count == 0 ? null : parseCost,
                    ParseReuse = parseReuse };
            if (dryRun.Found is { } found)
                summary = summary with
                {
                    Effects = new EffectsSummary(found.Count, true),
                    WordsInNoText = InNoTextLine(found.WordsInNoText),
                };
            limitations = facts!.Limitations.Select(code => new Limitation(code,
                code == "negative-context-unavailable" ? ["negative-controls"] :
                code == "expectation-identity-unavailable" ? ["wordforms", "controls"] :
                code == ReviewCaseClassifier.ReadingIdentityUnavailable ? ["wordforms"] :
                code == ReviewCaseClassifier.NegativePositiveConflict ? ["wordforms", "negative-controls"] : [],
                code == ReviewCaseClassifier.NegativePositiveConflict
                    ? "A word belongs to both a negative set and a positive or approved expectation; if it stops parsing, it is held as a loss instead of counted as a rejected negative."
                    : code,
                code == ReviewCaseClassifier.NegativePositiveConflict ? facts.NegativePositiveConflictWords : [])).ToList();
            // An undecided hold is not waivable; the limitation names its words and what clears it.
            var undecided = named.HoldUndecidedWords;
            if (undecided.Count > 0)
                limitations.Add(new Limitation(TrialGateEvaluation.HoldIdentityUnavailable, ["wordforms"],
                    TrialGateEvaluation.IdentityUnavailableReason(undecided), undecided));
            if (excuses.Unavailable)
                limitations.Add(new Limitation(AmbiguityPatternRule.PatternsUnavailable, ["wordforms"],
                    "The Baseline's ambiguity patterns or the project's opinions could not be read, so every double stays held.", []));
            foreach (var code in facts.Findings?.Limitations.Where(code => code is not ("warnings-unavailable" or "parsimony-unavailable")) ?? [])
                limitations.Add(new Limitation(code, ["warnings", "parsimony"], code, []));
            if (inputs.OmittedSetIds.Count > 0)
                limitations.Add(new Limitation("sets-omitted", ["evidence"], "Some configured review sets were omitted.", inputs.OmittedSetIds));
            if (work!.WordsCompared == 0)
                limitations.Add(new Limitation("work-unavailable", ["wordforms"],
                    "No word was searched to the end both before and after, so parser work was not measured and nothing holds on it.", []));
            if (!hasWarnings)
                limitations.Add(new Limitation("warnings-unavailable", ["warnings"], "Paired warning evidence is unavailable.", []));
            if (parsimony is null)
                limitations.Add(new Limitation("parsimony-unavailable", ["parsimony"], "Paired Parsimony evidence is unavailable.", []));
            if (dryRun.Found is not null)
                limitations.Add(new Limitation("effects-detail-unavailable", ["effects"], "The Dry Run effect rows are not retained in this report.", []));
            if (takenOver is { Warning: { } wrongRows, WrongBaselineWords: { } wrongRowWords })
                limitations.Add(new Limitation(TrialGateEvaluation.BaselineRowsDisagree, ["wordforms"], wrongRows, wrongRowWords));
            if (dryRun.Error is { } dryRunError)
                limitations.Add(new Limitation("dry-run-unreadable", ["effects"], dryRunError, []));
            summary = summary with { Incomplete = summary.Incomplete with { EvidenceGapCount = limitations.Count } };
            evidence = Enum.GetValues<ReviewFlagId>().Select(id => new FlagEvidence(id,
                id == ReviewFlagId.NewWarningsOrParsimony && parsimony is null && !hasWarnings ||
                    id == ReviewFlagId.ParserWorkIncrease && work.WordsCompared == 0 ? EvidenceState.Unavailable :
                id == ReviewFlagId.ParserWorkIncrease && work.LeftOut.Total > 0 ? EvidenceState.Partial :
                id == ReviewFlagId.KnownNonwordsNowAccepted && !inputs.Sets.Any(set => set.Role == "negative") ? EvidenceState.NotConfigured :
                id == ReviewFlagId.NewWarningsOrParsimony && (parsimony is null || !hasWarnings ||
                    (facts.Findings?.Limitations.Count ?? 0) > 0) ? EvidenceState.Partial :
                id == ReviewFlagId.KnownNonwordsNowAccepted &&
                    (facts.Limitations.Contains("negative-context-unavailable") || facts.Negatives.UnknownWords > 0) ||
                id is ReviewFlagId.NewWordFailures or ReviewFlagId.ConfirmedReadingsLost &&
                    facts.Limitations.Contains("expectation-identity-unavailable") ? EvidenceState.Partial :
                facts.IncompleteCases > 0 && id != ReviewFlagId.ParserWorkIncrease ? EvidenceState.Partial : EvidenceState.Complete,
                id == ReviewFlagId.KnownNonwordsNowAccepted && facts.Limitations.Contains("negative-context-unavailable")
                    ? ["negative-context-unavailable"] :
                id is ReviewFlagId.NewWordFailures or ReviewFlagId.ConfirmedReadingsLost &&
                    facts.Limitations.Contains("expectation-identity-unavailable") ? ["expectation-identity-unavailable"] : [],
                id switch { ReviewFlagId.NewWordFailures => facts.NewWordFailureWords,
                    ReviewFlagId.ConfirmedReadingsLost => facts.UniqueReadingLosses,
                    ReviewFlagId.KnownNonwordsNowAccepted => facts.NewlyAcceptedNegativeWords,
                    ReviewFlagId.ParserWorkIncrease => facts.Flags.Contains(ReviewFlagId.ParserWorkIncrease) ? 1 : 0,
                    ReviewFlagId.NewWarningsOrParsimony => (facts.Findings?.AddedWarnings.Count ?? 0) +
                        (facts.Findings?.Measures.Sum(measure => measure.Limitation is null ? measure.Added.Count : 0) ?? 0), _ => 0 })).ToArray();
        }
        var (parsedWaivers, waiverError) = CompetingParse.ParseWaivers(
            [.. input.ExpectedGoldDoubled ?? [], .. LaterDeclarations.Lines(later, TrialDeclarationKinds.GoldDoubled)]);
        if (waiverError is not null) throw new TrialGoldDoubledWaiversUnreadableException("The Trial's gold-doubled waivers are unreadable: " + waiverError);
        var goldWaivers = parsedWaivers
            .ToDictionary(item => item.Word, item => item.Reason, StringComparer.Ordinal);
        var attestation = retirement.Attestation(digest);
        var judged = AfterTrialLossDeclaration.Judge(
            [.. startNamed, .. declaredAfter], retirement.Rows, retirement);
        var excusedAfter = judged.Excused;
        // Read apart, so a later reason for a cause named at the start is no conflict.
        var (declaredCauses, causeError) = LostReadingCauses.Parse(input.ExpectedLostReadings);
        var (laterCauses, laterCauseError) = LostReadingCauses.Parse(
            [.. LaterDeclarations.Lines(later, TrialDeclarationKinds.LostReading)]);
        if ((causeError ?? laterCauseError) is { } unreadable)
            throw new TrialGoldDoubledWaiversUnreadableException("The Trial's lost-reading declarations are unreadable: " + unreadable);
        // A later reason for the same word or cause takes the earlier one's place.
        var lostReadings = named.LostCauses([.. declaredCauses
            .Where(start => !laterCauses.Any(given => given.What == start.What)), .. laterCauses]);
        var expectedLosses = startLosses.Concat(excusedAfter).ToArray();
        var losses = named.Losses with
        {
            RetirementAttestation = attestation,
            PartialLosses = partialLosses.Summary(expectedLosses.Concat(lostReadings.Covered)),
            LostGoldReadings = lostReadings.Causes,
            DeclaredLostReadings = lostReadings.Declared.Count == 0 ? null : lostReadings.Declared,
            UnmatchedLostReadingLines = lostReadings.Unmatched.Count == 0 ? null : lostReadings.Unmatched,
        };
        if (retirement.Rows.Count > 0)
            losses = losses with { NewlyLostReadings = losses.NewlyLostReadings.Concat(retirement.Rows)
                .OrderBy(item => item.Word, StringComparer.Ordinal).ThenBy(item => item.ReadingIdentity, StringComparer.Ordinal)
                .ThenBy(item => item.CaseKey, StringComparer.Ordinal).ToArray() };
        var unwaivedHeld = named.HeldWords.Where(word => !goldWaivers.ContainsKey(word.Normalize(System.Text.NormalizationForm.FormC))).ToArray();
        var unwaivedDoubled = named.DoubledWords.Where(word => !goldWaivers.ContainsKey(word.Normalize(System.Text.NormalizationForm.FormC))).ToArray();
        var unwaivedSplitListed = named.SplitListedWords.Where(word => !goldWaivers.ContainsKey(word.Normalize(System.Text.NormalizationForm.FormC))).ToArray();
        var heldWaived = named.HeldWords.Concat(named.DoubledWords).Concat(named.SplitListedWords).Order(StringComparer.Ordinal)
            .Where(word => goldWaivers.ContainsKey(word.Normalize(System.Text.NormalizationForm.FormC)))
            .Select(word => word + "\t" + goldWaivers[word.Normalize(System.Text.NormalizationForm.FormC)]).ToArray();
        var splitListedReason = input.ExpectedSplitListed ??
            LaterDeclarations.Lines(later, TrialDeclarationKinds.ExpectedSplitListed).FirstOrDefault();
        var hasSplitListed = unwaivedSplitListed.Length > 0;
        // A spelling still open in one writing system must keep its line, whatever another writing system read.
        openButRead.ExceptWith(unread);
        openButRead.ExceptWith(unjudgedOpen);
        var openWords = unread.Where(word => !declaredOpen.ContainsKey(word.Normalize(System.Text.NormalizationForm.FormC))).ToArray();
        var openWaived = unread.Where(word => declaredOpen.ContainsKey(word.Normalize(System.Text.NormalizationForm.FormC)))
            .Select(word => word + "\t" + declaredOpen[word.Normalize(System.Text.NormalizationForm.FormC)]).ToArray();
        var workReason = input.ExpectedWork ??
            LaterDeclarations.Lines(later, TrialDeclarationKinds.ExpectedWork).FirstOrDefault();
        var overWork = summary.ParserWork is { OverLimit: true };
        var report = new ReportView("motif.proposal-review-report", 1, "pending", digest, DetailLevel.Summary,
            pins, new Freshness(FreshnessRelation.Unknown, ["freshness-not-checked"]), summary, evidence,
            limitations, DetailAvailability.Available, [], null, null, null, [])
        { Losses = losses, StoppedWords = named.StoppedWords, StoppedWordsTotal = named.StoppedTotal, HeldWords = unwaivedHeld,
            HeldWaivedWords = heldWaived.Length == 0 ? null : heldWaived,
            DoubledWords = unwaivedDoubled.Length == 0 ? null : unwaivedDoubled,
            SplitListedWords = unwaivedSplitListed.Length == 0 ? null : unwaivedSplitListed,
            ExpectedSplitListedReason = hasSplitListed ? splitListedReason : null,
            UnusedSplitListedReason = hasSplitListed ? null : splitListedReason,
            PatternExcused = named.PatternExcused is { Count: > 0 } patterned
                ? [.. patterned.Take(TrialGateEvaluation.MaxNamedHeldWords)] : null,
            PatternExcusedTotal = named.PatternExcused.Count is var groups && groups > TrialGateEvaluation.MaxNamedHeldWords
                ? groups : null,
            // Empty says there is none; only a report from a build that recorded none leaves it out.
            OpenWords = openWords,
            OpenWaivedWords = openWaived.Length == 0 ? null : openWaived,
            DeclaredOpenButRead = openButRead.Count == 0 ? null : [.. openButRead],
            ExpectedCappedWords = named.ExpectedCappedWords is { Count: > 0 } capped ? capped : null,
            ExpectedWorkReason = overWork ? workReason : null, UnusedWorkReason = overWork ? null : workReason,
            GainTargets = named.GainTargetRows,
            DeclaredCappedButParsed = named.DeclaredCappedButParsed is { Count: > 0 } parsed ? parsed : null, DeclaredGate = inputs.DeclaredGate,
            Sample = input.Sample, SampleWords = input.SampleWords, WordListDigest = input.WordListDigest,
            Affected = input.Affected,
            Canary = input.Canary, Build = TrialBuildIdentity.MadeBy(job.ResultJson),
            LossDeclarations = declaredLines.Length == 0 && startNamed.Count == 0 ? null : new TrialLossDeclarations(
                startLosses.Concat(startNamed.Select(item => item.Line)).Order(StringComparer.Ordinal).ToArray(), declaredLines, excusedAfter.Order(StringComparer.Ordinal).ToArray(),
                judged.Refused.Order(StringComparer.Ordinal).ToArray(),
                later.Where(item => item.Kind == TrialDeclarationKinds.Loss).Min(item => item.DeclaredUtc) ?? job.CreatedUtc),
            LaterDeclarations = later.Count == 0 ? null : later };
        var (policyReason, policyWords) = DeclaredTrialGateEvaluation.Evaluate(inputs, summary, requiredIncomplete, unmeasuredForms, accepted,
            provingSets, parsimony);
        var gate = TrialGateEvaluation.GateOf(new AvailableTrialResult(report), expectedLosses,
            new TrialGateEvaluation.GateWords(losses.Words, named.BlockingStoppedWords) { ChangedCanaryWords = [.. changedCanary], UncomparableCanaryWords = [.. uncomparableCanary],
                UnjudgedOpenWords = [.. unjudgedOpen], LostReadingWords = lostReadings.Held,
                DeclaredReadingWords = [.. lostReadings.Covered.Except(losses.NewNoParseWords, StringComparer.Ordinal)],
                PolicyWords = policyWords,
                PolicyReason = policyReason,
                DepthStoppedWords = named.DepthStoppedWords, HasBudgetStop = named.HasBudgetStop });
        if (inputs.UnlistedWordSets is { Count: > 0 } unlistedSets)
            gate = gate with { UnlistedWordSets = unlistedSets };
        if (inputs.UnregisteredWordSets is { Count: > 0 } unregisteredSets)
            gate = gate with { UnregisteredWordSets = unregisteredSets };
        if (inputs.UnreadableWordSets is { Count: > 0 } unreadableSets)
            gate = gate with { UnreadableWordSets = unreadableSets };
        report = report with { Gate = gate };
        report = report with
        {
            ChangeFacts = changes.Facts(gate.ExpectedLosses, QuestionWords(report, named.BlockingStoppedWords)) with
            {
                SurfaceEchoes = surfaceEchoes,
                NeverFiredAllomorphs = neverFiredAllomorphs,
            },
            MeaningLosses = meaningLosses,
            ApprovedMatches = approvedMatches,
            Unsegmentable = unsegmentableAudit,
        };
        var references = (input.BaselineAssessmentIds ?? []).Concat(input.ReviewBaselines?.SelectMany(part => part.AssessmentIds) ?? [])
            .Concat(AfterAssessments(job.ResultJson)).Concat(["sha256:" + reference.Sha256])
            .Concat(input.ReviewBeforePartial is { } partial ? ["review-before:" + partial] : [])
            .Distinct(StringComparer.Ordinal).ToArray();
        ReviewReportProvenance provenance;
        IReadOnlyList<string> sections;
        long estimate;
        if (fastRefresh)
        {
            provenance = priorManifest!.Provenance!;
            sections = [];
            estimate = checked(10_000L + materialEstimateBytes + (long)inputs.Sets.Count * 2_000L);
        }
        else
        {
            var (_, beforeDispatchedSet) = TrialReviewEvidence.ReadBeforeDispatches(_database, input.ReviewBeforeDispatches);
            var parserVersions = new Dictionary<string, string>(StringComparer.Ordinal);
            if (pins.Checkpoints.ElementAtOrDefault(0)?.ParserVersion is { } beforeVer) parserVersions["before"] = beforeVer;
            if (pins.Checkpoints.ElementAtOrDefault(1)?.ParserVersion is { } afterVer) parserVersions["after"] = afterVer;
            var entryMerges = completion?.ReviewEntryMerges ?? ledger!.EntryMerges;
            static bool CompleteObs(TrialReviewObservation? obs) =>
                obs is not null && (obs.Completion == Completion.Complete || Rejected(obs));

            static bool ExpComplete(ParseWordEvidence? exp) =>
                exp is not null && TrialReviewEvidence.IsWordComplete(TrialReviewEvidence.PartialWord(exp));

            var expandedCount = 0;
            var beforeDispatchedCount = 0;
            var beforeFinishedCount = 0;
            var afterDispatchedCount = 0;
            var afterFinishedCount = 0;
            var measuredByWsForm = new Dictionary<(string WsKey, string NormalizedForm), bool>();
            void TrackMeasured(string? ws, string form, bool completeBefore, bool completeAfter,
                ParseWordEvidence? beforeMorph, ParseWordEvidence? afterMorph)
            {
                if (!completeBefore || !completeAfter ||
                    !TrialReviewEvidence.TryReadLexiconReadings(beforeMorph, out var beforeReadings) ||
                    !TrialReviewEvidence.TryReadLexiconReadings(afterMorph, out _))
                    return;
                measuredByWsForm.TryAdd((ws ?? "", form.Normalize(System.Text.NormalizationForm.FormC)), beforeReadings.Count > 0);
            }

            foreach (var item in inputs.Cases)
            {
                expandedCount++;
                before.TryGetValue(item.CaseKey, out var bObs);
                after.TryGetValue(item.CaseKey, out var aObs);
                var bDispatched = input.ReviewBeforeDispatches is { Count: > 0 }
                    ? beforeDispatchedSet.Contains((item.WritingSystemId, item.Word)) || bObs?.Morphology is not null
                    : bObs is { Morphology: not null } || (bObs is not null && bObs.Outcome != "not-measured");
                if (bDispatched) beforeDispatchedCount++;
                var bComplete = CompleteObs(bObs);
                if (bComplete) beforeFinishedCount++;
                if (aObs is { Morphology: not null } || (aObs is not null && aObs.Outcome != "not-measured")) afterDispatchedCount++;
                var aComplete = CompleteObs(aObs);
                if (aComplete) afterFinishedCount++;
                TrackMeasured(item.WritingSystemId, item.Word, bComplete, aComplete, bObs?.Morphology, aObs?.Morphology);

                var expansions = new HashSet<string>(StringComparer.Ordinal);
                if (artifact.BeforeExpansionForms is not null && artifact.BeforeExpansionForms.TryGetValue(item.CaseKey, out var plannedExp))
                    expansions.Add(plannedExp);
                if (beforeLower.TryGetValue((item.WritingSystemId, item.Word), out var bList))
                    foreach (var f in bList) expansions.Add(f);
                if (afterLower.TryGetValue((item.WritingSystemId, item.Word), out var aList))
                    foreach (var f in aList) expansions.Add(f);
                expansions.Remove(item.Word);

                foreach (var expandedForm in expansions)
                {
                    expandedCount++;
                    var bExpWord = extraBeforeWords.GetValueOrDefault((item.WritingSystemId, expandedForm));
                    var bExpObs = bObs?.ExpandedForms?.FirstOrDefault(f => string.Equals(f.Word, expandedForm, StringComparison.Ordinal));
                    var bExpDispatched = input.ReviewBeforeDispatches is { Count: > 0 }
                        ? beforeDispatchedSet.Contains((item.WritingSystemId, expandedForm)) || bExpWord?.Morphology is not null || bExpObs is not null
                        : bExpWord is not null || bExpObs is not null;
                    if (bExpDispatched) beforeDispatchedCount++;
                    var bExpComplete = TrialReviewEvidence.IsWordComplete(bExpWord) || ExpComplete(bExpObs);
                    if (bExpComplete) beforeFinishedCount++;

                    var aExpWord = extraAfterWords.GetValueOrDefault((item.WritingSystemId, expandedForm));
                    var aExpObs = aObs?.ExpandedForms?.FirstOrDefault(f => string.Equals(f.Word, expandedForm, StringComparison.Ordinal));
                    if (aExpWord is not null || aExpObs is not null) afterDispatchedCount++;
                    var aExpComplete = TrialReviewEvidence.IsWordComplete(aExpWord) || ExpComplete(aExpObs);
                    if (aExpComplete) afterFinishedCount++;
                    TrackMeasured(item.WritingSystemId, expandedForm, bExpComplete, aExpComplete,
                        bExpWord?.Morphology ?? bExpObs, aExpWord?.Morphology ?? aExpObs);
                }
            }
            var comparisonComplete = ledger!.Interruptions.Count == 0 &&
                beforeFinishedCount == expandedCount && afterFinishedCount == expandedCount;
            var seenFormCount = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var ((_, norm), lexBefore) in measuredByWsForm.OrderBy(static p => p.Key.WsKey, StringComparer.Ordinal)
                .ThenBy(static p => p.Key.NormalizedForm, StringComparer.Ordinal))
                seenFormCount.TryAdd(norm, lexBefore);
            var measuredFormsCount = seenFormCount.Count;
            var parsedBeforeFormsCount = seenFormCount.Values.Count(static v => v);
            provenance = new ReviewReportProvenance(
                baseline.SemanticSnapshotDigest,
                parserVersions.Count == 0 ? null : parserVersions,
                entryMerges,
                beforeAssessmentIds,
                afterAssessmentIds,
                inputs.Cases.Count,
                measuredCount,
                parsedBeforeCount,
                goldParsedBeforeCount)
            {
                ExpandedCount = expandedCount,
                FinishedCount = afterFinishedCount,
                BeforeDispatchedCount = beforeDispatchedCount,
                BeforeFinishedCount = beforeFinishedCount,
                AfterDispatchedCount = afterDispatchedCount,
                AfterFinishedCount = afterFinishedCount,
                ComparisonComplete = comparisonComplete,
                ProposalRevision = input.ExportRevision ?? input.ReviewRevision ?? IntentDigest.Compute(proposal),
                BaselineBundle = baseline.BundleDigest,
                MeasuredFormsCount = measuredFormsCount,
                ParsedBeforeFormsCount = parsedBeforeFormsCount,
            };
            estimate = checked(10_000L + materialEstimateBytes + (long)inputs.Sets.Count * 2_000L +
                (long)((warningRows?.Count ?? 0) + (parsimony?.Rows.Count ?? 0)) * 2_200L);
            var sectionList = new List<string> { "evidence" };
            if (warningRows is not null) sectionList.Add("warnings");
            if (parsimony is not null) sectionList.Add("parsimony");
            sections = sectionList;
        }
        var auditComplete = job.Status == SIL.Motif.Contract.Jobs.JobStatus.Completed &&
            (fastRefresh ? priorManifest?.Provenance?.ComparisonComplete == true : provenance.ComparisonComplete == true);
        var completedAudit = auditInput is null ? null : auditInput with
        {
            MissedCount = auditComplete ? missedAuditWords.Count : null,
            MissedWords = auditComplete
                ? [.. missedAuditWords.Take(SIL.Motif.Contract.Responses.TrialAffectedAudit.MaxNamedMissedWords)]
                : null,
        };
        if (completedAudit is not null && report.Affected is not null)
            report = report with { Affected = report.Affected with { Audit = completedAudit } };
        var publication = new ReviewReportPublication(inputs.ProjectKey, inputs.ProposalId, job.JobId, digest, report, references, estimate)
        { AvailableSections = sections,
            CombinedFrom = new LatestReport(combinedFrom),
            CopySectionsFromReportId = fastRefresh ? combinedFrom : null,
            IsDeltaIndexed = isDeltaIndexed,
            ExplicitCaseKeys = explicitCaseKeys,
            Provenance = provenance,
            SectionItems = fastRefresh ? null : Sections(SetRows(inputs).Concat(warningRows ?? []).Concat(parsimony?.Rows ?? []), ct) };
        Timed(TrialPhaseNames.Classify);
        BeforeStoringForTests.Value?.Invoke();
        var id = await new ReviewReportRepository(_database).PublishAsync(publication,
            StreamCases(materialCases, ct), ct).ConfigureAwait(false);
        if (completedAudit is { MissedCount: not null })
        {
            try { new JobRepository(_database).AppendCompletedTrialAffectedAudit(job.JobId, completedAudit); }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                System.Diagnostics.Trace.TraceError("Could not persist Trial Affected Set audit on job '{0}': {1}", job.JobId, exception.Message);
            }
        }
        TrialScratchRetention.TrySweepReviewInputs(_database);
        Timed(TrialPhaseNames.Store);
        if (Phases is not null)
        {
            Phases.AddCount(TrialPhaseNames.ReportPublish, "rows", reportWork.Rows);
            Phases.AddCount(TrialPhaseNames.ReportPublish, "statements", reportWork.Statements);
            Phases.AddCount(TrialPhaseNames.ReportPublish, "casesRead", reportWork.CasesRead);
            Phases.AddCount(TrialPhaseNames.ReportPublish, "readingsBuilt", System.Threading.Volatile.Read(ref readingBuilds.Value));
        }
        return id;
    }

    private static bool IsAuditUniverseCase(ReviewCaseDelta item, HashSet<string>? universeWords)
    {
        if (item.DeclaredOnly) return false;
        var key = SIL.Motif.Contract.Dispositions.WordTypeKey.Of(item.Word.Trim());
        if (universeWords is not null) return universeWords.Contains(key);
        return !(item.Memberships.Count > 0 && item.Memberships.All(m => m.SetId == "$inline-negative-probes"));
    }

    private static ((DryRunPin Pin, int Count, IReadOnlyList<string> WordsInNoText, JsonElement ExpectedEffects)? Found, string? Error) ReadDryRun(
        string job, string? json, string intent)
    {
        if (json is null) return (null, null);
        try
        {
            var published = PublishedDryRunCodec.ReadEnvelope(json);
            if (!PublishedDryRunCodec.MatchesProposal(published, intent))
                return (null, "The stored Dry Run does not match this Proposal's intent or effect digest.");
            return ((new DryRunPin(job, published.EffectDigest, published.Anchor.FootprintDigest),
                published.ExpectedEffects.GetArrayLength(), PublishedDryRunCodec.ExtractWordsInNoText(published),
                published.ExpectedEffects), null);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return (null, "The stored Dry Run could not be read: " + exception.Message);
        }
    }

    private MeaningLossSummary? ComputeMeaningLosses(
        string projectKey,
        string baselineSemanticDigest,
        string? baselineArtifactFile,
        JsonElement expectedEffectsJson,
        AssessmentRepository repository,
        IReadOnlyList<string> beforeAssessmentIds,
        FrozenReviewInputs inputs,
        IReadOnlyDictionary<string, TrialReviewObservation> before,
        IReadOnlyDictionary<string, TrialReviewObservation> after,
        IReadOnlyDictionary<(string? WritingSystemId, string Word), AssessedWord> extraBeforeWords,
        IReadOnlyDictionary<(string? WritingSystemId, string Word), AssessedWord> extraAfterWords,
        IReadOnlyDictionary<(string? WritingSystemId, string Original), List<string>> beforeLower,
        IReadOnlyDictionary<(string? WritingSystemId, string Original), List<string>> afterLower,
        IReadOnlyDictionary<string, string>? beforeExpansionForms)
    {
        IReadOnlyList<Model.Effects.ExpectedEffect> effects;
        try { effects = PublishedDryRunCodec.ReadExpectedEffects(expectedEffectsJson); }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
        if (effects.Count == 0) return null;

        // Zero-cost fast path: skip opening the Baseline or streaming assessments unless an effect might drop meaning.
        var pre = MeaningLossFinder.Extract(effects);
        var hasPotentialCascadeOrMerge = effects.Any(effect =>
            string.Equals(effect.Field, RemovedObjectViews.Field, StringComparison.Ordinal) ||
            ((string.Equals(effect.Field, SnapshotFields.LexEntrySenses, StringComparison.Ordinal) ||
              string.Equals(effect.Field, SnapshotFields.LexSenseSubsenses, StringComparison.Ordinal)) &&
             effect.Preview is { ValueKind: JsonValueKind.Object } preview &&
             preview.TryGetProperty("mergedSense", out _)));
        if (!pre.HasAnyChange && !hasPotentialCascadeOrMerge) return null;

        IReadOnlyList<ProjectTextSummary> texts = [];
        string? baselinePath = baselineArtifactFile is not null && File.Exists(baselineArtifactFile) ? baselineArtifactFile : null;
        try
        {
            if (new BaselineRepository(_database).GetCurrentEvidence(projectKey) is { } evidence &&
                evidence.Baseline.Token.SemanticSnapshotDigest == baselineSemanticDigest)
            {
                texts = evidence.Summary.Texts;
                baselinePath ??= File.Exists(evidence.Baseline.FwDataPath) ? evidence.Baseline.FwDataPath : null;
            }
        }
        catch (Exception exception) when (exception is BaselineSummaryMissingException or JsonException or IOException) { }

        if (baselinePath is null)
            return MeaningLossFinder.Analyze(
                pre, texts, null, _ => null, _ => (null, false), _ => new HashSet<(string, string)>(),
                readingsAvailable: false,
                MeaningLossSummary.TrialChangesKept, MeaningLossSummary.TrialWordsKept,
                "The Baseline project could not be opened to read glosses and example sentences.");

        try
        {
            using var scope = BaselineReadScope.Open(baselinePath);
            var cache = scope.Cache;
            var extracted = MeaningLossFinder.Extract(effects, beforeCache: cache);
            if (!extracted.HasAnyChange) return null;

            var exampleCounts = SIL.Motif.Host.Texts.ExampleWords.Count(cache).Counts;
            if (texts.Count == 0)
                texts = ProjectSummaryReader.Read(cache).Texts;
            var wordTexts = MeaningLossFinder.BuildWordTexts(texts, exampleCounts);
            var casing = LowercasePass.ForCache(cache);
            var beforeSignatureReader = new SIL.Motif.Host.PanGloss.ReadingSignatureReader(cache);

            IReadOnlyList<ReadingSignature>? SignaturesOf(ParseWordEvidence? evidence, SIL.Motif.Host.PanGloss.ReadingSignatureReader? reader)
            {
                if (evidence is null || evidence.InvalidShape || evidence.Refusal is not null) return null;
                var list = new List<ReadingSignature>(evidence.Analyses.Count);
                foreach (var analysis in evidence.Analyses)
                {
                    var sig = analysis.Signature;
                    if (sig is null)
                    {
                        if (reader is null) return null;
                        sig = reader.CaptureVerified(analysis).Signature;
                    }
                    if (sig is not null) list.Add(sig);
                }
                return list;
            }

            // Never verify after-side analyses against the before Baseline cache.
            var beforeByWord = new Dictionary<string, IReadOnlyList<ReadingSignature>>(StringComparer.Ordinal);
            var afterByWord = new Dictionary<string, IReadOnlyList<ReadingSignature>>(StringComparer.Ordinal);
            foreach (var item in inputs.Cases)
            {
                var key = item.Word.Normalize(NormalizationForm.FormD);
                if (!beforeByWord.ContainsKey(key) && before.TryGetValue(item.CaseKey, out var bObs) &&
                    SignaturesOf(bObs.Judged, beforeSignatureReader) is { } bSigs)
                    beforeByWord[key] = bSigs;
                if (!afterByWord.ContainsKey(key) && after.TryGetValue(item.CaseKey, out var aObs) &&
                    SignaturesOf(aObs.Judged, reader: null) is { } aSigs)
                    afterByWord[key] = aSigs;
            }
            foreach (var ((_, form), row) in extraBeforeWords)
            {
                var key = form.Normalize(NormalizationForm.FormD);
                if (!beforeByWord.ContainsKey(key) && SignaturesOf(row.Morphology, beforeSignatureReader) is { } sigs)
                    beforeByWord[key] = sigs;
            }
            foreach (var ((_, form), row) in extraAfterWords)
            {
                var key = form.Normalize(NormalizationForm.FormD);
                if (!afterByWord.ContainsKey(key) && SignaturesOf(row.Morphology, reader: null) is { } sigs)
                    afterByWord[key] = sigs;
            }

            // Stream any project Text / example sentence words not already loaded from the Trial.
            var needed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var word in wordTexts.Keys)
            {
                if (!beforeByWord.ContainsKey(word)) needed.Add(word);
                if (casing.LowercaseOf(word) is { } lower)
                {
                    var lowerKey = lower.Normalize(NormalizationForm.FormD);
                    if (!beforeByWord.ContainsKey(lowerKey)) needed.Add(lowerKey);
                }
            }
            var streamFailed = false;
            if (needed.Count > 0 && beforeAssessmentIds.Count > 0)
            {
                foreach (var assessmentId in beforeAssessmentIds)
                {
                    if (needed.Count == 0) break;
                    try
                    {
                        foreach (var row in repository.StreamMorphology(assessmentId, needed))
                        {
                            var key = row.Word.Normalize(NormalizationForm.FormD);
                            if (SignaturesOf(row.Morphology, beforeSignatureReader) is { } sigs && beforeByWord.TryAdd(key, sigs))
                                needed.Remove(key);
                        }
                    }
                    catch (Exception exception) when (exception is KeyNotFoundException or InvalidDataException)
                    {
                        streamFailed = true;
                    }
                }
            }

            IReadOnlyList<ReadingSignature>? Lookup(IReadOnlyDictionary<string, IReadOnlyList<ReadingSignature>> map, string word)
            {
                if (map.TryGetValue(word, out var direct) && direct.Count > 0) return direct;
                if (casing.LowercaseOf(word) is { } lower &&
                    map.TryGetValue(lower.Normalize(NormalizationForm.FormD), out var lowered) && lowered.Count > 0)
                    return lowered;
                return direct;
            }

            var hasAnyReadings = beforeByWord.Count > 0 || (beforeAssessmentIds.Count > 0 && !streamFailed);
            var streamNote = !hasAnyReadings && streamFailed
                ? "Saved Baseline readings could not be read for meaning-loss analysis."
                : null;
            var glossLookup = MeaningLossFinder.CreateGlossPartLookup(
                cache, extracted.GlossOverlays, extracted.RemovedSenseIds, extracted.RemovedEntryIds);

            return MeaningLossFinder.Analyze(
                extracted,
                texts,
                exampleCounts,
                word => Lookup(beforeByWord, word),
                word =>
                {
                    if (Lookup(afterByWord, word) is { } measured)
                        return (measured, true);
                    var b = Lookup(beforeByWord, word);
                    if (b is null) return (null, false);
                    if (!extracted.HasStructuralRemoval) return (b, true);
                    return (MeaningLossFinder.FilterSurviving(b, extracted.RemovedSenseIds, extracted.RemovedEntryIds), false);
                },
                glossLookup,
                readingsAvailable: hasAnyReadings,
                MeaningLossSummary.TrialChangesKept,
                MeaningLossSummary.TrialWordsKept,
                streamNote);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
        {
            return MeaningLossFinder.Analyze(
                pre, texts, null, _ => null, _ => (null, false), _ => new HashSet<(string, string)>(),
                readingsAvailable: false,
                MeaningLossSummary.TrialChangesKept, MeaningLossSummary.TrialWordsKept,
                "The Baseline project could not be read for meaning-loss analysis: " + exception.Message);
        }
    }

    private static string? InNoTextLine(IReadOnlyList<string> words) =>
        words.Count == 0 ? null
            : $"{words.Count} {(words.Count == 1 ? "word stands" : "words stand")} in no Text any more after this change: {string.Join(", ", words.Take(10))}" +
                (words.Count > 10 ? ", and more" : "") + ". The Dry Run lists them all.";

    internal static CheckpointPin Checkpoint(AssessmentRepository repository, Side side, IReadOnlyList<string> ids,
        TrialJobInput input, string? scopeDigest = null, Func<string, AssessmentRecord>? read = null)
    {
        var records = new List<AssessmentRecord>();
        foreach (var id in ids)
        {
            try { if ((read is null ? repository.GetHeader(id) : read(id)) is { } record) records.Add(record); }
            catch (KeyNotFoundException) { }
        }
        string? Common(IEnumerable<string?> values)
        {
            var distinct = values.Distinct(StringComparer.Ordinal).ToArray();
            return records.Count == ids.Count && distinct.Length == 1 ? distinct[0] : null;
        }
        var assessor = Common(records.Select(item => item.Assessor));
        var version = Common(records.Select(item => item.Invocation?.ExecutableVersion));
        var parser = Common(records.Select(item => item.Invocation?.ExecutableBytesSha256));
        var tokeniser = Common(records.Select(item => item.TokeniserName));
        var tokeniserVersion = Common(records.Select(item => item.TokeniserVersion));
        return new CheckpointPin(side, ids, assessor, version, parser, input.ReviewCounterSemantics?.ToString(),
            scopeDigest, tokeniser is null || tokeniserVersion is null ? null : new TokeniserPin(tokeniser, tokeniserVersion));
    }

    private static string Digest<T>(T value)
    {
        using var hashing = new HashingCountingStream();
        JsonSerializer.Serialize(hashing, value, MotifJson.CreateOptions());
        return "sha256:" + Convert.ToHexStringLower(hashing.GetHashAndReset());
    }

    private static Dictionary<string, TrialReviewObservation> Index(IReadOnlyList<TrialReviewObservation> observations)
    {
        var result = new Dictionary<string, TrialReviewObservation>(StringComparer.Ordinal);
        foreach (var observation in observations)
            if (!result.TryAdd(observation.CaseKey, observation)) throw new InvalidDataException("Duplicate Trial observation.");
        return result;
    }

    // Advisory (ADR 0005): the claims the changed words touch ride on the Guide check and never change a gate.
    internal static SIL.Motif.Contract.Responses.GdrCheckResponse? ClaimsTouched(TrialReviewLedger ledger, IReadOnlyList<string> changedWords, string proposalId) =>
        ledger.GdrSync is { } check && ledger.GdrClaimScopes is { Count: > 0 } scopes && changedWords.Count > 0
            ? SIL.Motif.Host.Gdr.GdrClaimTouches.With(check, scopes, changedWords, proposalId) : ledger.GdrSync;

    private static IEnumerable<ReviewCaseDelta> Classify(IReadOnlyList<ReviewPlannedCase> cases,
        IReadOnlyDictionary<string, TrialReviewObservation> before, IReadOnlyDictionary<string, TrialReviewObservation> after,
        DeclaredRetargets? retargets, EntryMergeMap merges, bool skipUnchangedReadings = false)
    {
        foreach (var item in cases)
        {
            before.TryGetValue(item.CaseKey, out var b);
            after.TryGetValue(item.CaseKey, out var a);
            var facts = new ReviewCaseFacts(item.CaseKey, item.WordKey, item.Word, item.WritingSystemId,
                Evidence(b), Evidence(a), item.Assertions, item.Memberships)
            { IdentityAvailable = !string.IsNullOrWhiteSpace(item.CaseKey) && !string.IsNullOrWhiteSpace(item.WordKey) &&
                !string.IsNullOrWhiteSpace(item.WritingSystemId), Retargeted = Retargeted(retargets, merges, item.Assertions) };
            var delta = ReviewCaseClassifier.Compare(facts, b?.Outcome, a?.Outcome);
            var captureReadings = ReadingsCaptured(b) && ReadingsCaptured(a) && (b?.Morphology is not null || a?.Morphology is not null) &&
                !(skipUnchangedReadings && SameCompleteNonEmptyObservations(b, a));
            var readings = captureReadings
                ? Readings(item.Assertions, b, Side.Before).Concat(Readings(item.Assertions, a, Side.After)).ToArray()
                : null;
            yield return delta with { Attested = item.Attested, DeclaredOnly = item.DeclaredOnly, Before = SideState(delta.Before, b), After = SideState(delta.After, a),
                Readings = readings };
        }
    }

    private static bool SameCompleteNonEmptyObservations(TrialReviewObservation? before, TrialReviewObservation? after)
    {
        if (before is null || after is null) return false;
        if (before.Completion != Completion.Complete || after.Completion != Completion.Complete) return false;
        if (before.Morphology is not { InvalidShape: false, Refusal: null, Analyses: { Count: > 0 } ba } ||
            after.Morphology is not { InvalidShape: false, Refusal: null, Analyses: { Count: > 0 } aa })
            return false;
        if (ReferenceEquals(before.Morphology, after.Morphology))
            return ba.All(analysis => analysis.Signature is not null);
        if (ba.Count != aa.Count) return false;
        for (var i = 0; i < ba.Count; i++)
        {
            var left = ba[i].Signature;
            var right = aa[i].Signature;
            if (left is null || right is null || !string.Equals(left.Id, right.Id, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static Dictionary<string, TrialReviewObservation> LoadSubsetObservations(
        AssessmentRepository repository,
        FrozenReviewInputs inputs,
        IReadOnlySet<string> subsetKeys,
        IEnumerable<(string? WritingSystemId, IReadOnlyList<string>? CaseKeys, IReadOnlyList<string> AssessmentIds)> partitions)
    {
        var merged = new Dictionary<string, TrialReviewObservation>(StringComparer.Ordinal);
        if (subsetKeys.Count == 0) return merged;
        var subsetCases = inputs.Cases.Where(item => subsetKeys.Contains(item.CaseKey)).ToArray();
        foreach (var (ws, caseKeys, assessmentIds) in partitions)
        {
            if (assessmentIds.Count == 0) continue;
            var partKeys = ReviewInputPartitions.ResolveCaseKeys(inputs, ws, caseKeys);
            var wantedCases = subsetCases.Where(item => partKeys.Contains(item.CaseKey)).ToArray();
            if (wantedCases.Length == 0) continue;
            var wantedWords = wantedCases.Select(item => item.Word).ToHashSet(StringComparer.Ordinal);
            var loaded = new Dictionary<(string? WritingSystemId, string Word), AssessedWord>();
            TrialReviewEvidence.LoadPartitionWords(repository, [(ws, assessmentIds)], _ => wantedWords, loaded);
            foreach (var item in wantedCases)
            {
                if (!loaded.TryGetValue((ws, item.Word), out var row)) continue;
                var obs = new TrialReviewObservation(item.CaseKey, item.Word, row.Outcome, row.Morphology);
                if (!merged.TryGetValue(obs.CaseKey, out var held) ||
                    obs.Completion == Completion.Complete || held.Completion != Completion.Complete)
                    merged[obs.CaseKey] = obs;
            }
        }
        return merged;
    }

    // A project assertion's id is its analysis's id, which is what a declared retarget names.
    internal static Dictionary<string, ApprovedMorphology>? Retargeted(DeclaredRetargets? retargets, EntryMergeMap merges,
        IReadOnlyList<ReviewAssertion> assertions)
    {
        if (retargets is null && merges.IsEmpty) return null;
        static string Carried(IReadOnlyDictionary<string, string> survivors, string id) =>
            Guid.TryParse(id, out var guid) && survivors.TryGetValue(CanonicalId.FromGuid(guid).Value, out var survivor) &&
            CanonicalId.TryParse(survivor, out var kept, out _) ? kept.ToGuid().ToString("D") : id;
        var found = new Dictionary<string, ApprovedMorphology>(StringComparer.Ordinal);
        foreach (var item in assertions.Where(item => item.Approved && item.Morphology is not null))
        {
            var retargeted = retargets?.Retargeted(item.Id, item.Morphology!);
            var now = retargeted ?? item.Morphology!;
            var carried = now.Morphs.Select(morph => morph with
            {
                Form = morph.Form is null ? null : Carried(merges.Allomorphs, morph.Form),
                Msa = morph.Msa is null ? null : Carried(merges.Msas, morph.Msa),
            }).ToArray();
            if (!carried.SequenceEqual(now.Morphs)) found[item.Id] = now with { Morphs = carried };
            else if (retargeted is not null) found[item.Id] = retargeted;
        }
        return found;
    }

    private static bool Rejected(TrialReviewObservation? observation) =>
        observation is not null && ReviewCaseClassifier.InventoryRejected(observation.Judged, observation.Word);

    private static bool ReadingsCaptured(TrialReviewObservation? observation) => observation?.Morphology is null ||
        observation.Morphology is { InvalidShape: false, Refusal: null, Analyses: { } analyses } &&
        analyses.All(ReviewCaseClassifier.Exact);

    private static ReviewCaseSideFacts SideState(ReviewCaseSideFacts side, TrialReviewObservation? observation) =>
        observation?.Completion is Completion.Stopped or Completion.Unavailable
            ? side with { Completion = observation.Completion, StopReasons = observation.StopReasons, Outcome = observation.Outcome,
                StopDetails = ReviewCaseClassifier.InvalidDetails(observation.Morphology, observation.Outcome) }
            : side;

    internal static IEnumerable<ReadingRow> Readings(IReadOnlyList<ReviewAssertion> assertions,
        TrialReviewObservation? observation, Side side)
    {
        if (observation?.Judged is not { InvalidShape: false, Refusal: null, Analyses: { } analyses }) yield break;
        foreach (var analysis in analyses.Where(ReviewCaseClassifier.Exact))
        {
            var signature = analysis.Signature;
            var matches = assertions.Where(assertion => assertion.Eligible && assertion.Morphology is not null &&
                ReviewCaseClassifier.Exact(assertion.Morphology) && AnalysisMorphologyMatcher.Matches(analysis, assertion.Morphology)).ToArray();
            static Morph[] Rows(IReadOnlyList<ParseMorph> morphs) => morphs.Select(morph => new Morph(morph.Form, morph.Msa,
                morph.InflType is null ? [] : [morph.InflType], morph.GuessedString ?? "", "")).ToArray();
            yield return new ReadingRow(signature?.Id, side, signature is null ? IdentityState.Unavailable : IdentityState.Exact,
                Rows(analysis.Morphs),
                true, matches.Select(assertion => assertion.Id).ToArray(),
                matches.SelectMany(assertion => assertion.SourceRefs).Distinct(StringComparer.Ordinal).ToArray())
                { Signature = signature, Occurrences = analysis.Occurrences?.Select(list => (IReadOnlyList<Morph>)Rows(list)).ToArray(),
                    SplitOfListedEntry = analysis.SplitOfListedEntry };
        }
    }

    private static IReadOnlyList<ReviewSectionItem> WarningRows(IReadOnlyList<GrammarWarning> before,
        IReadOnlyList<GrammarWarning> after)
    {
        Dictionary<string, (GrammarWarning Warning, ReviewDiagnostic Diagnostic)> Map(IReadOnlyList<GrammarWarning> warnings)
        {
            var rows = new Dictionary<string, (GrammarWarning, ReviewDiagnostic)>(StringComparer.Ordinal);
            foreach (var warning in warnings)
            {
                var diagnostic = ReviewDiagnosticIdentity.FromGrammarWarning(warning);
                if (!ReviewDiagnosticIdentity.TryCreate(diagnostic, out var id)) continue;
                rows.TryAdd(id, (warning, diagnostic));
            }
            return rows;
        }
        var old = Map(before);
        var current = Map(after);
        return old.Keys.Union(current.Keys).Order(StringComparer.Ordinal).Select(id =>
        {
            var hasBefore = old.TryGetValue(id, out var earlier);
            var hasAfter = current.TryGetValue(id, out var later);
            var chosen = hasAfter ? later : earlier;
            var change = !hasBefore ? DiagnosticChange.Added : !hasAfter ? DiagnosticChange.Removed :
                earlier.Diagnostic.Severity == later.Diagnostic.Severity ? DiagnosticChange.Unchanged : DiagnosticChange.Changed;
            var row = new DiagnosticRow(id, id, chosen.Diagnostic.Code, change, chosen.Diagnostic.Severity,
                chosen.Diagnostic.SubjectIds ?? [], chosen.Warning.Description, "not-attributed", [])
            { BeforeSeverity = hasBefore ? earlier.Diagnostic.Severity : null };
            return new ReviewSectionItem("warnings", row, Group: chosen.Diagnostic.Code, Outcome: change.ToString().ToLowerInvariant(),
                Flags: hasAfter && (later.Diagnostic.Severity is "warning" or "error") &&
                    (!hasBefore || earlier.Diagnostic.Severity == "info")
                    ? [ReviewFlagId.NewWarningsOrParsimony] : [], Changed: change != DiagnosticChange.Unchanged);
        }).ToArray();
    }

    private static IEnumerable<ReviewSectionItem> SetRows(FrozenReviewInputs inputs)
    {
        var rows = inputs.Sets.ToDictionary(set => set.Id,
            set => (Memberships: 0L, Words: new HashSet<string>(StringComparer.Ordinal),
                Expectations: new HashSet<string>(StringComparer.Ordinal)), StringComparer.Ordinal);
        foreach (var item in inputs.Cases)
        foreach (var member in item.Memberships)
        {
            if (!rows.TryGetValue(member.SetId, out var counts)) continue;
            counts.Memberships++;
            counts.Words.Add(item.WordKey);
            counts.Expectations.UnionWith(member.ExpectationIds);
            rows[member.SetId] = counts;
        }
        foreach (var set in inputs.Sets.OrderBy(set => set.Id, StringComparer.Ordinal))
        {
            var counts = rows[set.Id];
            yield return new ReviewSectionItem("evidence", new SetRow(set.Id, set.Name, set.Role,
                set.MembershipDigest, set.ExpectationDigest, counts.Memberships, counts.Words.Count,
                counts.Expectations.Count, []), Set: set.Id);
        }
    }

    private static async IAsyncEnumerable<ReviewSectionItem> Sections(IEnumerable<ReviewSectionItem> rows,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var emitted = 0;
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            yield return row;
            if ((++emitted & 255) == 0) await Task.Yield();
        }
    }

    private static TrialTakenOver? TakenOverOf(string? json)
    {
        if (json is null) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object &&
            document.RootElement.TryGetProperty("takenOver", out var taken)
            ? taken.Deserialize<TrialTakenOver>(MotifJson.CreateOptions()) : null;
    }

    private static IEnumerable<string> AfterAssessments(string? json)
    {
        if (json is null) return [];
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("assessmentIds", out var ids) || ids.ValueKind != JsonValueKind.Array) return [];
        return ids.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.String)
            .Select(value => value.GetString()!).ToArray();
    }

    private static ParseWordEvidence? Evidence(TrialReviewObservation? observation)
    {
        if (observation?.Morphology is not { } evidence) return null;
        if (observation.Completion == Completion.Complete) return evidence;
        if (observation.Completion == Completion.Stopped && !evidence.Capped && !evidence.TimedOut && !evidence.InvalidShape)
            return evidence with { Unavailable = [.. evidence.Unavailable, "stopped"] };
        return evidence;
    }

    private static async IAsyncEnumerable<ReviewCaseDelta> StreamCases(IReadOnlyList<ReviewCaseDelta> cases,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var emitted = 0;
        foreach (var item in cases)
        {
            ct.ThrowIfCancellationRequested();
            yield return item;
            if ((++emitted & 255) == 0) await Task.Yield();
        }
    }

    internal static GainSummary BuildGains(ReviewAccumulatedFacts facts, FrozenReviewInputs inputs,
        IEnumerable<OperationEnvelope> operations, bool incomplete) =>
        GainSummary.Create(facts.AttestedGained, facts.GeneratedGained, GrammarSizeDeltaCounter.Count(operations),
            inputs.GainGate ?? GainGatePolicy.Default, incomplete, inputs.RecordImport);

    internal static SameShapeSummary BuildSameShapes(FrozenReviewInputs inputs, IEnumerable<OperationEnvelope> operations)
    {
        var forms = inputs.VariantForms;
        var shapes = VariantOperationShapes.FromOperations(operations,
            id => forms is not null && forms.TryGetValue(id, out var form) ? form : null);
        return SameShapeSummary.Create(shapes);
    }

    private static WarningSummary WarningCounts(TrialReviewLedger ledger, ReviewAccumulatedFacts facts,
        bool hasWarnings, IReadOnlyList<ReviewSectionItem>? warningRows)
    {
        if (!hasWarnings || facts.Findings is null)
            return new WarningSummary(null, null, null) { Unavailable = "paired-warning-evidence-unavailable" };
        var removed = facts.Findings.RemovedWarnings.Count;
        var addedIds = facts.Findings.AddedWarnings.ToHashSet(StringComparer.Ordinal);
        NewWarning[]? added = null;
        if (addedIds.Count > 0 && warningRows is not null)
        {
            added = warningRows.Select(item => item.Row).OfType<DiagnosticRow>()
                .Where(row => addedIds.Contains(row.EventId))
                .OrderBy(row => row.Code, StringComparer.Ordinal)
                .ThenBy(row => row.Description, StringComparer.Ordinal)
                .Take(WarningSummary.MaxAddedShown)
                .Select(row => new NewWarning(row.Code, row.Severity, row.Description, row.SubjectIds))
                .ToArray();
        }
        return new WarningSummary(facts.Findings.AddedWarnings.Count, removed,
            Math.Max(0, ledger.BeforeWarnings!.Count - removed))
        {
            Added = added is { Length: > 0 } ? added : null,
        };
    }

    private static ReviewSummary BuildSummary(ReviewAccumulatedFacts facts, FrozenReviewInputs inputs, TrialReviewLedger ledger,
        long overlappingLosses, IReadOnlyList<string> negativeSets, bool hasWarnings,
        IReadOnlyList<ReviewSectionItem>? warningRows)
    {
        var work = facts.ParserWork ?? new ParserWorkChange();
        var flags = new List<FlagFact>();
        var state = facts.IncompleteCases > 0 ? EvidenceState.Partial : EvidenceState.Complete;
        if (facts.NewWordFailureWords > 0)
            flags.Add(new(ReviewFlagId.NewWordFailures, "New word failures", facts.NewWordFailureWords, null, state,
                ["wordforms"], [], new NewWordFacts(facts.NewNoParseWords, facts.NewApprovedLossWords, facts.OverlapWords)));
        if (facts.UniqueReadingLosses > 0)
            flags.Add(new(ReviewFlagId.ConfirmedReadingsLost, "Confirmed correct readings lost", null, facts.UniqueReadingLosses, state,
                ["controls"], [], new ReadingLossFacts(facts.UniqueReadingLosses, facts.ApprovedReadingLosses,
                    facts.ReferenceReadingLosses, facts.OverlapReadingLosses, overlappingLosses)));
        if (facts.NewlyAcceptedNegativeWords > 0)
            flags.Add(new(ReviewFlagId.KnownNonwordsNowAccepted, "Known non-words now accepted", facts.NewlyAcceptedNegativeWords,
                null, state, ["negative-controls"], [], new NegativeFacts(facts.NewlyAcceptedNegativeWords,
                    facts.NewlyAcceptedNegativeMemberships, negativeSets)));
        if (facts.Flags.Contains(ReviewFlagId.ParserWorkIncrease))
            flags.Add(new(ReviewFlagId.ParserWorkIncrease, "Parser work increased", null, null, EvidenceState.Complete,
                [], [], work));
        if (facts.Findings is { } findingDelta && (findingDelta.AddedWarnings.Count > 0 ||
            findingDelta.Measures.Any(measure => measure.Limitation is null && measure.Added.Count > 0)))
            flags.Add(new(ReviewFlagId.NewWarningsOrParsimony, "New warnings or Parsimony findings", null, null,
                findingDelta.Limitations.Count == 0 ? EvidenceState.Complete : EvidenceState.Partial,
                ["warnings", "parsimony"], [], new NewFindingFacts(hasWarnings ? findingDelta.AddedWarnings.Count : null, findingDelta.Measures.Where(measure => measure.Limitation is null && measure.Added.Count > 0)
                    .Select(measure => new FindingCount(measure.MeasureId, measure.Added.Count, measure.Unit)).ToArray())));
        var interruptions = ledger.Interruptions.Select(item => new RunInterruption(ledger.JobId, item.Code,
            item.Side == "before" ? Side.Before : Side.After, inputs.ScopeDigest, item.StoppedCaseKeys.Count, item.PendingCaseKeys.Count)).ToArray();
        return new ReviewSummary("No red flags means only 'not bad', never 'good'.", flags,
            new IncompleteSummary("Incomplete", inputs.Cases.Count, facts.IncompleteWords,
                facts.BeforeIncomplete, facts.AfterIncomplete, interruptions, 2),
            new WordformSummary(facts.Words, facts.WordBefore, facts.WordAfter, facts.NewNoParseWords, facts.NewApprovedLossWords)
            {
                DeclaredOnly = facts.DeclaredOnly,
                UntrackedDeclaredWords = facts.UntrackedDeclaredWords,
            },
            new ApprovedSummary(facts.ApprovedExpected, facts.ApprovedBeforeMatched, facts.ApprovedAfterMatched,
                facts.ApprovedNewlyLost, facts.ApprovedAfterUnknown),
            new CoverageSummary(facts.SetCountsByRole.GetValueOrDefault("sampled-tokens"), facts.TokensBefore, facts.TokensAfter,
                ReviewCoverage.DeltaPoints(facts.TokensBefore, facts.TokensAfter, true)),
            new CoverageSummary(facts.SetCountsByRole.GetValueOrDefault("paradigm-cells"), facts.CellsBefore, facts.CellsAfter,
                ReviewCoverage.DeltaPoints(facts.CellsBefore, facts.CellsAfter, true)),
            facts.Controls, facts.Negatives, work, WarningCounts(ledger, facts, hasWarnings, warningRows),
            facts.Findings?.Measures.Select(measure => new ParsimonySummary(measure.Group, measure.MeasureId,
                measure.Limitation is null ? measure.Added.Count : null, measure.Limitation is null ? measure.Removed.Count : null,
                measure.Limitation is null ? measure.EvidenceChanged.Count : null, measure.Unit,
                measure.Limitation is null ? EvidenceState.Complete : EvidenceState.Unavailable)).ToArray() ?? [],
            new EffectsSummary(null, false), facts.Sections);
    }
}

/// <summary>Streams UTF-8 JSON straight into a SHA-256 hash and counts bytes without buffering.</summary>
internal sealed class HashingCountingStream : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public long BytesWritten { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => BytesWritten;
    public override long Position
    {
        get => BytesWritten;
        set => throw new NotSupportedException();
    }

    public byte[] GetHashAndReset() => _hash.GetHashAndReset();

    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        _hash.AppendData(buffer, offset, count);
        BytesWritten += count;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        _hash.AppendData(buffer);
        BytesWritten += buffer.Length;
    }

    public override void WriteByte(byte value)
    {
        Span<byte> single = [value];
        _hash.AppendData(single);
        BytesWritten++;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>A Trial was queued with a gold-doubled waiver line that cannot be read, so its report cannot be judged.</summary>
public sealed class TrialGoldDoubledWaiversUnreadableException(string message) : InvalidOperationException(message);
