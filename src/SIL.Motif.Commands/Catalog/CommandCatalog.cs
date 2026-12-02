using System.Collections.Generic;
using SIL.Motif.Contract.HandAnalyses;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Corpus;

namespace SIL.Motif.Commands.Catalog;

/// <summary>
/// The sole enumeration of Motif's command handlers (ADR 0018 decision 2): one entry per public
/// handler in <see cref="ProposalCommands"/>, <see cref="PendingChanges"/>,
/// <see cref="CorpusCommands"/>, <see cref="ConfigCommands"/>,
/// <see cref="ReportCommands"/>, <see cref="CompareCommands"/>, <see cref="ReviewNumbersCommand"/>,
/// <see cref="BaselineCaptureCommand"/>, <see cref="FindComposerCommand"/>,
/// <see cref="Assess.AssessCommand"/>, <see cref="Assess.StatsCommand"/>, <see cref="SelectionCommands"/>,
/// <see cref="ProjectSetupCommands"/>, <see cref="Queries.TextInventoryQuery"/>, <see cref="OverviewCommand"/>,
/// <see cref="TimingCommand"/>, <see cref="Queries.GrammarCheckQuery"/>, <see cref="Queries.GrammarReadQuery"/>,
/// <see cref="JobCommands"/>, <see cref="PendingChangesWorkflow"/>, <see cref="ReadStateCommands"/>,
/// <see cref="PhonologyExampleCommands"/>,
/// <see cref="Queries.WordContextQuery"/>, <see cref="Queries.WordTraceQuery"/>, <see cref="Queries.ObjectUsesQuery"/>,
/// <see cref="Queries.InspectQuery"/>, and <see cref="Diagnostics.ArtifactRetentionCommands"/>.
/// The project setup group reaches <see cref="ProjectCreateCommand"/> and <see cref="ProjectInitializationCommand"/>.
/// The person-only project tag commands reach <see cref="ProjectTagCommands"/>.
/// </summary>
/// <remarks>
/// The report list reaches <see cref="ReportCommands.ListKinds"/>, waited Dry Runs reach
/// <see cref="JobCommands.WaitForDryRun"/>, waited Trials reach <see cref="JobCommands.WaitForJob"/>,
/// pending Trials reach <see cref="PendingChangesWorkflow.Measure"/>, every Apply verb reaches the one Apply path
/// in <see cref="PendingChangesWorkflow"/>, and a saved trace reaches <see cref="Queries.WordTraceQuery.Load"/>.
/// Each has its own entry. Every other name is the literal CLI
/// verb (or its complete space-separated nested form, such as <c>"jobs show"</c>) that reaches its one named
/// handler, pinned equal to <c>CliVerbCatalog.All</c> by
/// <c>CommandCatalogParityTests.EveryCataloguedCommandHasExactlyOneCliVerb</c>.
/// </remarks>
public static class CommandCatalog
{
    public static IReadOnlyList<CommandDescriptor> All { get; } = HandWritten().Concat(ProposalCommands.ComposerDescriptors.Select(
        composer => new CommandDescriptor(composer.Verb, typeof(ComposeIntentRequest), typeof(ComposedOperationsResponse),
            composer.Surface, composer.Agent) { ExposeAsAgentTool = composer.AgentTool })).ToArray();

