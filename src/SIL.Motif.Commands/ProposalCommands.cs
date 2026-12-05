using System.Globalization;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Query.Subjects;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.RichText;
using SIL.Motif.Host.Store;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Model.Effects;
using SIL.Motif.Projection;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.LCModel;

namespace SIL.Motif.Commands;

/// <summary>
/// Testable command handlers for every Proposal and project-reading Motif CLI verb, driving the
/// project's paired database (see <see cref="SIL.Motif.Worker.Store.ProposalRepository"/>) and the
/// real Contract/Runner/Host APIs end to end. Each method here is a plain function of an explicit
/// request record returning a <see cref="CommandOutcome{T}"/>; the front ends parse input, render
/// outcomes, and record explicit user actions.
/// </summary>
/// <remarks>
/// <para>
/// This class never re-implements dry-run/apply/log semantics: it calls
/// <see cref="ProposalDryRunner.Run(DryRunScratch, SIL.Motif.Contract.Model.Proposal, BaselineParseUse)"/>, <see cref="ProposalApplier.Apply"/>,
/// <see cref="ProjectAppliedLog.ReadAll"/>, and <see cref="FwDataProjectLoader"/> through the shared handlers.
/// </para>
/// <para>
/// The static constructor force-loads the Runner assembly's module initializers up front. Kind
/// constants such as <c>LexicalSenseOperationKinds.SetGloss</c> are compiler-inlined literals, so a
/// command that only ever touches Contract's <see cref="ProposalJsonParser"/> (building or
/// finalizing a draft) would never otherwise trigger the Runner assembly to load and register its
/// kinds, and "Unknown operation kind" would fire even though a later DryRun/Apply in the same
/// process would have worked. Forcing it here once, up front, makes registration independent of
/// which command runs first.
/// </para>
/// </remarks>
public static partial class ProposalCommands
{
    static ProposalCommands()
    {
        OperationRegistryBootstrap.Initialize();
    }

    // Stored and compared JSON must read the same on every OS, so indentation never uses Windows CRLF.
    private static readonly JsonSerializerOptions DraftJsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Case-insensitive: Anchor's nested record matches JSON to ctor params, robust across runtimes.
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions ProposalJsonOptions = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        // Omit null entityId entirely: ParseOptionalId treats present-but-null as a type error, not absent.
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static CommandOutcome<ProjectSummaryProjection> Open(OpenRequest request) =>
        BuildProjectSummary(request.FwDataPath, request.ProductVersion);

    private static CommandOutcome<ProjectSummaryProjection> BuildProjectSummary(string fwDataPath, string productVersion)
    {
        StoreOpenState? upgraded = null;
        try
        {
            var fullPath = ResolveProjectPath(fwDataPath);
            var store = ProjectStoreCommand.OpenAndUpgradeStore(fullPath, productVersion);
            if (store.Value is { State: StoreOpenState.Upgraded } done) upgraded = done;
            if (!store.Succeeded) return CommandOutcome<ProjectSummaryProjection>.Refused(store.Refusal!);
            var identity = SIL.Motif.Host.Projects.FwDataIdentityReader.Read(fullPath);
            return CommandOutcome<ProjectSummaryProjection>.Success(
                new ProjectSummaryProjection(identity.Name, identity.LexicalEntryCount)
                { WritingSystems = identity.WritingSystems, Store = store.Value! });
        }
        catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
        {
            return CommandOutcome<ProjectSummaryProjection>.Refused(
                upgraded is null ? ProjectFileRefusal(ex) : AfterUpgrade(ProjectFileRefusal(ex), upgraded));
        }
    }

    // The project load failed after the store was upgraded, so the refusal still says what the upgrade did.
    private static Refusal AfterUpgrade(Refusal refusal, StoreOpenState upgraded)
    {
        var facts = new Dictionary<string, string>(refusal.Facts, StringComparer.Ordinal)
        {
            [RefusalFactNames.StoreUpgraded] = "true",
            ["fromSchema"] = upgraded.FromSchema?.ToString(CultureInfo.InvariantCulture) ?? "",
            ["toSchema"] = upgraded.ToSchema?.ToString(CultureInfo.InvariantCulture) ?? "",
        };
        if (upgraded.BackupDirectory is { } backup) facts[RefusalFactNames.StoreBackupDirectory] = backup;
        if (upgraded.ReportPath is { } report) facts[RefusalFactNames.StoreUpgradeReport] = report;
        return new Refusal(refusal.Code, refusal.Reason,
            $"{refusal.Message} The Motif store was already upgraded" +
            (upgraded.BackupDirectory is null ? "." : $"; backup {upgraded.BackupDirectory}."), facts);
    }

    public static CommandOutcome<AnalysisAggregateProjection> Analyses(ManualAnalysesRequest request)
    {
        if (request.Word is not null && string.IsNullOrWhiteSpace(request.Word))
            return CommandOutcome<AnalysisAggregateProjection>.Refused(new Refusal("analyses.empty-word",
                FailureReason.InvalidArgument, "Enter a word to read its manual analyses, or leave the word out for all."));
        var outcome = BuildManualAnalysisProjection(request.FwDataPath);
        if (request.Word is null || outcome.Value is not { } projection) return outcome;
        var word = request.Word.Trim().Normalize(System.Text.NormalizationForm.FormD);
        return CommandOutcome<AnalysisAggregateProjection>.Success(projection with
        {
            WordForms = projection.WordForms
                .Where(form => string.Equals(form.Form.Normalize(System.Text.NormalizationForm.FormD), word, StringComparison.Ordinal))
                .ToList(),
        });
    }

