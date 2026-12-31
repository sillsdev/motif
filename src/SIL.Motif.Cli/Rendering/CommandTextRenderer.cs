using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalyses;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Phonology;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Projection.Rendering;

namespace SIL.Motif.Cli.Rendering;

/// <summary>
/// Single CLI entry point turning any command's typed <see cref="CommandOutcome{T}"/> into human
/// text or <c>--json</c>. Refusals always go through <see cref="CliRefusalRenderer"/>; human text
/// dispatches directly to typed domain renderers so no second <c>Render&lt;T&gt;</c> table can drift.
/// </summary>
public static class CommandTextRenderer
{
    /// <param name="successAsJson">
    /// Whether a successful result renders as JSON. A job just enqueued never grew a JSON success shape
    /// and must keep printing its bare id even when the caller passed <c>--json</c>; a refusal always
    /// follows <paramref name="asJson"/> regardless.
    /// </param>
    public static CommandResult Render<T>(CommandOutcome<T> outcome, bool asJson, bool successAsJson = true,
        bool includeEffects = false)
        where T : class? =>
        outcome.Succeeded
            ? RenderSuccess(outcome.Value!, asJson && successAsJson, includeEffects)
            : CliRefusalRenderer.Render(outcome.Refusal!, asJson);

    private static CommandResult RenderSuccess<T>(T value, bool asJson, bool includeEffects) where T : class?
    {
        if (!asJson && value is ComposedBatchResponse batch) value = (T)(object)batch.Bounded();
        // An --out receipt is JSON in both modes, and the intents with no file print as the file they would fill.
        if (value is ProposalDetailProjection { Out: not null }) asJson = true;

        if (asJson)
            return new CommandResult(0, (value is WordTraceResponse trace ? DiagnosticsTextRenderer.TraceJson(trace) :
                value is TrialReviewResult review ? JsonSerializer.Serialize(review, ReviewJson.Options) :
                value is AssessCommandResponse assessment ? AssessSummary.Full(assessment).ToJsonString(new JsonSerializerOptions { WriteIndented = true }) :
                value is TrialRecord trial ? AssessSummary.Trial(trial).ToJsonString(new JsonSerializerOptions { WriteIndented = true }) :
                value is OverviewResponse overview ? OverviewPresentation.Overview(overview).ToJsonString(new JsonSerializerOptions { WriteIndented = true }) :
                value is ParsimonyReportResponse or ParsimonyReportSetResponse ? ParsimonyReportJson.Serialize(value) :
                ProjectionJson.Serialize(value)) +
                Environment.NewLine);

        if (value is null)
            return new CommandResult(0, TrialAdvice.None(null, "<proposalId>") + Environment.NewLine);

        var text = value switch
        {
            // Shared projections
            ProjectSummaryProjection p => ProjectionTextRenderer.Render(p),
            ProposalListProjection p => ProjectionTextRenderer.Render(p),
            ProposalDetailProjection { Intents: { } intents } => intents.GetRawText() + Environment.NewLine,
            ProposalDetailProjection p => ProjectionTextRenderer.Render(p),
            CorpusListProjection p => ProjectionTextRenderer.Render(p),
            CorpusDetailProjection p => ProjectionTextRenderer.Render(p),
            ProjectConfigurationProjection p => ProjectionTextRenderer.Render(p),
            DryRunProjection p => ProjectionTextRenderer.Render(p, includeEffects),
            RetirementProposalReviewProjection p => ProjectionTextRenderer.Render(p),
            ApplyProjection p => ProjectionTextRenderer.Render(p, includeEffects),
            ApplyPendingResult { Receipt: { } receipt } => ProjectionTextRenderer.Render(receipt, includeEffects),
            ApplyPendingResult => "Nothing to apply." + Environment.NewLine,
            AppliedLogProjection p => ProjectionTextRenderer.Render(p),

            // Proposal, Draft, Compose, Apply, and decision-evidence responses
            PendingChangesSnapshot p => ProposalTextRenderer.RenderPendingChanges(p),
            DecisionEvidenceShowResponse r => ProposalTextRenderer.RenderEvidenceShow(r),
            DecisionEvidenceListResponse r => ProposalTextRenderer.RenderEvidenceList(r),
            DecisionEvidenceExportSummary r => ProposalTextRenderer.RenderEvidenceExport(r),
            DecisionEvidenceExportResponse r => ProposalTextRenderer.RenderDecisionEvidenceExportPage(r),
            TrialReportRowsSummary r => $"Wrote {r.Rows} row(s) ({r.RetirementRows} retirement, {r.Rows - r.RetirementRows - r.WitnessRows - r.StoppedRows} loss, {r.StoppedRows} stopped, {r.WitnessRows} witness; {r.Bytes} bytes, sha256 {r.Sha256}) to {r.Path}; attestation {(!r.HasAttestation ? "absent" : r.Complete ? "complete" : "incomplete: " + string.Join(", ", r.Limitations))}.{Environment.NewLine}",
            DraftCreatedResponse r => ProposalTextRenderer.RenderDraftCreated(r),
            SetGlossAddedResponse r => ProposalTextRenderer.RenderSetGlossAdded(r),
            DeleteLexemeFormAddedResponse r => ProposalTextRenderer.RenderDeleteLexemeFormAdded(r),
            ComposedOperationsResponse r => ProposalTextRenderer.RenderComposedOperations(r),
            ComposedBatchResponse r => ProposalTextRenderer.RenderComposedBatch(r),
            PromoteGlossAddedResponse r => ProposalTextRenderer.RenderPromoteGlossAdded(r),
            DraftFieldChangedResponse r => $"Set {r.Field} on draft '{r.DraftName}'.{Environment.NewLine}",
            ProposalStatusChangedResponse r => ProposalTextRenderer.RenderStatusChanged(r),
            ProposalTextChangedResponse r => ProposalTextRenderer.RenderTextChanged(r),
            ProposalTextCheckResponse r => ProposalTextRenderer.RenderTextCheck(r),
            ProposalCommentChangedResponse r => ProposalTextRenderer.RenderCommentChanged(r),
            ProposalPictureChangedResponse r => ProposalTextRenderer.RenderPictureChanged(r),
            ProposalPicturesResponse r => ProposalTextRenderer.RenderPictures(r),
            ProposalFinalizedResponse r => ProposalTextRenderer.RenderProposalFinalized(r),
            DraftDiscardedResponse r => ProposalTextRenderer.RenderDraftDiscarded(r),
            ReopenedResponse r => ProposalTextRenderer.RenderReopened(r),
            OperationsRemovedResponse r => ProposalTextRenderer.RenderOperationsRemoved(r),
            ProposalDeletedResponse r => ProposalTextRenderer.RenderProposalDeleted(r),
            ProposalReviewResponse r => ProposalTextRenderer.RenderProposalReview(r),
            ReviewMarkResponse r => $"Proposal {r.ProposalId}: entry {r.EntryKey} is " +
                (r.LookedAt ? "marked looked at." : "no longer marked looked at.") + Environment.NewLine,
            ProposalStandings r => ProposalTextRenderer.RenderProposalStandings(r),

            // Store, worker, project, corpus, report, and record import/export responses
            StorePruneResponse r => StoreAndProjectTextRenderer.RenderStorePrune(r),
            WorkerStopResponse r => StoreAndProjectTextRenderer.RenderWorkerStop(r),
            StoreBackupResponse r => string.Format(CultureInfo.CurrentCulture, CliStrings.StoreBackupFormat,
                r.BackupDirectory, r.SchemaVersion, r.Files.Count, r.FwDataNote) + Environment.NewLine,
            StoreRestoreResponse r => string.Format(CultureInfo.CurrentCulture, CliStrings.StoreRestoreFormat,
                r.StorePath, r.SchemaVersion, r.BackupDirectory,
                r.PreRestoreDirectory ?? "(there was no store to replace)", r.Quarantined.Count) + Environment.NewLine,
            StoreRestorePointResponse r => string.Format(CultureInfo.CurrentCulture, CliStrings.StoreRestorePointFormat,
                r.FwDataPath, r.ProposalId, r.PointCreatedUtc.ToString("u", CultureInfo.InvariantCulture), r.ProposalRows) +
                (r.KeptProjectFile is null ? "" :
                    string.Format(CultureInfo.CurrentCulture, CliStrings.StoreRestorePointKeptFormat, r.KeptProjectFile)) +
                Environment.NewLine,
            StoreRelocateResponse r => string.Format(CultureInfo.CurrentCulture,
                r.Changed ? CliStrings.StoreRelocateFormat : CliStrings.StoreRelocateUnchangedFormat,
                r.OldProjectPath, r.NewProjectPath, r.IdentityEvidence) +
                (r.OldProjectStillExists ? CliStrings.StoreRelocateOldStillExists : "") +
                (r.TransferredProjectTag is { } transferredTag
                    ? string.Format(CultureInfo.CurrentCulture, CliStrings.StoreRelocateTransferredTagFormat, transferredTag)
                    : "") +
                Environment.NewLine,
            CorpusAddedResponse r => StoreAndProjectTextRenderer.RenderCorpusAdded(r),
            CorpusBundleAddedResponse r => StoreAndProjectTextRenderer.RenderCorpusBundleAdded(r),
            ReportKindListResponse r => StoreAndProjectTextRenderer.RenderReportKindList(r),
            IdConvertResponse r => StoreAndProjectTextRenderer.RenderIdConvert(r),
            ReportResponse r => CliTextFormatting.WithReceipt(StoreAndProjectTextRenderer.RenderReport(r), r.Out),
            ProjectInitializationResponse r => StoreAndProjectTextRenderer.RenderProjectInitialization(r),
            ProjectTagResponse r => "Project tag: " + r.Tag + Environment.NewLine,
            ProjectCreatedResponse r => StoreAndProjectTextRenderer.RenderProjectCreated(r),
            ProjectCopiedResponse r => StoreAndProjectTextRenderer.RenderProjectCopied(r),
            ProjectExportedResponse r => StoreAndProjectTextRenderer.RenderProjectExported(r),
            ProjectPublishedResponse r => StoreAndProjectTextRenderer.RenderProjectPublished(r),
            ProjectPublishCheckResponse r => StoreAndProjectTextRenderer.RenderProjectPublishCheck(r),
            ProjectWordFormingResponse r => StoreAndProjectTextRenderer.RenderProjectWordForming(r),
            ProjectSetupResponse r => r.SetupSkipped
                ? "Setup skipped for this project." + Environment.NewLine
                : "Setup remains open." + Environment.NewLine,
            TextInventoryResponse r => StoreAndProjectTextRenderer.RenderTextInventory(r),
            WritingSystemsResponse r => StoreAndProjectTextRenderer.RenderWritingSystems(r),
            RecordImportResponse r => StoreAndProjectTextRenderer.RenderRecordImport(r),
            RecordExportResponse r => StoreAndProjectTextRenderer.RenderRecordExport(r),
            LexiconDocumentImportResponse r => StoreAndProjectTextRenderer.RenderLexiconDocumentImport(r),

            // Parsimony, retirement-review, notebook record-types, and composer discovery
            RetirementReviewQueryResponse r => ParsimonyTextRenderer.RenderRetirementReview(r),
            ParsimonyReportResponse r => ParsimonyTextRenderer.RenderParsimonyReport(r),
            ParsimonyReportSetResponse r => ParsimonyTextRenderer.RenderParsimonyReportSet(r),
            ParsimonyCandidateEvidenceResponse r => ParsimonyTextRenderer.RenderParsimonyCandidateEvidence(r),
            ParsimonyMeasureCatalogResponse r => ParsimonyTextRenderer.RenderParsimonyMeasureCatalog(r),
            NotebookRecordTypesResponse r => ParsimonyTextRenderer.RenderNotebookRecordTypes(r),
            ProposalParsimonyStatus r => ParsimonyStatusText.Render(r),
            ParsimonyExpectationProjection p => ParsimonyTextRenderer.RenderParsimonyExpectations(p),
            FindComposerResponse r => ParsimonyTextRenderer.RenderFindComposer(r),

            // Assessment, Trial, Baseline, Selection, Job, Progress, and Overview responses
            SameShapeSummary r => TrialReviewTextRenderer.RenderSameShapes(r),
            GrammarProgressResponse r => GrammarProgressText.Render(r),
            GrammarDuplicationResponse r => GrammarProgressText.RenderDuplication(r),
            ReadingDelta r => ReadingDeltaText.Render(r),
            ProposalTrialAnswer r => JsonNode.Parse(r.Json)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
            TrialRecord r => AssessmentTextRenderer.RenderTrial(r),
            TrialReviewResult r => TrialReviewTextRenderer.Render(r),
            JobEnqueuedResponse r => r.JobId + Environment.NewLine,
            JobStatusResponse r => AssessmentTextRenderer.RenderJobStatus(r),
            JobQueueListResponse r => AssessmentTextRenderer.RenderJobQueueList(r),
            JobAssessmentsResponse r => AssessmentTextRenderer.RenderJobAssessments(r),
            BaselineCaptureResponse r => AssessmentTextRenderer.RenderBaselineCaptured(r),
            AssessCommandResponse r => AssessmentTextRenderer.RenderAssessed(r),
            DefaultSelectionResponse r => AssessmentTextRenderer.RenderDefaultSelection(r),
            NamedSelectionProjection p => AssessmentTextRenderer.RenderDefaultSelection(new DefaultSelectionResponse(p)),
            ProgressResponse r => AssessmentTextRenderer.RenderProgress(r),
            SourceProgressResponse r => AssessmentTextRenderer.RenderSourceProgress(r),
            OverviewResponse r => AssessmentTextRenderer.RenderOverview(r),
            StatusResponse r => StoreAndProjectTextRenderer.RenderStatus(r),
            UndoResponse r => StoreAndProjectTextRenderer.RenderUndo(r),
            ReportProblemResponse r => StoreAndProjectTextRenderer.RenderReportProblem(r),
            ActivitySummary r => AssessmentTextRenderer.RenderActivity(r),

            // Diagnostics, forms queries, phonology examples, traces, warnings, grammar checks, and inspection
            PhonologyExamplesSavedResponse r => DiagnosticsTextRenderer.RenderPhonologyExamplesSaved(r),
            PhonologyExamplesListResponse r => DiagnosticsTextRenderer.RenderPhonologyExamplesList(r),
            PhonologyExamplesPageResponse r => DiagnosticsTextRenderer.RenderPhonologyExamplesPage(r),
            PhonologyResultsPageResponse r => DiagnosticsTextRenderer.RenderPhonologyResultsPage(r),
            PhonologyExampleResultResponse r => DiagnosticsTextRenderer.RenderPhonologyExampleResult(r),
            HandAnalysisCheckResponse r => "Hand analysis checked; no records changed.\n" +
                string.Join("\n", r.Pieces.Select(piece => $"  {piece.PieceKey}: type {piece.EffectiveMorphTypeId}; allomorph {piece.AllomorphId}")) +
                "\n" + string.Join("\n", r.Diagnostics.Select(diagnostic => $"  {diagnostic.Pointer}: {diagnostic.Message}")) + "\n",
            GrammarCheckResponse r => DiagnosticsTextRenderer.RenderGrammarCheck(r),
            WarningsResponse r => DiagnosticsTextRenderer.RenderWarnings(r),
            CheckResponse r => CheckText.Render(r),
            ObjectUsesResponse r => DiagnosticsTextRenderer.RenderUses(r),
            InspectResponse r => DiagnosticsTextRenderer.RenderInspect(r),
            WordTraceResponse r => DiagnosticsTextRenderer.RenderTrace(r),
            RejectionTraceResponse r => DiagnosticsTextRenderer.RenderRejectionTrace(r),
            WhyNotResponse r => WhyNotRenderer.Render(r),
            WhyLostResponse r => WhyLostRenderer.Render(r),
            FormsExplainResponse r => FormsExplainMarkdown.Render(r),
            FormsTransduceResponse r => DiagnosticsTextRenderer.RenderFormsTransduce(r),
            GenerateBatchResponse r => GenerateBatchMarkdown.Render(r),
            FormsQueryResponse r => DiagnosticsTextRenderer.RenderFormsQuery(r),
            WordReadStateResponse r => DiagnosticsTextRenderer.RenderWordReadState(r),
            WordContextResponse r => DiagnosticsTextRenderer.RenderWordContext(r),
            LexicalEntryResponse r => DiagnosticsTextRenderer.RenderLexicalEntries(r),

            // Grammar Decision Record (Guide) responses
            GdrListResponse r => GuideTextRenderer.RenderGdrList(r),
            GdrShowResponse r => GuideTextRenderer.RenderGdrShow(r),
            GdrCheckResponse r => GuideTextRenderer.RenderGdrCheck(r),
            GdrEditResponse r => GuideTextRenderer.RenderGdrEdit(r),
            GdrEditBatchResponse r => GuideTextRenderer.RenderGdrEditBatch(r),
            GdrDecideBatchResponse r => GuideTextRenderer.RenderGdrDecideBatch(r),
            GdrAddResponse r => GuideTextRenderer.RenderGdrAdd(r),
            GdrMoveResponse r => GuideTextRenderer.RenderGdrMove(r),
            GuideSourceAddResponse r => GuideTextRenderer.RenderGuideSourceAdd(r),
            GuideSourceLinkResponse r => GuideTextRenderer.RenderGuideSourceLink(r),
            GuideSourceLinkBatchResponse r => GuideTextRenderer.RenderGuideSourceLinkBatch(r),
            GuideSourceListResponse r => GuideTextRenderer.RenderGuideSourceList(r),
            GuidePatternAddResponse r => GuideTextRenderer.RenderGuidePatternAdd(r),
            GuidePatternRetireResponse r => GuideTextRenderer.RenderGuidePatternRetire(r),
            GuidePatternApproveResponse r => GuideTextRenderer.RenderGuidePatternApprove(r),
            GuideReaffirmResponse r => GuideTextRenderer.RenderGuideReaffirm(r),
            GdrRefreshTablesResponse r => GuideTextRenderer.RenderGdrRefresh(r),

            // Sources, requests, issues, coverage, dispositions, and word decisions
            SourcePassageResponse r => SourceTextRenderer.RenderPassage(r),
            SourceListResponse r => SourceTextRenderer.RenderList(r),
            SourceShowResponse r => SourceTextRenderer.RenderShow(r),
            SourceWhereResponse r => SourceTextRenderer.RenderWhere(r),
            CurrentGetResponse r => SourceTextRenderer.RenderCurrent(r),
            SourceLocalResponse r => SourceTextRenderer.RenderLocal(r),
            SourceStageResponse r => SourceTextRenderer.RenderStaged(r),
            SourceApprovalStageResponse r => SourceTextRenderer.RenderApprovalStaged(r),
            RequestListResponse r => RequestRenderer.RenderList(r),
            IssueResponse r => IssueRenderer.RenderItem(r),
            ProposalMetaResponse r => IssueRenderer.RenderProposalMeta(r),
            BlackRecordResponse r => r.Note,
            IssueListResponse r => IssueRenderer.RenderList(r),
            CoverageResponse r => CliTextFormatting.WithReceipt(CoverageRenderer.Render(r), r.Out),
            DisposeFormsResponse r => DispositionRenderer.RenderDisposed(r),
            DisposeFromFileResponse r => DispositionRenderer.RenderFromFile(r),
            ImportWordDecisionsResponse r => WordDecisionRenderer.RenderImport(r),
            ExportWordDecisionsResponse r => WordDecisionRenderer.RenderExport(r),
            UndisposeFormsResponse r => DispositionRenderer.RenderUndisposed(r),
            ShowDispositionResponse r => DispositionRenderer.RenderShown(r),
            ListDispositionsResponse r => DispositionRenderer.RenderListed(r),
            RequestCreatedResponse r => $"Request {r.Request.RequestId} is open: {r.Request.TargetLabel}.{Environment.NewLine}",
            RequestWithdrawnResponse r => $"Request {r.RequestId} withdrawn.{Environment.NewLine}",

            _ => throw new NotSupportedException($"No text rendering registered for '{typeof(T)}'."),
        };
        return new CommandResult(0, text);
    }
}
