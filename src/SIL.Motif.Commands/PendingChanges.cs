using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands.Store;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Owns the one persistent Draft shared by every page and the CLI.</summary>
public static class PendingChanges
{
    public const string DraftName = "pending-changes";

    /// <summary>Names the Assessment and the two Baselines, so the person knows which run to repeat.</summary>
    private static string StaleAssessmentMessage(string assessmentId, BaselineToken? assessed, BaselineToken current) =>
        $"Assessment {assessmentId} was run on the Baseline captured {assessed?.CapturedUtc ?? "at an unreadable time"}, " +
        $"not the current Baseline captured {current.CapturedUtc}; run the Assessment again.";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    public static CommandOutcome<PendingChangesSnapshot> Load(PendingChangesRequest request) =>
        ProjectStoreCommand.ReadExisting(request.FwDataPath,
            request.ProposalId is null ? CommandOutcome<PendingChangesSnapshot>.Success(new(null, "none", [], [])) : CommandOutcome<PendingChangesSnapshot>.Refused(ProposalCommands.ProposalLoadRefusal(new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found."))),
            (database, project) =>
        {
            var repository = new ProposalRepository(database);
            if (!TryResolve(repository, request.ProposalId, out _, out var targetRefusal))
                return CommandOutcome<PendingChangesSnapshot>.Refused(targetRefusal);
            return CommandOutcome<PendingChangesSnapshot>.Success(
                Snapshot(database, project, repository, persistFitState: false, proposalId: request.ProposalId));
        });

    internal static PendingChangesSnapshot ReadForSelection(MotifDatabase database, ProjectLocator project) =>
        Snapshot(database, project, new ProposalRepository(database), persistFitState: false);

    // Cites no Guide section (#1310): this records opinions on wordform analyses and changes no grammar.
    public static CommandOutcome<PendingChangesSnapshot> Put(PutPendingChangeRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var repository = new ProposalRepository(database);
            if (!TryResolve(repository, request.ProposalId, out var target, out var targetRefusal))
                return CommandOutcome<PendingChangesSnapshot>.Refused(targetRefusal);
            var current = target.Current;
            if (Revision(current?.ProposalJson) != request.ExpectedRevision)
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("changeId", request.Change.ChangeId), ("expectedRevision", request.ExpectedRevision));
            var change = request.Change;
            if (string.IsNullOrWhiteSpace(change.ChangeId) || string.IsNullOrWhiteSpace(change.Word))
                return Refuse("change.invalid-identity", "A change id and word are required.",
                    ("changeId", change.ChangeId), ("wordformId", change.WordformId));
            if (change.Occurrence is not null && change.Kind is not
                (AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or AnalysisChangeKinds.Candidate))
                return Refuse("change.occurrence-unavailable",
                    "Only an analysis opinion change can carry an occurrence anchor.",
                    ("changeId", change.ChangeId));
            if (change.Kind is AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or AnalysisChangeKinds.Candidate &&
                change.StoredAnalysisId is null && change.ReadingIndex is null)
                return Refuse("change.analysis-identity-required",
                    "Choose one analysis explicitly before changing its opinion.", ("changeId", change.ChangeId));
            if (change.Kind == AnalysisChangeKinds.RemoveAnalysis && change.StoredAnalysisId is null)
                return Refuse("change.analysis-identity-required",
                    "Choose one stored analysis to remove.", ("changeId", change.ChangeId));
            if ((change.Kind == AnalysisChangeKinds.AddCandidate ||
                 change.StoredAnalysisId is null && change.Kind is
                     AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or AnalysisChangeKinds.Candidate) &&
                change.AssessmentId is null)
                return Refuse("change.assessment-required",
                    "Name the Assessment that produced the chosen parser reading.",
                    ("changeId", change.ChangeId));
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            if (baseline is null)
                return Refuse("change.baseline-missing", Queries.BaselineAdvice.Missing("The project has no Baseline yet, so changes cannot be collected.", project.FullFwDataPath),
                    ("changeId", change.ChangeId));
            if (request.ExpectedContext?.Trial is { } trial &&
                (request.ProposalId is null || !IsTrialOf(trial, target)))
                return Refuse("texts.evidence-changed", "The Trial belongs to another Proposal. Reload it and try again.",
                    ("changeId", change.ChangeId));
            if (request.ExpectedContext is { } expectedContext &&
                !repository.IsCurrentExpectedContext(ProjectWorkspaceKey.Compute(project), expectedContext))
                return Refuse("texts.evidence-changed", "The saved Selection evidence changed. Reload it and try again.",
                    ("changeId", change.ChangeId));

            var draft = LoadDraft(current);
            using var baselineReader = LoadBaselineCache(baseline.FwDataPath);
            var cache = baselineReader.Cache;
            var saved = ComposeAndSave(cache, database, repository, target, draft, change, baseline, project,
                request.ExpectedRevision, request.ExpectedContext, actor);
            if (!saved.Succeeded)
                return CommandOutcome<PendingChangesSnapshot>.Refused(saved.Refusal!);
            var details = saved.Value!;
            return CommandOutcome<PendingChangesSnapshot>.Success(
                Snapshot(database, project, repository, fitCache: cache, fitCacheBaseline: baseline,
                    proposalId: request.ProposalId) with
                {
                    SkippedWord = details.SkippedWord,
                    ReplacedChangeId = details.ReplacedChangeId,
                    CancelledChangeId = details.CancelledChangeId,
                });
        });
    }

    // Cites no Guide section (#1310): this records opinions on wordform analyses and changes no grammar.
    public static CommandOutcome<PendingChangesSnapshot> RemoveAnalysis(RemoveAnalysisRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        if (request.AnalysisId is { } analysisId && request.TextId is null && request.AnalysisIds is null)
        {
            if (request.ChangeId is null || request.WordformId is null || request.Word is null)
                return Refuse("change.analysis-identity-required", "A change id, wordform, word, and analysis are required.");
            return Put(new PutPendingChangeRequest(request.FwDataPath, request.ProductVersion, request.ExpectedRevision,
                new ChangeIntent(request.ChangeId, AnalysisChangeKinds.RemoveAnalysis, request.WordformId,
                    request.Word, StoredAnalysisId: analysisId), request.ProposalId), actor);
        }

        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var repository = new ProposalRepository(database);
            if (!TryResolve(repository, request.ProposalId, out var target, out var targetRefusal))
                return CommandOutcome<PendingChangesSnapshot>.Refused(targetRefusal);
            var current = target.Current;
            if (Revision(current?.ProposalJson) != request.ExpectedRevision)
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("expectedRevision", request.ExpectedRevision));
            if ((request.TextId is null ? 0 : 1) + (request.AnalysisIds is null ? 0 : 1) != 1)
                return Refuse("change.scope-invalid", "Choose a list of analyses or one Text to remove analyses from.");
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            if (baseline is null)
                return Refuse("change.baseline-missing", Queries.BaselineAdvice.Missing("The project has no Baseline yet, so analysis removals cannot be collected.", project.FullFwDataPath));
            using var baselineReader = LoadBaselineCache(baseline.FwDataPath);
            var cache = baselineReader.Cache;
            var targets = new List<IWfiAnalysis>();
            if (request.TextId is { } textId)
            {
                var textWords = new BaselineRepository(database).GetCurrentTextWords(
                    ProjectWorkspaceKey.Compute(project), [textId]);
                if (textWords is null || textWords.Baseline.Token != baseline.Token ||
                    textWords.Projection.Texts.All(text => text.TextId != textId))
                    return Refuse("change.text-unavailable", "The selected Text is not in the current Baseline.",
                        ("textId", textId.ToString("D")));
                var text = cache.ServiceLocator.GetInstance<ITextRepository>().AllInstances()
                    .SingleOrDefault(item => item.Guid == textId);
                if (text is null)
                    return Refuse("change.text-unavailable", "The selected Text is no longer in the project.",
                        ("textId", textId.ToString("D")));
                foreach (var segment in text.ContentsOA?.ParagraphsOS.OfType<IStTxtPara>()
                             .SelectMany(paragraph => paragraph.SegmentsOS) ?? [])
                foreach (var item in segment.AnalysesRS)
                {
                    var analysis = item switch
                    {
                        IWfiAnalysis direct => direct,
                        IWfiGloss gloss => gloss.Owner as IWfiAnalysis,
                        _ => null,
                    };
                    if (analysis is not null) targets.Add(analysis);
                }
            }
            else
            {
                foreach (var id in request.AnalysisIds!.Distinct(StringComparer.Ordinal))
                {
                    if (!CanonicalId.TryParse(id, out var canonical) ||
                        !cache.ServiceLocator.ObjectRepository.TryGetObject(canonical.ToGuid(), out var item) ||
                        item is not IWfiAnalysis analysis)
                        return Refuse("change.stored-analysis-missing", "A selected analysis is no longer in the project.",
                            ("analysisId", id));
                    targets.Add(analysis);
                }
            }
            targets = targets.DistinctBy(item => item.Guid).ToList();
            if (targets.Count == 0)
                return Refuse("change.no-effect", "The selected Text contains no stored analyses to remove.");

            var draft = LoadDraft(current);
            var existingOperations = draft.Operations.Count == 0 ? Array.Empty<OperationEnvelope>() :
                ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft)).Operations;
            var additions = new List<(OperationEnvelope Operation, ChangeFitFingerprint Fingerprint,
                string ChangeId, IWfiAnalysis Analysis, IWfiWordform Wordform, string Form, ParseAnalysis Reading)>();
            var token = JsonSerializer.Serialize(baseline.Token, JsonOptions);
            foreach (var analysis in targets)
            {
                if (analysis.Owner is not IWfiWordform wordform)
                    return Refuse("change.analysis-owner-invalid", "A selected analysis is not owned by a wordform.",
                        ("analysisId", CanonicalId.FromGuid(analysis.Guid).Value));
                var wordformId = CanonicalId.FromGuid(wordform.Guid);
                var analysisId = CanonicalId.FromGuid(analysis.Guid);
                var form = wordform.Form.VernacularDefaultWritingSystem?.Text ?? "";
                var changeId = DerivedIdentity.Derive("pending-change-remove-analysis", wordformId.Value, analysisId.Value).Value;
                var reading = new ParseAnalysis(analysis.MorphBundlesOS.Select(bundle => new ParseMorph(
                    bundle.MorphRA?.Guid.ToString("D"), bundle.MsaRA?.Guid.ToString("D"),
                    bundle.InflTypeRA?.Guid.ToString("D"),
                    bundle.MorphRA is null ? bundle.Form.VernacularDefaultWritingSystem?.Text : null)).ToArray());
                IReadOnlyList<OperationEnvelope> operations;
                try
                {
                    operations = AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
                        AnalysisChangeKinds.RemoveAnalysis, wordformId, null, analysisId, changeId));
                }
                catch (Exception exception) when (exception is InvalidOperationException or FormatException)
                {
                    return Refuse("change.cannot-compose", exception.Message,
                        ("analysisId", analysisId.Value));
                }
                var fingerprint = new ChangeFitFingerprint(wordformId.Value, analysisId.Value,
                    form.Normalize(NormalizationForm.FormD), token, ChangeFitPreflight.ContentDigest(analysis),
                    ChangeFitPreflight.ReadingDigest(reading), reading,
                    analysis.GetAgentOpinion(cache.LangProject.DefaultUserAgent).ToString());
                additions.Add((operations[0], fingerprint, changeId, analysis, wordform, form, reading));
            }
            // Finalize stays the backstop for text-create dependencies; only slots are checked here.
            if (ProposalOperationSlotValidator.FindConflict(existingOperations.Concat(additions.Select(item => item.Operation)))
                is { } collision)
                return Refuse("change.slot-occupied", "Another change already addresses one of these analyses.",
                    ("operationId", collision.Existing.OperationId.Value));

            foreach (var addition in additions)
            {
                draft.Operations.Add(ToDraft(addition.Operation, addition.Fingerprint, addition.ChangeId));
                draft.ContractVersions[OperationKind.GetGroup(addition.Operation.Kind)] = "1.0";
                var intent = new ChangeIntent(addition.ChangeId, AnalysisChangeKinds.RemoveAnalysis,
                    CanonicalId.FromGuid(addition.Wordform.Guid).Value, addition.Form,
                    StoredAnalysisId: CanonicalId.FromGuid(addition.Analysis.Guid).Value);
                AddComposerProvenance(draft, actor, new
                {
                    composer = "AnalysisChange", changeId = addition.ChangeId,
                    kind = AnalysisChangeKinds.RemoveAnalysis, wordformId = intent.WordformId,
                    word = addition.Form, storedAnalysisId = intent.StoredAnalysisId,
                    displayAnalyses = DisplayAnalyses(database, cache,
                        Path.GetFileNameWithoutExtension(baseline.FwDataPath), addition.Wordform,
                        intent, null),
                    operationIds = new[] { addition.Operation.OperationId.Value },
                });
            }
            var saved = SaveDraft(database, repository, target, draft, actor);
            if (!saved)
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("expectedRevision", request.ExpectedRevision));
            return CommandOutcome<PendingChangesSnapshot>.Success(Snapshot(database, project, repository, proposalId: request.ProposalId));
        });
    }

    // Cites no Guide section (#1310): this records opinions on wordform analyses and changes no grammar.
    public static CommandOutcome<PendingChangesSnapshot> AcceptNewSet(AcceptNewSetRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var repository = new ProposalRepository(database);
            if (!TryResolve(repository, request.ProposalId, out var target, out var targetRefusal))
                return CommandOutcome<PendingChangesSnapshot>.Refused(targetRefusal);
            var current = target.Current;
            if (Revision(current?.ProposalJson) != request.ExpectedRevision)
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("assessmentId", request.AssessmentId), ("expectedRevision", request.ExpectedRevision));
            if ((request.WordformId is not null ? 1 : 0) + (request.TextId is not null ? 1 : 0) +
                (request.Selection ? 1 : 0) != 1)
                return Refuse("change.scope-invalid", "Choose one wordform, one Selection, or one Text.",
                    ("assessmentId", request.AssessmentId));

            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            if (baseline is null)
                return Refuse("change.baseline-missing", Queries.BaselineAdvice.Missing("The project has no Baseline yet, so parser readings cannot be accepted.", project.FullFwDataPath),
                    ("assessmentId", request.AssessmentId));
            AssessmentRecord assessment;
            try { assessment = new AssessmentRepository(database).Get(request.AssessmentId); }
            catch (KeyNotFoundException)
            {
                return Refuse("change.assessment-missing", "The Assessment is unavailable.",
                    ("assessmentId", request.AssessmentId));
            }
            if (assessment.Kind != AssessmentKind.Coverage.ToStoredKind())
                return Refuse("change.assessment-kind",
                    "Accept the new set requires an Assessment that parses every word. Run a complete Assessment first.",
                    ("assessmentId", request.AssessmentId));
            BaselineToken? assessmentBaseline;
            try
            {
                assessmentBaseline = JsonSerializer.Deserialize<BaselineToken>(assessment.BaselineToken, JsonOptions);
            }
            catch (Exception exception) when (exception is JsonException or ArgumentException)
            {
                assessmentBaseline = null;
            }
            if (assessmentBaseline != baseline.Token)
                return Refuse("change.assessment-stale", StaleAssessmentMessage(request.AssessmentId, assessmentBaseline, baseline.Token),
                    ("assessmentId", request.AssessmentId));

            using var baselineReader = LoadBaselineCache(baseline.FwDataPath);
            var cache = baselineReader.Cache;
            var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
            var selected = new List<IWfiWordform>();
            if (request.WordformId is { } wordformId)
            {
                if (!CanonicalId.TryParse(wordformId, out var canonical) ||
                    !cache.ServiceLocator.ObjectRepository.TryGetObject(canonical.ToGuid(), out var item) ||
                    item is not IWfiWordform wordform)
                    return Refuse("change.wordform-missing", "The selected wordform is no longer in the project.",
                        ("wordformId", wordformId));
                selected.Add(wordform);
            }
            else if (request.TextId is { } textId)
            {
                var textWords = new BaselineRepository(database).GetCurrentTextWords(
                    ProjectWorkspaceKey.Compute(project), [textId]);
                if (textWords is null || textWords.Baseline.Token != baseline.Token ||
                    textWords.Projection.Texts.All(text => text.TextId != textId))
                    return Refuse("change.text-unavailable", "The selected Text is not in the current Baseline.",
                        ("textId", textId.ToString("D")));
                foreach (var id in textWords.Projection.Texts.SelectMany(text => text.Lines)
                             .SelectMany(line => line.Tokens).Select(token => token.WordformId)
                             .OfType<Guid>().Distinct())
                    selected.Add(wordforms.GetObject(id));
            }
            else
            {
                foreach (var form in assessment.Selection.Words)
                {
                    var matches = wordforms.AllInstances().Where(item =>
                        (item.Form.VernacularDefaultWritingSystem?.Text ?? "")
                            .Normalize(NormalizationForm.FormD) == form.Normalize(NormalizationForm.FormD))
                        .Take(2).ToArray();
                    if (matches.Length != 1)
                        return Refuse(matches.Length == 0 ? "change.wordform-missing" : "change.wordform-ambiguous",
                            matches.Length == 0 ? "A selected word isn't in the FieldWorks project."
                                : "More than one wordform matches a word in the Selection.",
                            ("word", form), ("assessmentId", request.AssessmentId));
                    selected.Add(matches[0]);
                }
            }

            var assessmentWords = assessment.Words ?? [];
            var prepared = new List<(IWfiWordform Wordform, string Form, IReadOnlyList<ParseAnalysis> Readings)>();
            foreach (var wordform in selected.DistinctBy(item => item.Guid))
            {
                var form = wordform.Form.VernacularDefaultWritingSystem?.Text ?? "";
                var matching = assessmentWords.Where(item => item.Word.Normalize(NormalizationForm.FormD) ==
                    form.Normalize(NormalizationForm.FormD)).Take(2).ToArray();
                if (matching.Length != 1)
                    return Refuse("change.assessment-word-missing",
                        "The Assessment does not contain exactly one result for a selected word.",
                        ("word", form), ("assessmentId", request.AssessmentId));
                var word = matching[0];
                if (!word.Outcome.TryParseStoredOutcome(out var outcome) || word.IsIncomplete ||
                    outcome is WordOutcome.Capped or WordOutcome.MemoryCapped or WordOutcome.TimedOut or WordOutcome.Skipped ||
                    word.Morphology is not { } morphology || morphology.Capped || morphology.TimedOut ||
                    morphology.InvalidShape || morphology.Unavailable.Count > 0)
                    return Refuse("change.assessment-incomplete",
                        $"The Assessment did not finish parsing '{form}'. Run a complete Assessment before accepting its new set.",
                        ("word", form), ("assessmentId", request.AssessmentId));
                prepared.Add((wordform, form, morphology.Analyses));
            }

            var draft = LoadDraft(current);
            var existing = draft.Operations.Count == 0 ? Array.Empty<OperationEnvelope>() :
                ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft)).Operations;
            var additions = new List<(OperationEnvelope Operation, ChangeFitFingerprint Fingerprint,
                string ChangeId, IWfiWordform Wordform, string Form, ParseAnalysis Reading)>();
            var taken = TakenIds(repository, draft);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (wordform, form, readings) in prepared)
            foreach (var reading in readings)
            {
                var wordformKey = CanonicalId.FromGuid(wordform.Guid).Value;
                var readingDigest = ChangeFitPreflight.ReadingDigest(reading);
                if (!seen.Add(wordformKey + ":" + readingDigest) ||
                    wordform.AnalysesOC.Any(analysis => AnalysisChangeComposer.Matches(analysis, reading)) ||
                    draft.Operations.Any(operation => operation.Extensions is { ValueKind: JsonValueKind.Object } extensions &&
                        extensions.TryGetProperty("changeFit", out var fit) && fit.ValueKind == JsonValueKind.Object &&
                        Property(fit, "wordformId") == wordformKey &&
                        Property(fit, "readingContentDigest") == readingDigest))
                    continue;
                var changeId = DerivedIdentity.Derive("pending-change-add-candidate", wordformKey, readingDigest).Value;
                IReadOnlyList<OperationEnvelope> operations;
                try
                {
                    operations = AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
                        AnalysisChangeKinds.AddCandidate, CanonicalId.Parse(wordformKey), reading,
                        ChangeId: changeId, IsTaken: taken));
                }
                catch (Exception exception) when (exception is InvalidOperationException or FormatException)
                {
                    return Refuse("change.cannot-compose", exception.Message,
                        ("word", form), ("assessmentId", request.AssessmentId));
                }
                var token = JsonSerializer.Serialize(baseline.Token, JsonOptions);
                foreach (var operation in operations)
                    additions.Add((operation, new ChangeFitFingerprint(wordformKey, null,
                        form.Normalize(NormalizationForm.FormD), token, ReadingContentDigest: readingDigest,
                        Reading: reading), changeId, wordform, form, reading));
            }
            if (additions.Count == 0)
                return CommandOutcome<PendingChangesSnapshot>.Success(Snapshot(database, project, repository, proposalId: request.ProposalId));
            // Finalize stays the backstop for text-create dependencies; only slots are checked here.
            if (ProposalOperationSlotValidator.FindConflict(existing.Concat(additions.Select(item => item.Operation)))
                is { } collision)
                return Refuse("change.slot-occupied", "Another change already addresses one of these readings.",
                    ("assessmentId", request.AssessmentId), ("operationId", collision.Existing.OperationId.Value));

            var groupId = CanonicalId.Mint().Value;
            foreach (var addition in additions)
            {
                draft.Operations.Add(ToDraft(addition.Operation, addition.Fingerprint, addition.ChangeId));
                draft.ContractVersions[OperationKind.GetGroup(addition.Operation.Kind)] = "1.0";
            }
            foreach (var group in additions.GroupBy(item => item.ChangeId, StringComparer.Ordinal))
            {
                var addition = group.First();
                var intent = new ChangeIntent(addition.ChangeId, AnalysisChangeKinds.AddCandidate,
                    CanonicalId.FromGuid(addition.Wordform.Guid).Value, addition.Form,
                    AssessmentId: request.AssessmentId, Reading: addition.Reading);
                AddComposerProvenance(draft, actor, new
                {
                    composer = "AnalysisChange", changeId = addition.ChangeId, groupId,
                    kind = AnalysisChangeKinds.AddCandidate, wordformId = intent.WordformId,
                    word = addition.Form, assessmentId = request.AssessmentId,
                    displayAnalyses = DisplayAnalyses(database, cache,
                        Path.GetFileNameWithoutExtension(baseline.FwDataPath), addition.Wordform,
                        intent, addition.Reading),
                    operationIds = group.Select(item => item.Operation.OperationId.Value).ToArray(),
                });
            }
            var saved = SaveDraft(database, repository, target, draft, actor);
            if (!saved)
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("assessmentId", request.AssessmentId), ("expectedRevision", request.ExpectedRevision));
            return CommandOutcome<PendingChangesSnapshot>.Success(Snapshot(database, project, repository, proposalId: request.ProposalId));
        });
    }

    private static CommandOutcome<PutDetails> ComposeAndSave(LcmCache cache, MotifDatabase database,
        ProposalRepository repository, DraftTarget target, DraftDocument draft,
        ChangeIntent change, BaselineRecord baseline, ProjectLocator project, string expectedRevision,
        ExpectedContext? expectedContext, Actor actor)
    {
        IWfiWordform wordform;
        try
        {
            var words = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
            if (string.IsNullOrWhiteSpace(change.WordformId))
            {
                var matches = words.AllInstances().Where(item =>
                    (item.Form.VernacularDefaultWritingSystem?.Text ?? "")
                        .Normalize(NormalizationForm.FormD) == change.Word.Normalize(NormalizationForm.FormD))
                    .Take(2).ToArray();
                if (matches.Length == 0)
                    return RefusePut("change.wordform-missing", "The selected wordform is no longer in the project.",
                        ("changeId", change.ChangeId), ("word", change.Word));
                if (matches.Length > 1)
                    return RefusePut("change.wordform-ambiguous", "More than one wordform has this form.",
                        ("changeId", change.ChangeId), ("word", change.Word));
                wordform = matches[0];
            }
            else wordform = words.GetObject(CanonicalId.Parse(change.WordformId).ToGuid());
        }
        catch (Exception exception) when (exception is FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return RefusePut("change.wordform-missing", "The selected wordform is no longer in the project.",
                ("changeId", change.ChangeId), ("wordformId", change.WordformId));
        }
        change = change with { WordformId = CanonicalId.FromGuid(wordform.Guid).Value };
        var form = wordform.Form.VernacularDefaultWritingSystem?.Text ?? "";
        if (form.Normalize(NormalizationForm.FormD) != change.Word.Normalize(NormalizationForm.FormD))
            return RefusePut("change.wordform-changed", "The selected wordform changed its form.",
                ("changeId", change.ChangeId), ("wordformId", change.WordformId));

        OccurrenceFitEvidence? occurrenceEvidence = null;
        if (change.Occurrence is { } anchor)
        {
            var textWords = new BaselineRepository(database).GetCurrentTextWords(
                ProjectWorkspaceKey.Compute(project), [anchor.TextId]);
            if (textWords is null)
                return RefusePut("change.occurrence-unavailable",
                    "The selected Text is not in the current Baseline.",
                    ("changeId", change.ChangeId), ("wordformId", change.WordformId));
            if (textWords.Baseline.Token != baseline.Token)
                return RefusePut("change.refresh-required", "Refresh the project before collecting changes.",
                    ("changeId", change.ChangeId), ("wordformId", change.WordformId));
            if (!OccurrenceFitEvidenceResolver.TryCapture(textWords.Projection, anchor,
                    out occurrenceEvidence, out var reason))
                return RefusePut("change.occurrence-unavailable", reason,
                    ("changeId", change.ChangeId), ("wordformId", change.WordformId));
            if (!occurrenceEvidence!.ParseIsCurrent)
                return RefusePut("change.occurrence-unavailable", "The paragraph parse is not current.",
                    ("changeId", change.ChangeId), ("wordformId", change.WordformId));
            if (occurrenceEvidence.WordformId != change.WordformId)
                return RefusePut("change.occurrence-wordform-mismatch",
                    "The selected occurrence belongs to a different wordform.",
                    ("changeId", change.ChangeId), ("wordformId", change.WordformId));
        }

        if (change.Kind == AnalysisChangeKinds.AddCandidate &&
            draft.ComposerProvenance.Any(entry => Property(entry, "wordformId") == change.WordformId &&
                Property(entry, "kind") is AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or
                    AnalysisChangeKinds.Candidate))
        {
            return CommandOutcome<PutDetails>.Success(new PutDetails(change.Word, null, null));
        }

        var reading = change.Reading;
        if (reading is null && change.StoredAnalysisId is { } storedId)
        {
            IWfiAnalysis? stored;
            try
            {
                var guid = CanonicalId.Parse(storedId).ToGuid();
                stored = wordform.AnalysesOC.SingleOrDefault(item => item.Guid == guid);
            }
            catch (Exception exception) when (exception is FormatException or InvalidOperationException)
            {
                stored = null;
            }
            if (stored is null)
                return RefusePut("change.stored-analysis-missing", "The chosen analysis is no longer under this wordform.",
                    ("changeId", change.ChangeId), ("wordformId", change.WordformId),
                    ("storedAnalysisId", storedId));
            reading = new ParseAnalysis(stored.MorphBundlesOS.Select(bundle => new ParseMorph(
                bundle.MorphRA?.Guid.ToString("D"), bundle.MsaRA?.Guid.ToString("D"),
                bundle.InflTypeRA?.Guid.ToString("D"),
                bundle.MorphRA is null ? bundle.Form.VernacularDefaultWritingSystem?.Text : null)).ToArray());
        }
        if (change.AssessmentId is { } assessmentId)
        {
            try
            {
                var assessment = new AssessmentRepository(database).Get(assessmentId);
                BaselineToken? assessmentBaseline;
                try
                {
                    assessmentBaseline = JsonSerializer.Deserialize<BaselineToken>(
                        assessment.BaselineToken, JsonOptions);
                }
                catch (Exception exception) when (exception is JsonException or ArgumentException)
                {
                    assessmentBaseline = null;
                }
                if (assessmentBaseline != baseline.Token)
                    return RefusePut("change.assessment-stale", StaleAssessmentMessage(assessmentId, assessmentBaseline, baseline.Token),
                        ("changeId", change.ChangeId), ("wordformId", change.WordformId),
                        ("assessmentId", assessmentId));
                var word = assessment.Words?.SingleOrDefault(item =>
                    item.Word.Normalize(NormalizationForm.FormD) == form.Normalize(NormalizationForm.FormD));
                if (change.StoredAnalysisId is null && CarriesReading(change.Kind) &&
                    (reading is null || (change.ReadingIndex is { } index
                        ? index < 0 || index >= (word?.Morphology?.Analyses.Count ?? 0) ||
                          ChangeFitPreflight.ReadingDigest(word!.Morphology!.Analyses[index]) !=
                          ChangeFitPreflight.ReadingDigest(reading)
                        : word?.Morphology?.Analyses.Any(item =>
                            ChangeFitPreflight.ReadingDigest(item) == ChangeFitPreflight.ReadingDigest(reading)) != true)))
                    return RefusePut("change.reading-missing", "The chosen reading is absent from the Assessment.",
                        ("changeId", change.ChangeId), ("wordformId", change.WordformId),
                        ("assessmentId", assessmentId));
            }
            catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException)
            {
                return RefusePut("change.assessment-missing", "The Assessment is unavailable.",
                    ("changeId", change.ChangeId), ("assessmentId", assessmentId));
            }
        }
        if (CarriesReading(change.Kind) && reading is null)
            return RefusePut("change.reading-missing", "Choose an exact reading for this change.",
                ("changeId", change.ChangeId), ("wordformId", change.WordformId));

        var occupied = draft.Operations.Select(operation =>
        {
            if (operation.Extensions is not { ValueKind: JsonValueKind.Object } extensions ||
                !extensions.TryGetProperty("changeFit", out var fit) ||
                fit.ValueKind != JsonValueKind.Object) return (ChangeId: (string?)null, Fits: false);
            return (ChangeId: ChangeIdOf(operation), Fits:
                Property(fit, "wordformId") == change.WordformId &&
                (change.Kind == AnalysisChangeKinds.RemoveAnalysis
                    ? Property(fit, "analysisId") == change.StoredAnalysisId
                    : reading is not null && Property(fit, "readingContentDigest") ==
                      ChangeFitPreflight.ReadingDigest(reading)));
        }).FirstOrDefault(item => item.Fits);
        if (occupied.Fits && occupied.ChangeId is null)
            return RefusePut("change.slot-occupied", "An unmapped change addresses this word and reading.",
                ("changeId", change.ChangeId), ("wordformId", change.WordformId));
        var priorKind = draft.ComposerProvenance.Where(entry => ChangeIdOf(entry) == occupied.ChangeId)
            .Select(entry => Property(entry, "kind")).LastOrDefault();
        var cancelUnstoredChoice = change.Kind == AnalysisChangeKinds.Candidate && occupied.Fits &&
            priorKind is AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or
                AnalysisChangeKinds.Candidate or AnalysisChangeKinds.AddCandidate &&
            !wordform.AnalysesOC.Any(analysis => AnalysisChangeComposer.Matches(analysis, reading!));
        IReadOnlyList<OperationEnvelope> operations;
        try
        {
            operations = cancelUnstoredChoice ? [] : AnalysisChangeComposer.Build(cache,
                new AnalysisChangeIntent(change.Kind, CanonicalId.Parse(change.WordformId), reading,
                    change.StoredAnalysisId is null ? null : CanonicalId.Parse(change.StoredAnalysisId),
                    change.ChangeId, CreatedInProposal(draft), TakenIds(repository, draft)));
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException)
        {
            return RefusePut("change.cannot-compose", exception.Message,
                ("changeId", change.ChangeId), ("wordformId", change.WordformId));
        }
        if (actor.IsAgent && ProposalCommands.AgentApprovalRefusal(operations) is { } approval)
            return CommandOutcome<PutDetails>.Refused(approval);
        var removed = RemoveChange(draft, change.ChangeId);
        if (occupied.ChangeId is { } occupiedId && occupiedId != change.ChangeId)
            removed += RemoveChange(draft, occupiedId);
        PruneContractVersions(draft);
        if (operations.Count == 0 && removed == 0)
            return RefusePut("change.no-effect", "The chosen analysis already has that state.",
                ("changeId", change.ChangeId));
        var existingOperations = draft.Operations.Count == 0
            ? Array.Empty<OperationEnvelope>()
            : ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft)).Operations;
        // Finalize stays the backstop for text-create dependencies; only slots are checked here.
        if (ProposalOperationSlotValidator.FindConflict(existingOperations.Concat(operations)) is { } collision)
        {
            var existingChangeId = collision.Existing.Extensions is { ValueKind: JsonValueKind.Object } extension &&
                extension.TryGetProperty("changeId", out var id) ? id.GetString() : null;
            return RefusePut("change.slot-occupied", "Another change already addresses that project slot.",
                ("changeId", change.ChangeId), ("existingChangeId", existingChangeId),
                ("wordformId", change.WordformId));
        }
        var token = JsonSerializer.Serialize(baseline.Token, JsonOptions);
        foreach (var operation in operations)
        {
            var analysis = operation.Target is { } entity
                ? wordform.AnalysesOC.FirstOrDefault(item => item.Guid == entity.ToGuid()) : null;
            var fingerprint = new ChangeFitFingerprint(change.WordformId,
                analysis is null ? null : CanonicalId.FromGuid(analysis.Guid).Value,
                form.Normalize(NormalizationForm.FormD), token,
                analysis is null ? null : ChangeFitPreflight.ContentDigest(analysis),
                reading is null ? null : ChangeFitPreflight.ReadingDigest(reading), reading,
                analysis?.GetAgentOpinion(cache.LangProject.DefaultUserAgent).ToString(),
                operation.Kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus
                    ? wordform.SpellingStatus : null, occurrenceEvidence);
            draft.Operations.Add(ToDraft(operation, fingerprint, change.ChangeId));
            draft.ContractVersions[OperationKind.GetGroup(operation.Kind)] = "1.0";
        }
        if (operations.Count > 0)
            AddComposerProvenance(draft, actor, new
            {
                composer = "AnalysisChange", change.ChangeId, change.Kind, change.WordformId,
                change.Word, change.AssessmentId, change.DisplayReading, change.StoredAnalysisId, change.ReadingIndex,
                change.OriginPage, groupId = change.GroupId,
                displayAnalyses = DisplayAnalyses(database, cache, Path.GetFileNameWithoutExtension(
                    baseline.FwDataPath), wordform, change, reading),
                operationIds = operations.Select(operation => operation.OperationId.Value).ToArray(),
            });
        var saved = SaveDraft(database, repository, target, draft, actor, expectedContext,
            expectedContext is null ? null : ProjectWorkspaceKey.Compute(project));
        if (!saved)
        {
            if (expectedContext is not null)
                return RefusePut("texts.evidence-changed", "The saved Selection evidence changed. Reload it and try again.",
                    ("changeId", change.ChangeId));
            return RefusePut("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                ("changeId", change.ChangeId), ("expectedRevision", expectedRevision));
        }
        var replacedChangeId = operations.Count > 0 && occupied.ChangeId != change.ChangeId
            ? occupied.ChangeId : null;
        var cancelledChangeId = operations.Count == 0 && removed > 0
            ? occupied.ChangeId ?? change.ChangeId : null;
        return CommandOutcome<PutDetails>.Success(
            new PutDetails(null, replacedChangeId, cancelledChangeId));
    }

    // A new analysis never takes a Draft id or an id an applied Proposal created.
    private static Func<CanonicalId, bool> TakenIds(ProposalRepository repository, DraftDocument draft)
    {
        var applied = new Lazy<IReadOnlySet<string>>(repository.ListAppliedEntityIds);
        var inDraft = draft.Operations.SelectMany(operation => new[] { operation.OperationId, operation.EntityId, operation.Target }
            .OfType<string>()).ToHashSet(StringComparer.Ordinal);
        return id => inDraft.Contains(id.Value) || applied.Value.Contains(id.Value);
    }

    private static IReadOnlyDictionary<CanonicalId, CanonicalId> CreatedInProposal(DraftDocument draft) =>
        draft.Operations.Where(operation => operation.EntityId is not null)
            .GroupBy(operation => CanonicalId.Parse(operation.EntityId!))
            .ToDictionary(group => group.Key, group => CanonicalId.Parse(group.First().OperationId));

    private sealed record PutDetails(string? SkippedWord, string? ReplacedChangeId, string? CancelledChangeId);

    // Cites no Guide section (#1310): this records opinions on wordform analyses and changes no grammar.
    public static CommandOutcome<PendingChangesSnapshot> Remove(RemovePendingChangeRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            var selectors = (request.ChangeId is null ? 0 : 1) + (request.ChangeIds is null ? 0 : 1) + (request.AllAgentStaged ? 1 : 0);
            if (selectors != 1 || request.ChangeIds is { Count: 0 })
                return Refuse(RefusalCodes.ChangeScopeInvalid,
                    "Name the changes to remove with exactly one of --change-id <id>, --change-ids <id,id,...> or --all-agent-staged.");
            var repository = new ProposalRepository(database);
            if (!TryResolve(repository, request.ProposalId, out var target, out var targetRefusal))
                return CommandOutcome<PendingChangesSnapshot>.Refused(targetRefusal);
            var current = target.Current;
            var label = request.ChangeId ?? (request.ChangeIds is { } named ? string.Join(",", named) : "--all-agent-staged");
            if (Revision(current?.ProposalJson) != request.ExpectedRevision)
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("changeId", label), ("expectedRevision", request.ExpectedRevision));
            if (current is null)
                return Refuse("change.not-found", "The change is not in the pending Draft.",
                    ("changeId", label));
            var draft = ParseDraft(current.ProposalJson!);
            string[] ids = request.AllAgentStaged ? AllChangeIds(draft)
                : [.. (request.ChangeIds ?? [request.ChangeId!]).Distinct(StringComparer.Ordinal)];
            string[]? removedUnknownAuthor = null;
            var person = new List<string>();
            var unknown = new List<string>();
            foreach (var id in ids)
            {
                var (p, u) = NotAgentStaged(draft, id);
                person.AddRange(p);
                unknown.AddRange(u);
            }
            if (request.AllAgentStaged && !actor.IsAgent)
            {
                // A person's bulk call takes what an agent staged and leaves the rest.
                var excluded = person.Concat(unknown).ToHashSet(StringComparer.Ordinal);
                ids = [.. ids.Where(id => !excluded.Contains(id))];
                person.Clear();
                unknown.Clear();
            }
            if (actor.IsAgent)
            {
                var personIds = person.Distinct(StringComparer.Ordinal).ToArray();
                var unknownIds = unknown.Distinct(StringComparer.Ordinal).ToArray();
                // A person's setting opens unknown-author changes only; a change a person staged still needs a person.
                var mayRemoveUnknown = false;
                if (unknownIds.Length > 0)
                {
                    try { mayRemoveUnknown = new ProjectConfigurationReader().Read(project).MayRemoveUnknownAuthor; }
                    catch (ProjectConfigurationException exception)
                    {
                        return Refuse("config.invalid", exception.Message,
                            ("configPath", ProjectConfigurationReader.PathFor(project)));
                    }
                }
                if (personIds.Length > 0 || (unknownIds.Length > 0 && !mayRemoveUnknown))
                    return Refuse(RefusalCodes.AgentHumanOnly,
                        "An agent removes only changes an agent staged, and nothing was removed. " +
                        (personIds.Length > 0 ? $"Staged by a person: {Bounded(personIds)}. " : "") +
                        (unknownIds.Length > 0 ? $"No known author: {Bounded(unknownIds)}. " : "") +
                        "Ask the person to remove " + (personIds.Length + unknownIds.Length == 1 ? "it" : "them") +
                        (unknownIds.Length > 0 && !mayRemoveUnknown
                            ? $", or to set {RefusalFactNames.MayRemoveUnknownAuthorSetting} = true in the project's .motif.toml so an agent may remove changes with no known author."
                            : "."),
                        ("changeId", label),
                        (RefusalFactNames.PersonChangeIds, personIds.Length > 0 ? string.Join(",", personIds) : null),
                        (RefusalFactNames.UnknownAuthorChangeIds, unknownIds.Length > 0 ? string.Join(",", unknownIds) : null),
                        (RefusalFactNames.UnknownAuthorSetting, unknownIds.Length > 0 && !mayRemoveUnknown ? RefusalFactNames.MayRemoveUnknownAuthorSetting : null));
                if (unknownIds.Length > 0) removedUnknownAuthor = unknownIds;
            }
            // Removal is in memory until the save, so a missing id leaves the stored Draft whole.
            if (ids.Length == 0)
                return Refuse("change.not-found", request.AllAgentStaged ? "The pending Draft holds no change an agent staged." : "The change is not in the pending Draft.",
                    ("changeId", label));
            foreach (var id in ids)
                if (RemoveChange(draft, id) == 0)
                    return Refuse("change.not-found", "The change is not in the pending Draft.", ("changeId", id));
            PruneContractVersions(draft);
            // The record comes first: with no record of the grant's use, the removal does not happen.
            var discussion = new ProposalDiscussionRepository(database);
            CommentWrite? note = null;
            if (removedUnknownAuthor is not null)
            {
                CommentWriteOutcome? outcome;
                try
                {
                    note = NoteWriteForTests.Value?.Invoke() ?? discussion.AddSystemNote(current.ProposalId,
                        $"An agent used {RefusalFactNames.MayRemoveUnknownAuthorSetting} = true, removing " +
                        $"{removedUnknownAuthor.Length} unknown-author change(s): {string.Join(", ", removedUnknownAuthor)}.");
                    outcome = note.Value.Outcome;
                }
                catch (Microsoft.Data.Sqlite.SqliteException) { outcome = null; }
                if (outcome != CommentWriteOutcome.Written)
                    return Refuse(RefusalCodes.ChangeHistoryUnwritable,
                        "The removal was not made: Motif could not record the agent's use of " +
                        $"{RefusalFactNames.MayRemoveUnknownAuthorSetting} in the Proposal's history ({(outcome?.ToString() ?? "store write failed")}).",
                        ("changeId", label));
            }
            bool saved;
            try { saved = (note is not null ? SaveResultForTests.Value : null) ?? TrySave(database, repository, target, JsonSerializer.Serialize(draft, JsonOptions)); }
            catch (Exception saveFailure)
            {
                // A retract failure must not hide the save failure: keep both.
                if (note is { } written && TryRetract(discussion, written.CommentId) is { } retractFailure)
                    throw new AggregateException("The removal failed and its history note could not be taken back.",
                        saveFailure, retractFailure);
                throw;
            }
            if (!saved)
            {
                if (note is { } written && TryRetract(discussion, written.CommentId) is { } retractFailure)
                    return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again. " +
                        $"Its history note {written.CommentId} could not be taken back ({retractFailure.Message}); " +
                        "it records a removal that did not happen.",
                        ("changeId", label), ("expectedRevision", request.ExpectedRevision));
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("changeId", label), ("expectedRevision", request.ExpectedRevision));
            }
            var snapshot = Snapshot(database, project, repository, proposalId: request.ProposalId);
            return CommandOutcome<PendingChangesSnapshot>.Success(removedUnknownAuthor is null
                ? snapshot : snapshot with { RemovedUnknownAuthorChangeIds = removedUnknownAuthor });
        });
    }

    private static Exception? TryRetract(ProposalDiscussionRepository discussion, long commentId)
    {
        try { RetractHook.Value?.Invoke(); discussion.RetractSystemNote(commentId); return null; }
        catch (Exception failure) { return failure; }
    }

    /// <summary>Tests set this to stand in for the history-note write, to fail it.</summary>
    internal static readonly TestHook<Func<CommentWrite?>> NoteWriteForTests = new();

    /// <summary>Tests set this to run before a retract, to make it fail.</summary>
    internal static readonly TestHook<Action> RetractHook = new();

    /// <summary>Tests set this to make the draft save report a conflict after the note was written.</summary>
    internal static readonly TestHook<bool?> SaveResultForTests = new();

    /// <summary>The pending-changes Draft as it stood at one moment: its stored JSON, or null when there was none.</summary>
    internal sealed record PendingStagingMark(string? Json);

    /// <summary>Reads the pending Draft's stored form; null when the store cannot be read.</summary>
    internal static PendingStagingMark? MarkPending(string projectPath)
    {
        var read = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
            CommandOutcome<PendingStagingMark>.Success(
                new PendingStagingMark(new ProposalRepository(database).FindPendingChangesDraft()?.ProposalJson)));
        return read.Succeeded ? read.Value : null;
    }

    /// <summary>How <see cref="UndoStaging"/> left the pending Draft.</summary>
    internal enum StagingUndo
    {
        /// <summary>The Draft is back to how it was before the stage.</summary>
        Undone,

        /// <summary>The stage changed nothing, so there was nothing to take back.</summary>
        NothingStaged,

        /// <summary>Someone else's change was in the way, so the Draft was left alone.</summary>
        Left,

        /// <summary>The store could not be read, so what the Draft holds is not known.</summary>
        Unknown,
    }

    // The undo waits briefly for the lease instead of leaving the staged change when it is still being released.
    private static readonly TimeSpan UndoLeaseWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Puts the pending Draft back to <paramref name="before"/> when it still holds exactly <paramref name="after"/> and
    /// the difference between the two is exactly the operations <paramref name="ownOperationIds"/> names, so one command's
    /// refused stage-and-apply leaves nothing behind and never touches what anyone staged around it, before the stage,
    /// during it or after it. Anything else leaves the Draft alone. <paramref name="clearFolderOf"/> names a Source whose
    /// local folder the staged add recorded.
    /// </summary>
    internal static StagingUndo UndoStaging(string projectPath, PendingStagingMark? before, PendingStagingMark? after,
        IReadOnlyCollection<string> ownOperationIds, string? clearFolderOf = null)
    {
        if (before is null || after is null) return StagingUndo.Unknown;
        if (before.Json == after.Json) return StagingUndo.NothingStaged;
        if (!DifferenceIsExactly(before.Json, after.Json, ownOperationIds)) return StagingUndo.Left;
        var undone = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            var repository = new ProposalRepository(database);
            var current = repository.FindPendingChangesDraft();
            if (current is null || after.Json is null || current.ProposalJson != after.Json)
                return CommandOutcome<string>.Success(nameof(StagingUndo.Left));
            var leaseWait = Contention.Await(
                ContentionResource.ApplyLock,
                Contention.Budgets.ApplyLock(UndoLeaseWait),
                () => ProjectApplyLease.TryAcquire(database.Project.FullFwDataPath),
                _ => new Refusal(RefusalCodes.ApplyInProgress, FailureReason.Busy, "Apply lock is busy."),
                CancellationToken.None);
            if (leaseWait is not ContentionWait<ProjectApplyLease>.Held held)
                return CommandOutcome<string>.Success(nameof(StagingUndo.Left));
            using var lease = held.Lease;
            var restored = before.Json is null
                ? repository.DiscardDraft(current.DraftName!, after.Json)
                : repository.TrySaveDraft(current.DraftName!, after.Json, before.Json);
            if (restored && clearFolderOf is not null)
                SIL.Motif.Scripture.ScriptureLocalStore.ForInstallation()
                    .ClearSourcePath(ProjectWorkspaceKey.Compute(project), clearFolderOf);
            return CommandOutcome<string>.Success(restored ? nameof(StagingUndo.Undone) : nameof(StagingUndo.Left));
        });
        return undone.Succeeded ? Enum.Parse<StagingUndo>(undone.Value!) : StagingUndo.Unknown;
    }

    // Removing this call's operations from the after Draft must restore the before Draft's operations, in order.
    private static bool DifferenceIsExactly(string? beforeJson, string? afterJson, IReadOnlyCollection<string> ownOperationIds)
    {
        if (afterJson is null || ownOperationIds.Count == 0) return false;
        try
        {
            var own = ownOperationIds.ToHashSet(StringComparer.Ordinal);
            var afterOperations = ParseDraft(afterJson).Operations;
            if (!own.All(id => afterOperations.Any(operation => operation.OperationId == id))) return false;
            var remaining = afterOperations.Where(operation => !own.Contains(operation.OperationId))
                .Select(operation => JsonSerializer.Serialize(operation, JsonOptions));
            var earlier = beforeJson is null
                ? []
                : ParseDraft(beforeJson).Operations.Select(operation => JsonSerializer.Serialize(operation, JsonOptions));
            return remaining.SequenceEqual(earlier);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return false;
        }
    }

    public static CommandOutcome<PendingChangesSnapshot> Recheck(RecheckPendingChangesRequest request) =>
        RunCheckedDraft(request.FwDataPath, request.ProductVersion, request.ExpectedRevision, null, request.ProposalId,
            (database, project, repository, target, baseline, liveLastWriteTicks, draft, proposal) =>
            WithFitCache(project, baseline, liveLastWriteTicks, (cache, cacheLastWriteTicks) =>
            {
                var fits = ChangeFitPreflight.Check(cache, proposal, baseline.Token, requireSameBaseline: false)
                    .ToDictionary(fit => fit.OperationId, StringComparer.Ordinal);
                var token = JsonSerializer.Serialize(baseline.Token, JsonOptions);
                var changed = false;
                foreach (var operation in draft.Operations)
                {
                    if (!fits.TryGetValue(operation.OperationId, out var fit) ||
                        fit.Status == ChangeFitStatus.NoLongerFits) continue;
                    var fingerprint = ReadFingerprint(operation);
                    if (fingerprint is null || fingerprint.BaselineToken == token) continue;
                    ReplaceChangeFit(operation, fingerprint with { BaselineToken = token });
                    changed = true;
                }
                if (changed && !TrySave(database, repository, target, JsonSerializer.Serialize(draft, JsonOptions)))
                    return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.");
                return CommandOutcome<PendingChangesSnapshot>.Success(
                    Snapshot(database, project, repository, cache, cacheLastWriteTicks, baseline,
                        proposalId: request.ProposalId));
            }));

    public static CommandOutcome<PendingChangesSnapshot> Reconfirm(ReconfirmPendingChangeRequest request) =>
        RunCheckedDraft(request.FwDataPath, request.ProductVersion, request.ExpectedRevision, request.ChangeId, request.ProposalId,
            (database, project, repository, target, baseline, liveLastWriteTicks, draft, proposal) =>
            {
            var operations = draft.Operations.Where(operation => ChangeIdOf(operation) == request.ChangeId).ToArray();
            if (operations.Length == 0)
                return Refuse("change.not-found", "The change is not in the pending Draft.",
                    ("changeId", request.ChangeId));
            return WithFitCache(project, baseline, liveLastWriteTicks, (cache, cacheLastWriteTicks) =>
            {
                var fits = ChangeFitPreflight.Check(cache, proposal, baseline.Token, requireSameBaseline: false)
                    .ToDictionary(fit => fit.OperationId, StringComparer.Ordinal);
                var targetFits = operations.Select(operation => fits.GetValueOrDefault(operation.OperationId))
                    .ToArray();
                if (targetFits.Any(fit => fit is null || fit.Status == ChangeFitStatus.NoLongerFits))
                    return Refuse("change.reconfirm-not-allowed",
                        "This change no longer fits the project and cannot be reconfirmed.",
                        ("changeId", request.ChangeId));
                if (!targetFits.Any(fit => fit!.Status == ChangeFitStatus.Uncertain))
                    return Refuse("change.reconfirm-unneeded",
                        "This change is not uncertain and does not need another check.",
                        ("changeId", request.ChangeId));

                var textWords = new BaselineRepository(database).GetCurrentTextWords(
                    ProjectWorkspaceKey.Compute(project), operations.Select(operation =>
                    {
                        var fingerprint = ReadFingerprint(operation);
                        return fingerprint?.Occurrence?.Anchor.TextId ?? Guid.Empty;
                    }).Where(id => id != Guid.Empty).ToArray());
                if (textWords is null)
                    return Refuse("change.occurrence-unavailable",
                        "The occurrence is not available in the current Baseline.",
                        ("changeId", request.ChangeId));
                if (textWords.Baseline.Token != baseline.Token)
                    return Refuse("change.refresh-required", "Refresh the project before checking changes again.",
                        ("changeId", request.ChangeId));

                var token = JsonSerializer.Serialize(baseline.Token, JsonOptions);
                foreach (var operation in operations)
                {
                    var fingerprint = ReadFingerprint(operation);
                    if (fingerprint?.Occurrence is not { } oldEvidence)
                        return Refuse("change.occurrence-unavailable",
                            "The occurrence evidence is missing or invalid.",
                            ("changeId", request.ChangeId));
                    if (!OccurrenceFitEvidenceResolver.TryCapture(textWords.Projection, oldEvidence.Anchor,
                            out var currentEvidence, out var reason))
                        return Refuse("change.occurrence-unavailable",
                            reason,
                            ("changeId", request.ChangeId));
                    if (currentEvidence!.WordformId != fingerprint.WordformId)
                        return Refuse("change.occurrence-wordform-mismatch",
                            "The selected occurrence belongs to a different wordform.",
                            ("changeId", request.ChangeId));
                    if (OccurrenceFitEvidenceResolver.Compare(currentEvidence, textWords.Projection) is not null)
                        return Refuse("change.occurrence-unavailable",
                            "The occurrence evidence is still uncertain. Refresh the project parse before reconfirming.",
                            ("changeId", request.ChangeId));
                    ReplaceChangeFit(operation,
                        fingerprint with { BaselineToken = token, Occurrence = currentEvidence });
                }
                if (!TrySave(database, repository, target, JsonSerializer.Serialize(draft, JsonOptions)))
                    return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                        ("changeId", request.ChangeId), ("expectedRevision", request.ExpectedRevision));
                return CommandOutcome<PendingChangesSnapshot>.Success(
                    Snapshot(database, project, repository, cache, cacheLastWriteTicks, baseline,
                        proposalId: request.ProposalId));
            });
        });

    private static ChangeFitFingerprint? ReadFingerprint(DraftOperation operation)
    {
        if (operation.Extensions is not { ValueKind: JsonValueKind.Object } extensions ||
            !extensions.TryGetProperty("changeFit", out var fit) || fit.ValueKind != JsonValueKind.Object)
            return null;
        try { return JsonSerializer.Deserialize<ChangeFitFingerprint>(fit.GetRawText(), JsonOptions); }
        catch (JsonException) { return null; }
    }

    private static void ReplaceChangeFit(DraftOperation operation, ChangeFitFingerprint fingerprint)
    {
        if (operation.Extensions is not { ValueKind: JsonValueKind.Object } extensions)
            throw new InvalidDataException("The pending change has no extensions object.");
        var properties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            extensions.GetRawText(), JsonOptions)!;
        properties["changeFit"] = JsonSerializer.SerializeToElement(fingerprint, JsonOptions);
        operation.Extensions = JsonSerializer.SerializeToElement(properties, JsonOptions);
    }

    private static CommandOutcome<PendingChangesSnapshot> RunCheckedDraft(string fwDataPath,
        string productVersion, string expectedRevision, string? changeId, string? proposalId,
        Func<MotifDatabase, ProjectLocator, ProposalRepository, DraftTarget, BaselineRecord, long,
            DraftDocument, Proposal, CommandOutcome<PendingChangesSnapshot>> action) =>
        ProjectStoreCommand.Run(fwDataPath, productVersion, (database, project) =>
        {
            var repository = new ProposalRepository(database);
            if (!TryResolve(repository, proposalId, out var target, out var targetRefusal))
                return CommandOutcome<PendingChangesSnapshot>.Refused(targetRefusal);
            var current = target.Current;
            if (Revision(current?.ProposalJson) != expectedRevision)
                return Refuse("change.revision-conflict", "The pending Draft changed. Reload it and try again.",
                    ("changeId", changeId), ("expectedRevision", expectedRevision));
            if (current is null)
                return Refuse("change.not-found", changeId is null
                    ? "There are no pending changes to check."
                    : "The change is not in the pending Draft.", ("changeId", changeId));
            var baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            var liveLastWriteTicks = File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks;
            if (baseline is null || liveLastWriteTicks > baseline.SourceLastWriteUtc.UtcDateTime.Ticks)
                return Refuse("change.refresh-required", "Refresh the project before checking changes again.",
                    ("changeId", changeId));
            var draft = ParseDraft(current.ProposalJson!);
            var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
            return action(database, project, repository, target, baseline, liveLastWriteTicks, draft, proposal);
        });

    private const string ReviewDraftPrefix = Catalog.ProposalLifecycleCommand.ReviewDraftPrefix;

    /// <summary>The Draft one command edits, and the finalized Proposal it must reopen on first write.</summary>
    private sealed record DraftTarget(string Name, ProposalRecord? Current, CanonicalId? ReopenFrom, string? Role = null);

    private static bool TryResolve(ProposalRepository repository, string? proposalId, out DraftTarget target,
        out Refusal refusal)
    {
        refusal = null!;
        if (proposalId is null)
        {
            var pending = repository.FindPendingChangesDraft();
            target = new DraftTarget(pending?.DraftName ?? DraftName, pending, null, ProposalRoles.PendingChanges);
            return true;
        }
        target = null!;
        CanonicalId id;
        ProposalRecord record;
        try
        {
            id = CanonicalId.Parse(proposalId);
            record = repository.Get(id);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException or FormatException)
        {
            refusal = new Refusal("proposal.not-found", FailureReason.Refused,
                $"Proposal '{proposalId}' was not found.", new Dictionary<string, string> { ["proposalId"] = proposalId });
            return false;
        }
        if (record.DraftName is { } name)
        {
            target = new DraftTarget(name, repository.GetDraft(name), null);
            return true;
        }
        if (record.Status == ManifestStatus.Applied)
        {
            refusal = new Refusal("proposal.already-applied", FailureReason.Refused,
                "This Proposal was already applied. Start a new Proposal.",
                new Dictionary<string, string> { ["proposalId"] = proposalId });
            return false;
        }
        // Only a proposed or deferred Proposal is still wanted; a rejected or superseded one is not edited.
        if (record.IntentDigest is null || record.Status is not (ManifestStatus.Proposed or ManifestStatus.Deferred))
        {
            refusal = new Refusal("proposal.not-editable", FailureReason.Refused,
                $"A {record.Status} Proposal cannot be changed. Start a new Proposal.",
                new Dictionary<string, string> { ["proposalId"] = proposalId, ["status"] = record.Status });
            return false;
        }
        var (finalized, envelope) = repository.GetFinalized(id);
        var draft = ProposalCommands.DraftOf(id.Value, ProposalRecordMapping.ToManifest(finalized), envelope);
        var json = JsonSerializer.Serialize(draft, JsonOptions);
        target = new DraftTarget(ReviewDraftPrefix + id.Value, record with { ProposalJson = json }, id);
        return true;
    }

    // An older Trial still seeds further approvals; the store compares its Baseline, not the Draft revision.
    private static bool IsTrialOf(TrialEvidenceExpectation trial, DraftTarget target) =>
        target.Current?.ProposalJson is { } json && CanonicalId.TryParse(trial.ProposalId, out var trialId) &&
        CanonicalId.TryParse(ParseDraft(json).ProposalId, out var targetId) && trialId == targetId;

    private static DraftTarget Reopened(ProposalRepository repository, DraftTarget target)
    {
        if (target.ReopenFrom is { } id)
            repository.ReopenAsDraft(id, target.Name, target.Current!.ProposalJson!);
        return target with { ReopenFrom = null };
    }

    private static bool TrySave(MotifDatabase database, ProposalRepository repository, DraftTarget target, string json) =>
        WithPendingLease(database, target, () =>
            WithReopen(repository, target, name => repository.TrySaveDraft(name, target.Current!.ProposalJson!, json)));

    private static bool WithPendingLease(MotifDatabase database, DraftTarget target, Func<bool> save)
    {
        if (target.Role != ProposalRoles.PendingChanges && target.Current?.IsPendingChanges != true) return save();
        using var lease = ProjectApplyLease.TryAcquire(database.Project.FullFwDataPath);
        return lease is not null && save();
    }

    private static DraftDocument LoadDraft(ProposalRecord? current) => current is null
        ? new DraftDocument
        {
            ProposalId = CanonicalId.Mint().Value,
            Label = "Your changes",
        }
        : ParseDraft(current.ProposalJson!);

    private static bool SaveDraft(MotifDatabase database, ProposalRepository repository, DraftTarget target, DraftDocument draft,
        Actor actor, ExpectedContext? expectedContext = null, string? projectKey = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var current = target.Current;
        var json = JsonSerializer.Serialize(draft, JsonOptions);
        var saved = WithPendingLease(database, target, () => WithReopen(repository, target, name =>
        {
            if (expectedContext is not null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(projectKey);
                return current is null
                    ? repository.TryCreateDraftForExpectedContext(name, CanonicalId.Parse(draft.ProposalId), json,
                        projectKey, expectedContext, actor.Identity, target.Role)
                    : repository.TrySaveDraftForExpectedContext(name, current.ProposalJson!, json,
                        projectKey, expectedContext);
            }
            return current is null
                ? repository.TryCreateDraft(name, CanonicalId.Parse(draft.ProposalId), json, actor.Identity, target.Role)
                : repository.TrySaveDraft(name, current.ProposalJson!, json);
        }));
        // The person's own changes start with a standing Rationale, because finalizing a Proposal needs one.
        if (saved && current is null && target.ReopenFrom is null)
            repository.SetRationale(CanonicalId.Parse(draft.ProposalId), "Changes you made in Motif.");
        return saved;
    }

    /// <summary>
    /// The pending-changes Draft's name, creating the Draft as <see cref="Put"/> does when there is none, so another
    /// command can compose into it.
    /// </summary>
    internal static string EnsurePendingDraft(MotifDatabase database, ProposalRepository repository, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        TryResolve(repository, null, out var target, out _);
        if (target.Current is null) SaveDraft(database, repository, target, LoadDraft(null), actor);
        return repository.FindPendingChangesDraft()?.DraftName
            ?? throw new InvalidOperationException("The pending-changes Draft could not be created.");
    }

    // A refused write leaves a finalized Proposal finalized; a racing reopen is a conflict.
    private static bool WithReopen(ProposalRepository repository, DraftTarget target, Func<string, bool> save)
    {
        var reopened = target.ReopenFrom is not null;
        try { Reopened(repository, target); }
        catch (InvalidOperationException) { return false; }
        var saved = save(target.Name);
        if (!saved && reopened) repository.DiscardDraft(target.Name);
        return saved;
    }

    // A staged change records who staged it and whether an agent did, so an agent takes back only its own.
    private static void AddComposerProvenance(DraftDocument draft, Actor actor, object provenance)
    {
        var entry = JsonSerializer.SerializeToNode(provenance, JsonOptions)!.AsObject();
        entry["stagedBy"] = actor.Identity;
        entry["stagedByAgent"] = actor.IsAgent;
        draft.ComposerProvenance.Add(JsonSerializer.SerializeToElement(entry));
    }

    // A Draft that holds operations is refused unless the map names exactly the groups they use.
    private static void PruneContractVersions(DraftDocument draft)
    {
        foreach (var group in draft.ContractVersions.Keys.ToArray())
            if (!draft.Operations.Any(operation => OperationKind.GetGroup(operation.Kind) == group))
                draft.ContractVersions.Remove(group);
    }

    private static string Bounded(IReadOnlyList<string> ids) =>
        string.Join(", ", ids.Take(10)) + (ids.Count > 10 ? $" and {ids.Count - 10} more" : "");

    // Every change id the Draft holds, in the order it staged them.
    private static string[] AllChangeIds(DraftDocument draft) =>
        [.. draft.ComposerProvenance.Select(ChangeIdOf).Concat(draft.Operations.Select(ChangeIdOf))
            .OfType<string>().Distinct(StringComparer.Ordinal)];

    // The change ids an agent may not remove: staged by a person, or by nobody on record.
    private static (string[] Person, string[] Unknown) NotAgentStaged(DraftDocument draft, string changeId)
    {
        var entries = draft.ComposerProvenance.Where(entry => ChangeIdOf(entry) == changeId ||
            GroupIdOf(entry) == changeId).ToArray();
        var present = entries.Length > 0 || draft.Operations.Any(operation => ChangeIdOf(operation) == changeId);
        if (!present) return ([], []);
        var changeIds = entries.Length == 0 ? [changeId]
            : entries.Select(ChangeIdOf).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var person = new List<string>();
        var unknown = new List<string>();
        foreach (var id in changeIds)
        {
            var own = entries.Where(entry => ChangeIdOf(entry) == id).ToArray();
            var flags = own.Select(entry => entry.TryGetProperty("stagedByAgent", out var flag) ? flag.ValueKind : JsonValueKind.Undefined);
            if (own.Length == 0 || flags.Any(kind => kind is not (JsonValueKind.True or JsonValueKind.False))) unknown.Add(id);
            else if (flags.Any(kind => kind == JsonValueKind.False)) person.Add(id);
        }
        return ([.. person], [.. unknown]);
    }

    private static DraftDocument ParseDraft(string json) =>
        JsonSerializer.Deserialize<DraftDocument>(json, JsonOptions)
        ?? throw new InvalidDataException("The pending Draft has no content.");

    private static string Revision(string? json) => DraftRevision.Compute(json);

    private static PendingChangesSnapshot Snapshot(MotifDatabase database, ProjectLocator project,
        ProposalRepository repository, LcmCache? fitCache = null, long? observedLastWriteTicks = null,
        BaselineRecord? currentBaseline = null, bool persistFitState = true, BaselineRecord? fitCacheBaseline = null,
        string? proposalId = null)
    {
        var current = TryResolve(repository, proposalId, out var snapshotTarget, out _)
            ? snapshotTarget.Current : null;
        persistFitState &= proposalId is null;
        var fitRepository = new PendingChangeFitRepository(database);
        if (current is null)
        {
            if (persistFitState) fitRepository.Clear();
            return new PendingChangesSnapshot(null, "none", [], []);
        }
        var draft = ParseDraft(current.ProposalJson!);
        var provenance = ProvenanceByChange(draft);
        var changes = BuildChanges(draft, provenance);
        if (changes.Length == 0)
        {
            if (persistFitState) fitRepository.Clear();
            return new PendingChangesSnapshot(draft.ProposalId, Revision(current.ProposalJson), changes, []);
        }
        return SnapshotWithFits(database, project, draft, current, provenance, changes, fitRepository, fitCache,
            observedLastWriteTicks, currentBaseline, persistFitState, fitCacheBaseline, proposalId);
    }

    /// <summary>Reads the pending Draft's changes with their cached fit, as the Review list shows them.</summary>
    internal static PendingChangesSnapshot ReadSnapshot(MotifDatabase database, ProjectLocator project) =>
        Snapshot(database, project, new ProposalRepository(database), persistFitState: false);

    /// <summary>Groups any Draft's operations into the authored word changes they came from.</summary>
    internal static PendingChange[] ReadChanges(DraftDocument draft) =>
        BuildChanges(draft, ProvenanceByChange(draft));

    private static Dictionary<string, JsonElement> ProvenanceByChange(DraftDocument draft) =>
        draft.ComposerProvenance.Where(entry => ChangeIdOf(entry) is not null)
            .GroupBy(entry => ChangeIdOf(entry)!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);

    private static PendingChange[] BuildChanges(DraftDocument draft, Dictionary<string, JsonElement> provenance)
    {
        var byChange = draft.Operations.Select(operation => (Operation: operation, Id: ChangeIdOf(operation)))
            .Where(pair => pair.Id is not null)
            .ToLookup(pair => pair.Id!, pair => pair.Operation, StringComparer.Ordinal);
        var ids = provenance.Keys.Concat(byChange.Select(group => group.Key))
            .Distinct(StringComparer.Ordinal).ToArray();
        return ids.Select(id =>
        {
            provenance.TryGetValue(id, out var entry);
            var operations = byChange[id].ToArray();
            var operationIds = operations.Select(operation => operation.OperationId)
                .Concat(OperationIdsOf(entry)).Distinct(StringComparer.Ordinal).ToArray();
            var fingerprint = operations.Select(operation => operation.Extensions)
                .Where(extensions => extensions is { ValueKind: JsonValueKind.Object })
                .Select(extensions => extensions!.Value.TryGetProperty("changeFit", out var fit) ? fit : default)
                .FirstOrDefault(fit => fit.ValueKind == JsonValueKind.Object);
            var fitEvidence = FingerprintOf(fingerprint);
            var wordformId = Property(entry, "wordformId") ?? Property(fingerprint, "wordformId") ?? "";
            var word = Property(entry, "word") ?? Property(fingerprint, "wordformForm") ?? "";
            var kind = Property(entry, "kind") ?? operations.FirstOrDefault()?.Kind ?? "";
            var assessmentId = Property(entry, "assessmentId");
            var displayReading = Property(entry, "displayReading");
            var storedAnalysisId = Property(entry, "storedAnalysisId");
            var readingIndex = IntegerProperty(entry, "readingIndex");
            var originPage = Property(entry, "originPage");
            var groupId = Property(entry, "groupId");
            var stagingIntent = string.IsNullOrWhiteSpace(word) || string.IsNullOrWhiteSpace(kind) ||
                CarriesReading(kind) && fitEvidence?.Reading is null
                ? null
                : new ChangeIntent(id, kind, wordformId, word, assessmentId, fitEvidence?.Reading,
                    storedAnalysisId, displayReading, readingIndex, originPage, OccurrenceOf(fingerprint))
                {
                    GroupId = groupId,
                };
            return new PendingChange(id, wordformId, word, kind, assessmentId, displayReading, operationIds)
            {
                OriginPage = originPage,
                Analyses = DisplayAnalysesOf(entry),
                Occurrence = OccurrenceOf(fingerprint),
                StoredAnalysisId = storedAnalysisId,
                ReadingIndex = readingIndex,
                GroupId = groupId,
                StagingIntent = stagingIntent,
            };
        }).ToArray();
    }

    private static PendingChangesSnapshot SnapshotWithFits(MotifDatabase database, ProjectLocator project,
        DraftDocument draft, ProposalRecord current, Dictionary<string, JsonElement> provenance,
        PendingChange[] changes, PendingChangeFitRepository fitRepository, LcmCache? fitCache,
        long? observedLastWriteTicks, BaselineRecord? currentBaseline, bool persistFitState,
        BaselineRecord? fitCacheBaseline, string? proposalId)
    {
        var revision = Revision(current.ProposalJson);
        var baselineEvidence = new BaselineRepository(database).GetCurrentEvidence(ProjectWorkspaceKey.Compute(project));
        currentBaseline ??= baselineEvidence?.Baseline;
        var navigation = SavedProjectNavigation.Read(project.FullFwDataPath, currentBaseline?.Token.ProjectIdentity);
        changes = changes.Select(change => change with
        {
            WordWritingSystem = baselineEvidence?.Summary.WordWritingSystems.GetValueOrDefault(change.Word),
            Analyses = change.Analyses.Select(analysis => analysis with
                { Reading = navigation.Verify(analysis.Reading) }).ToArray(),
        }).ToArray();
        var baselineIdentity = BaselineIdentity(currentBaseline?.Token);
        var lastWriteTicks = observedLastWriteTicks ?? File.GetLastWriteTimeUtc(project.FullFwDataPath).Ticks;
        if (fitCacheBaseline is not null && (currentBaseline?.Token != fitCacheBaseline.Token ||
                lastWriteTicks != fitCacheBaseline.SourceLastWriteUtc.UtcDateTime.Ticks))
            fitCache = null;
        var fits = fitRepository.Get(revision, lastWriteTicks, baselineIdentity);
        if (fits is null)
        {
            var trialSet = proposalId is null ? null : TrialSetFor(database, project, proposalId);
            fits = trialSet is not null
                ? ComputeTrialFit(trialSet)
                : fitCache is null
                    ? WithFitCache(project, currentBaseline, lastWriteTicks, ComputeFit)
                    : ComputeFit(fitCache, lastWriteTicks);

            if (persistFitState) fitRepository.Save(revision, lastWriteTicks, baselineIdentity, fits);
        }
        fits = AddOccurrenceAnchors(fits, draft, changes);
        return new PendingChangesSnapshot(draft.ProposalId, revision, changes, fits);

        IReadOnlyList<ChangeFit> ComputeFit(LcmCache cache, long _) =>
            ComputeFitSummary(cache, draft, changes, provenance, currentBaseline?.Token);

        IReadOnlyList<ChangeFit> ComputeTrialFit(EvidenceSet set) => TrialFitMemo.GetOrCompute(proposalId!, revision,
            set.Origin.JobId, set.Origin.JobId is { } job && TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(job)) is not null,
            () => ComputeFitSummary(draft, changes, provenance, ChangeFitPreflight.Check(
                ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft)), set, null)));
    }

    private static EvidenceSet? TrialSetFor(MotifDatabase database, ProjectLocator project, string proposalId)
    {
        var trial = Trials.LatestStratifiedFor(database, project, proposalId);
        if (trial is null) return null;
        var set = EvidenceSets.ForTrial(database, project, trial);
        return set.Succeeded ? set.Value : null;
    }

    private static IReadOnlyList<ChangeFit> ComputeFitSummary(LcmCache cache, DraftDocument draft,
        IReadOnlyList<PendingChange> changes, IReadOnlyDictionary<string, JsonElement> provenance,
        BaselineToken? baseline)
    {
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        return ComputeFitSummary(draft, changes, provenance, ChangeFitPreflight.Check(cache, proposal, baseline));
    }

    private static IReadOnlyList<ChangeFit> ComputeFitSummary(DraftDocument draft,
        IReadOnlyList<PendingChange> changes, IReadOnlyDictionary<string, JsonElement> provenance,
        IReadOnlyList<ChangeFitResult> results)
    {
        var operationFits = results.ToDictionary(item => item.OperationId, StringComparer.Ordinal);
        return changes.Select(change =>
        {
            var operationResults = new List<ChangeFitResult>();
            var reasons = new List<string>();
            var mappingMissing = false;
            foreach (var id in change.OperationIds)
            {
                if (!draft.Operations.Any(operation => operation.OperationId == id &&
                        ChangeIdOf(operation) == change.ChangeId) || !operationFits.TryGetValue(id, out var fit))
                {
                    mappingMissing = true;
                    reasons.Add(ChangeFitReasons.MappingMissing);
                    continue;
                }
                operationResults.Add(fit);
                if (!fit.StillFits) reasons.Add(fit.Reason);
            }
            if (!provenance.ContainsKey(change.ChangeId) || change.OperationIds.Count == 0)
                reasons = [ChangeFitReasons.MappingMissing];
            mappingMissing |= !provenance.ContainsKey(change.ChangeId) || change.OperationIds.Count == 0;
            var distinctReasons = reasons.Distinct(StringComparer.Ordinal).ToArray();
            var status = distinctReasons.Length == 0 ? ChangeFitStatus.Fits :
                !mappingMissing && operationResults.Any(result => result.Status == ChangeFitStatus.Uncertain) &&
                !operationResults.Any(result => result.Status == ChangeFitStatus.NoLongerFits)
                    ? ChangeFitStatus.Uncertain : ChangeFitStatus.NoLongerFits;
            var uncertainty = status == ChangeFitStatus.Uncertain
                ? operationResults.FirstOrDefault(result => result.Status == ChangeFitStatus.Uncertain)?.Uncertainty
                : null;
            return new ChangeFit(change.ChangeId, status, distinctReasons)
            {
                Uncertainty = uncertainty,
                Occurrence = OccurrenceOf(draft, change),
            };
        }).ToArray();
    }

    private static IReadOnlyList<ChangeFit> AddOccurrenceAnchors(IReadOnlyList<ChangeFit> fits,
        DraftDocument draft, IReadOnlyList<PendingChange> changes)
    {
        var anchors = changes.ToDictionary(change => change.ChangeId,
            change => OccurrenceOf(draft, change), StringComparer.Ordinal);
        return fits.Select(fit => fit with { Occurrence = anchors.GetValueOrDefault(fit.ChangeId) }).ToArray();
    }

    private static OccurrenceAnchor? OccurrenceOf(DraftDocument draft, PendingChange change)
    {
        foreach (var id in change.OperationIds)
        {
            var operation = draft.Operations.FirstOrDefault(item => item.OperationId == id &&
                ChangeIdOf(item) == change.ChangeId);
            if (operation is not null && ReadFingerprint(operation)?.Occurrence is { } occurrence)
                return occurrence.Anchor;
        }

        return null;
    }

    private static IReadOnlyList<ReviewAnalysis> DisplayAnalyses(MotifDatabase database, LcmCache cache,
        string projectName, IWfiWordform wordform, ChangeIntent change, ParseAnalysis? reading)
    {
        var stored = StoredAnalyses(cache, projectName, CanonicalId.FromGuid(wordform.Guid).Value);
        if (change.AssessmentId is not { } assessmentId)
            return stored.Select(item => item.Analysis with
            {
                Touched = item.StoredAnalysisId == change.StoredAnalysisId,
            }).ToArray();
        try
        {
            var word = new AssessmentRepository(database).Get(assessmentId).Words?
                .SingleOrDefault(item => item.Word == change.Word);
            if (word?.Morphology is not { } morphology)
                return stored.Select(item => item.Analysis).ToArray();
            var readings = ParserReadingReader.Read(cache, projectName, morphology);
            var selected = change.ReadingIndex;
            if (selected is null && reading is { } authoredReading)
            {
                var digest = ChangeFitPreflight.ReadingDigest(authoredReading);
                var matching = morphology.Analyses.Select((analysis, index) => (analysis, index))
                    .Where(candidate => ChangeFitPreflight.ReadingDigest(candidate.analysis) == digest)
                    .Take(2).ToArray();
                if (matching.Length == 1) selected = matching[0].index;
            }
            var parserKeys = morphology.Analyses.Select(ProjectAnalysisKey.For).ToHashSet(StringComparer.Ordinal);
            return readings.Select((reading, position) =>
            {
                var index = reading.SourceIndex ?? position;
                var key = ProjectAnalysisKey.For(morphology.Analyses[index]);
                var match = stored.FirstOrDefault(item => item.Key == key);
                return new ReviewAnalysis(reading,
                    match.Analysis?.Opinion ?? word.ReadingGrades?.ElementAtOrDefault(index) ?? ReadingGrade.NoOpinion,
                    selected == index || match.StoredAnalysisId == change.StoredAnalysisId,
                    match.Analysis is not null);
            }).Concat(stored.Where(item => !parserKeys.Contains(item.Key))
                .Select(item => item.Analysis with
                {
                    Touched = item.StoredAnalysisId == change.StoredAnalysisId,
                })).ToArray();
        }
        catch (Exception exception) when (exception is KeyNotFoundException or InvalidOperationException)
        {
            return stored.Select(item => item.Analysis with
            {
                Touched = item.StoredAnalysisId == change.StoredAnalysisId,
            }).ToArray();
        }
    }

    private static IReadOnlyList<ReviewAnalysis> DisplayAnalysesOf(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("displayAnalyses", out var analyses) ||
            analyses.ValueKind != JsonValueKind.Array) return [];
        try
        {
            return JsonSerializer.Deserialize<IReadOnlyList<ReviewAnalysis>>(analyses.GetRawText(), JsonOptions)
                ?? throw new InvalidDataException("Stored change display analyses are incomplete.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Stored change display analyses are malformed.", exception);
        }
    }

    private static OccurrenceAnchor? OccurrenceOf(JsonElement fingerprint)
    {
        return FingerprintOf(fingerprint)?.Occurrence?.Anchor;
    }

    private static ChangeFitFingerprint? FingerprintOf(JsonElement fingerprint)
    {
        if (fingerprint.ValueKind != JsonValueKind.Object) return null;
        try
        {
            return JsonSerializer.Deserialize<ChangeFitFingerprint>(fingerprint.GetRawText(), JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static T WithFitCache<T>(ProjectLocator project, BaselineRecord? baseline,
        long liveLastWriteTicks, Func<LcmCache, long, T> action) =>
        ProjectReadCache.ReadCurrent(project, baseline, liveLastWriteTicks, action);

    private static BaselineReadCache LoadBaselineCache(string path)
    {
        if (File.Exists(path + ".lock"))
            throw new ProjectBaselineBusyException();
        try
        {
            return BaselineReadCache.Open(path);
        }
        catch (LcmFileLockedException)
        {
            throw new ProjectBaselineBusyException();
        }
    }

    private static string BaselineIdentity(BaselineToken? baselineToken) => baselineToken is null
        ? ""
        : JsonSerializer.Serialize(baselineToken.SemanticIdentity, JsonOptions);

    private static IReadOnlyList<(string Key, string StoredAnalysisId, ReviewAnalysis Analysis)> StoredAnalyses(
        LcmCache cache, string projectName, string wordformId)
    {
        if (!CanonicalId.TryParse(wordformId, out var id) ||
            !cache.ServiceLocator.GetInstance<IWfiWordformRepository>().TryGetObject(id.ToGuid(), out var wordform))
            return [];
        return wordform.AnalysesOC.Select(analysis =>
        {
            var morphs = analysis.MorphBundlesOS.Select(bundle => new ParseMorph(
                bundle.MorphRA?.Guid.ToString("D"), bundle.MsaRA?.Guid.ToString("D"),
                bundle.InflTypeRA?.Guid.ToString("D"), null)).ToArray();
            var key = AnalysisContent.ComputeDigest(morphs.Select(morph =>
                new MorphBundleContent(morph.Form, morph.Msa, morph.InflType)).ToArray());
            var opinion = wordform.HumanApprovedAnalyses.Contains(analysis) ? ReadingGrade.Approved :
                wordform.HumanDisapprovedParses.Contains(analysis) ? ReadingGrade.Disapproved : ReadingGrade.Candidate;
            var reading = new ParserReading(ParserReadingReader.ReadMorphs(cache, projectName, morphs))
            {
                Signature = ReadingSignatureReader.Read(analysis),
            };
            return (key, CanonicalId.FromGuid(analysis.Guid).Value,
                new ReviewAnalysis(reading, opinion, false, true));
        }).ToArray();
    }

    private static string? ChangeIdOf(DraftOperation operation) =>
        operation.Extensions is { ValueKind: JsonValueKind.Object } extensions &&
        extensions.TryGetProperty("changeId", out var id)
            ? id.GetString() : null;

    private static string? ChangeIdOf(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("changeId", out var id)
            ? id.GetString() : null;

    private static string? GroupIdOf(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("groupId", out var id)
            ? id.GetString() : null;

    internal static string? Property(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? IntegerProperty(JsonElement entry, string name) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : null;

    private static int RemoveChange(DraftDocument draft, string changeId)
    {
        var provenance = draft.ComposerProvenance.Where(entry => ChangeIdOf(entry) == changeId ||
            GroupIdOf(entry) == changeId).ToArray();
        var changeIds = provenance.Select(ChangeIdOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var operationIds = provenance
            .SelectMany(OperationIdsOf).ToHashSet(StringComparer.Ordinal);
        var removed = draft.Operations.RemoveAll(operation =>
            ChangeIdOf(operation) == changeId || changeIds.Contains(ChangeIdOf(operation) ?? "") ||
            operationIds.Contains(operation.OperationId));
        return removed + draft.ComposerProvenance.RemoveAll(entry => ChangeIdOf(entry) == changeId ||
            GroupIdOf(entry) == changeId);
    }

    private static IEnumerable<string> OperationIdsOf(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("operationIds", out var ids) &&
        ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String)
                .Select(id => id.GetString()!).ToArray()
            : [];

    private static DraftOperation ToDraft(OperationEnvelope operation, ChangeFitFingerprint fingerprint,
        string changeId) => new()
    {
        OperationId = operation.OperationId.Value,
        Kind = operation.Kind,
        Target = operation.Target?.Value,
        EntityId = operation.EntityId?.Value,
        DependsOn = operation.DependsOn.Select(item => item.OperationId.Value).ToList(),
        After = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(operation.After!.Value.GetRawText())!,
        Extensions = JsonSerializer.SerializeToElement(new { changeId, changeFit = fingerprint }, JsonOptions),
    };

    private static CommandOutcome<PendingChangesSnapshot> Refuse(string code, string message,
        params (string Name, string? Value)[] facts) => CommandOutcome<PendingChangesSnapshot>.Refused(
            new Refusal(code, FailureReason.Refused, message,
                facts.Where(item => item.Value is not null).ToDictionary(item => item.Name,
                    item => item.Value!, StringComparer.Ordinal)));

    // A spelling mark or a removal names the wordform or a stored analysis, never a parser reading.
    private static bool CarriesReading(string kind) =>
        kind is not (AnalysisChangeKinds.IncorrectSpelling or AnalysisChangeKinds.RemoveAnalysis);

    private static CommandOutcome<PutDetails> RefusePut(string code, string message,
        params (string Name, string? Value)[] facts) => CommandOutcome<PutDetails>.Refused(
            new Refusal(code, FailureReason.Refused, message,
                facts.Where(item => item.Value is not null).ToDictionary(item => item.Name,
                    item => item.Value!, StringComparer.Ordinal)));
}