    public static CommandOutcome<AnalysisAggregateProjection> Analyses(AssessmentAnalysesRequest request)
    {
        var invalid = ValidateAssessmentAnalysisIds(request.AssessmentId, request.CurrentSelectionSha256,
            request.CurrentGrammarSourceSha256);
        if (invalid is not null) return CommandOutcome<AnalysisAggregateProjection>.Refused(invalid);
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<AnalysisAggregateProjection>.Refused(AssessmentNotFound(request.AssessmentId)),
            (database, project) => BuildAssessmentAnalysisProjection(database, project, request.AssessmentId,
                request.CurrentSelectionSha256, request.CurrentGrammarSourceSha256));
    }

    private static Refusal? ValidateAssessmentAnalysisIds(string assessmentId, string currentSelectionSha256,
        string currentGrammarSourceSha256)
    {
        try
        {
            if (!CanonicalId.TryParse(assessmentId, out _))
                throw new ArgumentException("A canonical assessment id is required.", nameof(assessmentId));
            Sha256Value.RequireCanonical(currentSelectionSha256, nameof(currentSelectionSha256));
            Sha256Value.RequireCanonical(currentGrammarSourceSha256, nameof(currentGrammarSourceSha256));
            return null;
        }
        catch (ArgumentException exception)
        {
            return new Refusal("assessment.invalid-id", FailureReason.InvalidArgument, exception.Message,
                Fact(("assessmentId", assessmentId)));
        }
    }

    private static Refusal AssessmentNotFound(string assessmentId) => new(
        "assessment.not-found", FailureReason.NotFound,
        $"Assessment '{assessmentId}' was not found in the Motif store.", Fact(("assessmentId", assessmentId)));

    private static CommandOutcome<AnalysisAggregateProjection> BuildAssessmentAnalysisProjection(
        MotifDatabase database,
        ProjectLocator project,
        string assessmentId,
        string currentSelectionSha256,
        string currentGrammarSourceSha256)
    {
        try
        {
            var invalid = ValidateAssessmentAnalysisIds(assessmentId, currentSelectionSha256, currentGrammarSourceSha256);
            if (invalid is not null) return CommandOutcome<AnalysisAggregateProjection>.Refused(invalid);

            AssessmentRecord record;
            try
            {
                record = new AssessmentRepository(database).Get(assessmentId);
            }
            catch (KeyNotFoundException)
            {
                return CommandOutcome<AnalysisAggregateProjection>.Refused(AssessmentNotFound(assessmentId));
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                return InvalidAssessmentEvidence(assessmentId, ex);
            }

            if (!record.Kind.IsStoredKind(AssessmentKind.Correctness) && !record.Kind.IsStoredKind(AssessmentKind.ParseTime))
                return CommandOutcome<AnalysisAggregateProjection>.Refused(new Refusal(
                    "assessment.aggregate-unavailable", FailureReason.Refused,
                    "An analyses aggregate requires a per-word ParseTime or Correctness Assessment.",
                    Fact(("assessmentId", assessmentId))));

            BaselineRecord? baseline;
            try { baseline = FindAssessmentBaseline(database, project, record); }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException)
            {
                return InvalidAssessmentEvidence(assessmentId, ex);
            }
            if (baseline is null || !File.Exists(baseline.FwDataPath))
                return CommandOutcome<AnalysisAggregateProjection>.Refused(new Refusal(
                    "assessment.baseline-unavailable", FailureReason.Refused,
                    "The exact Baseline for this Assessment is unavailable. Capture a Baseline and assess it again.",
                    Fact(("assessmentId", assessmentId))));
            using var reader = BaselineReadCache.Open(baseline.FwDataPath);
            var context = new AnalysisProjectContext("baseline", baseline.Token, baseline.SourceLastWriteUtc);

            if (record.Kind.IsStoredKind(AssessmentKind.Correctness) ||
                record.Words?.Any(word => word.Morphology is not null) == true ||
                record.OutcomeDigest is null || record.SemanticDigest is null || record.ModelFingerprint is null ||
                record.Pipeline is null || record.DiagnosticCount is null)
            {
                try
                {
                    return CommandOutcome<AnalysisAggregateProjection>.Success(AnalysisAggregateProjectionQuery.ReadMorphology(
                        reader.Cache, record.Words ?? throw new InvalidDataException("Assessment word detail was not loaded."),
                        new AnalysisAssessmentProvenance(record.Selection.Name, record.Selection.Sha256, record.GrammarSourceSha256),
                        currentSelectionSha256, currentGrammarSourceSha256, record.Kind.IsStoredKind(AssessmentKind.Correctness),
                        record.Invocation?.GrammarWarningLines) with { ProjectContext = context });
                }
                catch (InvalidDataException ex)
                {
                    return InvalidAssessmentEvidence(assessmentId, ex);
                }
            }

            return CommandOutcome<AnalysisAggregateProjection>.Success(AnalysisAggregateProjectionQuery.Read(
                reader.Cache, record.ToStored(), currentSelectionSha256, currentGrammarSourceSha256)
                with { ProjectContext = context });
        }
        catch (ArgumentException ex)
        {
            return CommandOutcome<AnalysisAggregateProjection>.Refused(new Refusal(
                "assessment.invalid-id", FailureReason.InvalidArgument, ex.Message,
                Fact(("assessmentId", assessmentId))));
        }
        catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
        {
            return CommandOutcome<AnalysisAggregateProjection>.Refused(ProjectFileRefusal(ex));
        }
    }

    private static BaselineRecord? FindAssessmentBaseline(MotifDatabase database, ProjectLocator project, AssessmentRecord record)
    {
        var token = JsonSerializer.Deserialize<BaselineToken>(record.BaselineToken, MotifJson.CreateOptions())
            ?? throw new InvalidDataException("The Assessment has no recorded Baseline identity.");
        var projectKey = ProjectWorkspaceKey.Compute(project);
        if (record.Invocation?.InvocationId is { } invocationId)
        {
            try
            {
                var retained = new RetainedInvocationRepository(database).Get(invocationId);
                if (retained.ProjectKey != projectKey || retained.BaselineToken != token)
                    throw new InvalidDataException("The retained invocation does not identify this Assessment's Baseline.");
                return new BaselineRecord(projectKey, token, retained.BaselineRootDirectory, retained.BaselineFwDataPath,
                    retained.BaselineSourceLastWriteUtc, retained.BaselinePublishedUtc);
            }
            catch (KeyNotFoundException) { }
        }
        var current = new BaselineRepository(database).GetCurrentPublished(projectKey);
        return current?.Token == token ? current : null;
    }

    private static CommandOutcome<AnalysisAggregateProjection> InvalidAssessmentEvidence(string assessmentId, Exception exception) =>
        CommandOutcome<AnalysisAggregateProjection>.Refused(new Refusal(
            "assessment.invalid-evidence", FailureReason.Refused, exception.Message, Fact(("assessmentId", assessmentId))));

    private static CommandOutcome<AnalysisAggregateProjection> BuildManualAnalysisProjection(string fwDataPath)
    {
        try
        {
            var fullPath = ResolveProjectPath(fwDataPath);
            using var reader = BaselineReadCache.Open(fullPath);
            var saved = new DateTimeOffset(File.GetLastWriteTimeUtc(reader.Cache.ProjectId.Path), TimeSpan.Zero);
            return CommandOutcome<AnalysisAggregateProjection>.Success(ManualAnalysisProjectionQuery.Read(reader.Cache)
                with { ProjectContext = new AnalysisProjectContext("saved-project", null, saved) });
        }
        catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
        {
            return CommandOutcome<AnalysisAggregateProjection>.Refused(ProjectFileRefusal(ex));
        }
    }

    public static CommandOutcome<DraftCreatedResponse> New(NewDraftRequest request)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (repository.DraftNameExists(request.DraftName))
                {
                    return CommandOutcome<DraftCreatedResponse>.Refused(
                        EmptyDraftOf(repository, request.DraftName)
                            ? EmptyDraftCollision(request.DraftName, "creating a new draft with this name")
                            : NameCollision(request.DraftName, "creating a new draft with this name"));
                }

                var proposalId = CanonicalId.Mint();
                var draft = new DraftDocument
                {
                    ProposalId = proposalId.Value,
                    // Empty: EnsureContractVersion populates this from whatever operations actually get authored.
                    ContractVersions = new Dictionary<string, string>(),
                    Requires = new List<string>(),
                    Label = request.Label,
                    Operations = new List<DraftOperation>(),
                };

                // The pending changes' name is reserved for their role, which is what then identifies them.
                repository.CreateDraft(request.DraftName, proposalId, SerializeDraft(draft),
                    request.DraftName == PendingChanges.DraftName ? ProposalRoles.PendingChanges : null);

                if (request.RequestId is { } requestId)
                {
                    var linked = new RequestRepository(database).Link(proposalId, requestId);
                    if (linked != RequestWriteOutcome.Written)
                    {
                        repository.DiscardDraft(request.DraftName);
                        return CommandOutcome<DraftCreatedResponse>.Refused(RequestLinkRefusal(requestId, linked));
                    }
                }

                return CommandOutcome<DraftCreatedResponse>.Success(
                    new DraftCreatedResponse(request.DraftName, draft.ProposalId, request.Label));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<DraftCreatedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<DraftCreatedResponse>.Refused(
                    DraftInvalid(ex.Message, ("draftName", request.DraftName)));
            }
        });
    }

    private static Refusal RequestLinkRefusal(string requestId, RequestWriteOutcome outcome) => outcome switch
    {
        RequestWriteOutcome.NotFound => new Refusal(RefusalCodes.RequestNotFound, FailureReason.NotFound,
            $"Request '{requestId}' was not found. Use a requestId that list requests returns.", Fact(("requestId", requestId))),
        RequestWriteOutcome.NotOpen => new Refusal(RefusalCodes.RequestNotOpen, FailureReason.Refused,
            $"Request '{requestId}' is not open, so no new Proposal answers it. Call list requests for the open ones.",
            Fact(("requestId", requestId))),
        _ => new Refusal(RefusalCodes.RequestProposalOpen, FailureReason.Refused,
            $"Another Proposal that is not yet decided already answers Request '{requestId}'. Finish or withdraw that " +
            "one first.", Fact(("requestId", requestId))),
    };

    /// <summary>
    /// Stages one sense gloss in a Draft. Writing the same sense and writing system again replaces the earlier
    /// operation's value, and its citation with <paramref name="citation"/>.
    /// </summary>
    public static CommandOutcome<SetGlossAddedResponse> AddSetGloss(AddSetGlossRequest request,
        SIL.Motif.Contract.Model.OperationCitation? citation = null)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (!TryLoadDraft(repository, request.DraftName, out var draft, out var loadedJson))
                    return CommandOutcome<SetGlossAddedResponse>.Refused(DraftNotFound(request.DraftName));

                if (!ObjectId.TryParse(request.Target, out var targetId, out var idError))
                {
                    return CommandOutcome<SetGlossAddedResponse>.Refused(InvalidTarget(request.Target, idError));
                }

                if (string.IsNullOrEmpty(request.Ws))
                    return CommandOutcome<SetGlossAddedResponse>.Refused(InvalidWs(request.DraftName));

                if (!TryResolveDependsOn(draft, request.DependsOn, out var resolvedDependsOn, out var dependsOnError))
                {
                    return CommandOutcome<SetGlossAddedResponse>.Refused(new Refusal(
                        "operation.invalid-dependency", FailureReason.Refused, dependsOnError!,
                        Fact(("draftName", request.DraftName))));
                }

                var previous = draft.Operations.LastOrDefault(operation =>
                    operation.Kind == LexicalSenseOperationKinds.SetGloss &&
                    operation.Target == targetId.Value &&
                    operation.After.TryGetValue("ws", out var ws) &&
                    ws.ValueKind == JsonValueKind.String && ws.GetString() == request.Ws);
                var operationId = previous is null ? DraftOperationId("set-gloss", draft, targetId.Value + "|" + request.Ws) : CanonicalId.Parse(previous.OperationId);
                var authored = new DraftOperation
                {
                    OperationId = operationId.Value,
                    Kind = LexicalSenseOperationKinds.SetGloss,
                    Target = targetId.Value,
                    DependsOn = resolvedDependsOn,
                    After = new Dictionary<string, JsonElement>
                    {
                        ["ws"] = JsonSerializer.SerializeToElement(request.Ws),
                        ["text"] = JsonSerializer.SerializeToElement(request.Text),
                    },
                };
                if (previous is null) draft.Operations.Add(authored);
                else
                {
                    previous.After = authored.After;
                    previous.DependsOn = authored.DependsOn;
                    DropRecordImportMark(draft, previous.OperationId);
                }
                (previous ?? authored).Cite(citation);
                EnsureContractVersion(draft, LexicalSenseOperationKinds.SetGloss);
                RequireNoSlotConflict(draft, (previous ?? authored).OperationId);

                if (!TrySaveLoadedDraft(database, repository, request.DraftName, loadedJson, draft))
                    return CommandOutcome<SetGlossAddedResponse>.Refused(DraftRevisionConflict(request.DraftName));

                return CommandOutcome<SetGlossAddedResponse>.Success(new SetGlossAddedResponse(
                    request.DraftName, operationId.Value, targetId.Value, request.Ws, request.Text,
                    resolvedDependsOn, draft.Operations.Count, previous is not null));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<SetGlossAddedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<SetGlossAddedResponse>.Refused(
                    DraftInvalidFrom(ex, ("draftName", request.DraftName)));
            }
        });
    }

    /// <summary>
    /// Adds a <c>lexical/lexEntry/deleteLexemeForm</c> operation: a real, already-lowered
    /// cascading-delete operation kind (<see cref="LexEntryLexemeFormOperationKinds.DeleteLexemeForm"/>),
    /// exposed here so the removal analysis has a genuine cascading-delete operation to test
    /// against, not a synthetic one. Its <c>after</c> payload is the empty object — an entry has at
    /// most one lexeme form, so nothing is left to disambiguate once the target entry is known.
    /// An optional citation records the source beside that operation.
    /// </summary>
    public static CommandOutcome<DeleteLexemeFormAddedResponse> AddDeleteLexemeForm(
        AddDeleteLexemeFormRequest request, SIL.Motif.Contract.Model.OperationCitation? citation = null)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (!TryLoadDraft(repository, request.DraftName, out var draft, out var loadedJson))
                    return CommandOutcome<DeleteLexemeFormAddedResponse>.Refused(DraftNotFound(request.DraftName));

                if (!ObjectId.TryParse(request.Target, out var targetId, out var idError))
                {
                    return CommandOutcome<DeleteLexemeFormAddedResponse>.Refused(
                        InvalidTarget(request.Target, idError));
                }

                var operationId = DraftOperationId("delete-lexeme-form", draft, targetId.Value);

                var operation = new DraftOperation
                {
                    OperationId = operationId.Value,
                    Kind = LexEntryLexemeFormOperationKinds.DeleteLexemeForm,
                    Target = targetId.Value,
                    After = new Dictionary<string, JsonElement>(),
                };
                operation.Cite(citation);
                draft.Operations.Add(operation);
                EnsureContractVersion(draft, LexEntryLexemeFormOperationKinds.DeleteLexemeForm);
                RequireNoSlotConflict(draft, operationId.Value);

                if (!TrySaveLoadedDraft(database, repository, request.DraftName, loadedJson, draft))
                    return CommandOutcome<DeleteLexemeFormAddedResponse>.Refused(DraftRevisionConflict(request.DraftName));

                return CommandOutcome<DeleteLexemeFormAddedResponse>.Success(new DeleteLexemeFormAddedResponse(
                    request.DraftName, operationId.Value, targetId.Value, draft.Operations.Count));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<DeleteLexemeFormAddedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<DeleteLexemeFormAddedResponse>.Refused(
                    DraftInvalidFrom(ex, ("draftName", request.DraftName)));
            }
        });
    }

    /// <summary>
    /// Runs <see cref="AuthorLexemeFormComposer"/> against a live project and appends the operations
    /// it resolves to a draft — the CLI's first Layer-1 authoring surface (ADR 0013 decision 1). The
    /// agent authors one intent rather than enumerating up to three operations by hand; the intent
    /// itself is recorded as non-hashed provenance on the eventual Proposal, never entering its intent
    /// digest.
    /// </summary>
    /// <remarks>
    /// <see cref="ComposeAuthorLexemeFormRequest.IntentJson"/> is
    /// <c>{ "entry": "...", "morphType": "...", "ws": "...", "text": "...", "isAbstract": false,
    /// "sense": "...", "glossWs": "...", "glossText": "..." }</c> — see
    /// <see cref="AuthorLexemeFormIntentParser"/> for the exact closed schema.
    /// </remarks>
    public static CommandOutcome<ComposedOperationsResponse> ComposeAuthorLexemeForm(
        ComposeAuthorLexemeFormRequest request)
    {
        return ComposeSoundSystem(request.FwDataPath, request.ProductVersion, request.DraftName, request.IntentJson,
            DraftComposers["compose-author-lexeme-form"]);
    }

    /// <summary>
    /// Appends an empty feature-structure create for an existing or earlier-staged stem, inflectional affix or
    /// derivational affix MSA to a Draft. An occupied owning slot is refused; the existing structure is preserved.
    /// </summary>
    /// <remarks>
    /// Closed input is <c>{ "msa": "&lt;canonical ID&gt;" }</c>. The exact MSA identity selects
    /// <c>grammar/moStemMsa/createMsFeatures</c> or <c>grammar/moInflAffMsa/createInflFeats</c>, or for a derivational affix with <c>side</c> the
    /// <c>grammar/moDerivAffMsa/createFromMsFeatures</c> or <c>createToMsFeatures</c> kind.
    /// Inflectional affix features are word requirements. The returned
    /// <see cref="ComposedOperationsResponse.CreatedObjects"/> entry carries the actual dispatched create
    /// kind and structure identity to use in <see cref="ComposeIntent"/> with the <c>compose-author-feature-value</c> verb.
    /// </remarks>
    public static CommandOutcome<ComposedOperationsResponse> ComposeAuthorFeatureStructure(
        ComposeAuthorFeatureStructureRequest request)
    {
        return ComposeSoundSystem(request.FwDataPath, request.ProductVersion, request.DraftName, request.IntentJson,
            DraftComposers["compose-author-feature-structure"]);
    }

    /// <summary>
    /// Adds a <c>lexical/lexSense/setGloss</c> operation evidenced by a stored corpus — the only
    /// sanctioned route from the Motif store into the language project (ADR 0023 decision 1). The
    /// corpus's origin travels with the operation as non-hashed provenance, so a licence obligation a
    /// promoted value carries (e.g. CC-BY-SA attribution) is never lost between the evidence and the
    /// dictionary entry it justified. An optional citation records the source of that value separately.
    /// </summary>
    /// <remarks>
    /// The draft and the corpus both live in the project's paired database, opened once through
    /// <see cref="ProjectStoreCommand.Run{T}"/> so the two never disagree about which project a corpus
    /// id names.
    /// </remarks>
    public static CommandOutcome<PromoteGlossAddedResponse> PromoteGloss(PromoteGlossRequest request,
        SIL.Motif.Contract.Model.OperationCitation? citation = null)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (!TryLoadDraft(repository, request.DraftName, out var draft, out var loadedJson))
                    return CommandOutcome<PromoteGlossAddedResponse>.Refused(DraftNotFound(request.DraftName));

                var corpus = CorpusCommands.StoreFor(database).Load(request.CorpusId);
                if (corpus is null)
                {
                    return CommandOutcome<PromoteGlossAddedResponse>.Refused(new Refusal(
                        "corpus.not-found", FailureReason.NotFound,
                        $"Corpus '{request.CorpusId}' not found. Run 'corpora' to see what is there.",
                        Fact(("corpusId", request.CorpusId))));
                }

                if (request.DocumentId is not null && corpus.Documents.All(d => d.DocumentId != request.DocumentId))
                {
                    return CommandOutcome<PromoteGlossAddedResponse>.Refused(new Refusal(
                        "corpus.document-not-found", FailureReason.NotFound,
                        $"Corpus '{request.CorpusId}' has no document '{request.DocumentId}'.",
                        Fact(("corpusId", request.CorpusId), ("documentId", request.DocumentId))));
                }

                if (!ObjectId.TryParse(request.Target, out var targetId, out var idError))
                {
                    return CommandOutcome<PromoteGlossAddedResponse>.Refused(
                        InvalidTarget(request.Target, idError));
                }

                if (string.IsNullOrEmpty(request.Ws))
                    return CommandOutcome<PromoteGlossAddedResponse>.Refused(InvalidWs(request.DraftName));

                var operationId = DraftOperationId("promote-gloss", draft, targetId.Value + "|" + request.Ws);

                var operation = new DraftOperation
                {
                    OperationId = operationId.Value,
                    Kind = LexicalSenseOperationKinds.SetGloss,
                    Target = targetId.Value,
                    After = new Dictionary<string, JsonElement>
                    {
                        ["ws"] = JsonSerializer.SerializeToElement(request.Ws),
                        ["text"] = JsonSerializer.SerializeToElement(request.Text),
                    },
                };
                operation.Cite(citation);
                draft.Operations.Add(operation);
                EnsureContractVersion(draft, LexicalSenseOperationKinds.SetGloss);
                RequireNoSlotConflict(draft, operationId.Value);

                var origin = corpus.Provenance.Origin;
                var provenanceJson = JsonSerializer.Serialize(new
                {
                    operationId = operationId.Value,
                    corpusId = request.CorpusId,
                    documentId = request.DocumentId,
                    description = origin.Description,
                    licence = origin.Licence,
                    retrievedUtc = origin.RetrievedUtc,
                });
                using var provenanceDocument = JsonDocument.Parse(provenanceJson);
                draft.PromotionProvenance.Add(provenanceDocument.RootElement.Clone());

                if (!TrySaveLoadedDraft(database, repository, request.DraftName, loadedJson, draft))
                    return CommandOutcome<PromoteGlossAddedResponse>.Refused(DraftRevisionConflict(request.DraftName));

                return CommandOutcome<PromoteGlossAddedResponse>.Success(new PromoteGlossAddedResponse(
                    request.DraftName, operationId.Value, targetId.Value, request.Ws, request.Text,
                    request.CorpusId, origin.Licence, draft.Operations.Count));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<PromoteGlossAddedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<PromoteGlossAddedResponse>.Refused(
                    DraftInvalidFrom(ex, ("draftName", request.DraftName)));
            }
        });
    }

    /// <summary>Validates each dependsOn id is already a canonical operation id present in draft.</summary>
    private static bool TryResolveDependsOn(
        DraftDocument draft, IReadOnlyList<string>? dependsOn, out List<string> resolved, out string? error)
    {
        resolved = new List<string>();
        error = null;

        if (dependsOn is null)
            return true;

        var existingIds = new HashSet<string>(draft.Operations.Select(o => o.OperationId), StringComparer.Ordinal);

        foreach (var raw in dependsOn)
        {
            if (!CanonicalId.TryParse(raw, out var id, out var idError))
            {
                error = $"--depends-on '{raw}' is not a valid canonical operation id: {idError}";
                return false;
            }

            if (!existingIds.Contains(id.Value))
            {
                error = $"--depends-on '{id.Value}' does not name an operation already in this draft.";
                return false;
            }

            resolved.Add(id.Value);
        }

        return true;
    }

    public static CommandOutcome<DraftFieldChangedResponse> Label(LabelRequest request) =>
        SetDraftField(request.FwDataPath, request.ProductVersion, request.DraftName, "label", request.Text,
            (draft) => draft.Label = request.Text);

    private static CommandOutcome<DraftFieldChangedResponse> SetDraftField(
        string fwDataPath, string productVersion, string draftName, string fieldName, string value,
        Action<DraftDocument> setter)
    {
        return ProjectStoreCommand.Run(fwDataPath, productVersion, (database, _) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (!TryLoadDraft(repository, draftName, out var draft, out var loadedJson))
                    return CommandOutcome<DraftFieldChangedResponse>.Refused(DraftNotFound(draftName));

                setter(draft);
                if (!TrySaveLoadedDraft(database, repository, draftName, loadedJson, draft))
                    return CommandOutcome<DraftFieldChangedResponse>.Refused(DraftRevisionConflict(draftName));

                return CommandOutcome<DraftFieldChangedResponse>.Success(
                    new DraftFieldChangedResponse(draftName, fieldName, value));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<DraftFieldChangedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(fwDataPath));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<DraftFieldChangedResponse>.Refused(
                    DraftInvalid(ex.Message, ("draftName", draftName)));
            }
        });
    }

    public static CommandOutcome<ProposalFinalizedResponse> Finalize(FinalizeRequest request) => Finalize(request, ProposalTexts.Check);

    /// <summary>Finalizes with <paramref name="check"/> as the Rationale check, which a test may interleave a write with.</summary>
    internal static CommandOutcome<ProposalFinalizedResponse> Finalize(FinalizeRequest request, ProposalTexts.TextCheck check)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (!repository.DraftNameExists(request.DraftName))
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(DraftNotFound(request.DraftName));
                var draftRecord = repository.GetDraft(request.DraftName);
                if (request.ExpectedRevision is not null &&
                    DraftRevision.Compute(draftRecord.ProposalJson) != request.ExpectedRevision)
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(DraftRevisionConflict(request.DraftName));
                var draft = DeserializeDraft(draftRecord.ProposalJson!);

                if (string.IsNullOrWhiteSpace(draft.Label))
                {
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(DraftInvalid(
                        $"Draft '{request.DraftName}' cannot be finalized without a short description (label). " +
                        $"Set it with 'label --draft {request.DraftName} <text>', then finalize again.",
                        ("draftName", request.DraftName)));
                }

                if (string.IsNullOrWhiteSpace(draftRecord.Rationale))
                {
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(new Refusal(
                        "proposal.rationale-empty", FailureReason.InvalidArgument,
                        $"Draft '{request.DraftName}' cannot be finalized without a Rationale. Write what the " +
                        $"Proposal changes and why with 'proposal rationale {draft.ProposalId} --text <markdown>', " +
                        "then finalize again.",
                        Fact(("draftName", request.DraftName), ("proposalId", draft.ProposalId))));
                }

                // Rechecked as the Baseline may have moved; a Draft declined or withdrawn reaches no reviewer.
                var reachesReviewer = request.ThenMove?.To is not (ManifestStatus.Rejected or ManifestStatus.Withdrawn);
                var storedRationale = draftRecord.Rationale;
                if (reachesReviewer)
                {
                    var rationale = check(database, project, draftRecord.Rationale);
                    if (rationale.ProjectUnavailable)
                        return CommandOutcome<ProposalFinalizedResponse>.Refused(ProposalTexts.RationaleUnchecked(
                            $"Draft '{request.DraftName}' cannot be finalized yet: its Rationale links to the project, " +
                            "but the project's Baseline could not be read to check it. Try again, or capture a Baseline first.",
                            ("draftName", request.DraftName), ("proposalId", draft.ProposalId)));
                    if (!rationale.IsClean)
                        return CommandOutcome<ProposalFinalizedResponse>.Refused(ProposalTexts.RationaleFindings(
                            $"Draft '{request.DraftName}' cannot be finalized while its Rationale has something a reader " +
                            $"would see as wrong. Fix these with 'proposal rationale {draft.ProposalId} --text <markdown>', " +
                            "then finalize again:", rationale.Findings,
                            ("draftName", request.DraftName), ("proposalId", draft.ProposalId)));
                    // An older text with a raw < is stored in its normalised form; only that escape is rewritten here.
                    var normalized = ProposalTextChecker.Normalize(storedRationale!);
                    if (!string.Equals(normalized, storedRationale, StringComparison.Ordinal))
                    {
                        if (!repository.NormalizeRationaleText(CanonicalId.Parse(draft.ProposalId), storedRationale!, normalized,
                                new RationaleWriteExpectation(draftRecord.Status, draftRecord.DraftName)))
                            return CommandOutcome<ProposalFinalizedResponse>.Refused(ProposalTexts.RationaleStale(
                                $"Draft '{request.DraftName}' was not finalized: its Rationale changed after it was checked. " +
                                "Finalize again.", ("draftName", request.DraftName), ("proposalId", draft.ProposalId)));
                        storedRationale = normalized;
                    }
                }
                var thenMove = request.ThenMove is { Comment: { } comment } move
                    ? move with { Comment = ProposalTexts.Check(database, project, comment).Text }
                    : request.ThenMove;

                if (draft.Operations.Count == 0)
                {
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(DraftInvalid(
                        $"Draft '{request.DraftName}' has no operations; add at least one (e.g. " +
                        "'add-set-gloss') before finalize.",
                        ("draftName", request.DraftName)));
                }

                var proposalJson = BuildProposalJson(draft);
                SIL.Motif.Host.LcmUtils.FwDataProjectLoader.EnsureSldr();

                SIL.Motif.Contract.Model.Proposal envelope;
                try
                {
                    envelope = ProposalJsonParser.Parse(proposalJson);
                }
                catch (ContractParseException ex)
                {
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(new Refusal(
                        "proposal.inconsistent", FailureReason.Refused,
                        $"Draft '{request.DraftName}' failed Proposal validation: {ex.Message}",
                        Fact(("draftName", request.DraftName))));
                }

                SIL.Motif.Runner.Operations.ProposalOperationSlotValidator.Validate(envelope);

                var intentDigest = IntentDigest.Compute(envelope);

                var finalization = repository.Finalize(request.DraftName, intentDigest, proposalJson,
                    draft.Label!, request.ExpectedRevision, thenMove, reachesReviewer ? storedRationale : null);
                if (finalization == DraftFinalizationResult.DraftChanged)
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(DraftRevisionConflict(request.DraftName));
                if (finalization == DraftFinalizationResult.RationaleChanged)
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(ProposalTexts.RationaleStale(
                        $"Draft '{request.DraftName}' was not finalized: its Rationale changed after it was checked. " +
                        "Finalize again.", ("draftName", request.DraftName), ("proposalId", draft.ProposalId)));
                if (finalization == DraftFinalizationResult.MoveRefused)
                    return CommandOutcome<ProposalFinalizedResponse>.Refused(new Refusal(
                        "proposal.invalid-status", FailureReason.Refused,
                        $"Proposal {draft.ProposalId} could not be moved, so the Draft was left as it was.",
                        Fact(("proposalId", draft.ProposalId), ("draftName", request.DraftName))));

                return CommandOutcome<ProposalFinalizedResponse>.Success(new ProposalFinalizedResponse(
                    request.DraftName, draft.ProposalId, intentDigest, envelope.Operations.Count,
                    finalization == DraftFinalizationResult.Amended));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<ProposalFinalizedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<ProposalFinalizedResponse>.Refused(
                    DraftInvalid(ex.Message, ("draftName", request.DraftName)));
            }
        });
    }

    private static Refusal DraftRevisionConflict(string draftName) => new(
        "draft.revision-conflict", FailureReason.Refused,
        "The Draft changed after it was checked. Reload it before finalizing.",
        Fact(("draftName", draftName)));

    /// <summary>
    /// Discards a Draft. A never-finalized Draft (from <see cref="New"/> or <see cref="Duplicate"/>) has
    /// its row deleted outright, after its Trial jobs and the evidence they recorded are removed in the same
    /// transaction. It is kept, with a named refusal and nothing changed, while a Trial runs or when a result
    /// is still pinned, retained or cited. A Draft <see cref="Reopen"/> produced is reverted instead: only
    /// <c>DraftName</c>/<c>DraftJson</c> are cleared, in one transaction, leaving the Proposal it was
    /// reopened from exactly at its prior committed revision
    /// (<see cref="ProposalRepository.DiscardDraft(string, string?)"/>).
    /// </summary>
    public static CommandOutcome<DraftDiscardedResponse> DiscardDraft(DiscardDraftRequest request) =>
        DiscardDraft(request, emptyDraftId: null);

    /// <summary>
    /// Discards a Draft the caller names, as the CLI offers it. The pending-changes Draft is the person's own and is
    /// refused here; the window discards it through <see cref="DiscardDraft(DiscardDraftRequest)"/>.
    /// </summary>
    public static CommandOutcome<DraftDiscardedResponse> DiscardNamedDraft(DiscardDraftRequest request) =>
        request.DraftName == PendingChanges.DraftName
            ? CommandOutcome<DraftDiscardedResponse>.Refused(new Refusal(RefusalCodes.DraftDiscardPendingChanges,
                FailureReason.Refused,
                "The pending-changes Draft holds a person's unapplied changes. Apply or discard it in the window.",
                Fact(("draftName", request.DraftName))))
            : DiscardDraft(request);

    private static CommandOutcome<DraftDiscardedResponse> DiscardDraft(DiscardDraftRequest request, CanonicalId? emptyDraftId)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                var draft = repository.GetDraft(request.DraftName);
                if (RefusalIfNotYours(repository, draft.ProposalId, request.DraftName) is { } notYours)
                    return CommandOutcome<DraftDiscardedResponse>.Refused(notYours);
                if (request.ExpectedRevision is not null &&
                    DraftRevision.Compute(draft.ProposalJson) != request.ExpectedRevision)
                    return CommandOutcome<DraftDiscardedResponse>.Refused(DraftRevisionConflict(request.DraftName));
                var removedTrials = new List<string>();
                var wasReopened = repository.DiscardDraft(request.DraftName, draft.ProposalJson,
                    DraftDiscardTrials.Remover(database, project, removedTrials), emptyDraftId);
                if (!wasReopened) Review.ReviewMarks.ClearAll(database, draft.ProposalId.Value);
                TrialScratchRetention.DeleteJobs(removedTrials);

                return CommandOutcome<DraftDiscardedResponse>.Success(
                    new DraftDiscardedResponse(request.DraftName, wasReopened));
            }
            catch (KeyNotFoundException)
            {
                return CommandOutcome<DraftDiscardedResponse>.Refused(DraftNotFound(request.DraftName));
            }
            catch (DraftChangedException)
            {
                return CommandOutcome<DraftDiscardedResponse>.Refused(DraftRevisionConflict(request.DraftName));
            }
            catch (DraftAuthoredContentException exception)
            {
                return CommandOutcome<DraftDiscardedResponse>.Refused(new Refusal(RefusalCodes.DraftAuthoredContent,
                    FailureReason.Refused, exception.Message, Fact(("draftName", request.DraftName))));
            }
            catch (DraftTrialRunningException)
            {
                return CommandOutcome<DraftDiscardedResponse>.Refused(new Refusal(RefusalCodes.DraftTrialRunning,
                    FailureReason.Refused, "This Draft is being tried. Wait for the try to finish, then discard it.",
                    Fact(("draftName", request.DraftName))));
            }
            catch (ProposalRetainedByExampleSetException exception)
            {
                return CommandOutcome<DraftDiscardedResponse>.Refused(new Refusal(RefusalCodes.DraftRetainedByExampleSet,
                    FailureReason.Refused, exception.Message, Fact(("draftName", request.DraftName))));
            }
            catch (ProposalEvidenceRetainedException exception)
            {
                return CommandOutcome<DraftDiscardedResponse>.Refused(new Refusal(RefusalCodes.DraftEvidenceRetained,
                    FailureReason.Refused, exception.Message, Fact(("draftName", request.DraftName))));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<DraftDiscardedResponse>.Refused(
                    DraftInvalid(ex.Message, ("draftName", request.DraftName)));
            }
        });
    }

    /// <summary>Loads a finalized revision's content into a Draft with the SAME proposal id, so finalize amends.</summary>
    internal static DraftDocument DraftOf(string id, ManifestDocument manifest, SIL.Motif.Contract.Model.Proposal envelope) => new()
    {
        ProposalId = id,
        ContractVersions = new Dictionary<string, string>(envelope.ContractVersions),
        Requires = envelope.Requires.Select(r => r.Value).ToList(),
        Label = manifest.Label,
        Operations = envelope.Operations.Select(ToDraftOperation).ToList(),
        ComposerProvenance = ExtractComposerProvenance(envelope.Extensions),
        PromotionProvenance = ExtractPromotionProvenance(envelope.Extensions),
    };

    public static CommandOutcome<ReopenedResponse> Reopen(ReopenRequest request)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var id = request.ProposalId;
            try
            {
                var repository = new ProposalRepository(database);
                if (repository.DraftNameExists(request.DraftName))
                {
                    return CommandOutcome<ReopenedResponse>.Refused(NameCollision(
                        request.DraftName, "reopening a Proposal with this draft name"));
                }

                id = NormalizeId(request.ProposalId);
                var canonicalId = CanonicalId.Parse(id);
                var (record, envelope) = repository.GetFinalized(canonicalId);
                var manifest = ProposalRecordMapping.ToManifest(record);
                if (SIL.Motif.Host.CallerIdentity.IsAgent && AgentApprovalRefusal(envelope.Operations) is { } copiedApproval)
                    return CommandOutcome<ReopenedResponse>.Refused(copiedApproval);
                if (record.Status == ManifestStatus.Applied)
                    return CommandOutcome<ReopenedResponse>.Refused(new Refusal(
                        "proposal.already-applied", FailureReason.Refused,
                        "An applied Proposal cannot be amended under the same ID. Create a new Proposal.",
                        Fact(("proposalId", id))));
                if (record.Status == ManifestStatus.Superseded)
                    return CommandOutcome<ReopenedResponse>.Refused(new Refusal(
                        "proposal.superseded", FailureReason.Refused,
                        $"This Proposal was replaced by {record.SupersededBy}. Open that one instead.",
                        Fact(("proposalId", id), ("supersededBy", record.SupersededBy))));

                var draft = DraftOf(id, manifest, envelope);
                using var lease = record.IsPendingChanges ? ProjectApplyLease.TryAcquire(database.Project.FullFwDataPath) : null;
                if (record.IsPendingChanges && lease is null)
                    return CommandOutcome<ReopenedResponse>.Refused(ProjectApplyLease.Busy(request.FwDataPath));
                repository.ReopenAsDraft(canonicalId, request.DraftName, SerializeDraft(draft));

                return CommandOutcome<ReopenedResponse>.Success(new ReopenedResponse(
                    id, request.DraftName, manifest.CurrentIntentDigest, draft.Operations.Count));
            }
            catch (RequestProposalOpenException ex)
            {
                return CommandOutcome<ReopenedResponse>.Refused(RequestLinkRefusal(ex.RequestId, RequestWriteOutcome.ProposalOpen));
            }
            catch (KeyNotFoundException)
            {
                return CommandOutcome<ReopenedResponse>.Refused(ProposalNotFound(id));
            }
            catch (InvalidDataException ex)
            {
                return CommandOutcome<ReopenedResponse>.Refused(new Refusal(
                    "proposal.inconsistent", FailureReason.StoreInconsistent, ex.Message,
                    Fact(("proposalId", id))));
            }
            catch (ArgumentException ex)
            {
                return CommandOutcome<ReopenedResponse>.Refused(new Refusal(
                    "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                    Fact(("proposalId", id))));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ReopenedResponse>.Refused(new Refusal(
                    "proposal.inconsistent", FailureReason.Refused, ex.Message, Fact(("proposalId", id))));
            }
        });
    }

    private static readonly string[] DeferrableFrom = ProposalLifecycle.AllowedFromWire(ProposalTransition.Defer);
    private static readonly string[] UndeferrableFrom = ProposalLifecycle.AllowedFromWire(ProposalTransition.Undefer);
    private static readonly string[] RejectableFrom = ProposalLifecycle.AllowedFromWire(ProposalTransition.Reject);
    private static readonly string[] WithdrawableFrom = ProposalLifecycle.AllowedFromWire(ProposalTransition.Withdraw);
    private static readonly string[] SupersedableFrom = ProposalLifecycle.AllowedFromWire(ProposalTransition.Supersede);

    /// <summary>Moves a Proposal to <c>deferred</c>: still wanted, not currently applicable (ADR 0007 decision 3).</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Defer(DeferRequest request) =>
        TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Deferred,
            DeferrableFrom, null,
            (repository, id, _) => repository.Transition(id, DeferrableFrom, ManifestStatus.Deferred), ownOnly: true);

    /// <summary>The system Comment an undefer leaves, so the Proposal's conversation shows it came back.</summary>
    public const string UndeferNote = "Brought back to Waiting.";

    /// <summary>
    /// Moves a Deferred Proposal back to <c>proposed</c>, the open state it was deferred from, and records a system
    /// Comment saying so. Any evidence released at the Deferral is not restored; a new Trial measures again.
    /// </summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Undefer(UndeferRequest request) =>
        TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Proposed,
            UndeferrableFrom, null,
            (repository, id, _) => repository.TransitionWithSystemNote(id, UndeferrableFrom, ManifestStatus.Proposed, UndeferNote),
            ownOnly: true);

    /// <summary>Moves a Proposal to <c>rejected</c>: not wanted, as opposed to wanted later.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Reject(RejectRequest request) =>
        TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Rejected,
            RejectableFrom, null,
            (repository, id, _) => repository.Transition(id, RejectableFrom, ManifestStatus.Rejected));

    /// <summary>Declines a Proposal and saves the person's reason as one store transaction.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> RejectWithComment(RejectRequest request, string reason) =>
        TransitionStatus(request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Rejected,
            RejectableFrom, null,
            (repository, id, tidy) => repository.TransitionWithComment(id, RejectableFrom, ManifestStatus.Rejected, tidy(reason)));

    /// <summary>Moves an open Proposal to <c>withdrawn</c>: its author took it back; it can be reopened as a Draft.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Withdraw(RejectRequest request) =>
        TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Withdrawn,
            WithdrawableFrom, null,
            (repository, id, _) => repository.Transition(id, WithdrawableFrom, ManifestStatus.Withdrawn), ownOnly: true);

    /// <summary>Marks a Proposal <c>superseded</c> by another, naming which one replaced it.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Supersede(SupersedeRequest request)
    {
        string supersededById;
        try
        {
            supersededById = NormalizeId(request.SupersededByProposalId);
        }
        catch (ArgumentException ex)
        {
            return CommandOutcome<ProposalStatusChangedResponse>.Refused(new Refusal(
                "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                Fact(("supersededByProposalId", request.SupersededByProposalId))));
        }

        string proposalId;
        try
        {
            proposalId = NormalizeId(request.ProposalId);
        }
        catch (ArgumentException ex)
        {
            return CommandOutcome<ProposalStatusChangedResponse>.Refused(new Refusal(
                "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                Fact(("proposalId", request.ProposalId))));
        }

        if (string.Equals(proposalId, supersededById, StringComparison.Ordinal))
        {
            return CommandOutcome<ProposalStatusChangedResponse>.Refused(new Refusal(
                "proposal.supersede-self", FailureReason.InvalidArgument,
                $"Proposal {proposalId} cannot be replaced by itself. Name the other Proposal that replaces it.",
                Fact(("proposalId", proposalId), ("supersededByProposalId", supersededById))));
        }

        return TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Superseded,
            SupersedableFrom, supersededById,
            (repository, id, _) =>
            {
                // Any status counts as existing: a replacement may itself be rejected or applied.
                try
                {
                    repository.GetForTransition(CanonicalId.Parse(supersededById));
                }
                catch (KeyNotFoundException)
                {
                    throw new KeyNotFoundException(
                        $"The replacement Proposal '{supersededById}' is not in the store, so {id} was left as it was. " +
                        "Run 'proposals --include-set-aside' to see committed proposals.");
                }

                return repository.Transition(
                    id, SupersedableFrom, ManifestStatus.Superseded, supersededById);
            }, ownOnly: true);
    }

    /// <summary>Moves a Proposal to a new status, refusing if its current status is not an allowed origin.</summary>
    private static CommandOutcome<ProposalStatusChangedResponse> TransitionStatus(
        string fwDataPath, string productVersion, string proposalId, string newStatus, string[] allowedFrom,
        string? relatedProposalId, Func<ProposalRepository, CanonicalId, Func<string, string>, StatusTransitionOutcome> persist,
        bool ownOnly = false)
    {
        return ProjectStoreCommand.Run(fwDataPath, productVersion, (database, project) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                var id = NormalizeId(proposalId);
                var canonicalId = CanonicalId.Parse(id);

                CommandOutcome<ProposalStatusChangedResponse> InvalidStatus(string status) =>
                    CommandOutcome<ProposalStatusChangedResponse>.Refused(new Refusal(
                        "proposal.invalid-status", FailureReason.Refused,
                        $"Proposal {id} is '{status}'; cannot move to '{newStatus}' from there. " +
                        $"Allowed from: {string.Join(", ", allowedFrom)}.",
                        Fact(("proposalId", id), ("status", status), ("requestedStatus", newStatus))));

                ProposalRecord record;
                try
                {
                    record = repository.GetForTransition(canonicalId);
                }
                catch (KeyNotFoundException)
                {
                    return CommandOutcome<ProposalStatusChangedResponse>.Refused(ProposalNotFound(id));
                }

                if (ownOnly && RefusalIfNotYours(repository, canonicalId, id) is { } notYours)
                    return CommandOutcome<ProposalStatusChangedResponse>.Refused(notYours);
                if (Array.IndexOf(allowedFrom, record.Status) < 0) return InvalidStatus(record.Status);

                // The write re-checks status in its own transaction; an Apply may commit after the read.
                var outcome = persist(repository, canonicalId, text => ProposalTexts.Check(database, project, text).Text);
                if (!outcome.Moved) return InvalidStatus(outcome.Status);

                return CommandOutcome<ProposalStatusChangedResponse>.Success(
                    new ProposalStatusChangedResponse(id, newStatus, relatedProposalId));
            }
            catch (ArgumentException ex)
            {
                return CommandOutcome<ProposalStatusChangedResponse>.Refused(new Refusal(
                    "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                    Fact(("proposalId", proposalId))));
            }
            catch (KeyNotFoundException ex)
            {
                return CommandOutcome<ProposalStatusChangedResponse>.Refused(new Refusal(
                    "proposal.not-found", FailureReason.NotFound, ex.Message,
                    Fact(("proposalId", proposalId))));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ProposalStatusChangedResponse>.Refused(new Refusal(
                    "proposal.inconsistent", FailureReason.Refused, ex.Message, Fact(("proposalId", proposalId))));
            }
        });
    }

    /// <summary>Ensures a newly appended operation's contract group has a declared version.</summary>
    private static void EnsureContractVersion(DraftDocument draft, string kind)
    {
        var group = SIL.Motif.Contract.Model.OperationKind.GetGroup(kind);
        if (!draft.ContractVersions.ContainsKey(group))
            draft.ContractVersions[group] = "1.0";
    }

    /// <summary>Recovers composer provenance from a committed Proposal's <c>extensions</c>.</summary>
    private static List<JsonElement> ExtractComposerProvenance(JsonElement? extensions) =>
        ExtractProvenanceArray(extensions, "composers");

    /// <summary>Recovers promotion provenance from a committed Proposal's <c>extensions</c>.</summary>
    private static List<JsonElement> ExtractPromotionProvenance(JsonElement? extensions) =>
        ExtractProvenanceArray(extensions, "promotions");

    private static List<JsonElement> ExtractProvenanceArray(JsonElement? extensions, string propertyName)
    {
        if (extensions is not { } present ||
            present.ValueKind != JsonValueKind.Object ||
            !present.TryGetProperty(propertyName, out var array) ||
            array.ValueKind != JsonValueKind.Array)
        {
            return new List<JsonElement>();
        }

        return array.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    /// <summary>Loads a committed Proposal's content back into the editable Draft shape.</summary>
    internal static DraftDocument ToDraftDocument(
        string proposalId, SIL.Motif.Contract.Model.Proposal envelope, string? label) => new()
    {
        ProposalId = proposalId,
        ContractVersions = new Dictionary<string, string>(envelope.ContractVersions),
        Requires = envelope.Requires.Select(r => r.Value).ToList(),
        Label = label,
        Operations = envelope.Operations.Select(ToDraftOperation).ToList(),
        ComposerProvenance = ExtractComposerProvenance(envelope.Extensions),
        PromotionProvenance = ExtractPromotionProvenance(envelope.Extensions),
    };

    private static DraftOperation ToDraftOperation(SIL.Motif.Contract.Model.OperationEnvelope operation)
    {
        if (operation.Target is not { } target)
        {
            throw new NotSupportedException(
                $"Reopen does not yet support an operation with no 'target' (kind '{operation.Kind}').");
        }

        if (operation.After is not { } after)
        {
            throw new NotSupportedException(
                $"Reopen does not yet support an operation with no 'after' payload (kind '{operation.Kind}').");
        }

        var afterDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(after.GetRawText())
            ?? new Dictionary<string, JsonElement>();

        return new DraftOperation
        {
            OperationId = operation.OperationId.Value,
            Kind = operation.Kind,
            Target = target.Value,
            EntityId = operation.EntityId?.Value,
            Placement = operation.Placement is { } p ? new DraftPlacement(p.After?.Value, p.Before?.Value) : null,
            StorageIdOverride = operation.StorageIdOverride?.Value,
            DependsOn = operation.DependsOn.Select(d => d.OperationId.Value).ToList(),
            After = afterDict,
            Extensions = operation.Extensions,
            Provenance = operation.Provenance.ToList(),
        };
    }

    /// <summary>
    /// Duplicates a committed Proposal's current content into a brand-new draft under a freshly
    /// minted <c>proposalId</c> — a distinct Proposal, not a revision of the source (contrast
    /// <see cref="Reopen"/>, which keeps the source id and produces an amend).
    /// </summary>
    public static CommandOutcome<DuplicatedResponse> Duplicate(DuplicateRequest request)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var sourceId = request.SourceProposalId;
            try
            {
                var repository = new ProposalRepository(database);
                if (repository.DraftNameExists(request.NewDraftName))
                {
                    return CommandOutcome<DuplicatedResponse>.Refused(NameCollision(
                        request.NewDraftName, "duplicating a Proposal into a draft with this name"));
                }

                sourceId = NormalizeId(request.SourceProposalId);
                var (record, envelope) = repository.GetFinalized(CanonicalId.Parse(sourceId));
                var manifest = ProposalRecordMapping.ToManifest(record);
                if (SIL.Motif.Host.CallerIdentity.IsAgent && AgentApprovalRefusal(envelope.Operations) is { } copiedApproval)
                    return CommandOutcome<DuplicatedResponse>.Refused(copiedApproval);

                var newProposalId = CanonicalId.Mint();
                var draft = new DraftDocument
                {
                    ProposalId = newProposalId.Value,
                    ContractVersions = new Dictionary<string, string>(envelope.ContractVersions),
                    Requires = envelope.Requires.Select(r => r.Value).ToList(),
                    Label = manifest.Label,
                    Operations = envelope.Operations.Select(ToDraftOperation).ToList(),
                    ComposerProvenance = ExtractComposerProvenance(envelope.Extensions),
                    PromotionProvenance = ExtractPromotionProvenance(envelope.Extensions),
                };

                repository.CreateDraft(request.NewDraftName, newProposalId, SerializeDraft(draft));
                if (manifest.Rationale is not null) repository.SetRationale(newProposalId, manifest.Rationale);

                return CommandOutcome<DuplicatedResponse>.Success(new DuplicatedResponse(
                    sourceId, request.NewDraftName, draft.ProposalId, draft.Operations.Count));
            }
            catch (KeyNotFoundException)
            {
                return CommandOutcome<DuplicatedResponse>.Refused(ProposalNotFound(sourceId));
            }
            catch (InvalidDataException ex)
            {
                return CommandOutcome<DuplicatedResponse>.Refused(new Refusal(
                    "proposal.inconsistent", FailureReason.StoreInconsistent, ex.Message,
                    Fact(("proposalId", sourceId))));
            }
            catch (ArgumentException ex)
            {
                return CommandOutcome<DuplicatedResponse>.Refused(new Refusal(
                    "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                    Fact(("proposalId", sourceId))));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<DuplicatedResponse>.Refused(new Refusal(
                    "proposal.inconsistent", FailureReason.Refused, ex.Message, Fact(("proposalId", sourceId))));
            }
        });
    }

    /// <summary>
    /// Removes one or more operations from a draft (created by <see cref="New"/> or reopened by
    /// <see cref="Reopen"/>), applying ADR 0007 decision 7: a removal with no dependents
    /// just happens; a removal that would orphan a dependent operation warns and names every
    /// consequence, then requires <c>Force</c>; a removal whose consequences cannot be
    /// honestly enumerated (a cascading <c>delete</c> operation — see
    /// <see cref="OperationDependencyGraph.IsCascadingDelete"/>) is refused outright, never forced.
    /// The caller still runs <c>finalize</c> afterwards (an amend, if this draft came from
    /// <c>reopen</c>) — this composes with the existing reopen/amend loop rather than bypassing it,
    /// which is also what clears a stale bound-DryRun anchor: <c>Finalize</c>'s amend path already
    /// sets <c>manifest.Anchor = null</c> on any content change, and a removal is exactly that.
    /// </summary>
    public static CommandOutcome<OperationsRemovedResponse> RemoveOperations(RemoveOperationsRequest request)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (!TryLoadDraft(repository, request.DraftName, out var draft, out var loadedJson))
                    return CommandOutcome<OperationsRemovedResponse>.Refused(DraftNotFound(request.DraftName));

                var removal = RemoveFromDraft(draft, request.DraftName, request.OperationIds, request.Force,
                    out var requestedIds, out var consequences);
                if (removal is not null) return CommandOutcome<OperationsRemovedResponse>.Refused(removal);
                if (!TrySaveLoadedDraft(database, repository, request.DraftName, loadedJson, draft))
                    return CommandOutcome<OperationsRemovedResponse>.Refused(DraftRevisionConflict(request.DraftName));

                return CommandOutcome<OperationsRemovedResponse>.Success(new OperationsRemovedResponse(
                    request.DraftName,
                    requestedIds,
                    consequences.Select(e => new RemovedDependent(e.DependentOperationId, e.DependentKind)).ToList(),
                    draft.Operations.Count));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<OperationsRemovedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)            {
                return CommandOutcome<OperationsRemovedResponse>.Refused(
                    DraftInvalid(ex.Message, ("draftName", request.DraftName)));
            }
        });
    }

    // Removes the named operations from a loaded Draft in memory; returns the refusal that stops it, or null.
    private static Refusal? RemoveFromDraft(DraftDocument draft, string draftName, IReadOnlyList<string> operationIds,
        bool force, out List<string> requestedIds, out IReadOnlyList<DeclaredDependencyEdge> consequences)
    {
        requestedIds = [];
        consequences = [];
        if (operationIds.Count == 0)
        {
            return new Refusal(
                "operation.invalid-id", FailureReason.InvalidArgument,
                "Specify at least one operation id to remove.",
                Fact(("draftName", draftName)));
        }

        requestedIds = new List<string>();
        foreach (var raw in operationIds)
        {
            if (!CanonicalId.TryParse(raw, out var id, out var error))
            {
                return new Refusal(
                    "operation.invalid-id", FailureReason.InvalidArgument,
                    $"'{raw}' is not a valid canonical operation id: {error}",
                    Fact(("draftName", draftName)));
            }
            requestedIds.Add(id.Value);
        }

        var byId = draft.Operations.ToDictionary(o => o.OperationId, StringComparer.Ordinal);
        var missing = requestedIds.Where(id => !byId.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            return new Refusal(
                "operation.invalid-id", FailureReason.Refused,
                $"Draft '{draftName}' has no operation(s) " +
                $"{string.Join(", ", missing.Select(m => $"'{m}'"))}. Run 'show' on the source " +
                "Proposal, or inspect the draft file, to find valid operation ids.",
                Fact(("draftName", draftName)));
        }

        var requestedOps = requestedIds.Select(id => byId[id]).ToList();

        // Decision 6, point 4: force never means "guess" -- a cascading delete's reach is discovered-only, so refuse.
        var unenumerable =
            requestedOps.FirstOrDefault(op => OperationDependencyGraph.IsCascadingDelete(op.Kind));
        if (unenumerable is not null)
        {
            return new Refusal(
                "operation.cascading-delete", FailureReason.Refused,
                $"Cannot remove operation '{unenumerable.OperationId}' ({unenumerable.Kind}): it is a " +
                "cascading delete. LibLCM's ownership cascade reaches objects this Proposal never " +
                "names, and that reach is only known by inspecting the live project — this store has " +
                "no way to enumerate what removing it would affect. This removal is refused, not " +
                "forced; --force cannot help, because there is no enumerated consequence set for it " +
                "to accept.",
                Fact(("draftName", draftName), ("operationId", unenumerable.OperationId)));
        }

        var requestedSet = new HashSet<string>(requestedIds, StringComparer.Ordinal);
        consequences = OperationDependencyGraph.TransitiveDependents(draft.Operations, requestedSet);

        if (consequences.Count > 0 && !force)
        {
            var sb = new StringBuilder();
            sb.AppendLine(
                $"Removing {DescribeOperationIds(requestedIds)} from draft '{draftName}' would " +
                $"orphan {consequences.Count} dependent operation(s):");
            foreach (var edge in consequences)
                sb.AppendLine($"  - {edge.Reason}");
            sb.AppendLine(
                "Re-run with --force to remove the requested operation(s) together with every " +
                "enumerated dependent above (force accepts the whole named consequence set, never a " +
                "guess).");
            return new Refusal(
                "operation.invalid-dependency", FailureReason.InvalidArgument,
                sb.ToString().TrimEnd('\r', '\n'),
                Fact(("draftName", draftName)));
        }

        var toRemove = new HashSet<string>(requestedSet, StringComparer.Ordinal);
        foreach (var edge in consequences)
            toRemove.Add(edge.DependentOperationId);

        draft.Operations = draft.Operations.Where(o => !toRemove.Contains(o.OperationId)).ToList();
        // A composer entry whose every operation is gone describes nothing and would mislead a later replacement.
        draft.ComposerProvenance.RemoveAll(entry => ProvenanceOperationIds(entry) is { Length: > 0 } ids &&
                                                    ids.All(toRemove.Contains));
        // A contract group nothing uses any more must leave the map, or the Draft stops parsing.
        foreach (var group in draft.ContractVersions.Keys.ToArray())
            if (!draft.Operations.Any(o => SIL.Motif.Contract.Model.OperationKind.GetGroup(o.Kind) == group))
                draft.ContractVersions.Remove(group);

        return null;
    }

    private static string[]? ProvenanceOperationIds(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("operationIds", out var ids) &&
        ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).ToArray()
            : null;

    private static string DescribeOperationIds(IReadOnlyList<string> ids) =>
        ids.Count == 1 ? $"operation '{ids[0]}'" : $"operations {string.Join(", ", ids.Select(i => $"'{i}'"))}";

    /// <summary>
    /// Splits a committed Proposal's current operations into several brand-new drafts, each under
    /// its own freshly minted <c>proposalId</c>. The unit of splitting is the individual operation,
    /// subject to <c>requires</c>/<c>dependsOn</c>. <see cref="SplitRequest.Groups"/> must
    /// partition every operation in the source exactly once. If a declared dependency (<c>dependsOn</c>
    /// or a <c>target</c> naming another operation's <c>entityId</c>) would be severed by landing its
    /// two ends in different groups, that is named as a consequence and requires <c>Force</c> — the
    /// same warn/enumerate/force rule as <see cref="RemoveOperations"/> (decision 6), because nothing
    /// here is discovered-only: every edge is declared in the source Proposal, so this never hits the
    /// "cannot be enumerated" refusal.
    /// </summary>
    /// <remarks>
    /// The source Proposal is left exactly as it was — split does not supersede or discard it. A
    /// "superseded" status transition is a separate concern this method intentionally does not decide.
    /// </remarks>
    public static CommandOutcome<ProposalSplitResponse> Split(SplitRequest request)
    {
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, _) =>
        {
            var sourceId = request.SourceProposalId;
            try
            {
                if (request.Groups.Count == 0)
                {
                    return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                        "draft.invalid", FailureReason.InvalidArgument,
                        "Specify at least one group to split into."));
                }

                var repository = new ProposalRepository(database);
                sourceId = NormalizeId(request.SourceProposalId);
                var (record, envelope) = repository.GetFinalized(CanonicalId.Parse(sourceId));
                var manifest = ProposalRecordMapping.ToManifest(record);
                if (SIL.Motif.Host.CallerIdentity.IsAgent && AgentApprovalRefusal(envelope.Operations) is { } copiedApproval)
                    return CommandOutcome<ProposalSplitResponse>.Refused(copiedApproval);
                var sourceOperations = envelope.Operations.Select(ToDraftOperation).ToList();
                var allIds = sourceOperations.Select(o => o.OperationId).ToList();

                foreach (var draftName in request.Groups.Select(g => g.DraftName))
                {
                    if (repository.DraftNameExists(draftName))
                    {
                        return CommandOutcome<ProposalSplitResponse>.Refused(
                            NameCollision(draftName, "splitting into a draft with this name"));
                    }
                }
                if (request.Groups.Select(g => g.DraftName).Distinct(StringComparer.Ordinal).Count()
                    != request.Groups.Count)
                {
                    return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                        "draft.invalid", FailureReason.InvalidArgument,
                        "Each split group must target a distinct draft name."));
                }

                // Validate the groups partition every source operation exactly once.
                var groupOfId = new Dictionary<string, string>(StringComparer.Ordinal);
                var duplicates = new List<string>();
                var unknown = new List<string>();
                foreach (var group in request.Groups)
                {
                    foreach (var rawId in group.OperationIds)
                    {
                        if (!CanonicalId.TryParse(rawId, out var id, out var idError))
                        {
                            return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                                "operation.invalid-id", FailureReason.InvalidArgument,
                                $"'{rawId}' is not a valid canonical operation id: {idError}",
                                Fact(("sourceProposalId", sourceId))));
                        }

                        if (!allIds.Contains(id.Value))
                        {
                            unknown.Add(id.Value);
                            continue;
                        }

                        if (!groupOfId.TryAdd(id.Value, group.DraftName))
                            duplicates.Add(id.Value);
                    }
                }

                if (unknown.Count > 0)
                {
                    return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                        "operation.invalid-id", FailureReason.Refused,
                        $"Proposal {sourceId} has no operation(s) " +
                        $"{string.Join(", ", unknown.Select(u => $"'{u}'"))}.",
                        Fact(("sourceProposalId", sourceId))));
                }
                if (duplicates.Count > 0)
                {
                    return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                        "proposal.split-duplicate-operation", FailureReason.Refused,
                        $"Operation(s) {string.Join(", ", duplicates.Select(d => $"'{d}'"))} were assigned to " +
                        "more than one split group; each operation must go to exactly one.",
                        Fact(("sourceProposalId", sourceId), ("operationIds", string.Join(",", duplicates)))));
                }
                var unassigned = allIds.Where(id => !groupOfId.ContainsKey(id)).ToList();
                if (unassigned.Count > 0)
                {
                    return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                        "operation.invalid-id", FailureReason.Refused,
                        $"Operation(s) {string.Join(", ", unassigned.Select(u => $"'{u}'"))} from Proposal " +
                        $"{sourceId} were not assigned to any split group. A split must place every operation " +
                        "in exactly one resulting Proposal.",
                        Fact(("sourceProposalId", sourceId))));
                }

                var allEdges = OperationDependencyGraph.AllEdges(sourceOperations);
                var severed = allEdges
                    .Where(e => groupOfId[e.DependentOperationId] != groupOfId[e.RequiredOperationId])
                    .ToList();

                if (severed.Count > 0 && !request.Force)
                {
                    var sb = new StringBuilder();
                    sb.AppendLine(
                        $"Splitting Proposal {sourceId} this way would sever {severed.Count} declared " +
                        "dependency edge(s) across the resulting Proposals:");
                    foreach (var edge in severed)
                    {
                        sb.AppendLine(
                            $"  - {edge.Reason} ('{edge.DependentOperationId}' -> draft " +
                            $"'{groupOfId[edge.DependentOperationId]}'; '{edge.RequiredOperationId}' -> draft " +
                            $"'{groupOfId[edge.RequiredOperationId]}').");
                    }
                    sb.AppendLine(
                        "Re-run with --force to proceed anyway. The dependency reference is kept exactly as " +
                        "authored in the receiving Proposal, which will then name an operation id outside its " +
                        "own operations array.");
                    return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                        "operation.invalid-dependency", FailureReason.InvalidArgument,
                        sb.ToString().TrimEnd('\r', '\n'), Fact(("sourceProposalId", sourceId))));
                }

                var results = new List<SplitDraftResult>();
                foreach (var group in request.Groups)
                {
                    var groupOperations =
                        sourceOperations.Where(o => groupOfId[o.OperationId] == group.DraftName).ToList();
                    var usedGroups = new HashSet<string>(
                        groupOperations.Select(o => SIL.Motif.Contract.Model.OperationKind.GetGroup(o.Kind)),
                        StringComparer.Ordinal);
                    var contractVersions = envelope.ContractVersions
                        .Where(kv => usedGroups.Contains(kv.Key))
                        .ToDictionary(kv => kv.Key, kv => kv.Value);

                    var newProposalId = CanonicalId.Mint();
                    var draft = new DraftDocument
                    {
                        ProposalId = newProposalId.Value,
                        ContractVersions = contractVersions,
                        Requires = envelope.Requires.Select(r => r.Value).ToList(),
                        Label = manifest.Label is null ? null : $"{manifest.Label} (split: {group.DraftName})",
                        Operations = groupOperations,
                        ComposerProvenance = CarryRecordImportMarks(envelope.Extensions,
                            groupOperations.Select(o => o.OperationId).ToHashSet(StringComparer.Ordinal)),
                    };
                    repository.CreateDraft(group.DraftName, newProposalId, SerializeDraft(draft));
                    if (manifest.Rationale is not null) repository.SetRationale(newProposalId, manifest.Rationale);

                    results.Add(new SplitDraftResult(group.DraftName, draft.ProposalId, draft.Operations.Count));
                }

                return CommandOutcome<ProposalSplitResponse>.Success(
                    new ProposalSplitResponse(sourceId, results, severed.Count));
            }
            catch (KeyNotFoundException)
            {
                return CommandOutcome<ProposalSplitResponse>.Refused(ProposalNotFound(sourceId));
            }
            catch (InvalidDataException ex)
            {
                return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                    "proposal.inconsistent", FailureReason.StoreInconsistent, ex.Message,
                    Fact(("sourceProposalId", sourceId))));
            }
            catch (ArgumentException ex)
            {
                return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                    "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                    Fact(("sourceProposalId", sourceId))));
            }
            catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
            {
                return CommandOutcome<ProposalSplitResponse>.Refused(new Refusal(
                    "proposal.inconsistent", FailureReason.Refused, ex.Message,
                    Fact(("sourceProposalId", sourceId))));
            }
        });
    }

    public static CommandOutcome<ProposalListProjection> List(ListProposalsRequest request)
    {
        if (request.Status is not null && !ListedStatuses.Contains(request.Status, StringComparer.Ordinal))
            return CommandOutcome<ProposalListProjection>.Refused(new Refusal("proposal.unknown-status",
                FailureReason.InvalidArgument,
                $"'{request.Status}' is not a Proposal status. Use one of: {string.Join(", ", ListedStatuses)}.",
                Fact(("status", request.Status))));
        return ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ProposalListProjection>.Success(new([])),
            (database, _) =>
            BuildProposalList(database, request.All, request.Status));
    }

    private static readonly string[] ListedStatuses =
    [
        "draft", ManifestStatus.Proposed, ManifestStatus.Deferred, ManifestStatus.Applied, ManifestStatus.Rejected,
        ManifestStatus.Superseded, ManifestStatus.Withdrawn,
    ];

    private static CommandOutcome<ProposalListProjection> BuildProposalList(MotifDatabase database, bool all,
        string? status)
    {
        if (status is not null && !ListedStatuses.Contains(status, StringComparer.Ordinal))
            return CommandOutcome<ProposalListProjection>.Refused(new Refusal("proposal.unknown-status",
                FailureReason.InvalidArgument,
                $"'{status}' is not a Proposal status. Use one of: {string.Join(", ", ListedStatuses)}.",
                Fact(("status", status))));
        try
        {
            var repository = new ProposalRepository(database);
            var manifests = repository.List(new ProposalListFilter(status, IncludeArchived: all || status is not null))
                .Select(record => ProposalRecordMapping.ToManifest(record))
                .ToList();
            return CommandOutcome<ProposalListProjection>.Success(ProposalListProjectionBuilder.Build(manifests));
        }
        catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
        {
            return CommandOutcome<ProposalListProjection>.Refused(ProposalLoadRefusal(ex));
        }
    }

    public static CommandOutcome<ProposalDetailProjection> Show(ShowProposalRequest request) =>
        ShowSelectRefusal(request) is { } selectRefusal ? CommandOutcome<ProposalDetailProjection>.Refused(selectRefusal) :
        ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ProposalDetailProjection>.Refused(ProposalLoadRefusal(new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found."))),
            (database, project) =>
        {
            SIL.Motif.Contract.Model.Proposal? content = null;
            var result = BuildProposalDetail(new ProposalRepository(database), request.ProposalId, database,
                request.WithCurrent || request.Select is not null ? seen => content = seen : null);
            if (!result.Succeeded) return result;
            var detail = result.Value!;
            if (request.Select is not null && content is not null) return ShowIntents(request, detail, content);
            detail = detail with { RegressionWords = ProposalRegressionCommands.Read(database, detail.ProposalId) };
            if (string.Equals(detail.Status, ProposalLifecycle.ToWire(ProposalStatus.Applied), StringComparison.Ordinal))
                detail = detail with { AppliedRecord = ProposalAppliedRecord.Read(database, detail.ProposalId) };
            detail = detail with
            {
                Comments = detail.Comments?.Select(comment => comment with
                {
                    Findings = ProposalTexts.Check(database, project, comment.Markdown).Findings,
                }).ToArray(),
            };
            // A record grouping lists files, not operations, so no operation row is left to carry entries.
            if (request.Records is { } grouping) return GroupByRecord(detail, grouping);
            var attached = ProposalCurrentValues.Attach(database, project, detail, request.WithCurrent ? content : null);
            return request.OutPath is null ? CommandOutcome<ProposalDetailProjection>.Success(attached) : ShowWhole(request, attached);
        });

    // The whole detail, extensions included, goes to the file; the reply is the header and the receipt.
    private static CommandOutcome<ProposalDetailProjection> ShowWhole(ShowProposalRequest request, ProposalDetailProjection detail)
    {
        var written = ReadFile.WriteWhole(request.OutPath!, request.Force, detail.WithTotal(), detail.Operations.Count);
        if (written.Refusal is not null) return CommandOutcome<ProposalDetailProjection>.Refused(written.Refusal);
        return CommandOutcome<ProposalDetailProjection>.Success(detail with
        {
            Rationale = null, Comments = null, Operations = [], ExtensionsJson = null, AppliedRecord = null,
            RegressionWords = null, CommentsChanged = false, OperationTotal = detail.Operations.Count, Out = written.Receipt,
        });
    }

    /// <summary>Swaps a record import's operations for one row per record file.</summary>
    private static CommandOutcome<ProposalDetailProjection> GroupByRecord(ProposalDetailProjection detail, ShowRecordGrouping grouping)
    {
        if (!ProposalRecordRow.Sorts.Contains(grouping.Sort, StringComparer.Ordinal))
            return CommandOutcome<ProposalDetailProjection>.Refused(new Refusal(RefusalCodes.ProposalRecordSortUnknown,
                FailureReason.InvalidArgument,
                $"'{grouping.Sort}' is not a record order. Use one of: {string.Join(", ", ProposalRecordRow.Sorts)}.",
                Fact(("sort", grouping.Sort))));
        if (ProposalRecordRow.From(detail.ExtensionsJson) is not { } rows)
            return CommandOutcome<ProposalDetailProjection>.Refused(new Refusal(RefusalCodes.ProposalNoRecordImport,
                FailureReason.InvalidArgument,
                "The Proposal holds no record import, so it has no record files to group by.",
                Fact(("proposal", detail.ProposalId))));
        return CommandOutcome<ProposalDetailProjection>.Success(detail with
        {
            Records = ProposalRecordRow.Arrange(rows, grouping.Sort, grouping.RefusedOnly),
            Operations = [], ExtensionsJson = null, OperationTotal = detail.Operations.Count,
        });
    }

    internal static CommandOutcome<ProposalDetailProjection> BuildProposalDetail(
        IProposalRepository repository, string proposalSelector, MotifDatabase? marksDatabase = null,
        Action<SIL.Motif.Contract.Model.Proposal>? sawContent = null)
    {
        try
        {
            if (!CanonicalId.TryParse(proposalSelector, out var canonicalId))
                return BuildDraftDetail(repository, repository.GetDraft(proposalSelector), marksDatabase, sawContent);

            ProposalRecord current;
            try
            {
                current = repository.Get(canonicalId);
            }
            catch (KeyNotFoundException) when (repository.DraftNameExists(proposalSelector))
            {
                return BuildDraftDetail(repository, repository.GetDraft(proposalSelector), marksDatabase, sawContent);
            }
            if (current.DraftName is not null)
                return BuildDraftDetail(repository, current, marksDatabase, sawContent);

            var (record, envelope) = repository.GetFinalized(canonicalId);
            sawContent?.Invoke(envelope);
            var manifest = ProposalRecordMapping.ToManifest(record, CommentsOf(marksDatabase, canonicalId));
            return CommandOutcome<ProposalDetailProjection>.Success(ProposalDetailProjectionBuilder.Build(
                canonicalId.Value, manifest, envelope, RationaleLookedAt(marksDatabase, manifest),
                RevisionLookup(repository, canonicalId), ComposerVerbNames.Of));
        }
        catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
        {
            return CommandOutcome<ProposalDetailProjection>.Refused(ProposalLoadRefusal(ex));
        }
    }

    private static IReadOnlyList<ProposalCommentRecord> CommentsOf(MotifDatabase? database, CanonicalId proposalId) =>
        database is null ? [] : new ProposalDiscussionRepository(database).ListComments(proposalId);

    internal static bool RationaleLookedAt(MotifDatabase? database, ManifestDocument manifest) =>
        database is not null && manifest.Rationale is not null &&
        SIL.Motif.Commands.Review.ReviewMarks.Read(database, manifest.ProposalId)
            .TryGetValue(ProposalDetailProjectionBuilder.RationaleEntryKey, out var mark) &&
        mark.ContentDigest == ProposalDetailProjectionBuilder.RationaleContentDigest(manifest.Rationale);

    private static Func<string, SIL.Motif.Contract.Model.Proposal?> RevisionLookup(
        IProposalRepository repository, CanonicalId proposalId) =>
        digest => repository.GetRevisionContent(proposalId, digest);

    private static CommandOutcome<ProposalDetailProjection> BuildDraftDetail(
        IProposalRepository repository, ProposalRecord record, MotifDatabase? marksDatabase,
        Action<SIL.Motif.Contract.Model.Proposal>? sawContent = null)
    {
        var draftJson = record.ProposalJson ??
            throw new InvalidDataException("Stored Draft content must not be empty.");
        var draftName = record.DraftName ??
            throw new InvalidDataException("Stored Draft name must not be empty.");
        var draft = DeserializeDraft(draftJson);
        var proposal = ProposalJsonParser.Parse(BuildProposalJson(draft));
        sawContent?.Invoke(proposal);
        var manifest = ProposalRecordMapping.ToManifest(record with { Label = draft.Label },
            CommentsOf(marksDatabase, record.ProposalId));
        var detail = ProposalDetailProjectionBuilder.Build(record.ProposalId.Value, manifest, proposal,
            RationaleLookedAt(marksDatabase, manifest), RevisionLookup(repository, record.ProposalId),
            ComposerVerbNames.Of);
        return CommandOutcome<ProposalDetailProjection>.Success(detail with
        {
            DraftName = draftName,
            DraftRevision = DraftRevision.Compute(draftJson),
        });
    }

    /// <remarks>
    /// A failed apply rolls back, and a rollback is not an Undo: LexEntry headword/homograph and
    /// MoStemAllomorph monomorphemic caches can be left stale, and ADR 0017's non-undoable schema
    /// phase can survive outright. There is no field list to consult and nothing here can repair it —
    /// the rule is unconditional (ADR 0017): a caller must discard this <see cref="LcmCache"/> and
    /// reload the project rather than reuse it after a failed apply.
    /// </remarks>
    public static CommandOutcome<ApplyProjection> Apply(ApplyRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (ApplyAttributionCheck.Refusal(request.Attribution, request.Force) is { } refusal)
            return CommandOutcome<ApplyProjection>.Refused(refusal);
        if (!File.Exists(request.FwDataPath)) return ApplyWithinLease(request);
        CommandOutcome<ApplyProjection> outcome;
        using (var lease = ProjectApplyLease.TryAcquire(request.FwDataPath))
        {
            if (lease is null) return CommandOutcome<ApplyProjection>.Refused(ProjectApplyLease.Busy(request.FwDataPath));
            outcome = ApplyWithinLease(request);
        }
        if (outcome.Succeeded && request.NoBackground)
            outcome = CommandOutcome<ApplyProjection>.Success(
                WithSourceIndexNote(outcome.Value!, request.FwDataPath, request.ProductVersion));
        return outcome;
    }

    /// <summary>
    /// Finishes the Source index a foreground-only Apply left pending, after the Apply lease is released because the build
    /// reads the project beside it. A failed build leaves the index pending-foreground and is named in the result note;
    /// the Apply still succeeded.
    /// </summary>
    internal static ApplyProjection WithSourceIndexNote(ApplyProjection projection, string fwDataPath, string productVersion)
    {
        string? failure;
        try
        {
            failure = ProjectStoreCommand.Run(fwDataPath, productVersion, (database, _) =>
                CommandOutcome<string>.Success(
                    SIL.Motif.Worker.Sources.SourceIndexRefresh.BuildInForeground(database) ?? "")).Value;
        }
        catch (Exception exception)
        {
            failure = exception.Message;
        }
        if (string.IsNullOrEmpty(failure)) return projection;
        ProjectDiagnosticLog.Append(fwDataPath, "Apply completed, but its Source index could not be built in the foreground.", new InvalidOperationException(failure));
        return projection with { ResultNote = projection.ResultNote + " Apply completed, but the Source index could not be " +
            "built in the foreground and stays pending-foreground. The apply succeeded. Finish this stage with " +
            "`motif baseline capture --project \"" + fwDataPath + "\"`." };
    }

    internal static CommandOutcome<ApplyProjection> ApplyWithinLease(ApplyRequest request) =>
        ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            BuildApplyProjection(database, project, request.ProposalId, request.Force, request.Attribution,
                request.NoBackground, request.RaiseLimit, request.SetAside));

    /// <summary>Lets a test give the calling flow its own loader to control the save; other flows are unaffected.</summary>
    internal static AsyncLocal<Func<FwDataProjectLoader>?> ApplyLoaderOverride { get; } = new();
    internal static AsyncLocal<Action?> BeforeProgressPublication { get; } = new();

    private static ProposalRepository CommandRepository(MotifDatabase database, ProjectLocator project) =>
        new(database)
        {
            CleanupFailed = exception => ProjectDiagnosticLog.Append(project.FullFwDataPath,
                "A Receipt was recorded, but tidying after it failed.", exception),
        };

    private static (string? Cause, string? SqliteCode) DescribeCause(Exception? exception)
    {
        if (exception is null) return (null, null);
        string? code = null;
        for (var inner = exception; inner is not null; inner = inner.InnerException)
            if (inner is Microsoft.Data.Sqlite.SqliteException sqlite) { code = sqlite.SqliteErrorCode.ToString(); break; }
        return (exception.GetType().Name + ": " + exception.Message, code);
    }

    private static CommandOutcome<ApplyProjection> RecoverFromMarker(MotifDatabase database,
        ProposalRepository repository, ProjectLocator project, string id, SIL.Motif.Contract.Model.Proposal envelope)
    {
        var loader = ApplyLoaderFactory();
        var markerCache = loader.LoadCache(project.FullFwDataPath);
        try
        {
            FwDataProjectLoader.RequireProjectPath(markerCache, project.FullFwDataPath);
            var recovered = RecordAlreadyAppliedFromLog(repository, project, id, envelope, markerCache);
            if (recovered is null)
            {
                return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                    "apply.reconciliation-needed", FailureReason.StoreInconsistent,
                    $"An earlier Apply left a warning beside this project ({ProjectReconciliationMarker.PathFor(project.FullFwDataPath)}), " +
                    $"and the project's applied log has no entry for Proposal {id}. Inspect the project file, then choose " +
                    "Refresh in the Motif window to acknowledge the warning, before applying.",
                    Fact(("proposalId", id))));
            }
            return WithWarning(recovered, ClearMarkerIfNothingOutstanding(repository, project, markerCache));
        }
        finally { markerCache.Dispose(); }
    }

    private static CommandOutcome<ApplyProjection> WithWarning(CommandOutcome<ApplyProjection> outcome, string? warning) =>
        warning is null ? outcome
            : CommandOutcome<ApplyProjection>.Success(outcome.Value! with { ResultNote = outcome.Value.ResultNote + " " + warning });

    // Clears the marker once everything it names is recorded; a failure here is a warning.
    private static string? ClearMarkerIfNothingOutstanding(ProposalRepository repository, ProjectLocator project,
        LcmCache cache)
    {
        var path = project.FullFwDataPath;
        try
        {
            if (!ProjectReconciliationMarker.Exists(path)) return null;
            if (!ProjectReconciliationMarker.ClearableByCommand(path, out var named)) return null;
            var (_, unresolved) = RecordRemainingUnrecorded(repository, project, cache);
            if (unresolved > 0)
                return "Another saved Apply could not be recorded, so the warning beside the project stays; " +
                    "run 'motif apply --proposal <id>' for it, or inspect the project and choose Refresh in the Motif window.";
            foreach (var namedId in named)
                if (repository.Get(CanonicalId.Parse(namedId)).Status != ManifestStatus.Applied) return null;
            ProjectReconciliationMarker.Clear(path);
            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return "Motif could not finish checking the warning beside the project, so it stays: " + exception.Message;
        }
    }

    private static (int Recorded, int Unresolved) RecordRemainingUnrecorded(ProposalRepository repository,
        ProjectLocator project, LcmCache cache)
    {
        var recorded = 0;
        var unresolved = 0;
        foreach (var listed in repository.List(new ProposalListFilter(ManifestStatus.Proposed)))
        {
            SIL.Motif.Contract.Model.Proposal envelope;
            try { (_, envelope) = repository.GetFinalized(listed.ProposalId); }
            catch (KeyNotFoundException) { continue; }
            try
            {
                if (RecordAlreadyAppliedFromLog(repository, project, listed.ProposalId.Value, envelope, cache) is not null)
                    recorded++;
            }
            catch (AppliedContentMismatchException) { unresolved++; }
            catch (NeedsReconciliationException)
            {
                unresolved++;
                ProjectReconciliationMarker.Mark(project.FullFwDataPath, ReconciliationBoundary.ReceiptRecording,
                    listed.ProposalId.Value);
            }
        }
        return (recorded, unresolved);
    }

    /// <summary>Adds the composers that made the Apply's effects to its Receipt.</summary>
    private static SIL.Motif.Model.Receipts.Receipt WithComposers(SIL.Motif.Model.Receipts.Receipt receipt,
        SIL.Motif.Contract.Model.Proposal envelope)
    {
        if (receipt.AlreadyApplied) return receipt;
        var rows = SIL.Motif.Projection.EffectProjectionBuilder.Build(receipt.ActualEffects, envelope, ComposerVerbNames.Of)
            .Where(effect => effect.Field != SIL.Motif.Model.Effects.ExpectedEffect.WarningField);
        var composers = rows.GroupBy(effect => effect.Composer ?? SIL.Motif.Contract.Model.OperationComposers.Unknown,
                StringComparer.Ordinal)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => new SIL.Motif.Model.Receipts.AppliedComposer(group.Key,
                group.Select(effect => effect.ChangeId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray(),
                group.Select(effect => effect.CanonicalId).Distinct(StringComparer.Ordinal).ToArray()))
            .ToArray();
        return receipt with { Composers = composers };
    }

    /// <summary>Adds a record-import Proposal's saved file digests to its Receipt.</summary>
    private static SIL.Motif.Model.Receipts.Receipt WithRecordFiles(SIL.Motif.Model.Receipts.Receipt receipt,
        SIL.Motif.Contract.Model.Proposal envelope, LcmCache applied)
    {
        if (receipt.AlreadyApplied || envelope.Extensions?.GetRawText().Contains("\"RecordImport\"", StringComparison.Ordinal) != true)
            return receipt;
        try
        {
            // The cache Apply just saved holds the state the file reads back, so the project is not loaded a second time.
            var files = SIL.Motif.Commands.Records.RecordImportCommand.PostApplyFiles(applied, envelope);
            return files is null ? receipt : receipt with { RecordFiles = files };
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return receipt;
        }
    }

    /// <summary>Records the Receipt of a Proposal the applied log holds; null if absent.</summary>
    private static CommandOutcome<ApplyProjection>? RecordAlreadyAppliedFromLog(ProposalRepository repository,
        ProjectLocator project, string id, SIL.Motif.Contract.Model.Proposal envelope, LcmCache cache)
    {
        if (ProposalApplier.FindAlreadyApplied(cache, envelope) is not { } receipt) return null;
        try { repository.RecordAppliedReceipt(receipt); }
        catch (Exception ex)
        {
            throw new NeedsReconciliationException(
                ReconciliationBoundary.ReceiptRecording,
                $"Proposal {id} is in the project's applied log, but recording that in the proposal store " +
                "failed again. The project is not changed. Run 'motif apply --proposal " + id + " --project " +
                project.FullFwDataPath + "' again once the store is free.",
                ex);
        }
        var entry = receipt.AppliedLogEntry;
        return CommandOutcome<ApplyProjection>.Success(new ApplyProjection(id, true,
            receipt.ResultNote + " Motif had not recorded it in the proposal store; it is recorded now.", [],
            receipt.EffectDigest, new AppliedLogEntrySummary(entry.ProposalId.ToString("D"), entry.TimestampUtc,
                entry.User, entry.IntentDigest, receipt.Mode, receipt.Message), null));
    }

    /// <summary>What one pass over a project's unrecorded Applies did.</summary>
    /// <param name="Recorded">Proposals whose Receipt was recorded from the project's applied log.</param>
    /// <param name="Unresolved">Proposals the log holds for different content, which stay unrecorded.</param>
    public sealed record UnrecordedAppliesResult(int Recorded, int Unresolved);

    /// <summary>
    /// Records a Receipt for every <c>proposed</c> Proposal whose change the project's applied log already holds
    /// with a matching intent digest, then clears the project's reconciliation marker unless one holds different content.
    /// </summary>
    public static CommandOutcome<UnrecordedAppliesResult> RecordUnrecordedApplies(string fwDataPath, string productVersion)
    {
        using var lease = ProjectApplyLease.TryAcquire(fwDataPath);
        if (lease is null)
            return CommandOutcome<UnrecordedAppliesResult>.Refused(ProjectApplyLease.Busy(fwDataPath));
        return ProjectStoreCommand.Run(fwDataPath, productVersion, (database, project) =>
        {
            var repository = CommandRepository(database, project);
            var recorded = 0;
            var unresolved = 0;
            LcmCache? cache = null;
            try
            {
                if (repository.List(new ProposalListFilter(ManifestStatus.Proposed)).Count > 0)
                {
                    cache = ApplyLoaderFactory().LoadCache(project.FullFwDataPath);
                    (recorded, unresolved) = RecordRemainingUnrecorded(repository, project, cache);
                }
            }
            catch (LcmFileLockedException)
            {
                return CommandOutcome<UnrecordedAppliesResult>.Refused(new Refusal(
                    "apply.project-in-use", FailureReason.Busy,
                    ProjectStoreCommand.ProjectInUseMessage(project.FullFwDataPath, "apply"), Fact()));
            }
            catch (NeedsReconciliationException ex)
            {
                var (cause, causeCode) = DescribeCause(ex.InnerException);
                return CommandOutcome<UnrecordedAppliesResult>.Refused(new Refusal(
                    "apply.reconciliation-needed", ReasonFor(ex), ex.Message,
                    Fact(("cause", cause), ("causeSqliteCode", causeCode))));
            }
            finally { cache?.Dispose(); }
            if (unresolved == 0) ProjectReconciliationMarker.Clear(project.FullFwDataPath);
            return CommandOutcome<UnrecordedAppliesResult>.Success(new UnrecordedAppliesResult(recorded, unresolved));
        });
    }

    private static FwDataProjectLoader ApplyLoaderFactory() =>
        ApplyLoaderOverride.Value?.Invoke() ?? new FwDataProjectLoader { KeepWritingSystemsInProject = true };

    /// <summary>The Correctness Assessments of one Proposal revision, newest first.</summary>
    internal static IReadOnlyList<string> CandidateAssessmentIds(
        AssessmentRepository assessments, CanonicalId proposalId, string intentDigest) =>
        assessments.ListByProposal(proposalId)
            .Where(header => string.Equals(header.ProposalIntentDigest, intentDigest, StringComparison.Ordinal) &&
                string.Equals(header.Kind, RegressionChecker.RequiredKind, StringComparison.Ordinal))
            .Select(header => header.AssessmentId).Reverse().ToArray();

    /// <summary>How many of a revision's newest Correctness Assessments Review and Apply load in full.</summary>
    internal const int MaxCandidatesRead = 10;

    /// <summary>The Assessment Readiness read, why, how many were weighed, and how many were left unread.</summary>
    internal sealed record CandidateChoice(AssessmentRecord? Candidate, Readiness.Decision Decision, int Considered,
        int Unread = 0);

    /// <summary>
    /// Takes the newest Assessment of the revision that leaves the Proposal ready, so a later Trial of another
    /// Selection never hides an Apply-ready one; a newer ready Assessment always wins over an older one. It stops at
    /// the first ready one and loads no more than the newest <see cref="MaxCandidatesRead"/>, so a Proposal with
    /// many Trials costs a bounded read on every Review refresh; older ones are counted as unread. When none is
    /// ready the newest is the one reported.
    /// </summary>
    internal static CandidateChoice ChooseCandidate(IReadOnlyList<string> idsNewestFirst,
        Func<string, AssessmentRecord> load, Func<AssessmentRecord?, Readiness.Decision> evaluate)
    {
        if (idsNewestFirst.Count == 0) return new CandidateChoice(null, evaluate(null), 0);
        var read = Math.Min(idsNewestFirst.Count, MaxCandidatesRead);
        var unread = idsNewestFirst.Count - read;
        CandidateChoice? newest = null;
        for (var index = 0; index < read; index++)
        {
            var candidate = load(idsNewestFirst[index]);
            var decision = evaluate(candidate);
            newest ??= new CandidateChoice(candidate, decision, read, unread);
            if (decision.Reasons.Count == 0) return new CandidateChoice(candidate, decision, read, unread);
        }
        return newest!;
    }

    /// <summary>Names the Assessment Readiness read, so a refusal says which Trial's evidence it judged.</summary>
    internal static string DescribeCandidate(AssessmentRecord? candidate, int considered, int unread = 0) =>
        candidate is null ? "" :
        $" Apply read Correctness Assessment {candidate.AssessmentId} (Selection '{candidate.Selection.Name}', " +
        $"{candidate.Selection.Words.Count} words, saved {candidate.SavedUtc})" +
        (considered > 1
            ? $"; the other {considered - 1} Assessment(s) of this revision were checked too and none is ready"
            : "") +
        (unread > 0 ? $"; {unread} older Assessment(s) were not read, as only the newest {MaxCandidatesRead} are" : "") +
        ".";

    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRun(
        MotifDatabase database,
        ProjectLocator project,
        string proposalJson,
        ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal) =>
        FindCurrentBoundDryRun(database, project, proposalJson, manifest, proposal, out _);

    /// <summary>Whether a stored Dry Run's recorded effect digest no longer equals the digest of its effects.</summary>
    internal static bool EffectDigestIsStale(SIL.Motif.Model.DryRun.DryRun dryRun) =>
        !string.Equals(ExpectedEffectSetDigest.Compute(dryRun.ExpectedEffects), dryRun.EffectDigest, StringComparison.Ordinal);

    /// <summary><paramref name="digestStale"/> is set when a stored Dry Run of this anchor was skipped because its effect digest no longer matches its effects.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRun(
        MotifDatabase database,
        ProjectLocator project,
        string proposalJson,
        ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal,
        out bool digestStale)
    {
        digestStale = false;
        if (manifest.CurrentIntentDigest is not { } currentIntentDigest || manifest.Anchor is not { } boundAnchor ||
            !string.Equals(IntentDigest.Compute(proposal), currentIntentDigest, StringComparison.Ordinal))
            return null;

        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var currentBaseline = new BaselineRepository(database).GetCurrent(workspaceKey);
        if (currentBaseline is null)
            return null;

        var matches = new List<SIL.Motif.Model.DryRun.DryRun>();
        var jobs = new JobRepository(database);
        // Headers pick the published jobs; each is read in full alone.
        foreach (var header in jobs.ListHeadersByProjectAndKind(workspaceKey, JobCommands.DryRunKind))
        {
            if (header.Status != JobStatus.CompletedDryRunOnly || !header.DryRunPublished ||
                !header.HasDryRun || !header.HasResult)
                continue;

            try
            {
                if (jobs.Get(header.JobId) is not { DryRunJson: { } dryRunJson, ResultJson: { } resultJson } job) continue;
                if (!DryRunInputContainsProposal(job.InputJson, proposalJson))
                    continue;

                var input = DryRunJobInput.Parse(job.InputJson);
                if (!string.Equals(input.Proposal.ProposalId, proposal.ProposalId.Value, StringComparison.Ordinal) ||
                    !string.Equals(input.Proposal.IntentDigest, currentIntentDigest, StringComparison.Ordinal))
                    continue;

                var completion = DryRunJobCompletion.Parse(resultJson);
                if (input.SourceBaseline is { } queuedSource && queuedSource != completion.SourceBaseline)
                    continue;

                var dryRun = JobCommands.ParsePublishedDryRun(dryRunJson);
                if (!string.Equals(dryRun.IntentDigest, currentIntentDigest, StringComparison.Ordinal) ||
                    dryRun.Anchor != boundAnchor ||
                    !string.Equals(dryRun.Anchor.IntentDigest, currentIntentDigest, StringComparison.Ordinal) ||
                    !string.Equals(dryRun.EffectDigest, boundAnchor.EffectDigest, StringComparison.Ordinal))
                    continue;
                if (EffectDigestIsStale(dryRun))
                {
                    digestStale = true;
                    continue;
                }

                if (completion.ContentDigest != currentIntentDigest ||
                    !DryRunUsesCurrentBaseline(completion, currentBaseline.Token) ||
                    !new BaselineRepository(database).IsCurrentEvidence(workspaceKey, completion.BaselineToken))
                    continue;

                matches.Add(dryRun);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                               KeyNotFoundException or JsonException or ContractParseException or
                                               InvalidDataException or IOException or UnauthorizedAccessException or
                                               NotSupportedException)
            {
                return null;
            }
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    /// <summary>The Dry Run of the Proposal's current Trial, when it is the one the bound anchor names.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindTrialBoundDryRun(
        MotifDatabase database, ProjectLocator project, CanonicalId proposalId, ManifestDocument manifest,
        string? parserPath = null, Trials.TrialRead? known = null)
    {
        if (manifest.Anchor is not { } anchor) return null;
        var dryRun = known is null ? TrialDryRun(database, project, proposalId, parserPath) : BoundDryRunOf(known);
        return dryRun is not null && dryRun.Anchor == anchor ? dryRun : null;
    }

    /// <summary>The Dry Run a current Trial of this Proposal published, or null without one.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? TrialDryRun(
        MotifDatabase database, ProjectLocator project, CanonicalId proposalId, string? parserPath = null)
    {
        // The Trial read parsed the stored Dry Run once to build its record; it hands that parse back.
        var read = Trials.GateTrialReadFor(database, project, proposalId.Value, parserPath);
        return read is null ? null : BoundDryRunOf(read);
    }

    /// <summary>The Dry Run of a read Trial that is current and not a working-set Trial, or null.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? BoundDryRunOf(Trials.TrialRead read) =>
        read.Record is { Freshness: TrialFreshness.Current } trial && !TrialSampleKind.IsWorkingSet(trial.Sample)
            ? read.DryRun : null;

    private static bool DryRunInputContainsProposal(string inputJson, string proposalJson)
    {
        using var document = JsonDocument.Parse(inputJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("proposal", out var frozenProposal) ||
            frozenProposal.ValueKind != JsonValueKind.Object ||
            !frozenProposal.TryGetProperty(nameof(FrozenProposalRevision.ProposalJson), out var frozenProposalJson) ||
            frozenProposalJson.ValueKind != JsonValueKind.String)
            return false;

        return string.Equals(frozenProposalJson.GetString(), proposalJson, StringComparison.Ordinal);
    }

    private static bool DryRunUsesCurrentBaseline(DryRunJobCompletion completion, BaselineToken currentBaseline)
    {
        if (completion.Freshness is not ("current" or "currentness-not-checked"))
            return false;
        return currentBaseline.HasSameSemanticIdentity(completion.BaselineToken);
    }

    internal static bool AssessmentUsesCurrentBaseline(BaselineRepository baselines, string projectKey,
        AssessmentRecord? assessment)
    {
        if (assessment is null) return false;
        try
        {
            var token = JsonSerializer.Deserialize<BaselineToken>(assessment.BaselineToken, MotifJson.CreateOptions());
            return token is not null && baselines.IsCurrentEvidence(projectKey, token);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private static BeforeEvidenceReport BindBeforeAssessment(MotifDatabase database, AssessmentRepository assessments,
        CanonicalId proposalId, AssessmentRecord candidate, LcmCache current, GrammarParityReport? parity)
    {
        try { return BindVerifiedBeforeAssessment(database, assessments, proposalId, candidate, current, parity); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            JsonException or ArgumentException or InvalidDataException or InvalidOperationException)
        {
            return BeforeEvidenceReport.Unbound("binding failed: " + exception.Message);
        }
    }

    private static BeforeEvidenceReport BindVerifiedBeforeAssessment(MotifDatabase database, AssessmentRepository assessments,
        CanonicalId proposalId, AssessmentRecord candidate, LcmCache current, GrammarParityReport? parity)
    {
        var invocation = candidate.Invocation;
        if (invocation?.ApprovedExpectationsSha256 is null)
            return BeforeEvidenceReport.Unbound("the Trial's after-evidence has no approved-expectations digest");
        if (BatchInvocationEvidence.DigestSource(invocation.SourcePath) != invocation.SourceBytesSha256)
            return BeforeEvidenceReport.Unbound("the evidence's source grammar file changed since it was parsed");
        var baseline = JsonSerializer.Deserialize<BaselineToken>(candidate.BaselineToken, MotifJson.CreateOptions());
        if (baseline is null || baseline.ProjectionVersion != BaselineSemanticDigest.ProjectionVersion)
            return BeforeEvidenceReport.Unbound("the evidence's baseline projection version is not current");
        if (parity?.TrialGrammarDigest is null || parity.AppliedGrammarDigest is null)
            return BeforeEvidenceReport.Unbound("grammar parity was not measured: " + (parity?.Reason ?? "no result"));
        if (!parity.Equal) return BeforeEvidenceReport.Unbound("the parsed grammar differs from the saved grammar");
        var digest = parity.AppliedGrammarDigest;
        var before = assessments.ListByProposal(proposalId).LastOrDefault(record =>
            record.Kind == AssessmentKinds.ParseTime && record.Invocation?.InvocationId == invocation.InvocationId);
        if (before is null) return BeforeEvidenceReport.Unbound("the Trial's parse-time assessment was not found");
        if (ShouldFailBindForTest(current.ProjectId.Path))
            throw new IOException("Injected before-evidence binding failure.");
        var binding = new BeforeAssessmentBindingRepository(database);
        var identity = new BaselineSemanticIdentity(baseline.ProjectIdentity, digest, baseline.ProjectionVersion);
        var timing = assessments.ListByInvocationAndKind(invocation.InvocationId, AssessmentKinds.ObjectTiming)
            .FirstOrDefault(record => record.ProposalId == proposalId);
        // One transaction, so a retry after a lock never repeats rows an earlier attempt wrote.
        var ids = new List<string> { candidate.AssessmentId, before.AssessmentId };
        if (timing is not null) ids.Add(timing.AssessmentId);
        binding.BindAll(ids, identity);
        return new BeforeEvidenceReport(true, before.Selection.Words.Count, invocation.PerWordTimeoutMs, before.AssessmentId);
    }

    /// <summary>
    /// Compares the semantic grammar digest of the project as saved on disk with the Trial's after-side grammar, the
    /// file its parse read, through the one <see cref="BaselineSemanticDigest"/>. Equal means the Trial's evidence is the
    /// saved project's. A grammar that cannot be read is reported with a reason, never thrown.
    /// </summary>
    internal static GrammarParityReport MeasureGrammarParity(BatchInvocationEvidence? invocation, string savedFwDataPath)
    {
        string? applyDigest = null;
        try
        {
            using var applied = new FwDataProjectLoader().LoadScratchCache(savedFwDataPath);
            applyDigest = BaselineSemanticDigest.Compute(applied);
            if (invocation is null || string.IsNullOrEmpty(invocation.SourcePath) || invocation.SourceBytesSha256 is null)
                return new GrammarParityReport(null, applyDigest, false, "the Trial's after-evidence names no grammar file");
            using var sourceLock = StatsCacheLock.AcquireForFile(invocation.SourcePath);
            if (BatchInvocationEvidence.DigestSource(invocation.SourcePath) != invocation.SourceBytesSha256)
                return new GrammarParityReport(null, applyDigest, false,
                    "the evidence's source grammar file changed since it was parsed");
            using var isolated = AssessmentSourceScratch.Create(invocation.SourcePath, invocation.SourceBytesSha256);
            using var source = new FwDataProjectLoader().LoadScratchCache(isolated.Path);
            var trialDigest = BaselineSemanticDigest.Compute(source);
            if (BatchInvocationEvidence.DigestSource(invocation.SourcePath) != invocation.SourceBytesSha256)
                return new GrammarParityReport(null, applyDigest, false,
                    "the evidence's source grammar file changed while it was read");
            if (trialDigest == applyDigest) return new GrammarParityReport(trialDigest, applyDigest, true);
            return new GrammarParityReport(trialDigest, applyDigest, false, null,
                BaselineSemanticDigest.DifferingObjects(source, applied, GrammarParityReport.ObjectLimit));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            InvalidDataException or InvalidOperationException or JsonException or System.Xml.XmlException)
        {
            return new GrammarParityReport(null, applyDigest, false, "the grammar could not be read: " + exception.Message);
        }
    }

    private static bool ShouldFailBindForTest(string fwDataPath) =>
        IsTestTarget("MOTIF_TEST_FAIL_BIND_FOR", fwDataPath);

    internal static IReadOnlyCollection<string> ChangedWords(SIL.Motif.Contract.Model.Proposal proposal) =>
        Distinct(proposal, FitWord);

    // Trial scope only: never an Apply readiness or overlap "changed word".
    internal static IReadOnlyCollection<string> TrialScopeWords(SIL.Motif.Contract.Model.Proposal proposal) =>
        Distinct(proposal, extension => FitWord(extension).Concat(TrialWords(extension)));

    private static IReadOnlyCollection<string> Distinct(
        SIL.Motif.Contract.Model.Proposal proposal, Func<JsonElement, IEnumerable<string?>> pick) =>
        proposal.Operations.Select(operation => operation.Extensions)
            .Where(extension => extension is { ValueKind: JsonValueKind.Object })
            .SelectMany(extension => pick(extension!.Value))
            .Where(word => !string.IsNullOrWhiteSpace(word))
            .Select(word => word!)
            .Distinct(StringComparer.Ordinal).ToArray();

    private static IEnumerable<string?> FitWord(JsonElement extension) =>
        extension.TryGetProperty("changeFit", out var fit) && fit.ValueKind == JsonValueKind.Object &&
        fit.TryGetProperty("wordformForm", out var form)
            ? [form.GetString()] : [];

    // An operation that moves no parse may still name the words it sits on, so a Trial measures just those.
    private static IEnumerable<string?> TrialWords(JsonElement extension) =>
        extension.TryGetProperty("trialWords", out var words) && words.ValueKind == JsonValueKind.Array
            ? words.EnumerateArray().Where(word => word.ValueKind == JsonValueKind.String).Select(word => word.GetString())
            : [];

    internal static CommandOutcome<ApplyProjection> BuildApplyProjection(
        MotifDatabase database, ProjectLocator project, string proposalId, bool force = false,
        ApplyAttribution? attribution = null, bool noBackground = false, int? raiseLimit = null,
        IReadOnlyList<string>? setAside = null)
    {
        LcmCache? cache = null;
        var receiptRecorded = false;
        attribution ??= new ApplyAttribution();
        if (ApplyAttributionCheck.Refusal(attribution, force) is { } attributionRefusal)
            return CommandOutcome<ApplyProjection>.Refused(attributionRefusal);
        try
        {
            var repository = CommandRepository(database, project);
            var id = NormalizeId(proposalId);
            var canonicalId = CanonicalId.Parse(id);
            ProposalRecord record;
            SIL.Motif.Contract.Model.Proposal envelope;
            try
            {
                (record, envelope) = repository.GetFinalized(canonicalId);
            }
            catch (KeyNotFoundException)
            {
                ProposalRecord? stored = null;
                try { stored = repository.Get(canonicalId); }
                catch (KeyNotFoundException) { }
                if (stored?.DraftName is null) throw;
                return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                    "proposal.has-draft", FailureReason.Refused,
                    $"Proposal {id} has an open Draft '{stored.DraftName}'. Finalize or discard the Draft before applying it.",
                    Fact(("proposalId", id), ("draftName", stored.DraftName))));
            }
            (string? StatusWord, string? NextStep) closedStatus = record.Status switch
            {
                ManifestStatus.Rejected => ("Declined", "Reopen it, then Finalize its Draft, before applying it."),
                ManifestStatus.Withdrawn => ("Withdrawn", "Reopen it, then Finalize its Draft, before applying it."),
                ManifestStatus.Superseded => ("Superseded", $"Open replacement Proposal {record.SupersededBy} instead."),
                _ => (null, null),
            };
            if (closedStatus.StatusWord is not null)
            {
                return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                    "proposal.invalid-status", FailureReason.Refused,
                    $"Proposal {id} is {closedStatus.StatusWord} and cannot be applied. {closedStatus.NextStep}",
                    Fact(("proposalId", id), ("status", record.Status), ("supersededBy", record.SupersededBy))));
            }

            // Recover a saved but unrecorded Apply before any preflight judges its changes.
            if (record.Status != ManifestStatus.Applied && ProjectReconciliationMarker.Exists(project.FullFwDataPath))
            {
                return RecoverFromMarker(database, repository, project, id, envelope);
            }

            if (ApplyAuthorization.PendingChangesRefusal(database, record.ProposalId) is { } pendingRefusal)
                return CommandOutcome<ApplyProjection>.Refused(pendingRefusal);
            if (record.Status != ManifestStatus.Applied && AgentApplyPersonApprovalsRefusal(id, envelope.Operations, record.IsPendingChanges) is { } personApprovals)
                return CommandOutcome<ApplyProjection>.Refused(personApprovals);
            if (record.Status != ManifestStatus.Applied &&
                SIL.Motif.Commands.Answers.AnswerStoreWriter.Preflight(database, project, record.ProposalId.Value, envelope) is { } answerRefusal)
                return CommandOutcome<ApplyProjection>.Refused(answerRefusal);

            if (attribution.ReceiptPath is { } receiptPath &&
                SIL.Motif.Commands.Review.TrialReceiptFile.Verify(database, project, record, receiptPath) is { } receiptRefusal)
                return CommandOutcome<ApplyProjection>.Refused(receiptRefusal);

            SIL.Motif.Model.Receipts.TrialGateWaiver? gateWaiver = null;
            if (attribution.Mode == ApplyModes.Autonomous &&
                AutonomousTrialGate.Check(database, project, record, out _) is { } gateRefusal)
                return CommandOutcome<ApplyProjection>.Refused(gateRefusal);

            var manifest = ProposalRecordMapping.ToManifest(record);

            // ADR 0017 decision 4: a bare apply with no bound DryRun is a hard error, checked before loading the project.
            if (manifest.Anchor is null)
            {
                return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                    "apply.dry-run-missing", FailureReason.Refused,
                    $"Proposal {id} has no bound DryRun recorded. Run 'dry-run {id} --project <fwdata>' first, " +
                    $"then 'apply --proposal {id} --force'.",
                    Fact(("proposalId", id))));
            }

            var configuration = new ProjectConfigurationReader().Read(project);
            var assessments = new AssessmentRepository(database);

            // Checked before loading the project, same as the anchor check above.
            var authorization = ApplyAuthorization.Evaluate(database, project, record, envelope, manifest);
            if (authorization.PendingRefusal is { } authorizationRefusal)
                return CommandOutcome<ApplyProjection>.Refused(authorizationRefusal);
            var candidate = authorization.Candidate;
            var readiness = authorization.Readiness;
            if (!authorization.Authorized(force))
            {
                var guidance = candidate is null
                    ? "Apply requires a Correctness Assessment for this revision. Run a Trial that collects " +
                      "approved morphology comparisons; timing-only evidence cannot satisfy this requirement. " +
                      "In a project with no stems, inspect the recorded parse results and approved comparisons. " +
                      "A Correctness result with zero approved expectations supplies no comparison of approved readings."
                    : "Review the Correctness evidence and resolve the reported readiness reasons before applying.";
                return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                    readiness.IsRegression ? "apply.regression"
                        : readiness.HasDroppedGrammar ? "apply.dropped-grammar" : "apply.not-ready",
                    FailureReason.Refused,
                    $"Proposal {id} is not ready to apply: {string.Join("; ", readiness.Reasons)}. {guidance}" +
                    DescribeCandidate(candidate, authorization.Considered, authorization.Unread),
                    Fact(("proposalId", id), ("assessmentId", candidate?.AssessmentId))));
            }

            // Judge the word limit before the project changes.
            if (record.Status != ManifestStatus.Applied &&
                ProposalRegressionCommands.Check(database, canonicalId.Value, raiseLimit, setAside) is { } regressionRefusal)
                return CommandOutcome<ApplyProjection>.Refused(regressionRefusal);

            var loader = ApplyLoaderFactory();
            if (IsTestTarget("MOTIF_TEST_FAIL_LIVE_APPLY_WRITING_SYSTEM_FOR", project.FullFwDataPath))
                throw ProjectWritingSystemsUnavailableException.MissingStore(project.FullFwDataPath);
            var recordedSource = ProgressRepository.ReadSourceIdentity(database);
            var originalIdentity = ProgressSourceIdentity.Parse(recordedSource);
            var loadedSidecars = ProgressSourceIdentity.CaptureSidecars(project.FullFwDataPath);
            cache = loader.LoadCache(project.FullFwDataPath);
            try
            {
                FwDataProjectLoader.RequireProjectPath(cache, project.FullFwDataPath);
                if (record.Status != ManifestStatus.Applied &&
                    RecordAlreadyAppliedFromLog(repository, project, id, envelope, cache) is { } recordedFromLog)
                {
                    receiptRecorded = true;
                    return WithWarning(recordedFromLog, ClearMarkerIfNothingOutstanding(repository, project, cache));
                }
                if (attribution.Mode == ApplyModes.Autonomous &&
                    AutonomousTrialGate.Check(database, project, record, out gateWaiver, cache) is { } liveGateRefusal)
                    return CommandOutcome<ApplyProjection>.Refused(liveGateRefusal);
                if (attribution.ReceiptPath is not null &&
                    SIL.Motif.Commands.Review.TrialReceiptFile.VerifyLive(database, project, record, cache) is { } liveReceiptRefusal)
                    return CommandOutcome<ApplyProjection>.Refused(liveReceiptRefusal);
                if (loadedSidecars?.Current(project.FullFwDataPath) != true) loadedSidecars = null;
                var loadedSource = originalIdentity is null ? null : ProgressSourceIdentity.Capture(project.FullFwDataPath);
                if (record.Status != ManifestStatus.Applied)
                {
                    var currentBaseline = new BaselineRepository(database)
                        .GetCurrent(ProjectWorkspaceKey.Compute(project))?.Token;
                    var nonFitting = ChangeFitPreflight.Check(cache, envelope, currentBaseline)
                        .Where(change => !change.StillFits).ToArray();
                    if (nonFitting.Length > 0)
                    {
                        var uncertain = nonFitting
                            .Where(change => change.Status == ChangeFitStatus.Uncertain).ToArray();
                        if (uncertain.Length > 0)
                        {
                            var changeIds = uncertain.Select(change => change.ChangeId ?? change.OperationId).ToArray();
                            return CommandOutcome<ApplyProjection>.Refused(
                                PendingChangeRefusals.Uncertain(changeIds, id));
                        }
                        return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                            "apply.change-no-longer-fits", FailureReason.Refused,
                            $"Cannot apply Proposal {id}: {string.Join("; ", nonFitting.Select(change => change.Reason))}. " +
                            "Reopen it and remove or replace the changes that no longer fit.",
                            Fact(("proposalId", id))));
                    }
                }
                if (attribution.WriteNote && !ApplyNoteWriter.CanWrite(cache))
                {
                    return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                        RefusalCodes.ApplyNoteUnavailable, FailureReason.Refused,
                        "This project has no Research Notebook, so Apply cannot write a note there. " +
                        "Apply again without the note.", Fact(("proposalId", id))));
                }
                var description = string.IsNullOrWhiteSpace(attribution.Message)
                    ? manifest.Label ?? ""
                    : attribution.Message.Trim();
                var note = attribution.WriteNote
                    ? new ApplyNote(manifest.Label ?? "Motif change", record.Rationale)
                    : null;
                if (ApplyAuthorization.PendingChangesRefusal(database, canonicalId) is { } beforeMutationRefusal)
                    return CommandOutcome<ApplyProjection>.Refused(beforeMutationRefusal);
                var receipt = ProposalApplier.Apply(cache, envelope, manifest.Anchor, string.Empty, description,
                    attribution.Mode, note, authorization.BoundDryRun?.ExpectedEffects);

                // The core never saves; the host does, only after the unit of work has closed.
                if (!receipt.AlreadyApplied)
                {
                    try { loader.Save(cache, project.FullFwDataPath); }
                    catch (Exception ex)
                    {
                        throw new NeedsReconciliationException(
                            ReconciliationBoundary.Save,
                            $"Proposal {id} committed to the live project, but saving it to the .fwdata " +
                            "file failed partway through. This is not a rollback: the file's on-disk " +
                            "state is not guaranteed intact, and the project's WritingSystemStore (the LDML files) may also " +
                            "have changed, because it is written just before the commit. Do not retry automatically -- inspect the " +
                            "project file before doing anything else with it.",
                            ex);
                    }
                    // The save returned; confirm the file holds the change before anything is recorded.
                    ApplySaveCheck.RequireOnDisk(project.FullFwDataPath, receipt.AppliedLogEntry.ProposalId);
                }

                if (IsTestTarget("MOTIF_TEST_DISPOSED_IN_APPLY_FOR", project.FullFwDataPath))
                    throw new ObjectDisposedException("SQLitePCL.sqlite3");

                try
                {
                    if (ShouldFailReceiptWriteForTest(project.FullFwDataPath))
                        throw new IOException("Injected receipt write failure.", unchecked((int)0x80070020));
                    if (IsTestTarget("MOTIF_TEST_BUSY_RECEIPT_WRITE_FOR", project.FullFwDataPath))
                        throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
                    repository.RecordAppliedReceipt(WithComposers(WithRecordFiles(gateWaiver is null ? receipt : receipt with { TrialGateWaiver = gateWaiver }, envelope, cache), envelope));
                }
                catch (Exception ex)
                {
                    throw new NeedsReconciliationException(
                        ReconciliationBoundary.ReceiptRecording,
                        $"Proposal {id} was applied and saved to the project, but recording that in the " +
                        "proposal store failed. The project and the store now disagree about whether " +
                        "this Proposal is applied. To recover, run 'motif apply --proposal " + id + " --project " +
                        project.FullFwDataPath + "': Motif checks the project's applied log and records the " +
                        "Receipt only if the change is there.",
                        ex);
                }

                receiptRecorded = true;
                var postApplyNotes = new List<string>();
                var logged = false;
                void NotePostApplyFailure(string note, Exception exception)
                {
                    postApplyNotes.Add(note);
                    if (logged) return;
                    logged = ProjectDiagnosticLog.Append(project.FullFwDataPath,
                        $"Apply of Proposal {id} completed, but: {note}", exception);
                    if (logged)
                        postApplyNotes.Add($"Details are in {ProjectDiagnosticLog.PathFor(project.FullFwDataPath)}.");
                }
                void TryPostApplyStep(string action, string next, Action work)
                {
                    try { BusyRetry.Run(work); }
                    catch (Exception exception)
                    {
                        NotePostApplyFailure($"Apply completed, but {action} could not be completed. " +
                            $"The apply succeeded. {next}", exception);
                    }
                }
                var quotedProject = "\"" + project.FullFwDataPath + "\"";
                var refreshVerb = $"Finish this stage with `motif baseline capture --project {quotedProject}`.";
                var promoteNext = "The new Assessment was not made current; `motif assess --project " + quotedProject +
                    "` creates a fresh current one.";
                var bindNext = "The Before Assessment was not bound to the saved project state, so a later Trial of this " +
                    "project may measure its Before state again.";
                var cleanupNext = "Older Assessments of this Proposal were not removed; they are harmless and may stay.";

                TryPostApplyStep("the Regression Selection edit",
                    $"Run `motif apply --proposal {canonicalId.Value} --project <fwdata>` again to carry the Proposal's Regression Selection words; add --raise-limit or --set-aside when it is over the word limit.", () =>
                {
                    if (ProposalRegressionCommands.Carry(database, canonicalId.Value, raiseLimit, setAside) is { } failure)
                        throw new InvalidOperationException(failure);
                });
                TryPostApplyStep("keeping the Answers about words the project does not hold",
                    $"Run `motif apply --proposal {canonicalId.Value} --project <fwdata>` again to keep them.", () =>
                    SIL.Motif.Commands.Answers.AnswerStoreWriter.Carry(database, canonicalId.Value, envelope));
                TryPostApplyStep("Source index queueing", refreshVerb, () =>
                {
                    IReadOnlyList<SIL.Motif.Scripture.SourceListEntry> sources;
                    try { sources = SIL.Motif.Scripture.SourceList.Read(cache); }
                    catch (SIL.Motif.Scripture.SourceListAmbiguousException) { sources = []; }
                    // Foreground-only: mark pending, queue nothing; the caller builds it after the lease is released.
                    if (noBackground) SIL.Motif.Worker.Sources.SourceIndexRefresh.MarkPending(database, sources);
                    else SIL.Motif.Worker.Sources.SourceIndexRefresh.Enqueue(database, sources);
                });
                TryPostApplyStep("Progress publication", refreshVerb, () =>
                {
                    var pending = ProgressRepository.PendingReceipt(database, canonicalId.Value);
                    if (pending is null) return;
                    BeforeProgressPublication.Value?.Invoke();
                    var existing = ProgressRepository.ReadPending(database, pending);
                    if (existing is null) return;
                    var sourceMatches = !receipt.AlreadyApplied && loadedSource is not null &&
                        originalIdentity is not null && loadedSource.Digest == originalIdentity.Digest &&
                        existing.Value.State.SourceIdentityJson == recordedSource;
                    var progress = sourceMatches
                        ? ProgressDeltaBuilder.Apply(cache, existing.Value.Projection, envelope.Operations) : null;
                    var incremental = progress is not null;
                    var contentRevision = existing.Value.State.ContentRevision;
                    if (progress is null)
                    {
                        var textWords = TextWordsProjectionBuilder.Build(cache, CancellationToken.None, includeCoverage: true);
                        progress = ProgressProjectionBuilder.Build(textWords);
                        contentRevision = "content/" + pending;
                    }
                    var saved = new DateTimeOffset(File.GetLastWriteTimeUtc(project.FullFwDataPath), TimeSpan.Zero);
                    var savedSource = ProgressSourceIdentity.Capture(project.FullFwDataPath);
                    if (loadedSidecars is null || savedSource?.SidecarDigest != loadedSidecars.Digest) return;
                    ProgressRepository.PublishApplied(database, progress, pending, saved, contentRevision,
                        incremental ? existing.Value.Projection : null, savedSource.Serialize());
                });

                TryPostApplyStep("post-receipt housekeeping", refreshVerb, () =>
                {
                    if (ShouldFailAfterReceiptForTest(project.FullFwDataPath))
                        throw new IOException("Injected post-receipt failure.");
                });
                BeforeEvidenceReport? beforeEvidence = null;
                GrammarParityReport? parity = null;
                if (candidate is not null)
                {
                    TryPostApplyStep("Assessment promotion", promoteNext, () =>
                        assessments.PromoteToCurrent(candidate.AssessmentId));
                    TryPostApplyStep("Grammar parity check", bindNext, () =>
                        parity = MeasureGrammarParity(candidate.Invocation, project.FullFwDataPath));
                    beforeEvidence = BeforeEvidenceReport.Unbound("binding did not complete");
                    TryPostApplyStep("Before Assessment binding", bindNext, () =>
                        beforeEvidence = BindBeforeAssessment(database, assessments, canonicalId, candidate, cache, parity));
                }
                else beforeEvidence = BeforeEvidenceReport.Unbound("the Apply had no Trial after-evidence to bind");
                if (configuration.PurgeOnApply)
                {
                    TryPostApplyStep("Assessment cleanup", cleanupNext, () =>
                        assessments.DeleteByProposal(canonicalId, candidate?.AssessmentId));
                }

                var readinessProjection = authorization.ToProjection(force);
                ApplyProjection projection;
                try
                {
                    var citations = envelope.Operations
                        .Select(operation => (Operation: operation, Citation: CitationView.Of(operation)))
                        .Where(item => item.Citation is not null)
                        .Select(item => new CitedOperationRow(id, manifest.Label, item.Operation.OperationId.Value,
                            item.Operation.Kind, item.Operation.Target?.Value, item.Operation.EntityId?.Value,
                            item.Citation))
                        .ToArray();
                    projection = ApplyProjectionBuilder.Build(id, receipt, readinessProjection,
                        citations.Length == 0 ? null : citations,
                        envelope.Operations.Select(operation => operation.Kind).ToArray(), envelope, ComposerVerbNames.Of);
                }
                catch (Exception exception)
                {
                    NotePostApplyFailure("The Apply result could not include its complete effect summary.", exception);
                    projection = new ApplyProjection(id, receipt.AlreadyApplied, receipt.ResultNote, [],
                        receipt.EffectDigest, new AppliedLogEntrySummary(
                            receipt.AppliedLogEntry.ProposalId.ToString("D"), receipt.AppliedLogEntry.TimestampUtc,
                            receipt.AppliedLogEntry.User, receipt.AppliedLogEntry.IntentDigest,
                            receipt.Mode, receipt.Message), readinessProjection)
                    {
                        OperationKinds = envelope.Operations.Select(operation => operation.Kind).ToArray(),
                    };
                }
                if (readiness.CorrectnessAssessmentExemptionReason is { } reason)
                    postApplyNotes.Add("Correctness Assessment not required: " + reason);
                // Disposed here rather than in the finally so a failure can still reach the result's note.
                try
                {
                    if (ShouldFailCacheDisposeForTest(project.FullFwDataPath))
                        throw new IOException("Injected cache disposal failure.");
                    cache.Dispose();
                }
                catch (Exception exception)
                {
                    NotePostApplyFailure("Apply completed, but Motif could not close the project cleanly.", exception);
                }
                projection = projection with { BeforeEvidence = beforeEvidence, Parity = parity, WaivedLosses = gateWaiver?.Losses.Select(loss => loss.Word).ToArray(), DeclaredSets = AutonomousTrialGate.EchoOf(gateWaiver) };
                if (postApplyNotes.Count > 0)
                    projection = projection with { ResultNote = projection.ResultNote + " " +
                        string.Join(" ", postApplyNotes) };
                return CommandOutcome<ApplyProjection>.Success(projection);
            }
            finally
            {
                if (cache is { IsDisposed: false })
                {
                    if (!receiptRecorded) cache.Dispose();
                    else
                    {
                        try { cache.Dispose(); }
                        catch (Exception exception)
                        {
                            ProjectDiagnosticLog.Append(project.FullFwDataPath,
                                $"Apply of Proposal {proposalId} recorded its receipt, but closing the project failed.",
                                exception);
                        }
                    }
                }
            }
        }
        catch (ProjectStartupBusyException failure)
        {
            return CommandOutcome<ApplyProjection>.Refused(failure.ToRefusal(proposalId));
        }
        catch (LcmFileLockedException)
        {
            // A held project is retryable once it is let go, which is what Busy tells a caller.
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "apply.project-in-use", FailureReason.Busy,
                ProjectStoreCommand.ProjectInUseMessage(project.FullFwDataPath, "apply"),
                Fact(("proposalId", proposalId))));
        }
        catch (NeedsReconciliationException ex)
        {
            // Distinct from the rollback wording below: the mutation may already be durable.
            var message = ex.Message;
            try { ProjectReconciliationMarker.Mark(project.FullFwDataPath, ex.Boundary, NormalizeId(proposalId)); }
            catch (Exception markerFailure) when (markerFailure is IOException or UnauthorizedAccessException)
            {
                message += " Motif could not save a warning beside the project: " + markerFailure.Message;
            }
            var (cause, causeCode) = DescribeCause(ex.InnerException);
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "apply.reconciliation-needed", ReasonFor(ex), message,
                Fact(("proposalId", proposalId), ("boundary", ex.Boundary.ToString()), ("cause", cause),
                    ("causeSqliteCode", causeCode))));
        }
        catch (ApplySaveNotLandedException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                RefusalCodes.ApplyNotSaved, FailureReason.Refused, ex.Message, Fact(("proposalId", proposalId))));
        }
        catch (AppliedContentMismatchException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "apply.applied-content-mismatch", FailureReason.Refused,
                ex.Message + (ProjectReconciliationMarker.Exists(project.FullFwDataPath)
                    ? " The project carries a reconciliation warning: inspect the project, then choose Refresh in the Motif window to acknowledge it."
                    : ""),
                Fact(("proposalId", proposalId))));
        }
        catch (ProposalRefusalException ex)
        {
            // Thrown before any unit of work opens, so nothing rolled back and the cache is still sound.
            return CommandOutcome<ApplyProjection>.Refused(ProposalRefusals.ToRefusal(ex, ("proposalId", proposalId)));
        }
        catch (ArgumentException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "proposal.invalid-id", FailureReason.InvalidArgument, ex.Message,
                Fact(("proposalId", proposalId))));
        }
        catch (KeyNotFoundException ex)
        {
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "proposal.not-found", FailureReason.NotFound, ex.Message,
                Fact(("proposalId", proposalId))));
        }
        catch (Exception ex) when (ex is not (ProjectWritingSystemsUnavailableException or ObjectDisposedException))
        {
            // A failed apply rolled back, not Undo: derived caches may be stale (ADR 0017) -- see the remarks above.
            return CommandOutcome<ApplyProjection>.Refused(new Refusal(
                "apply.drift", FailureReason.StoreInconsistent,
                ex.Message +
                " [This LcmCache is no longer trustworthy: a failed apply rolls back, which does not " +
                "refresh LibLCM's derived caches. Discard it and reload the project.]",
                Fact(("proposalId", proposalId))));
        }
    }

    private static bool ShouldFailReceiptWriteForTest(string fwDataPath)
    {
        var requestedPath = Environment.GetEnvironmentVariable("MOTIF_TEST_FAIL_RECEIPT_WRITE_FOR");
        if (requestedPath is null) return false;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(requestedPath), Path.GetFullPath(fwDataPath), comparison);
    }

    private static bool ShouldFailCacheDisposeForTest(string fwDataPath) =>
        IsTestTarget("MOTIF_TEST_FAIL_CACHE_DISPOSE_FOR", fwDataPath);

    private static bool ShouldFailAfterReceiptForTest(string fwDataPath) =>
        IsTestTarget("MOTIF_TEST_FAIL_AFTER_RECEIPT_FOR", fwDataPath);

    private static bool IsTestTarget(string variable, string fwDataPath)
    {
        var requestedPath = Environment.GetEnvironmentVariable(variable);
        if (requestedPath is null) return false;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(requestedPath), Path.GetFullPath(fwDataPath), comparison);
    }

    public static CommandOutcome<AppliedLogProjection> Log(LogRequest request) =>
        BuildAppliedLog(request.FwDataPath);

    private static CommandOutcome<AppliedLogProjection> BuildAppliedLog(string fwDataPath)
    {
        try
        {
            var fullFwDataPath = ResolveProjectPath(fwDataPath);
            var project = new ProjectLocator(fullFwDataPath, Path.GetFileNameWithoutExtension(fullFwDataPath));
            return ProjectReadCache.ReadSaved(project, (_, cache) =>
            {
                var diagnostics = new List<string>();
                var entries = ProjectAppliedLog.ReadAll(cache,
                    (name, error) => diagnostics.Add($"  [unparseable Motif entry] name='{name}' error='{error}'"));
                return CommandOutcome<AppliedLogProjection>.Success(
                    AppliedLogProjectionBuilder.Build(fullFwDataPath, entries, diagnostics));
            });
        }
        catch (Exception ex) when (ex is not ProjectWritingSystemsUnavailableException)
        {
            return CommandOutcome<AppliedLogProjection>.Refused(ProjectFileRefusal(ex));
        }
    }

    internal static string BuildProposalJson(DraftDocument draft)
    {
        var document = new
        {
            contractVersions = draft.ContractVersions,
            proposalId = draft.ProposalId,
            requires = draft.Requires,
            operations = draft.Operations.Select(op => new
            {
                operationId = op.OperationId,
                kind = op.Kind,
                entityId = op.EntityId,
                target = op.Target,
                placement = op.Placement is { } p ? new { after = p.After, before = p.Before } : null,
                storageIdOverride = op.StorageIdOverride,
                dependsOn = op.DependsOn,
                after = op.After,
                provenance = op.Provenance.Count > 0 ? op.Provenance : null,
                extensions = op.Extensions,
            }).ToList(),
            extensions = BuildExtensions(draft),
        };

        return JsonSerializer.Serialize(document, ProposalJsonOptions);
    }

    private static object? BuildExtensions(DraftDocument draft)
    {
        if (draft.ComposerProvenance.Count == 0 && draft.PromotionProvenance.Count == 0)
            return null;

        return new
        {
            composers = draft.ComposerProvenance.Count > 0 ? draft.ComposerProvenance : null,
            promotions = draft.PromotionProvenance.Count > 0 ? draft.PromotionProvenance : null,
        };
    }

    private static string ResolveProjectPath(string fwDataPath)
    {
        var full = Path.GetFullPath(fwDataPath);
        if (!File.Exists(full))
            throw new FileNotFoundException($"Project file not found: '{full}'.", full);
        return full;
    }

    /// <summary>Normalizes a caller-supplied Proposal id; shared with <see cref="JobCommands"/>'s enqueue path.</summary>
    internal static string NormalizeId(string proposalId)
    {
        if (!CanonicalId.TryParse(proposalId, out var id, out var error))
            throw new ArgumentException($"'{proposalId}' is not a valid canonical Proposal id: {error}");
        return id.Value;
    }

    private static string DraftNotFoundMessage(string draftName) =>
        $"Draft '{draftName}' not found in store. Run 'new --draft {draftName}' first.";

    private static string ProposalNotFoundMessage(string id) =>
        $"Proposal '{id}' not found in store. Run 'proposals --include-set-aside' to see committed proposals.";

    /// Discarding the colliding draft frees a different name than the one this call is trying to use.
    private static string DraftNameCollisionMessage(string draftName, string trailingClause) =>
        $"Draft '{draftName}' already exists. Finalize it, or use another name, before {trailingClause}.";

    private static Refusal DraftNotFound(string draftName) =>
        new("draft.not-found", FailureReason.NotFound, DraftNotFoundMessage(draftName),
            Fact(("draftName", draftName)));

    internal static Refusal ProposalNotFound(string proposalId) =>
        new("proposal.not-found", FailureReason.NotFound, ProposalNotFoundMessage(proposalId),
            Fact(("proposalId", proposalId)));

    // A Draft that holds no operation can only be what an earlier compose left behind after it failed.
    private static bool EmptyDraftOf(ProposalRepository repository, string draftName)
    {
        try { return repository.GetDraft(draftName).ProposalJson is { } json && DeserializeDraft(json).Operations.Count == 0; }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException) { return false; }
    }

    private static Refusal EmptyDraftCollision(string draftName, string trailingClause) =>
        new("draft.name-collision", FailureReason.Refused,
            DraftNameCollisionMessage(draftName, trailingClause) +
            $" It holds no changes, as when an earlier compose into it failed: compose into it again with --draft {draftName}, " +
            $"or remove it with `discard-draft --draft {draftName}`.",
            Fact(("draftName", draftName)));

    private static Refusal NameCollision(string draftName, string trailingClause) =>
        new("draft.name-collision", FailureReason.Refused, DraftNameCollisionMessage(draftName, trailingClause),
            Fact(("draftName", draftName)));

    private static Refusal InvalidTarget(string target, string? error) =>
        new("operation.invalid-target", FailureReason.InvalidArgument,
            $"--target '{target}' is not a valid canonical id or guid: {error}", Fact(("target", target)));

    private static Refusal InvalidWs(string draftName) =>
        new("operation.invalid-writing-system", FailureReason.InvalidArgument, "--ws must not be empty.",
            Fact(("draftName", draftName)));

    /// <summary>A Draft refusal; a slot conflict adds the colliding operation ids as facts.</summary>
    private static Refusal DraftInvalidFrom(Exception exception, params (string Key, string? Value)[] facts)
    {
        var refusal = exception as ProposalRefusalException ?? exception.InnerException as ProposalRefusalException;
        return refusal is null ? DraftInvalid(exception.Message, facts) : ProposalRefusals.ToRefusal(refusal, facts);
    }

    /// <summary>Throws when the added operation would share a slot with another, before saving.</summary>
    private static void RequireNoSlotConflict(DraftDocument draft, string addedOperationId)
    {
        var operations = ProposalJsonParser.Parse(BuildProposalJson(draft)).Operations;
        ProposalOperationSlotValidator.ValidateAppend(
            operations.Where(operation => operation.OperationId.Value != addedOperationId).ToList(),
            operations.Where(operation => operation.OperationId.Value == addedOperationId).ToList());
    }

    private static Refusal DraftInvalid(string message, params (string Key, string? Value)[] facts) =>
        new("draft.invalid", FailureReason.Refused, message, Fact(facts));

    /// <summary>Loads one Draft's in-progress content by name, or reports it is not there.</summary>
    // A direct verb's operation id comes from what it acts on and the Draft's operations, so a replay agrees.
    private static CanonicalId DraftOperationId(string role, DraftDocument draft, string subject) =>
        DerivedIdentity.Derive($"draft-{role}-operation", subject,
            string.Join(",", draft.Operations.Select(operation => operation.OperationId)));

    private static bool TryLoadDraft(ProposalRepository repository, string draftName, out DraftDocument draft,
        out string loadedJson)
    {
        try
        {
            loadedJson = repository.GetDraft(draftName).ProposalJson!;
            draft = DeserializeDraft(loadedJson);
            return true;
        }
        catch (KeyNotFoundException)
        {
            draft = null!;
            loadedJson = null!;
            return false;
        }
    }

    // Lets a test land a racing edit between a Draft edit's read and its save.
    internal static readonly AsyncLocal<Action<string>?> BeforeDraftSave = new();

    // Every Draft edit is a compare-and-swap against what it read, so a racing edit is refused, never lost.
    private static bool TrySaveLoadedDraft(MotifDatabase database, ProposalRepository repository, string draftName,
        string loadedJson, DraftDocument draft)
    {
        BeforeDraftSave.Value?.Invoke(draftName);
        if (!repository.GetDraft(draftName).IsPendingChanges)
            return repository.TrySaveDraft(draftName, loadedJson, SerializeDraft(draft));
        using var lease = ProjectApplyLease.TryAcquire(database.Project.FullFwDataPath);
        return lease is not null && repository.TrySaveDraft(draftName, loadedJson, SerializeDraft(draft));
    }

    internal static DraftDocument DeserializeDraft(string json) =>
        JsonSerializer.Deserialize<DraftDocument>(json, DraftJsonOptions)
        ?? throw new InvalidOperationException("Draft content is empty or invalid.");

    internal static string SerializeDraft(DraftDocument draft) =>
        JsonSerializer.Serialize(draft, DraftJsonOptions);

    private static Dictionary<string, string> Fact(params (string Key, string? Value)[] entries)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is not null) facts[key] = value;
        }
        return facts;
    }

    /// A project file that will not open, keyed by the same exception shape <see cref="ReasonFor"/> reads.
    private static Refusal ProjectFileRefusal(Exception exception) =>
        new(ProjectFileRefusalCode(exception), ReasonFor(exception), exception.Message);

    private static string ProjectFileRefusalCode(Exception exception) => exception switch
    {
        FileNotFoundException or DirectoryNotFoundException => "project.not-found",
        ArgumentException => "project.invalid",
        KeyNotFoundException => "project.not-found",
        InvalidDataException => "store.inconsistent",
        _ => "project.refused",
    };

    /// <summary>
    /// A Proposal load failure, keyed by the same exception shape <see cref="ReasonForProposal"/> reads.
    /// Internal: shared with <see cref="JobCommands"/>'s enqueue path.
    /// </summary>
    internal static Refusal ProposalLoadRefusal(Exception exception) =>
        new(ProposalLoadRefusalCode(exception), ReasonForProposal(exception),
            exception is ContractParseException parse ? UnreadableContentMessage(parse) : exception.Message);

    /// <summary>The bounded message for stored content that does not parse as a Proposal.</summary>
    internal static string UnreadableContentMessage(ContractParseException exception) =>
        DroppedGrammarClassifier.BoundMessage(
            "A stored Proposal or Draft could not be read as a Proposal: " + exception.Message);

    private static string ProposalLoadRefusalCode(Exception exception) => exception switch
    {
        ContractParseException => RefusalCodes.ProposalUnreadable,
        FileNotFoundException or DirectoryNotFoundException => "proposal.not-found",
        ArgumentException => "proposal.invalid-id",
        KeyNotFoundException => "proposal.not-found",
        InvalidDataException => "proposal.inconsistent",
        _ => "proposal.inconsistent",
    };

    /// In a Proposal-loading helper an absent file names an absent Proposal, which the type alone cannot say.
    private static FailureReason ReasonForProposal(Exception exception) => exception switch
    {
        FileNotFoundException or DirectoryNotFoundException => FailureReason.NotFound,
        _ => ReasonFor(exception),
    };

    /// A caught exception knows more than a broad catch does; anything else is refused, which does not retry.
    private static FailureReason ReasonFor(Exception exception) => exception switch
    {
        NeedsReconciliationException => FailureReason.StoreInconsistent,
        FileNotFoundException or DirectoryNotFoundException => FailureReason.InvalidArgument,
        ArgumentException => FailureReason.InvalidArgument,
        KeyNotFoundException => FailureReason.NotFound,
        InvalidDataException => FailureReason.StoreInconsistent,
        _ => FailureReason.Refused,
    };
}