    private static CommandDescriptor[] HandWritten() => new[]
    {
        new CommandDescriptor("query forms", typeof(FormsQueryRequest), typeof(FormsQueryResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("query pairs", typeof(PairsQueryRequest), typeof(PairsQueryResponse), CommandSurface.Released, AgentClass.Read)
            { ExposeAsAgentTool = false },
        new CommandDescriptor("query values", typeof(QueryValuesRequest), typeof(PhonValuesResponse), CommandSurface.Released, AgentClass.Read)
            { ExposeAsAgentTool = false },
        new CommandDescriptor("query corpus forms", typeof(CorpusFormsRequest), typeof(CorpusFormsResponse), CommandSurface.Released, AgentClass.Read)
            { ExposeAsAgentTool = false },
        new CommandDescriptor("query corpus screen", typeof(CorpusScreenRequest), typeof(CorpusScreenResponse), CommandSurface.Released, AgentClass.Evaluate),
        // ProposalCommands
        new CommandDescriptor("open", typeof(OpenRequest), typeof(ProjectSummaryProjection), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("hand-analysis check", typeof(HandAnalysisCheckRequest), typeof(HandAnalysisCheckResponse),
            CommandSurface.Released, AgentClass.Read) { ExposeAsAgentTool = false },
        new CommandDescriptor("progress", typeof(ProgressRequest), typeof(ProgressResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("analyses", typeof(ManualAnalysesRequest), typeof(AnalysisAggregateProjection), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("new", typeof(NewDraftRequest), typeof(DraftCreatedResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("import", typeof(RecordImportRequest), typeof(RecordImportResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("record export", typeof(RecordExportRequest), typeof(RecordExportResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("pending-changes", typeof(PendingChangesRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.Read),
        new CommandDescriptor("put-pending-change", typeof(PutPendingChangeRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("remove-analysis", typeof(RemoveAnalysisRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("accept-new-set", typeof(AcceptNewSetRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("remove-pending-change", typeof(RemovePendingChangeRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("recheck-pending-changes", typeof(RecheckPendingChangesRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("reconfirm-pending-change", typeof(ReconfirmPendingChangeRequest),
            typeof(PendingChangesSnapshot), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("apply --all-pending", typeof(ApplyPendingRequest),
            typeof(ApplyPendingResult), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("trial --pending", typeof(MeasurePendingRequest),
            typeof(MeasurePendingResult), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("find-composer", typeof(FindComposerRequest), typeof(FindComposerResponse),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("review-numbers", typeof(ReviewNumbersCommand.Request),
            typeof(ReviewNumbersResponse), CommandSurface.Developer, AgentClass.Read),
        new CommandDescriptor("add-set-gloss", typeof(AddSetGlossRequest), typeof(SetGlossAddedResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor(
            "add-delete-lexeme-form", typeof(AddDeleteLexemeFormRequest), typeof(DeleteLexemeFormAddedResponse), CommandSurface.Autonomous, AgentClass.Draft),
        new CommandDescriptor(
            "compose-author-lexeme-form", typeof(ComposeAuthorLexemeFormRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor(
            "compose-author-feature-structure", typeof(ComposeAuthorFeatureStructureRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-phoneme", typeof(ComposeAuthorPhonemeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-natural-class", typeof(ComposeAuthorNaturalClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-edit-natural-class", typeof(ComposeEditNaturalClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-relink-natural-class", typeof(ComposeRelinkNaturalClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-environment", typeof(ComposeAuthorEnvironmentRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-phonological-rule", typeof(ComposeAuthorPhonologicalRuleRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-metathesis-rule", typeof(ComposeAuthorMetathesisRuleRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-part-of-speech", typeof(ComposeAuthorPartOfSpeechRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-inflection-feature", typeof(ComposeAuthorInflectionFeatureRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-inflection-class", typeof(ComposeAuthorInflectionClassRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-stem-name", typeof(ComposeAuthorStemNameRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-lexical-entry", typeof(ComposeAuthorLexicalEntryRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-alternate-form", typeof(ComposeAuthorAlternateFormRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-affix-slot", typeof(ComposeAuthorAffixSlotRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-affix-template", typeof(ComposeAuthorAffixTemplateRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-edit-adhoc-prohibition", typeof(ComposeEditAdhocProhibitionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-edit-affix-slot", typeof(ComposeEditAffixSlotRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-edit-affix-template", typeof(ComposeEditAffixTemplateRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-edit-inflectional-affix", typeof(ComposeEditInflectionalAffixRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-edit-allomorph-condition", typeof(ComposeEditAllomorphConditionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("order-allomorphs", typeof(ComposeOrderAllomorphsRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-author-text", typeof(ComposeAuthorTextRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-edit-analysis-decision", typeof(ComposeEditAnalysisDecisionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose-batch", typeof(ComposeBatchRequest),
            typeof(ComposedBatchResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("compose", typeof(ComposeRequest),
            typeof(ComposedBatchResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("promote-gloss", typeof(PromoteGlossRequest), typeof(PromoteGlossAddedResponse), CommandSurface.Autonomous, AgentClass.Draft),
        new CommandDescriptor("label", typeof(LabelRequest), typeof(DraftFieldChangedResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("finalize", typeof(FinalizeRequest), typeof(ProposalFinalizedResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("discard-draft", typeof(DiscardDraftRequest), typeof(DraftDiscardedResponse), CommandSurface.Autonomous, AgentClass.HumanOnly),
        new CommandDescriptor("discard-empty-drafts", typeof(DiscardEmptyDraftsRequest), typeof(EmptyDraftsDiscardedResponse), CommandSurface.Autonomous, AgentClass.HumanOnly),
        new CommandDescriptor("duplicate", typeof(DuplicateRequest), typeof(DuplicatedResponse), CommandSurface.Autonomous, AgentClass.Draft),
        new CommandDescriptor(
            "remove-operations", typeof(RemoveOperationsRequest), typeof(OperationsRemovedResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("split", typeof(SplitRequest), typeof(ProposalSplitResponse), CommandSurface.Autonomous, AgentClass.Draft),
        new CommandDescriptor("defer", typeof(DeferRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Autonomous, AgentClass.HumanOnly),
        new CommandDescriptor("undefer", typeof(UndeferRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Autonomous, AgentClass.HumanOnly),
        new CommandDescriptor("supersede", typeof(SupersedeRequest), typeof(ProposalStatusChangedResponse), CommandSurface.Autonomous, AgentClass.HumanOnly),
        new CommandDescriptor("show", typeof(ShowProposalRequest), typeof(ProposalDetailProjection), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("preflight", typeof(PreflightRequest), typeof(PreflightResponse), CommandSurface.Autonomous, AgentClass.Evaluate),
        new CommandDescriptor("apply", typeof(ApplyRequest), typeof(ApplyPendingResult), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("log", typeof(LogRequest), typeof(AppliedLogProjection), CommandSurface.Developer, AgentClass.Read),
        new CommandDescriptor("citations", typeof(CitationsRequest), typeof(CitationTraceResponse), CommandSurface.Developer, AgentClass.Read),
        new CommandDescriptor("evidence show", typeof(EvidenceShowRequest), typeof(DecisionEvidenceShowResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("evidence list", typeof(EvidenceListRequest), typeof(DecisionEvidenceListResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("evidence export", typeof(EvidenceExportRequest), typeof(DecisionEvidenceExportResponse), CommandSurface.Released, AgentClass.Read),

        // CorpusCommands
        new CommandDescriptor("add-corpus", typeof(AddCorpusRequest), typeof(CorpusAddedResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("add-document", typeof(AddDocumentRequest), typeof(CorpusDocumentAddedResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("add-corpus-bundle", typeof(AddCorpusBundleRequest), typeof(CorpusBundleAddedResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("corpora", typeof(ListCorporaRequest), typeof(CorpusListProjection), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("show-corpus", typeof(ShowCorpusRequest), typeof(CorpusDetailProjection), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("corpus-paste", typeof(PasteCorpusDocumentRequest), typeof(CorpusDocumentAddedResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("corpus-reindex", typeof(RebuildCorpusIndexRequest), typeof(RebuildCorpusIndexResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("corpus-open", typeof(OpenCorpusDocumentRequest), typeof(CorpusViewerDocument), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("corpus-range", typeof(CorpusRangeRequest), typeof(CorpusRangeResponse), CommandSurface.Developer, AgentClass.Read),

        // ConfigCommands
        new CommandDescriptor("config show", typeof(ShowConfigRequest), typeof(ProjectConfigurationProjection), CommandSurface.Released, AgentClass.Read),

        // IdConvertCommand
        new CommandDescriptor("id convert", typeof(IdConvertRequest), typeof(IdConvertResponse), CommandSurface.Released, AgentClass.Read),

        // ReportCommands — one verb, two handlers (see remarks)
        new CommandDescriptor("report", typeof(ProduceReportRequest), typeof(ReportResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("report --list-kinds", typeof(ListReportKindsRequest), typeof(ReportKindListResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony", typeof(EnqueueParsimonyReportRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("parsimony --wait", typeof(WaitForParsimonyReportRequest), typeof(ParsimonyReportResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("parsimony --measure all --wait", typeof(WaitForParsimonyReportSetRequest), typeof(ParsimonyReportSetResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("parsimony --rule-attempts", typeof(CheckRuleAttemptsRequest), typeof(SIL.Motif.Contract.Review.RuleAttemptSummary), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony --group", typeof(EnqueueParsimonyGroupRequest), typeof(ParsimonyReportSetResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("parsimony --dry-run", typeof(EnqueueParsimonyCandidateRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("parsimony --dry-run --wait", typeof(WaitForParsimonyCandidateRequest), typeof(ParsimonyCandidateEvidenceResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("parsimony status", typeof(ReadProposalParsimonyStatusRequest), typeof(ProposalParsimonyStatus), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony show", typeof(ShowParsimonyReportRequest), typeof(ParsimonyReportResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony latest", typeof(ReadLatestParsimonyReportRequest), typeof(ParsimonyLatestReportResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony retirement-review", typeof(ReadRetirementReviewRequest),
            typeof(RetirementReviewQueryResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony measures", typeof(ListParsimonyMeasuresRequest), typeof(ParsimonyMeasureCatalogResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony expectations", typeof(ReadParsimonyExpectationsRequest), typeof(ParsimonyExpectationProjection), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony view", typeof(ReadParsimonyViewRequest), typeof(ParsimonyNamedViewResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("parsimony record-types", typeof(ListNotebookRecordTypesRequest),
            typeof(NotebookRecordTypesResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parsimony dispose", typeof(RecordParsimonyDispositionFromFindingRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("parsimony revise", typeof(ReviseParsimonyDispositionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("parsimony retract", typeof(RetractParsimonyDispositionRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("parsimony negative confirm", typeof(ConfirmReviewedNegativeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("parsimony negative retract", typeof(RetractReviewedNegativeRequest),
            typeof(ComposedOperationsResponse), CommandSurface.Released, AgentClass.HumanOnly),

        // CompareCommands
        new CommandDescriptor("compare", typeof(ProduceComparisonRequest), typeof(CompareResponse), CommandSurface.Released, AgentClass.Evaluate),

        // BaselineCaptureCommand
        new CommandDescriptor("baseline capture", typeof(BaselineCaptureRequest), typeof(BaselineCaptureResponse), CommandSurface.Released, AgentClass.Evaluate),

        // AssessCommand
        new CommandDescriptor("assess", typeof(AssessRequest), typeof(AssessCommandResponse), CommandSurface.Released, AgentClass.Evaluate),

        // StatsCommand
        new CommandDescriptor("stats", typeof(StatsRequest), typeof(StatsCommandResponse), CommandSurface.Released, AgentClass.Evaluate),

        // Saved default Selection
        new CommandDescriptor("project create", typeof(ProjectCreateRequest),
            typeof(ProjectCreatedResponse), CommandSurface.Autonomous, AgentClass.HumanOnly),
        new CommandDescriptor("store backup", typeof(StoreBackupRequest),
            typeof(StoreBackupResponse), CommandSurface.Released, AgentClass.HumanOnly) { ExposeAsAgentTool = false },
        new CommandDescriptor("store restore", typeof(StoreRestoreRequest),
            typeof(StoreRestoreResponse), CommandSurface.Released, AgentClass.HumanOnly) { ExposeAsAgentTool = false },
        new CommandDescriptor("project word-forming", typeof(ProjectWordFormingRequest),
            typeof(ProjectWordFormingResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("project tag", typeof(ReadProjectTagRequest),
            typeof(ProjectTagResponse), CommandSurface.Released, AgentClass.Read)
            { ExposeAsAgentTool = false },
        new CommandDescriptor("project tag --set", typeof(SetProjectTagRequest),
            typeof(ProjectTagResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("project initialize", typeof(ProjectInitializationRequest),
            typeof(ProjectInitializationResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("selection show", typeof(ReadDefaultSelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("selection regression show", typeof(ReadRegressionSelectionRequest), typeof(RegressionSelectionResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("selection regression add", typeof(AddRegressionWordsRequest), typeof(RegressionEditResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("selection regression set-aside", typeof(SetAsideRegressionWordsRequest), typeof(RegressionEditResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("selection regression restore", typeof(RestoreRegressionWordsRequest), typeof(RegressionEditResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("selection regression remove", typeof(RemoveRegressionWordsRequest), typeof(RegressionEditResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("selection regression limit", typeof(RegressionLimitRequest), typeof(RegressionLimitResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("selection set-default", typeof(SetDefaultSelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("selection set-parsimony", typeof(SetParsimonySelectionRequest), typeof(DefaultSelectionResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("selection set-limits", typeof(SetSelectionLimitsRequest), typeof(NamedSelectionProjection), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("setup skip", typeof(SkipSetupRequest), typeof(ProjectSetupResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("store relocate", typeof(StoreRelocateRequest), typeof(StoreRelocateResponse), CommandSurface.Released, AgentClass.HumanOnly) { ExposeAsAgentTool = false },
        new CommandDescriptor("store prune", typeof(StorePruneRequest), typeof(StorePruneResponse), CommandSurface.Released, AgentClass.HumanOnly) { ExposeAsAgentTool = false },
        new CommandDescriptor("store artifacts", typeof(ArtifactInventoryRequest), typeof(ArtifactInventoryResponse),
            CommandSurface.Developer, AgentClass.HumanOnly) { ExposeAsAgentTool = false },
        new CommandDescriptor("texts list", typeof(TextInventoryRequest), typeof(TextInventoryResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("word read-state", typeof(WordReadStateRequest), typeof(WordReadStateResponse), CommandSurface.Developer, AgentClass.Draft),

        new CommandDescriptor("phonology-examples save", typeof(SavePhonologyExamplesRequest),
            typeof(PhonologyExamplesSavedResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("phonology-examples list", typeof(ListPhonologyExamplesRequest),
            typeof(PhonologyExamplesListResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("phonology-examples show", typeof(ShowPhonologyExamplesRequest),
            typeof(PhonologyExamplesPageResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("phonology-examples check", typeof(PhonologyCheckRequest),
            typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("phonology-examples results", typeof(PhonologyResultsRequest),
            typeof(PhonologyResultsResponse), CommandSurface.Released, AgentClass.Read),

        new CommandDescriptor("writing-systems", typeof(WritingSystemsRequest),
            typeof(WritingSystemsResponse), CommandSurface.Released, AgentClass.Read),

        // GdrQuery: the Grammar Guide from the current Baseline.
        new CommandDescriptor("guide list", typeof(GdrListRequest), typeof(GdrListResponse), CommandSurface.Autonomous, AgentClass.Read),
        new CommandDescriptor("guide show", typeof(GdrShowRequest), typeof(GdrShowResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("guide check", typeof(GdrCheckRequest), typeof(GdrCheckResponse), CommandSurface.Autonomous, AgentClass.Read),
        new CommandDescriptor("guide edit", typeof(GdrEditRequest), typeof(GdrEditResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("guide add", typeof(GdrAddRequest), typeof(GdrAddResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("guide move", typeof(GdrMoveRequest), typeof(GdrMoveResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("guide refresh-tables", typeof(GdrRefreshTablesRequest), typeof(GdrRefreshTablesResponse), CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("guide decide", typeof(GdrDecideRequest), typeof(GdrEditResponse), CommandSurface.Autonomous, AgentClass.Draft),

        // SourceQuery: Motif Sources from the current Baseline and the local file, behind the developer gate
        new CommandDescriptor("source list", typeof(SourceListRequest), typeof(SourceListResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("source show", typeof(SourceShowRequest), typeof(SourceShowResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("source passage", typeof(SourcePassageRequest), typeof(SourcePassageResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("source where", typeof(SourceWhereRequest), typeof(SourceWhereResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("current get", typeof(CurrentGetRequest), typeof(CurrentGetResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("source set-folder", typeof(SourceSetFolderRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source clear-folder", typeof(SourceClearFolderRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source add", typeof(SourceAddRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source set-name", typeof(SourceSetNameRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source set-context", typeof(SourceSetContextRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source set-versification", typeof(SourceSetVersificationRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source remove", typeof(SourceRemoveRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source restore", typeof(SourceRestoreRequest), typeof(SourceStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source approve", typeof(SourceApproveRequest), typeof(SourceApprovalStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("source clear", typeof(SourceClearApprovalRequest), typeof(SourceApprovalStageResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("current set", typeof(CurrentSetRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("current set --clear", typeof(CurrentClearRequest), typeof(SourceLocalResponse), CommandSurface.Developer, AgentClass.HumanOnly),

        // Overview and Timing
        new CommandDescriptor("overview", typeof(OverviewRequest), typeof(OverviewResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("difference produce", typeof(ProposalDifferenceProduceRequest), typeof(ProposalDifferenceResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("difference show", typeof(ProposalDifferenceShowRequest), typeof(ProposalDifferenceResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("group", typeof(GroupRequest), typeof(GroupResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("inventory", typeof(InventoryRequest), typeof(InventoryResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("workset build", typeof(WorksetBuildRequest), typeof(WorksetBuildResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("proposal compare", typeof(CompareProposalsRequest), typeof(ProposalComparison),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("proposal trial delta", typeof(ReadTrialDeltaRequest), typeof(ReadingDelta), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("proposal trial export", typeof(ReadTrialExportRequest), typeof(TrialExportReceipt),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("proposal trial", typeof(ReviewReadRequest), typeof(TrialReviewResult), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("warnings", typeof(WarningsRequest), typeof(WarningsResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("grammar check", typeof(GrammarCheckRequest), typeof(GrammarCheckResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("grammar progress", typeof(GrammarProgressRequest), typeof(GrammarProgressResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("grammar read", typeof(GrammarReadRequest), typeof(GrammarReadResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("lexicon find", typeof(LexiconFindRequest), typeof(System.Text.Json.Nodes.JsonObject), CommandSurface.Released, AgentClass.Read)
            { ExposeAsAgentTool = false },
        new CommandDescriptor("query timing", typeof(TimingRequest), typeof(TimingResponse), CommandSurface.Released, AgentClass.Read),
        // motif_activity is the MCP rendering of this summary, with Proposals and jobs the file cannot hold.
        new CommandDescriptor("activity", typeof(ActivityRequest), typeof(ActivitySummary), CommandSurface.Released, AgentClass.Read)
            { ExposeAsAgentTool = false },

        // ObjectUsesQuery: the words that use an object, the words it ran in, and what a set of words shares
        new CommandDescriptor("uses", typeof(ObjectUsesRequest), typeof(ObjectUsesResponse), CommandSurface.Developer, AgentClass.Read),

        // InspectQuery: one subject's facts, uses, timings and warnings, each section from its own source
        new CommandDescriptor("inspect", typeof(InspectRequest), typeof(InspectResponse), CommandSurface.Developer, AgentClass.Read),

        new CommandDescriptor("word-context", typeof(WordContextRequest), typeof(WordContextResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("lexical-entry", typeof(LexicalEntryRequest), typeof(LexicalEntryResponse), CommandSurface.Released, AgentClass.Read),

        // WordTraceQuery: one word's trace, live or from a saved file, as Try a Word reads it
        new CommandDescriptor("trace", typeof(WordTraceRequest), typeof(WordTraceResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("trace --load", typeof(WordTraceLoadRequest), typeof(WordTraceResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("parse", typeof(ParseTraceRequest), typeof(RejectionTraceResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("generate --batch", typeof(GenerateBatchRequest), typeof(GenerateBatchResponse), CommandSurface.Released, AgentClass.Evaluate) { ExposeAsAgentTool = false },
        new CommandDescriptor("forms explain", typeof(FormsExplainRequest), typeof(FormsExplainResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("forms transduce", typeof(FormsTransduceRequest), typeof(FormsTransduceResponse), CommandSurface.Released, AgentClass.Draft) { ExposeAsAgentTool = false },
        new CommandDescriptor("why-not", typeof(WhyNotRequest), typeof(WhyNotResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("proposal why-lost", typeof(WhyLostRequest), typeof(WhyLostResponse), CommandSurface.Released, AgentClass.Evaluate),


        // JobCommands
        new CommandDescriptor("dry-run", typeof(EnqueueDryRunRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("dry-run --wait", typeof(WaitForDryRunRequest), typeof(DryRunProjection), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("trial", typeof(EnqueueTrialRequest), typeof(JobEnqueuedResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("trial --wait", typeof(WaitForJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Evaluate),
        new CommandDescriptor("jobs wait", typeof(JobsWaitRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("jobs show", typeof(ShowJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("jobs assessments", typeof(JobAssessmentsRequest), typeof(JobAssessmentsResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("jobs list", typeof(ListActiveJobsRequest), typeof(JobQueueListResponse), CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("worker stop", typeof(WorkerStopRequest), typeof(WorkerStopResponse), CommandSurface.Released, AgentClass.HumanOnly) { ExposeAsAgentTool = false },
        new CommandDescriptor("jobs cancel", typeof(CancelJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("jobs requeue", typeof(RequeueJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("jobs move", typeof(MoveJobRequest), typeof(JobStatusResponse), CommandSurface.Released, AgentClass.HumanOnly),

        // ProposalStandingsCommand
        new CommandDescriptor("proposals", typeof(ProposalStandingsRequest), typeof(ProposalStandings), CommandSurface.Released, AgentClass.Read),

        // ProposalLifecycleCommand
        new CommandDescriptor("delete --proposal", typeof(DeleteProposalRequest), typeof(ProposalDeletedResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("reject --proposal", typeof(DeclineProposalRequest),
            typeof(ProposalStatusChangedResponse), CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("reopen --proposal", typeof(ReopenProposalRequest), typeof(ReopenedResponse),
            CommandSurface.Autonomous, AgentClass.Draft),
        new CommandDescriptor("withdraw", typeof(WithdrawProposalRequest), typeof(ProposalStatusChangedResponse),
            CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("proposal review", typeof(ProposalReviewRequest), typeof(ProposalReviewResponse),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("proposal rationale", typeof(SetRationaleRequest), typeof(ProposalTextChangedResponse),
            CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("proposal comment add", typeof(AddCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("proposal comment edit", typeof(EditCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("proposal comment delete", typeof(DeleteCommentRequest), typeof(ProposalCommentChangedResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("proposal picture add", typeof(AddPictureRequest), typeof(ProposalPictureChangedResponse),
            CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("proposal picture remove", typeof(RemovePictureRequest), typeof(ProposalPictureChangedResponse),
            CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("proposal picture show", typeof(ShowPicturesRequest), typeof(ProposalPicturesResponse),
            CommandSurface.Developer, AgentClass.HumanOnly),
        new CommandDescriptor("proposal regression", typeof(ProposalRegressionRequest), typeof(ProposalRegressionResponse),
            CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("proposal looked-at", typeof(ReviewMarkRequest), typeof(ReviewMarkResponse),
            CommandSurface.Developer, AgentClass.HumanOnly),
        // RequestCommands
        new CommandDescriptor("list requests", typeof(ListRequestsRequest), typeof(RequestListResponse),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("request create", typeof(CreateRequestRequest), typeof(RequestCreatedResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("request withdraw", typeof(WithdrawRequestRequest), typeof(RequestWithdrawnResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("request ask-again", typeof(AskAgainRequest), typeof(RequestCreatedResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        // HypothesisCommands: the ledger is CLI-only (ADR 0011); nothing here is an MCP tool.
        new CommandDescriptor("hypothesis add", typeof(AddHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("hypothesis test", typeof(RecordHypothesisTestRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("hypothesis decide", typeof(DecideHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("hypothesis link", typeof(LinkHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("hypothesis grade", typeof(GradeHypothesisRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("hypothesis answer", typeof(AnswerHypothesisQuestionRequest), typeof(HypothesisResponse),
            CommandSurface.Released, AgentClass.HumanOnly),
        new CommandDescriptor("hypothesis neighbours", typeof(HypothesisNeighboursRequest),
            typeof(HypothesisNeighboursResponse), CommandSurface.Released, AgentClass.Read) { ExposeAsAgentTool = false },
        new CommandDescriptor("hypothesis report", typeof(HypothesisReportRequest), typeof(HypothesisReportResponse),
            CommandSurface.Released, AgentClass.Read) { ExposeAsAgentTool = false },
        new CommandDescriptor("list hypotheses", typeof(ListHypothesesRequest), typeof(HypothesisListResponse),
            CommandSurface.Released, AgentClass.Read) { ExposeAsAgentTool = false },
        // WordTypeDispositionCommands: the three writes are agent-callable.
        new CommandDescriptor("wordform dispose", typeof(DisposeWordFormsRequest), typeof(DisposeFormsResponse),
            CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("wordform dispose --from-file", typeof(DisposeFromFileRequest), typeof(DisposeFromFileResponse),
            CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("wordform undispose", typeof(UndisposeWordFormsRequest), typeof(UndisposeFormsResponse),
            CommandSurface.Released, AgentClass.Draft),
        new CommandDescriptor("disposition show", typeof(ShowDispositionRequest), typeof(ShowDispositionResponse),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("disposition list", typeof(ListDispositionsRequest), typeof(ListDispositionsResponse),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("coverage", typeof(CoverageRequest), typeof(CoverageResponse),
            CommandSurface.Released, AgentClass.Read),
        new CommandDescriptor("apply --proposal", typeof(ApplyProposalRequest), typeof(ApplyPendingResult),
            CommandSurface.Released, AgentClass.HumanOnly),
    };
}
