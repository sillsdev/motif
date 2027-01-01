using Microsoft.Data.Sqlite;
using SIL.Motif.Host;
using System.Diagnostics;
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
using System.Threading;
using SIL.Motif.Commands.Queries;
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
using SIL.Motif.Host.Platform;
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
using SIL.Motif.Worker;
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


    public static CommandOutcome<ProjectSummaryProjection> Open(OpenRequest request) =>
        ProjectOpenCommand.Open(request);

    public static CommandOutcome<DraftCreatedResponse> New(NewDraftRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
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
                    actor.Identity,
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
    public static CommandOutcome<SetGlossAddedResponse> AddSetGloss(AddSetGlossRequest request, Actor actor,
        SIL.Motif.Contract.Model.OperationCitation? citation = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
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

                if (ValidateTarget<ILexSense>(project, draft, request.DraftName, targetId,
                        "sense", LexEntrySensesOperationKinds.Create, LexSenseSensesOperationKinds.Create) is { } targetRefusal)
                    return CommandOutcome<SetGlossAddedResponse>.Refused(targetRefusal);

                var guideRefs = ResolveGuideCitationFor(database, project, draft.Operations, actor);
                var previous = draft.Operations.LastOrDefault(operation =>
                    operation.Kind == LexicalSenseOperationKinds.SetGloss &&
                    operation.Target == targetId.Value &&
                    operation.After.TryGetValue("ws", out var ws) &&
                    ws.ValueKind == JsonValueKind.String && ws.GetString() == request.Ws);
                var stager = IsPendingChanges(repository, draft) ? actor : null;
                var keepsAnothers = false;
                if (stager is { IsAgent: true } && previous is not null &&
                    PendingActorCheck.NotAgentStaged(draft.ComposerProvenance, [previous]) is var (persons, unknown) &&
                    persons.Length + unknown.Length > 0)
                {
                    if (!previous.After.TryGetValue("text", out var pending) || pending.GetString() != request.Text)
                    {
                        if (PendingActorCheck.ReadSetting(project, out var may) is { } invalid)
                            return CommandOutcome<SetGlossAddedResponse>.Refused(invalid);
                        return CommandOutcome<SetGlossAddedResponse>.Refused(new Refusal(RefusalCodes.AgentHumanOnly,
                            FailureReason.Refused, PendingActorCheck.OverwriteMessage(persons, unknown, may),
                            Fact(("draftName", request.DraftName))));
                    }
                    keepsAnothers = true;
                }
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
                (previous ?? authored).CiteGuides(guideRefs);
                if (!keepsAnothers)
                    RecordStagingComposer(draft, ComposerVerbNames.AddSetGlossComposer, operationId.Value, stager);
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
            catch (Exception ex) when (!IsProjectReadFailure(ex))
            {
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
        AddDeleteLexemeFormRequest request, Actor actor, SIL.Motif.Contract.Model.OperationCitation? citation = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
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

                if (ValidateTarget<ILexEntry>(project, draft, request.DraftName, targetId,
                        "lexical entry", LexDbEntriesOperationKinds.Create) is { } targetRefusal)
                    return CommandOutcome<DeleteLexemeFormAddedResponse>.Refused(targetRefusal);

                var guideRefs = ResolveGuideCitationFor(database, project, draft.Operations, actor);
                var operationId = DraftOperationId("delete-lexeme-form", draft, targetId.Value);

                var operation = new DraftOperation
                {
                    OperationId = operationId.Value,
                    Kind = LexEntryLexemeFormOperationKinds.DeleteLexemeForm,
                    Target = targetId.Value,
                    After = new Dictionary<string, JsonElement>(),
                };
                operation.Cite(citation);
                operation.CiteGuides(guideRefs);
                draft.Operations.Add(operation);
                RecordStagingComposer(draft, ComposerVerbNames.AddDeleteLexemeFormComposer, operationId.Value,
                    IsPendingChanges(repository, draft) ? actor : null);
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
            catch (Exception ex) when (!IsProjectReadFailure(ex))
            {
                return CommandOutcome<DeleteLexemeFormAddedResponse>.Refused(
                    DraftInvalidFrom(ex, ("draftName", request.DraftName)));
            }
        });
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
    public static CommandOutcome<PromoteGlossAddedResponse> PromoteGloss(PromoteGlossRequest request, Actor actor,
        SIL.Motif.Contract.Model.OperationCitation? citation = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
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

                if (ValidateTarget<ILexSense>(project, draft, request.DraftName, targetId,
                        "sense", LexEntrySensesOperationKinds.Create, LexSenseSensesOperationKinds.Create) is { } targetRefusal)
                    return CommandOutcome<PromoteGlossAddedResponse>.Refused(targetRefusal);

                var guideRefs = ResolveGuideCitationFor(database, project, draft.Operations, actor);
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
                operation.CiteGuides(guideRefs);
                draft.Operations.Add(operation);
                RecordStagingComposer(draft, ComposerVerbNames.PromoteGlossComposer, operationId.Value,
                    IsPendingChanges(repository, draft) ? actor : null);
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
            catch (Exception ex) when (!IsProjectReadFailure(ex))
            {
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

    /// <summary>Finalizes the Draft, then tracks the Proposal in the project's issues as <paramref name="actor"/>.</summary>
    public static CommandOutcome<ProposalFinalizedResponse> Finalize(FinalizeRequest request, Actor actor) =>
        Finalize(request, actor, ProposalTexts.Check);

    /// <summary>Finalizes with <paramref name="check"/> as the Rationale check, which a test may interleave a write with.</summary>
    internal static CommandOutcome<ProposalFinalizedResponse> Finalize(FinalizeRequest request, Actor actor,
        ProposalTexts.TextCheck check)
    {
        ArgumentNullException.ThrowIfNull(actor);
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
                // Rechecked as the Baseline may have moved; a Draft declined or withdrawn reaches no reviewer.
                var reachesReviewer = request.ThenMove?.To is not (ManifestStatus.Rejected or ManifestStatus.Withdrawn);
                var judged = JudgeDraft(database, project, repository, request.DraftName, draftRecord, reachesReviewer, check,
                    // An older text with a raw < is stored in its normalised form; only that escape is rewritten here.
                    (proposalId, stored, normalized) => repository.NormalizeRationaleText(CanonicalId.Parse(proposalId), stored,
                        normalized, new RationaleWriteExpectation(draftRecord.Status, draftRecord.DraftName)));
                if (judged.Refusal is not null) return CommandOutcome<ProposalFinalizedResponse>.Refused(judged.Refusal);
                var (draft, envelope, proposalJson, storedRationale, black) =
                    (judged.Draft!, judged.Envelope!, judged.ProposalJson!, judged.Rationale, judged.Black);
                var thenMove = request.ThenMove is { Comment: { } comment } move
                    ? move with { Comment = ProposalTexts.Check(database, project, comment).Text }
                    : request.ThenMove;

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

                // The Proposal is committed by now, so a failure to track it must not read as a refused finalize.
                (string? ItemId, bool Filed, string? Problem) tracked = black is null
                    ? default : TrackInIssues(database, draftRecord, draft, black, request.FwDataPath,
                        request.ProductVersion, actor);
                return CommandOutcome<ProposalFinalizedResponse>.Success(new ProposalFinalizedResponse(
                    request.DraftName, draft.ProposalId, intentDigest, envelope.Operations.Count,
                    finalization == DraftFinalizationResult.Amended, tracked.ItemId, tracked.Filed, tracked.Problem,
                    FinalizeWarnings(database, project, envelope)));
            }
            catch (Exception ex) when (SqliteConnections.IsBusy(ex))
            {
                return CommandOutcome<ProposalFinalizedResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
            }
            catch (Exception ex) when (ex is not (ProjectWritingSystemsUnavailableException or ProjectSavingException))
            {
                return CommandOutcome<ProposalFinalizedResponse>.Refused(
                    DraftInvalid(ex.Message, ("draftName", request.DraftName)));
            }
        });
    }

    private static IReadOnlyList<string>? FinalizeWarnings(MotifDatabase database, ProjectLocator project,
        SIL.Motif.Contract.Model.Proposal envelope)
    {
        var warnings = new List<string>();
        if (SIL.Motif.Runner.Operations.UnattributedImportWarnings.Read(envelope.Operations) is { } untagged)
            warnings.Add(untagged);
        // The Proposal is committed by now, so an unreadable configuration or list must not read as a refusal.
        try { warnings.AddRange(DeclaredNegativeWords.NewHeadwordWarnings(database, project, envelope)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add($"New headwords were not looked up in the negative word sets: {exception.Message}");
        }
        return warnings.Count > 0 ? warnings : null;
    }

    /// <summary>What finalizing a Draft finds: the refusal, or the content it would commit.</summary>
    internal sealed record DraftJudgment(Refusal? Refusal, DraftDocument? Draft = null,
        SIL.Motif.Contract.Model.Proposal? Envelope = null, string? ProposalJson = null, string? Rationale = null,
        BlackRecordView? Black = null);

    /// <summary>
    /// Every check finalizing a Draft makes. It writes only through <paramref name="normalize"/>, so a caller that passes
    /// none changes nothing.
    /// </summary>
    internal static DraftJudgment JudgeDraft(MotifDatabase database, ProjectLocator project, ProposalRepository repository,
        string draftName, ProposalRecord draftRecord, bool reachesReviewer, ProposalTexts.TextCheck check,
        Func<string, string, string, bool>? normalize = null)
    {
        var draft = DeserializeDraft(draftRecord.ProposalJson!);

        if (string.IsNullOrWhiteSpace(draft.Label))
        {
            return new(DraftInvalid(
                $"Draft '{draftName}' cannot be finalized without a short description (label). " +
                $"Set it with 'label --draft {draftName} <text>', then finalize again.",
                ("draftName", draftName)));
        }

        if (string.IsNullOrWhiteSpace(draftRecord.Rationale))
        {
            return new(new Refusal(
                "proposal.rationale-empty", FailureReason.InvalidArgument,
                $"Draft '{draftName}' cannot be finalized without a Rationale. Write what the " +
                $"Proposal changes and why with 'proposal rationale {draft.ProposalId} --text <markdown>', " +
                "then finalize again.",
                Fact(("draftName", draftName), ("proposalId", draft.ProposalId))));
        }

        var storedRationale = draftRecord.Rationale;
        if (reachesReviewer)
        {
            var rationale = check(database, project, draftRecord.Rationale);
            if (rationale.ProjectUnavailable)
                return new(ProposalTexts.RationaleUnchecked(
                    $"Draft '{draftName}' cannot be finalized yet: its Rationale links to the project, " +
                    "but the project's Baseline could not be read to check it. Try again, or capture a Baseline first.",
                    ("draftName", draftName), ("proposalId", draft.ProposalId)));
            if (!rationale.IsClean)
                return new(ProposalTexts.RationaleFindings(
                    $"Draft '{draftName}' cannot be finalized while its Rationale has something a reader " +
                    $"would see as wrong. Fix these with 'proposal rationale {draft.ProposalId} --text <markdown>', " +
                    "then finalize again:", rationale.Findings,
                    ("draftName", draftName), ("proposalId", draft.ProposalId)));
            var normalized = ProposalTextChecker.Normalize(storedRationale!);
            if (normalize is not null && !string.Equals(normalized, storedRationale, StringComparison.Ordinal))
            {
                if (!normalize(draft.ProposalId, storedRationale!, normalized))
                    return new(ProposalTexts.RationaleStale(
                        $"Draft '{draftName}' was not finalized: its Rationale changed after it was checked. " +
                        "Finalize again.", ("draftName", draftName), ("proposalId", draft.ProposalId)));
                storedRationale = normalized;
            }
        }

        if (draft.Operations.Count == 0)
        {
            return new(DraftInvalid(
                $"Draft '{draftName}' has no operations; add at least one (e.g. " +
                "'add-set-gloss') before finalize.",
                ("draftName", draftName)));
        }

        // Pending changes, declined and withdrawn Drafts reach no reviewer.
        var needsBlack = reachesReviewer && !draftRecord.IsPendingChanges;
        BlackRecordView? black = null;
        if (needsBlack && BlackRefusal(database, project, repository, draftRecord, draft, out black) is { } blackRefusal)
            return new(blackRefusal);

        var proposalJson = BuildProposalJson(draft);
        // Parsing canonicalizes language tags, and finalize opens no project that would have started SLDR.
        SIL.Motif.Host.LcmUtils.FwDataProjectLoader.Init();

        SIL.Motif.Contract.Model.Proposal envelope;
        try
        {
            envelope = ProposalJsonParser.Parse(proposalJson);
        }
        catch (ContractParseException ex)
        {
            return new(new Refusal(
                "proposal.inconsistent", FailureReason.Refused,
                $"Draft '{draftName}' failed Proposal validation: {ex.Message}",
                Fact(("draftName", draftName))));
        }

        SIL.Motif.Runner.Operations.ProposalOperationSlotValidator.Validate(envelope);

        if (reachesReviewer && SourcePathRefusal(project, envelope, draftName) is { } pathRefusal)
            return new(pathRefusal);
        return new(null, draft, envelope, proposalJson, storedRationale, black);
    }

    private static Refusal DraftRevisionConflict(string draftName) => new(
        "draft.revision-conflict", FailureReason.Refused,
        "The Draft changed after it was checked. Reload it before finalizing.",
        Fact(("draftName", draftName)));

    /// <summary>
    /// Discards a Draft. A never-finalized Draft (from <see cref="New"/>) has
    /// its row deleted outright, after its Trial jobs and the evidence they recorded are removed in the same
    /// transaction. It is kept, with a named refusal and nothing changed, while a Trial runs or when a result
    /// is still pinned, retained or cited. A Draft <see cref="Reopen"/> produced is reverted instead: only
    /// <c>DraftName</c>/<c>DraftJson</c> are cleared, in one transaction, leaving the Proposal it was
    /// reopened from exactly at its prior committed revision
    /// (<see cref="ProposalRepository.DiscardDraft(string, string?)"/>).
    /// </summary>
    public static CommandOutcome<DraftDiscardedResponse> DiscardDraft(DiscardDraftRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return DiscardDraft(request, emptyDraftId: null, actor);
    }

    /// <summary>
    /// Discards a Draft the caller names, as the CLI offers it. The pending-changes Draft is the person's own and is
    /// refused here; the window discards it through <see cref="DiscardDraft(DiscardDraftRequest, Actor)"/>.
    /// </summary>
    public static CommandOutcome<DraftDiscardedResponse> DiscardNamedDraft(DiscardDraftRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return request.DraftName == PendingChanges.DraftName
            ? CommandOutcome<DraftDiscardedResponse>.Refused(new Refusal(RefusalCodes.DraftDiscardPendingChanges,
                FailureReason.Refused,
                "The pending-changes Draft holds a person's unapplied changes. Apply or discard it in the window.",
                Fact(("draftName", request.DraftName))))
            : DiscardDraft(request, actor);
    }

    private static CommandOutcome<DraftDiscardedResponse> DiscardDraft(DiscardDraftRequest request, CanonicalId? emptyDraftId, Actor actor)
    {
        using var tokens = ProgressEventFacts.WithTokens(request.InputTokens, request.OutputTokens);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var repository = new ProposalRepository(database) { ProgressFailed = ProgressFailure(project) };
                var draft = repository.GetDraft(request.DraftName);
                if (RefusalIfNotYours(repository, draft.ProposalId, request.DraftName, actor) is { } notYours)
                    return CommandOutcome<DraftDiscardedResponse>.Refused(notYours);
                if (request.ExpectedRevision is not null &&
                    DraftRevision.Compute(draft.ProposalJson) != request.ExpectedRevision)
                    return CommandOutcome<DraftDiscardedResponse>.Refused(DraftRevisionConflict(request.DraftName));
                var removedTrials = new List<string>();
                // Read before the discard removes the Trial jobs; the internal removal of an empty Draft is no event.
                var progress = emptyDraftId is not null ? null : ProgressEventFacts.ForClosing(database, project,
                    draft.ProposalId, ProgressOutcome.Discarded, DraftOperationCount(draft.ProposalJson),
                    ProgressEventFacts.RevisionOf(() => draft));
                var wasReopened = repository.DiscardDraft(request.DraftName, draft.ProposalJson,
                    DraftDiscardTrials.Remover(database, project, removedTrials), emptyDraftId, progress);
                if (!wasReopened) Review.ReviewMarks.ClearAll(database, draft.ProposalId.Value);
                TrialScratchRetention.DeleteJobs(removedTrials, ProjectWorkspaceKey.Compute(project));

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

    public static CommandOutcome<ReopenedResponse> Reopen(ReopenRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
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
                if (actor.IsAgent && AgentApprovalRefusal(envelope.Operations) is { } copiedApproval)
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
                    return CommandOutcome<ReopenedResponse>.Refused(ProjectLeaseRefusal.Busy(request.FwDataPath));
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
    public static CommandOutcome<ProposalStatusChangedResponse> Defer(DeferRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Deferred,
            DeferrableFrom, null,
            (repository, id, _) => repository.Transition(id, DeferrableFrom, ManifestStatus.Deferred), actor, ownOnly: true);
    }

    /// <summary>The system Comment an undefer leaves, so the Proposal's conversation shows it came back.</summary>
    public const string UndeferNote = "Brought back to Waiting.";

    /// <summary>
    /// Moves a Deferred Proposal back to <c>proposed</c>, the open state it was deferred from, and records a system
    /// Comment saying so. Any evidence released at the Deferral is not restored; a new Trial measures again.
    /// </summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Undefer(UndeferRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Proposed,
            UndeferrableFrom, null,
            (repository, id, _) => repository.TransitionWithSystemNote(id, UndeferrableFrom, ManifestStatus.Proposed, UndeferNote),
            actor, ownOnly: true);
    }

    /// <summary>Moves a Proposal to <c>rejected</c>: not wanted, as opposed to wanted later.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Reject(RejectRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Rejected,
            RejectableFrom, null,
            (repository, id, _) => repository.Transition(id, RejectableFrom, ManifestStatus.Rejected), actor);
    }

    /// <summary>Declines a Proposal and saves the person's reason as one store transaction.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> RejectWithComment(RejectRequest request, string reason, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return TransitionStatus(request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Rejected,
            RejectableFrom, null,
            (repository, id, tidy) => repository.TransitionWithComment(id, RejectableFrom, ManifestStatus.Rejected, tidy(reason)), actor);
    }

    /// <summary>Moves an open Proposal to <c>withdrawn</c>: its author took it back; it can be reopened as a Draft.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Withdraw(RejectRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return TransitionStatus(
            request.FwDataPath, request.ProductVersion, request.ProposalId, ManifestStatus.Withdrawn,
            WithdrawableFrom, null,
            (repository, id, _) => repository.Transition(id, WithdrawableFrom, ManifestStatus.Withdrawn), actor, ownOnly: true);
    }

    /// <summary>Marks a Proposal <c>superseded</c> by another, naming which one replaced it.</summary>
    public static CommandOutcome<ProposalStatusChangedResponse> Supersede(SupersedeRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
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
            }, actor, ownOnly: true);
    }

    // Null when the content cannot be read; the event then says so.
    private static int? DraftOperationCount(string? draftJson)
    {
        try { return draftJson is null ? null : DeserializeDraft(draftJson).Operations.Count; }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException)) { return null; }
    }

    private static int? FinalizedOperationCount(ProposalRepository repository, CanonicalId id)
    {
        try { return repository.GetFinalized(id).Envelope.Operations.Count; }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException)) { return null; }
    }

    /// <summary>Moves a Proposal to a new status, refusing if its current status is not an allowed origin.</summary>
    private static CommandOutcome<ProposalStatusChangedResponse> TransitionStatus(
        string fwDataPath, string productVersion, string proposalId, string newStatus, string[] allowedFrom,
        string? relatedProposalId, Func<ProposalRepository, CanonicalId, Func<string, string>, StatusTransitionOutcome> persist,
        Actor actor, bool ownOnly = false)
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

                if (ownOnly && RefusalIfNotYours(repository, canonicalId, id, actor) is { } notYours)
                    return CommandOutcome<ProposalStatusChangedResponse>.Refused(notYours);
                if (Array.IndexOf(allowedFrom, record.Status) < 0) return InvalidStatus(record.Status);

                var closed = newStatus is ManifestStatus.Withdrawn or ManifestStatus.Rejected or ManifestStatus.Superseded
                    ? newStatus : null;
                var progress = closed is null ? null : ProgressEventFacts.ForClosing(database, project, canonicalId,
                    closed, FinalizedOperationCount(repository, canonicalId),
                    ProgressEventFacts.RevisionOf(() => repository.Get(canonicalId)));

                // The write re-checks status in its own transaction; an Apply may commit after the read.
                var outcome = persist(repository, canonicalId, text => ProposalTexts.Check(database, project, text).Text);
                if (!outcome.Moved) return InvalidStatus(outcome.Status);
                if (progress is not null)
                    ProgressEventStore.TryAppend(database.OpenConnection, progress, DateTimeOffset.UtcNow,
                        ProgressFailure(project));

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

    /// <summary>Records the composer of a directly staged operation, and who staged a pending one.</summary>
    private static void RecordStagingComposer(DraftDocument draft, string composer, string operationId, Actor? stager)
    {
        draft.ComposerProvenance.RemoveAll(entry => ProvenanceOperationIds(entry) is { } ids && ids.Contains(operationId));
        draft.ComposerProvenance.Add(JsonSerializer.SerializeToElement(new
        {
            composer, operationIds = new[] { operationId }, stagedBy = stager?.Identity, stagedByAgent = stager?.IsAgent,
        }, ComposerProvenanceOptions));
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
    /// <param name="request">The Draft and the operation ids to remove.</param>
    /// <param name="actor">Who is removing: an agent takes only operations an agent staged out of the pending changes.</param>
    public static CommandOutcome<OperationsRemovedResponse> RemoveOperations(RemoveOperationsRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
        {
            try
            {
                var repository = new ProposalRepository(database);
                if (!TryLoadDraft(repository, request.DraftName, out var draft, out var loadedJson))
                    return CommandOutcome<OperationsRemovedResponse>.Refused(DraftNotFound(request.DraftName));

                var removal = RemoveFromDraft(draft, request.DraftName, request.OperationIds, request.Force, actor.IsAgent,
                    IsPendingChanges(repository, draft), project, out var requestedIds, out var consequences,
                    out var unknownAuthor);
                if (removal is not null) return CommandOutcome<OperationsRemovedResponse>.Refused(removal);
                if (SaveAfterRemoval(database, repository, request.DraftName, loadedJson, draft, unknownAuthor) is { } unsaved)
                    return CommandOutcome<OperationsRemovedResponse>.Refused(unsaved);

                return CommandOutcome<OperationsRemovedResponse>.Success(new OperationsRemovedResponse(
                    request.DraftName,
                    requestedIds,
                    consequences.Select(e => new RemovedDependent(e.DependentOperationId, e.DependentKind)).ToList(),
                    draft.Operations.Count)
                {
                    RemovedUnknownAuthorOperationIds = unknownAuthor,
                });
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
        bool force, bool isAgent, bool pendingChanges, ProjectLocator project, out List<string> requestedIds,
        out IReadOnlyList<DeclaredDependencyEdge> consequences, out string[]? unknownAuthor)
    {
        unknownAuthor = null;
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
            sb.AppendLine(isAgent
                ? "If you staged every one of them, name them in the same call; if not, ask the person."
                : "Re-run with --force to remove the requested operation(s) together with every " +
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

        if (isAgent && pendingChanges)
        {
            var (persons, unknown) = PendingActorCheck.NotAgentStaged(
                draft.ComposerProvenance, draft.Operations.Where(o => toRemove.Contains(o.OperationId)));
            var mayRemoveUnknown = false;
            if (unknown.Length > 0 && PendingActorCheck.ReadSetting(project, out mayRemoveUnknown) is { } invalid)
                return invalid;
            if (persons.Length > 0 || (unknown.Length > 0 && !mayRemoveUnknown))
                return new Refusal(
                    RefusalCodes.AgentHumanOnly, FailureReason.Refused,
                    PendingActorCheck.RemovalMessage("operations", persons, unknown, mayRemoveUnknown),
                    Fact(("draftName", draftName),
                        (RefusalFactNames.UnknownAuthorSetting, unknown.Length > 0 && !mayRemoveUnknown
                            ? RefusalFactNames.MayRemoveUnknownAuthorSetting : null)));
            if (unknown.Length > 0) unknownAuthor = unknown;
        }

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

    // The pending changes are the one Draft a person and an agent both stage into, whatever it is named now.
    private static bool IsPendingChanges(ProposalRepository repository, DraftDocument draft) =>
        repository.FindPendingChangesDraft() is { } pending && pending.ProposalId.Value == draft.ProposalId;

    // The note of a used grant comes first: with no record of it, nothing is removed.
    private static Refusal? SaveAfterRemoval(MotifDatabase database, ProposalRepository repository, string draftName,
        string loadedJson, DraftDocument draft, string[]? unknownAuthor)
    {
        if (unknownAuthor is null)
            return TrySaveLoadedDraft(database, repository, draftName, loadedJson, draft)
                ? null : DraftRevisionConflict(draftName);
        return PendingChanges.SaveWithGrantNote(database, CanonicalId.Parse(draft.ProposalId),
            PendingActorCheck.GrantNote("operation", unknownAuthor),
            () => TrySaveLoadedDraft(database, repository, draftName, loadedJson, draft),
            DraftRevisionConflict(draftName), ("draftName", draftName));
    }

    private static bool StagedByAgent(
        IReadOnlyList<JsonElement> provenance, SIL.Motif.Contract.Model.OperationEnvelope operation) =>
        PendingActorCheck.NotAgentStaged(provenance, [new DraftOperation
        {
            OperationId = operation.OperationId.Value, Kind = operation.Kind, EntityId = operation.EntityId?.Value,
            Extensions = operation.Extensions, After = new Dictionary<string, JsonElement>(),
        }]) is ([], []);

    private static bool IsAgentStaged(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("stagedByAgent", out var flag) &&
        flag.ValueKind == JsonValueKind.True;

    private static string[]? ProvenanceOperationIds(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("operationIds", out var ids) &&
        ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Where(id => id.ValueKind == JsonValueKind.String).Select(id => id.GetString()!).ToArray()
            : null;

    private static string DescribeOperationIds(IReadOnlyList<string> ids) =>
        ids.Count == 1 ? $"operation '{ids[0]}'" : $"operations {string.Join(", ", ids.Select(i => $"'{i}'"))}";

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

    public static CommandOutcome<ProposalDetailProjection> Show(ShowProposalRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        return ShowSelectRefusal(request) is { } selectRefusal ? CommandOutcome<ProposalDetailProjection>.Refused(selectRefusal) :
        ProjectStoreCommand.ReadExisting(request.FwDataPath,
            CommandOutcome<ProposalDetailProjection>.Refused(ProposalLoadRefusal(new KeyNotFoundException($"Proposal '{request.ProposalId}' was not found."))),
            (database, project) =>
        {
            SIL.Motif.Contract.Model.Proposal? content = null;
            var result = BuildProposalDetail(new ProposalRepository(database), request.ProposalId, database,
                request.WithCurrent || request.Select is not null ? seen => content = seen : null);
            if (!result.Succeeded) return result;
            var detail = result.Value!;
            if (request.Select is not null && content is not null) return ShowIntents(request, detail, content, actor);
            var meta = ProposalMetaCommands.ProposalMetaReader(database)(detail.ProposalId);
            detail = detail with
            {
                Labels = meta.Labels.Count == 0 ? null : meta.Labels,
                Links = meta.Links.Count == 0 ? null : meta.Links,
            };
            if (string.Equals(detail.Status, ProposalLifecycle.ToWire(ProposalStatus.Applied), StringComparison.Ordinal))
                detail = detail with { AppliedRecord = ProposalAppliedRecord.Read(database, detail.ProposalId) };
            detail = detail with
            {
                Comments = detail.Comments?.Select(comment => comment with
                {
                    Findings = ProposalTexts.Check(database, project, comment.Markdown).Findings,
                }).ToArray(),
            };
            if (detail.Operations.Count > 0)
                detail = detail with
                {
                    GuideSections = ProposalGuideSections.Read(database, project, detail.ProposalId,
                        includeAll: request.OutPath is not null && request.Records is null),
                    Reaffirmations = ProposalGuideSections.Reaffirmations(database, detail.ProposalId),
                };
            // A record grouping lists files, not operations, so no operation row is left to carry entries.
            if (request.Records is { } grouping) return GroupByRecord(detail, grouping);
            var attached = ProposalCurrentValues.Attach(database, project, detail, request.WithCurrent ? content : null);
            return request.OutPath is null ? CommandOutcome<ProposalDetailProjection>.Success(attached) : ShowWhole(request, attached, actor);
        });
    }

    // The whole detail, extensions included, goes to the file; the reply is the header and the receipt.
    private static CommandOutcome<ProposalDetailProjection> ShowWhole(ShowProposalRequest request, ProposalDetailProjection detail, Actor actor)
    {
        var written = OutFileGuard.WriteJson(request.OutPath!, request.Force, detail.WithTotal(), detail.Operations.Count, request.FwDataPath, actor);
        if (written.Refusal is not null) return CommandOutcome<ProposalDetailProjection>.Refused(written.Refusal);
        var guideSections = detail.GuideSections is { Sections.Count: > GuideSectionsAffected.Shown } full
            ? full with
            {
                Sections = [.. full.Sections.Take(GuideSectionsAffected.Shown)],
                Next = $"motif query guide --project <fwdata> --at {detail.ProposalId} --affected",
            }
            : detail.GuideSections;
        return CommandOutcome<ProposalDetailProjection>.Success(detail with
        {
            Rationale = null, Comments = null, Operations = [], ExtensionsJson = null, AppliedRecord = null,
            CommentsChanged = false, OperationTotal = detail.Operations.Count, Out = written.Receipt,
            GuideSections = guideSections,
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
        // Running out of memory says nothing about the stored Proposal, so it goes to the host's own refusal.
        catch (Exception ex) when (ex is not (ProjectWritingSystemsUnavailableException or OutOfMemoryException))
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
        using var timed = ProgressEventFacts.TimeApply();
        if (ApplyAttributionCheck.Refusal(request.Actor, request.Attribution, request.Force) is { } refusal)
            return CommandOutcome<ApplyProjection>.Refused(refusal);
        // A missing project stops here, so no Apply runs without its lease.
        if (ProjectStoreCommand.LocateProject(request.FwDataPath) is { Succeeded: false } missing)
            return CommandOutcome<ApplyProjection>.Refused(missing.Refusal!);
        CommandOutcome<ApplyProjection> outcome;
        using (var lease = ProjectApplyLease.TryAcquire(request.FwDataPath))
        {
            if (lease is null) return CommandOutcome<ApplyProjection>.Refused(ProjectLeaseRefusal.Busy(request.FwDataPath));
            outcome = ApplyWithinLease(request, lease);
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

    internal sealed record PreflightedEnvelope(string IntentDigest, SIL.Motif.Contract.Baselines.BaselineToken? BaselineToken);

    internal sealed class OpenedApplyProject(
        LcmCache cache,
        FwDataProjectLoader loader,
        string? recordedSource,
        ProgressSourceIdentity? originalIdentity,
        ProgressSidecarIdentity? loadedSidecars,
        SIL.Motif.Contract.Baselines.BaselineToken? currentBaseline) : IDisposable
    {
        private LcmCache? _cache = cache;

        public LcmCache Cache => _cache ?? throw new ObjectDisposedException(nameof(OpenedApplyProject));
        public FwDataProjectLoader Loader { get; } = loader;
        public string? RecordedSource { get; } = recordedSource;
        public ProgressSourceIdentity? OriginalIdentity { get; } = originalIdentity;
        public ProgressSidecarIdentity? LoadedSidecars { get; } = loadedSidecars;
        public SIL.Motif.Contract.Baselines.BaselineToken? CurrentBaseline { get; } = currentBaseline;
        public PreflightedEnvelope? Preflighted { get; set; }

        public LcmCache TakeCache()
        {
            var taken = Cache;
            _cache = null;
            return taken;
        }

        public void Dispose()
        {
            var cache = _cache;
            _cache = null;
            cache?.Dispose();
        }
    }

    internal static CommandOutcome<OpenedApplyProject> OpenApplyCache(
        MotifDatabase database, ProjectLocator project, ProjectApplyLease? lease)
    {
        var loader = ApplyLoaderFactory();
        if (IsTestTarget(TestPoints.FailLiveApplyWritingSystemFor, project.FullFwDataPath))
            throw ProjectWritingSystemsUnavailableException.MissingStore(project.FullFwDataPath);
        var recordedSource = ProgressRepository.ReadSourceIdentity(database);
        var originalIdentity = ProgressSourceIdentity.Parse(recordedSource);
        var loadedSidecars = ProgressSourceIdentity.CaptureSidecars(project.FullFwDataPath);
        var published = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
        LcmCache cache;
        try
        {
            cache = LoadedProjectDigest.Load(project.FullFwDataPath, published, () => lease is null
                ? loader.LoadCache(project.FullFwDataPath) : loader.LoadCacheForWrite(project.FullFwDataPath, lease));
        }
        catch (ProjectModelOlderException exception)
        {
            return CommandOutcome<OpenedApplyProject>.Refused(ProjectLeaseRefusal.OlderModel(project.FullFwDataPath, exception));
        }
        return CommandOutcome<OpenedApplyProject>.Success(new OpenedApplyProject(
            cache, loader, recordedSource, originalIdentity, loadedSidecars, published?.Token));
    }

    internal static CommandOutcome<ApplyProjection> ApplyWithinLease(ApplyRequest request, ProjectApplyLease? lease,
        CancellationToken cancellationToken = default, bool gatesPerson = true, OpenedApplyProject? opened = null)
    {
        using var fileDigestMemo = FileDigestMemo.Current is null ? FileDigestMemo.Start() : null;
        return ProjectStoreCommand.Run(request.FwDataPath, request.ProductVersion, (database, project) =>
            BuildApplyProjection(database, project, request.ProposalId, request.Actor, lease, request.Force, request.Attribution,
                request.NoBackground, cancellationToken, gatesPerson, opened));
    }

    /// <summary>Lets a test give the calling flow its own loader to control the save; other flows are unaffected.</summary>
    internal static AsyncLocal<Func<FwDataProjectLoader>?> ApplyLoaderOverride { get; } = new();
    internal static AsyncLocal<Action?> BeforeProgressPublication { get; } = new();

    private static ProposalRepository CommandRepository(MotifDatabase database, ProjectLocator project) =>
        new(database)
        {
            CleanupFailed = exception => ProjectDiagnosticLog.Append(project.FullFwDataPath,
                "A Receipt was recorded, but tidying after it failed.", exception),
            ProgressFailed = ProgressFailure(project),
        };

    private static Action<Exception> ProgressFailure(ProjectLocator project) => exception =>
        ProjectDiagnosticLog.Append(project.FullFwDataPath,
            "The change was made, but its progress event could not be written.", exception);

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
            var recovered = RecordAlreadyAppliedFromLog(database, repository, project, id, envelope, markerCache);
            if (recovered is null)
            {
                return CommandOutcome<ApplyProjection>.Refused(ReconciliationNeededRefusal(project, id));
            }
            return WithWarning(recovered, ClearMarkerIfNothingOutstanding(database, repository, project, markerCache));
        }
        finally { markerCache.Dispose(); }
    }

    private static CommandOutcome<ApplyProjection> WithWarning(CommandOutcome<ApplyProjection> outcome, string? warning) =>
        warning is null ? outcome
            : CommandOutcome<ApplyProjection>.Success(outcome.Value! with { ResultNote = outcome.Value.ResultNote + " " + warning });

    // Clears the marker once everything it names is recorded; a failure here is a warning.
    private static string? ClearMarkerIfNothingOutstanding(MotifDatabase database,
        ProposalRepository repository, ProjectLocator project,
        LcmCache cache)
    {
        var path = project.FullFwDataPath;
        try
        {
            if (!ProjectReconciliationMarker.Exists(path)) return null;
            if (!ProjectReconciliationMarker.ClearableByCommand(path, out var named)) return null;
            var (_, unresolved) = RecordRemainingUnrecorded(database, repository, project, cache);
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

    private static (int Recorded, int Unresolved) RecordRemainingUnrecorded(MotifDatabase database,
        ProposalRepository repository,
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
                if (RecordAlreadyAppliedFromLog(database, repository, project, listed.ProposalId.Value, envelope, cache) is not null)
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

    private const int ForcedReasonsKept = 10;
    private const int ForcedReasonLimit = 1000;

    // What --force went past, for the Receipt; read before the project changes, or the Trial would read as stale.
    private static AppliedForce ForcedPast(MotifDatabase database, ProjectLocator project, CanonicalId proposal,
        SIL.Motif.Contract.Model.Proposal envelope, ApplyAuthorizationDecision authorization,
        AutonomousTrialGate.GateStop? gateStop, LcmCache? live = null)
    {
        var refusals = new List<Refusal?>();
        try
        {
            if (!AutonomousTrialGate.ExemptOperations(project, envelope.Operations, live))
                refusals.Add(PendingChangesWorkflow.CheckTrial(database, project, proposal, parserPath: null));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning("The Trial of '{0}' could not be read: {1}", proposal.Value, exception.Message);
        }
        refusals.Add(authorization.BuildRefusal);
        var readiness = authorization.Readiness;
        // One entry per hold, without the refusal's wording about an Apply that did not happen.
        var held = gateStop is null ? []
            : gateStop.Holds.Count == 0 ? [(gateStop.Code, Reason: gateStop.Reason)]
            : gateStop.Holds.Select(hold => (gateStop.Code,
                Reason: AutonomousTrialGate.Describe(hold, ForcedReasonLimit))).ToArray();
        var reasons = refusals.OfType<Refusal>().DistinctBy(refusal => refusal.Code)
            .Select(refusal => (refusal.Code, Reason: refusal.Message))
            .Concat(held)
            .Concat(readiness.Reasons.Select(reason => (
                Code: reason == readiness.DroppedGrammarReason ? RefusalCodes.ApplyDroppedGrammar
                    : readiness.IsRegression ? RefusalCodes.ApplyRegression : RefusalCodes.ApplyNotReady,
                Reason: reason)))
            .ToList();
        if (reasons.Count > ForcedReasonsKept)
        {
            var left = reasons.Count - (ForcedReasonsKept - 1);
            var code = reasons[ForcedReasonsKept - 1].Code;
            reasons.RemoveRange(ForcedReasonsKept - 1, left);
            reasons.Add((code, left + " more reason(s) this Receipt does not keep"));
        }
        return new AppliedForce(reasons
            .Select(item => new OverriddenReason(item.Code, RefusalText.Bound(item.Reason, ForcedReasonLimit))).ToArray());
    }

    /// <summary>The gating Trial's result, which Apply records before it releases the jobs.</summary>
    private static SIL.Motif.Model.Receipts.AppliedTrial? TrialAtApply(MotifDatabase database, ProjectLocator project,
        CanonicalId proposal, (string JobId, string Gate)? checkedTrial)
    {
        // A Trial that cannot be read must not stop an Apply that was already admitted.
        try
        {
            if (Trials.GateStandingFor(database, project, proposal, checkedTrial?.JobId) is not { } trial) return null;
            var standing = TrialStanding.Of(trial);
            var gate = checkedTrial?.Gate;
            if (gate is null)
            {
                try
                {
                    var read = new SIL.Motif.Commands.Review.TrialReviewCommands(database).Read(new SIL.Motif.Contract.Review.ReviewReadRequest(
                        ProjectWorkspaceKey.Compute(project), proposal.Value, JobId: trial.JobId));
                    if (read.Value is SIL.Motif.Contract.Review.AvailableTrialResult { Gate: { } judged }) gate = SIL.Motif.Contract.Review.TrialGateStateNames.Name(judged.State);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    System.Diagnostics.Trace.TraceWarning("The gate of Trial '{0}' could not be read: {1}", trial.JobId, exception.Message);
                }
            }
            return new SIL.Motif.Model.Receipts.AppliedTrial(trial.JobId, standing.Kind, standing.Reason, gate, trial.CompletedUtc);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning("The Trial of Proposal '{0}' could not be read: {1}", proposal.Value, exception.Message);
            return null;
        }
    }

    /// <summary>Records the first Trial's creation time in the Receipt; Apply releases the jobs.</summary>
    private static SIL.Motif.Model.Receipts.Receipt WithFirstTrial(MotifDatabase database, ProjectLocator project,
        CanonicalId proposal, SIL.Motif.Model.Receipts.Receipt receipt)
    {
        if (receipt.FirstTrialUtc is not null) return receipt;
        try
        {
            var first = Trials.JobsFor(database, project, proposal).Select(job => job.CreatedUtc)
                .OrderBy(created => DateTimeOffset.Parse(created, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind)).FirstOrDefault();
            return first is null ? receipt : receipt with { FirstTrialUtc = first };
        }
        catch (Exception exception) when (exception is FormatException or Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            return receipt;
        }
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
    private static CommandOutcome<ApplyProjection>? RecordAlreadyAppliedFromLog(MotifDatabase database,
        ProposalRepository repository,
        ProjectLocator project, string id, SIL.Motif.Contract.Model.Proposal envelope, LcmCache cache)
    {
        if (ProposalApplier.FindAlreadyApplied(cache, envelope) is not { } found) return null;
        // The Apply that saved the project recorded nothing, so whether it was forced is not known.
        var receipt = found with { Forced = new AppliedForce([]) { NotRecorded = true } };
        var progress = ProgressEventFacts.ForApply(database, project, CanonicalId.Parse(id), envelope.Operations.Count,
            before: null, after: null, gateJobId: null,
            IntentDigest.Compute(envelope), recovered: true);
        try { repository.RecordAppliedReceipt(WithFirstTrial(database, project, CanonicalId.Parse(id), receipt), progress); }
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
            return CommandOutcome<UnrecordedAppliesResult>.Refused(ProjectLeaseRefusal.Busy(fwDataPath));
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
                    (recorded, unresolved) = RecordRemainingUnrecorded(database, repository, project, cache);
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
        IReadOnlyList<AssessmentRecord> headers, string intentDigest) =>
        headers.Where(header => string.Equals(header.ProposalIntentDigest, intentDigest, StringComparison.Ordinal) &&
                string.Equals(header.Kind, RegressionChecker.RequiredKind, StringComparison.Ordinal))
            .Select(header => header.AssessmentId).Reverse().ToArray();

    /// <summary>One Correctness Assessment and the writing system its Trial measured it in.</summary>
    internal sealed record CandidateRecord(string Id, string? WritingSystem = null);

    /// <summary>The Correctness Assessments that are judged together: those of one Trial.</summary>
    /// <param name="Records">Newest first.</param>
    /// <param name="SeveralWritingSystems">Whether each record speaks for one writing system only.</param>
    /// <param name="RecordMissing">Whether an Assessment the Trial recorded is no longer stored.</param>
    internal sealed record CandidateTrial(IReadOnlyList<CandidateRecord> Records,
        bool SeveralWritingSystems = false, bool RecordMissing = false);

    /// <summary>
    /// Groups a revision's Correctness Assessments by the Trial that recorded them, in the order of each Trial's newest
    /// one. An Assessment no stored Trial names stands alone.
    /// </summary>
    internal static IReadOnlyList<CandidateTrial> GroupByTrial(IReadOnlyList<string> idsNewestFirst,
        IReadOnlyList<Trials.RecordedTrial> trials, IReadOnlySet<string> storedIds)
    {
        var candidates = idsNewestFirst.ToHashSet(StringComparer.Ordinal);
        var trialByAssessment = new Dictionary<string, Trials.RecordedTrial>(StringComparer.Ordinal);
        foreach (var item in trials)
            foreach (var assessmentId in item.AssessmentIds)
                trialByAssessment.TryAdd(assessmentId, item);
        var grouped = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<CandidateTrial>();
        foreach (var id in idsNewestFirst)
        {
            if (grouped.Contains(id)) continue;
            var trial = trialByAssessment.GetValueOrDefault(id);
            if (trial is null || !trial.SeveralWritingSystems)
            {
                result.Add(new CandidateTrial([new CandidateRecord(id)]));
                continue;
            }
            var records = trial.Partitions!.SelectMany(partition => partition.AssessmentIds
                    .Where(candidates.Contains)
                    .Select(recorded => new CandidateRecord(recorded, partition.WritingSystemId)))
                .OrderBy(record => record.Id == id ? 0 : 1).ToArray();
            grouped.UnionWith(records.Select(record => record.Id));
            result.Add(new CandidateTrial(records, SeveralWritingSystems: true,
                RecordMissing: !trial.AssessmentIds.All(storedIds.Contains)));
        }
        return result;
    }

    /// <summary>How many of a revision's newest Trials Review and Apply judge.</summary>
    internal const int MaxCandidatesRead = 10;

    /// <summary>The Assessment Readiness read, why, how many Trials were weighed, and how many were left unread.</summary>
    internal sealed record CandidateChoice(AssessmentRecord? Candidate, Readiness.Decision Decision, int Considered,
        int Unread = 0)
    {
        /// <summary>How many Assessments of the chosen Trial were judged together.</summary>
        public int JudgedTogether { get; init; } = 1;

        /// <summary>Whether any weighed Trial holds more than one Assessment, so Trials are counted, not Assessments.</summary>
        public bool CountsTrials { get; init; }
    }

    /// <summary>
    /// Takes the newest Trial of the revision that leaves the Proposal ready, so a later Trial of another
    /// Selection never hides an Apply-ready one; a newer ready Trial always wins over an older one. A Trial is ready
    /// only when each of its Assessments is. It stops at the first ready Trial and judges no more than the newest
    /// <see cref="MaxCandidatesRead"/>, so a Proposal with many Trials costs a bounded read on every Review refresh;
    /// older ones are counted as unread. When none is ready the newest is the one reported. <c>evaluate</c> judges one
    /// Assessment against the changed words that one has to have measured.
    /// </summary>
    internal static CandidateChoice ChooseCandidate(IReadOnlyList<CandidateTrial> trialsNewestFirst,
        Func<string, AssessmentRecord> load,
        Func<AssessmentRecord?, IReadOnlyCollection<string>, Readiness.Decision> evaluate,
        IReadOnlyCollection<string> changedWords)
    {
        if (trialsNewestFirst.Count == 0) return new CandidateChoice(null, evaluate(null, changedWords), 0);
        var read = Math.Min(trialsNewestFirst.Count, MaxCandidatesRead);
        var unread = trialsNewestFirst.Count - read;
        var countsTrials = trialsNewestFirst.Take(read).Any(trial => trial.SeveralWritingSystems);
        CandidateChoice? newest = null;
        for (var index = 0; index < read; index++)
        {
            var trial = trialsNewestFirst[index];
            var (candidate, decision) = Judge(trial, load, evaluate, changedWords);
            var choice = new CandidateChoice(candidate, decision, read, unread)
            { JudgedTogether = trial.Records.Count, CountsTrials = countsTrials };
            if (decision.Reasons.Count == 0) return choice;
            newest ??= choice;
        }
        return newest!;
    }

    // Loads one Assessment at a time: the one that stands for the Trial is kept without its words.
    private static (AssessmentRecord Candidate, Readiness.Decision Decision) Judge(CandidateTrial trial,
        Func<string, AssessmentRecord> load,
        Func<AssessmentRecord?, IReadOnlyCollection<string>, Readiness.Decision> evaluate,
        IReadOnlyCollection<string> changedWords)
    {
        if (!trial.SeveralWritingSystems)
        {
            var only = load(trial.Records[0].Id);
            return (only, evaluate(only, changedWords));
        }

        var changed = changedWords.Select(Nfd).ToHashSet(StringComparer.Ordinal);
        var unclaimed = new HashSet<string>(changed, StringComparer.Ordinal);
        var verdicts = new List<(string? WritingSystem, Readiness.Decision Decision)>();
        AssessmentRecord? standing = null;
        var standingIsReady = true;
        foreach (var record in trial.Records)
        {
            var candidate = load(record.Id);
            var own = candidate.Selection.Words.Select(Nfd).Where(changed.Contains).ToArray();
            unclaimed.ExceptWith(own);
            var decision = evaluate(candidate, own);
            verdicts.Add((record.WritingSystem, decision));
            if (standing is not null && (!standingIsReady || decision.Reasons.Count == 0)) continue;
            standing = candidate with { Details = new AssessmentRecordDetails.Unloaded(candidate.Invocation) };
            standingIsReady = decision.Reasons.Count == 0;
        }
        return (standing!, Together(trial, verdicts, unclaimed));

        static string Nfd(string word) => word.Normalize(System.Text.NormalizationForm.FormD);
    }

    // The union of what stops each writing system, each reason named for the writing systems that give it.
    private static Readiness.Decision Together(CandidateTrial trial,
        IReadOnlyList<(string? WritingSystem, Readiness.Decision Decision)> verdicts, IReadOnlyCollection<string> unclaimed)
    {
        var first = verdicts[0].Decision;
        if (!first.CorrectnessAssessmentRequired) return first;
        var grammar = verdicts.Select(item => item.Decision).FirstOrDefault(item => item.HasDroppedGrammar)
            ?? verdicts.Select(item => item.Decision).FirstOrDefault(item => item.DroppedGrammarReason is not null);
        var reasons = new List<string>();
        if (trial.RecordMissing)
            reasons.Add("an Assessment its Trial recorded is no longer stored, so not every writing system can be " +
                "judged; run a new Trial");
        if (unclaimed.Count > 0)
            reasons.Add(Readiness.DescribeUnmeasuredChangedWords(unclaimed.Order(StringComparer.Ordinal)));
        reasons.AddRange(verdicts
            .SelectMany(item => item.Decision.Reasons.Where(reason => reason != item.Decision.DroppedGrammarReason)
                .Select(reason => (Reason: reason, item.WritingSystem)))
            .GroupBy(item => item.Reason, item => item.WritingSystem, StringComparer.Ordinal)
            .Select(group => Named([.. group.Distinct(StringComparer.Ordinal)], group.Key)));
        // Dropped grammar is the Trial's; an unchecked one is named only when alone.
        if (grammar is { HasDroppedGrammar: false } && reasons.Count > 0) grammar = null;
        if (grammar is not null) reasons.Add(grammar.DroppedGrammarReason!);
        return new Readiness.Decision(reasons, verdicts.Any(item => item.Decision.IsRegression),
            HasDroppedGrammar: grammar?.HasDroppedGrammar == true,
            DroppedGrammarReason: grammar?.DroppedGrammarReason, Dropped: grammar?.Dropped)
        { Orphans = [.. verdicts.SelectMany(item => item.Decision.Orphans).Distinct()] };

        static string Named(string?[] writingSystems, string reason)
        {
            var named = writingSystems.OfType<string>().Order(StringComparer.Ordinal).ToArray();
            var parts = new List<string>();
            if (named.Length > 0)
                parts.Add((named.Length == 1 ? "writing system " : "writing systems ") + string.Join(" and ", named));
            if (named.Length < writingSystems.Length) parts.Add("words with no writing system");
            return "in " + string.Join(" and in ", parts) + ", " + reason;
        }
    }

    /// <summary>Names the Assessment Readiness read, so a refusal says which Trial's evidence it judged.</summary>
    internal static string DescribeCandidate(AssessmentRecord? candidate, int considered, int unread = 0,
        int judgedTogether = 1, bool countsTrials = false)
    {
        if (candidate is null) return "";
        var unit = countsTrials ? "Trial(s)" : "Assessment(s)";
        return $" Apply read Correctness Assessment {candidate.AssessmentId} (Selection '{candidate.Selection.Name}', " +
            $"{candidate.Selection.Words.Count} words, saved {candidate.SavedUtc})" +
            (judgedTogether > 1
                ? $" together with the {judgedTogether - 1} other(s) of its Trial, one for each writing system"
                : "") +
            (considered > 1
                ? $"; the other {considered - 1} {unit} of this revision were checked too and none is ready"
                : "") +
            (unread > 0
                ? $"; {unread} older {unit} were not read, as only the newest {MaxCandidatesRead} are"
                : "") +
            ".";
    }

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
        out bool digestStale,
        ICollection<string>? unreadable = null)
    {
        digestStale = false;
        if (manifest.CurrentIntentDigest is not { } currentIntentDigest || manifest.Anchor is not { } boundAnchor ||
            !string.Equals(IntentDigest.Compute(proposal), currentIntentDigest, StringComparison.Ordinal))
            return null;

        // Matches share the bound anchor, so they are one Dry Run in substance; bind the newest.
        return FindNewestDryRun(database, project, proposal.ProposalId.Value, currentIntentDigest, proposalJson,
            boundAnchor, out digestStale, unreadable);
    }

    /// <summary>
    /// The newest published Dry Run of one Proposal revision against the current Baseline, or null. A
    /// <paramref name="proposalJson"/> or <paramref name="boundAnchor"/> also narrows it to that stored content or anchor.
    /// </summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindNewestDryRun(
        MotifDatabase database,
        ProjectLocator project,
        string proposalId,
        string currentIntentDigest,
        string? proposalJson,
        SIL.Motif.Model.DryRun.BoundDryRunAnchor? boundAnchor,
        out bool digestStale,
        ICollection<string>? unreadable = null,
        Func<string, string?>? readDryRunJson = null)
    {
        digestStale = false;
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        var baselines = new BaselineRepository(database);
        var currentBaseline = baselines.GetCurrent(workspaceKey);
        if (currentBaseline is null)
            return null;

        var expectedContentDigest = proposalJson is null
            ? null
            : FrozenProposalRevision.Digest(Encoding.UTF8.GetBytes(proposalJson));
        var jobs = new JobRepository(database);
        var readDryRun = readDryRunJson ?? jobs.GetDryRunJson;
        // Filter in SQLite newest-first so non-matching jobs skip payload reads and source hashing.
        var candidateJobIds = jobs.ListDryRunCandidateJobIds(workspaceKey, proposalId, currentIntentDigest,
            expectedContentDigest);
        foreach (var jobId in candidateJobIds)
        {
            try
            {
                if (jobs.GetWithoutDryRun(jobId) is not { ResultJson: { } resultJson } job) continue;
                if (!DryRunInputNames(job.InputJson, expectedContentDigest))
                    continue;

                var input = DryRunJobInput.ParseWithoutSourceCheck(job.InputJson);
                if (!string.Equals(input.Proposal.ProposalId, proposalId, StringComparison.Ordinal) ||
                    !string.Equals(input.Proposal.IntentDigest, currentIntentDigest, StringComparison.Ordinal))
                    continue;

                var completion = DryRunJobCompletion.Parse(resultJson);
                if (input.SourceBaseline is { } queuedSource && queuedSource != completion.SourceBaseline)
                    continue;

                if (completion.ContentDigest != currentIntentDigest ||
                    !DryRunUsesCurrentBaseline(completion, currentBaseline.Token) ||
                    !baselines.IsCurrentEvidence(workspaceKey, completion.BaselineToken))
                    continue;

                input.SourceBaseline?.Validate();

                if (readDryRun(jobId) is not { } dryRunJson)
                    continue;

                var dryRun = SIL.Motif.Model.DryRun.PublishedDryRunCodec.ReadPublished(dryRunJson);
                if (!string.Equals(dryRun.IntentDigest, currentIntentDigest, StringComparison.Ordinal) ||
                    !string.Equals(dryRun.Anchor.IntentDigest, currentIntentDigest, StringComparison.Ordinal) ||
                    (boundAnchor is not null && (dryRun.Anchor != boundAnchor ||
                        !string.Equals(dryRun.EffectDigest, boundAnchor.EffectDigest, StringComparison.Ordinal))))
                    continue;
                if (EffectDigestIsStale(dryRun))
                {
                    digestStale = true;
                    continue;
                }

                return dryRun;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                               KeyNotFoundException or JsonException or ContractParseException or
                                               InvalidDataException or IOException or UnauthorizedAccessException or
                                               NotSupportedException)
            {
                unreadable?.Add(jobId);
            }
        }

        return null;
    }

    /// <summary>The stored Dry Run the bound anchor names, whether or not it is still current.</summary>
    internal static SIL.Motif.Model.DryRun.DryRun? FindAnchoredDryRun(
        MotifDatabase database, ProjectLocator project, ManifestDocument manifest)
    {
        if (manifest.Anchor is not { } anchor) return null;
        var jobs = new JobRepository(database);
        foreach (var header in jobs.ListHeadersByProjectAndKind(
                     ProjectWorkspaceKey.Compute(project), JobCommands.DryRunKind))
        {
            if (!header.DryRunPublished || !header.HasDryRun) continue;
            try
            {
                if (jobs.Get(header.JobId)?.DryRunJson is not { } json) continue;
                var dryRun = SIL.Motif.Model.DryRun.PublishedDryRunCodec.ReadPublished(json);
                if (dryRun.Anchor == anchor) return dryRun;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                               KeyNotFoundException or JsonException or ContractParseException or
                                               InvalidDataException or IOException)
            {
                // Another stored Dry Run may still hold it; without one, only removals by name are allowed.
            }
        }
        return null;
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

    // A Dry Run another build queued is skipped; a given document also has to be the one it measured.
    private static bool DryRunInputNames(string inputJson, string? expectedContentDigest)
    {
        using var document = JsonDocument.Parse(inputJson);
        var root = document.RootElement;
        if (!DryRunJobInput.HasCurrentSchema(root)) return false;
        if (expectedContentDigest is null) return true;
        return root.TryGetProperty("proposal", out var named) && named.ValueKind == JsonValueKind.Object &&
            named.TryGetProperty("contentSha256", out var digest) && digest.ValueKind == JsonValueKind.String &&
            digest.GetString() == expectedContentDigest;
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

    private static bool LiveMatchesCandidateBaseline(LcmCache live, AssessmentRecord? candidate)
    {
        if (candidate is null) return false;
        try
        {
            var token = JsonSerializer.Deserialize<BaselineToken>(candidate.BaselineToken, MotifJson.CreateOptions());
            return token is not null && AutonomousTrialGate.LiveMatchesBaseline(live, token);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            return false;
        }
    }

    private sealed record VerifiedBeforeBinding(
        BaselineSemanticIdentity Identity, IReadOnlyList<string> AssessmentIds, int Words,
        int? PerWordTimeoutMs, string CoverageAssessmentId);

    /// <summary>One run of the applied Trial: verified for binding, or why not.</summary>
    private sealed record BeforeRun(string AssessmentId, int? Words, VerifiedBeforeBinding? Verified, string? Reason);

    /// <summary>Checks every After run of <paramref name="candidate"/>'s Trial, its own first.</summary>
    private static IReadOnlyList<BeforeRun> VerifyTrialRuns(MotifDatabase database, ProjectLocator project,
        AssessmentRepository assessments, CanonicalId proposalId, string expectedIntentDigest,
        AssessmentRecord candidate, LcmCache current, string? parserPath,
        CancellationToken cancellationToken, Action<Exception> recordFailure)
    {
        var runs = new List<(string Id, AssessmentRecord? Record)> { (candidate.AssessmentId, candidate) };
        try
        {
            var trial = Trials.RecordedTrials(database, project, proposalId)
                .FirstOrDefault(item => item.AssessmentIds.Contains(candidate.AssessmentId, StringComparer.Ordinal));
            var others = (trial?.AssessmentIds ?? [])
                .Select(id => (Id: id, Record: assessments.GetHeader(id)))
                .Where(item => item.Record is null || (item.Record.Invocation?.InvocationId is { } invocationId &&
                    invocationId != candidate.Invocation?.InvocationId &&
                    item.Record.Kind is AssessmentKinds.Coverage or AssessmentKinds.Correctness))
                .ToArray();
            runs.AddRange(others.Where(item => item.Record is null));
            // A run is checked from its correctness assessment when it has one, as the gate's own run is.
            runs.AddRange(others.Where(item => item.Record is not null)
                .GroupBy(item => item.Record!.Invocation!.InvocationId, StringComparer.Ordinal)
                .Select(run => run.OrderBy(item => item.Record!.Kind == AssessmentKinds.Correctness ? 0 : 1).First()));
        }
        catch (Exception exception)
        {
            try { recordFailure(exception); }
            catch (Exception) { /* A log that cannot be written must not fail a committed Apply. */ }
        }

        var digests = new Dictionary<string, string?>(StringComparer.Ordinal);
        string? Digest(string path, string label) => digests.TryGetValue(path, out var known)
            ? known
            : digests[path] = CostTally.Time("applied-grammar-digest",
                () => ReadAppliedDigest(parserPath!, path, label, cancellationToken));
        string? cachedSemanticDigest = null;
        string SemanticDigest() => cachedSemanticDigest ??= CostTally.Time("baseline-semantic-digest",
            () => BaselineSemanticDigest.Compute(current));
        var proposalAssessments = new Lazy<IReadOnlyList<AssessmentRecord>>(
            () => assessments.ListByProposal(proposalId));
        var parserVersion = parserPath is null ? null
            : new Lazy<string>(() => ParserExecutableIdentity.CheckVersion(parserPath, fresh: true).Version);
        return runs.Select(run =>
        {
            if (run.Record is not { } record)
                return new BeforeRun(run.Id, null, null, "the Trial's assessment is no longer stored");
            var (verified, failure) = VerifyBeforeAssessment(assessments, proposalId, expectedIntentDigest,
                record, current, parserPath, Digest, SemanticDigest, proposalAssessments, parserVersion,
                cancellationToken, recordFailure);
            return new BeforeRun(run.Id, record.Selection.Words.Count, verified, failure.Reason);
        }).ToArray();
    }

    private static (VerifiedBeforeBinding? Verified, BeforeEvidenceReport Failure) VerifyBeforeAssessment(
        AssessmentRepository assessments, CanonicalId proposalId, string expectedIntentDigest,
        AssessmentRecord candidate, LcmCache current, string? parserPath, Func<string, string, string?> appliedDigest,
        Func<string> semanticDigest, Lazy<IReadOnlyList<AssessmentRecord>> proposalAssessments,
        Lazy<string>? parserVersion, CancellationToken cancellationToken, Action<Exception> recordFailure)
    {
        // The change is already committed and receipted, so nothing here may fail the Apply.
        try
        {
            return VerifyBeforeAssessmentCore(assessments, proposalId, expectedIntentDigest,
                candidate, current, parserPath, appliedDigest, semanticDigest, proposalAssessments, parserVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return (null, BeforeEvidenceReport.NotBound(
                "binding was cancelled after the change was applied, while confirming the applied grammar"));
        }
        catch (Exception exception)
        {
            try { recordFailure(exception); }
            catch (Exception) { /* A log that cannot be written must not fail a committed Apply. */ }
            return (null, BeforeEvidenceReport.NotBound("binding failed: " + exception.Message));
        }
    }

    private static (VerifiedBeforeBinding? Verified, BeforeEvidenceReport Failure) VerifyBeforeAssessmentCore(
        AssessmentRepository assessments, CanonicalId proposalId, string expectedIntentDigest,
        AssessmentRecord candidate, LcmCache current, string? parserPath, Func<string, string, string?> appliedDigest,
        Func<string> semanticDigest, Lazy<IReadOnlyList<AssessmentRecord>> proposalAssessments,
        Lazy<string>? parserVersion)
    {
        static (VerifiedBeforeBinding?, BeforeEvidenceReport) Unbound(string reason) =>
            (null, BeforeEvidenceReport.NotBound(reason));
        var invocation = candidate.Invocation;
        if (invocation?.ApprovedExpectationsSha256 is null)
            return Unbound("the Trial's after-evidence has no approved-expectations digest");
        if (!string.Equals(candidate.ProposalIntentDigest, expectedIntentDigest, StringComparison.Ordinal))
            return Unbound("the Trial measured a different Proposal intent than was applied");
        var unretainedTrial = candidate.ProposalId is not null &&
            invocation.SourcePath is null && invocation.WordsPath is null &&
            invocation.TsvPath is null && invocation.StandardErrorPath is null &&
            invocation.AnalysesPath is null && invocation.ImportedSnapshotPath is null &&
            invocation.ImportedSnapshotSha256 is null;
        if (unretainedTrial)
        {
            if (invocation.SourceBytesSha256 is null ||
                !string.Equals(candidate.GrammarSourceSha256, invocation.SourceBytesSha256, StringComparison.Ordinal))
                return Unbound("the Trial's after-evidence source digest does not match its Assessment");
        }
        else
        {
            if (string.IsNullOrEmpty(invocation.SourcePath) || invocation.SourceBytesSha256 is null)
                return Unbound("the Trial's after-evidence names no grammar file");
            if (!File.Exists(invocation.SourcePath) ||
                BatchInvocationEvidence.DigestSource(invocation.SourcePath) != invocation.SourceBytesSha256)
                return Unbound("the evidence's source grammar file changed since it was parsed");
        }
        var baseline = JsonSerializer.Deserialize<BaselineToken>(candidate.BaselineToken, MotifJson.CreateOptions());
        if (baseline is null || baseline.ProjectionVersion != BaselineSemanticDigest.ProjectionVersion)
            return Unbound("the evidence's baseline projection version is not current");
        var storedScope = ScopeCodec.ReadTrial(candidate.ScopeJson, "apply");
        var collectedCoverage = storedScope.Collect.Count == 0 || storedScope.Collect.Contains(AssessmentKind.Coverage);
        var collectedCorrectness = storedScope.Collect.Count == 0 || storedScope.Collect.Contains(AssessmentKind.Correctness);
        AssessmentRecord before;
        string[] assessmentIds;
        string missingWordsReason;
        if (collectedCoverage)
        {
            var coverage = proposalAssessments.Value.LastOrDefault(record =>
                record.Kind == AssessmentKinds.Coverage && record.Invocation?.InvocationId == invocation.InvocationId);
            if (coverage is null) return Unbound("the Trial's coverage assessment was not found");
            if (coverage.Selection.Sha256 != candidate.Selection.Sha256 ||
                !coverage.Selection.Words.SequenceEqual(candidate.Selection.Words, StringComparer.Ordinal))
                return Unbound("the Trial's coverage and correctness assessments cover different words");
            before = coverage;
            assessmentIds = [candidate.AssessmentId, coverage.AssessmentId];
            missingWordsReason = "the Trial's coverage words could not be read";
        }
        else if (collectedCorrectness)
        {
            var correctness = candidate.Kind == AssessmentKinds.Correctness
                ? candidate
                : proposalAssessments.Value.LastOrDefault(record =>
                    record.Kind == AssessmentKinds.Correctness && record.Invocation?.InvocationId == invocation.InvocationId);
            if (correctness is null) return Unbound("the Trial's correctness assessment was not found");
            if (correctness.Selection.Sha256 != candidate.Selection.Sha256 ||
                !correctness.Selection.Words.SequenceEqual(candidate.Selection.Words, StringComparer.Ordinal))
                return Unbound("the Trial's correctness assessments cover different words");
            before = correctness;
            assessmentIds = correctness.AssessmentId == candidate.AssessmentId
                ? [candidate.AssessmentId]
                : [candidate.AssessmentId, correctness.AssessmentId];
            missingWordsReason = "the Trial's correctness words could not be read";
        }
        else
        {
            return Unbound("the Trial's scope collected neither coverage nor correctness");
        }
        if (parserPath is null)
            return Unbound("no parser is available to confirm the applied project matches the Trial");
        if (!File.Exists(parserPath) || !ListedStemGuesses.NamesFile(invocation.ExecutableBytesSha256, parserPath))
            return Unbound("the parser changed since the Trial measured it");
        if (ListedStemGuesses.ParserKeyFor(current.ProjectId.Path, parserPath) != invocation.ExecutableBytesSha256)
            return Unbound(ListedStemGuesses.ChangedReason);
        var version = parserVersion!.Value;
        if (version == "unavailable" || version != invocation.ExecutableVersion)
            return Unbound("the parser version changed since the Trial measured it");
        var expectedGrammarDigest = unretainedTrial
            ? invocation.GrammarDigestSemantics == PanGlossInterfaceVersions.GrammarDigestSemantics &&
                PanGlossGrammarDigest.IsDigest(invocation.GrammarDigest)
                ? invocation.GrammarDigest : null
            : appliedDigest(invocation.SourcePath!, "apply-trial-source-digest");
        if (expectedGrammarDigest is null)
            return Unbound("the Trial's after-state grammar digest is unavailable or uses another rule");
        var appliedGrammarDigest = appliedDigest(current.ProjectId.Path, "apply-project-digest");
        if (appliedGrammarDigest is null)
            return Unbound("the applied project's grammar digest could not be read");
        if (!string.Equals(appliedGrammarDigest, expectedGrammarDigest, StringComparison.Ordinal))
            return Unbound("the applied project's grammar differs from the Trial's after-state");
        var beforeFacts = assessments.ReadWordReuseFacts(before.AssessmentId);
        if (beforeFacts?.Words is not { } parsedWords)
            return Unbound(missingWordsReason);
        var approved = ApprovedMorphologyReader.Read(current, ApprovedMorphologyReader.FormsOf(parsedWords));
        if (!ApprovedExpectationsDigest.Matches(invocation.ApprovedExpectationsSha256, approved))
            return Unbound("the applied project's approved expectations differ from the Trial's after-evidence");
        var digest = semanticDigest();
        var identity = new BaselineSemanticIdentity(baseline.ProjectIdentity, digest, baseline.ProjectionVersion);
        return (new VerifiedBeforeBinding(identity, assessmentIds,
            before.Selection.Words.Count, invocation.PerWordTimeoutMs, before.AssessmentId),
            BeforeEvidenceReport.NotBound("binding did not complete"));
    }

    // No machine slot, because Apply holds the project lease; null for a partial grammar.
    internal static string? ReadAppliedDigest(string parserPath, string path, string label,
        CancellationToken cancellationToken)
    {
        var cacheRoot = SIL.Motif.Commands.Queries.RealizesParseIndexCache.DefaultRoot;
        string? parserDigest = null;
        string ParserDigest() => parserDigest ??= BatchInvocationEvidence.DigestFile(parserPath);
        var noSettings = new Dictionary<string, string>(StringComparer.Ordinal);
        var identity = SIL.Motif.Commands.Queries.GrammarDigestMemo.IdentityOf(path, ParserDigest, noSettings);
        if (identity is not null && SIL.Motif.Commands.Queries.GrammarDigestMemo.Read(cacheRoot, identity) is { } remembered)
            return remembered;
        var stamp = SIL.Motif.Commands.Queries.GrammarDigestMemo.StampOf(path);
        var (digest, whole) = SIL.Motif.Commands.Queries.PanGlossIndexBuilder.ReadGrammarDigest(
            parserPath, path, label, cancellationToken, cap: PanGlossGrammarDigest.DefaultTimeout);
        if (!whole) return null;
        if (identity is not null &&
            identity == SIL.Motif.Commands.Queries.GrammarDigestMemo.IdentityOf(path, ParserDigest, noSettings) &&
            stamp == SIL.Motif.Commands.Queries.GrammarDigestMemo.StampOf(path))
            SIL.Motif.Commands.Queries.GrammarDigestMemo.Write(cacheRoot, identity, digest);
        return digest;
    }

    private static bool ShouldFailBindForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailBindFor, fwDataPath);

    internal static IReadOnlyCollection<string> ChangedWords(SIL.Motif.Contract.Model.Proposal proposal) =>
        Distinct(proposal, FitWord);

    internal static IEnumerable<string> ChangedWords(JsonElement? extension) =>
        extension is { ValueKind: JsonValueKind.Object } payload
            ? FitWord(payload).Where(word => !string.IsNullOrWhiteSpace(word)).Select(word => word!)
            : [];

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

    /// <summary>Why a declined, withdrawn or superseded Proposal cannot be applied, or null for any other status.</summary>
    internal static Refusal? ClosedStatusRefusal(ProposalRecord record, string id)
    {
        (string? StatusWord, string? NextStep) closed = record.Status switch
        {
            ManifestStatus.Rejected => ("Declined", "Reopen it, then Finalize its Draft, before applying it."),
            ManifestStatus.Withdrawn => ("Withdrawn", "Reopen it, then Finalize its Draft, before applying it."),
            ManifestStatus.Superseded => ("Superseded", $"Open replacement Proposal {record.SupersededBy} instead."),
            _ => (null, null),
        };
        return closed.StatusWord is null ? null : new Refusal(
            "proposal.invalid-status", FailureReason.Refused,
            $"Proposal {id} is {closed.StatusWord} and cannot be applied. {closed.NextStep}",
            Fact(("proposalId", id), ("status", record.Status), ("supersededBy", record.SupersededBy)));
    }

    internal static Refusal AppliedContentMismatchRefusal(ProjectLocator project, string id,
        AppliedContentMismatchException mismatch) => new(
        "apply.applied-content-mismatch", FailureReason.Refused,
        mismatch.Message + (ProjectReconciliationMarker.Exists(project.FullFwDataPath)
            ? " The project carries a reconciliation warning: inspect the project, then choose Refresh in the Motif window to acknowledge it."
            : ""),
        Fact(("proposalId", id)));

    internal static Refusal DryRunMissingRefusal(string id) => new(
        "apply.dry-run-missing", FailureReason.Refused,
        $"Proposal {id} has no bound DryRun recorded. Run 'motif dry-run {id} --project <fwdata>' first, " +
        $"then 'motif apply --proposal {id} --project <fwdata>'.",
        Fact(("proposalId", id)));

    internal static Refusal ReconciliationNeededRefusal(ProjectLocator project, string id) => new(
        "apply.reconciliation-needed", FailureReason.StoreInconsistent,
        $"An earlier Apply left a warning beside this project ({ProjectReconciliationMarker.PathFor(project.FullFwDataPath)}), " +
        $"and the project's applied log has no entry for Proposal {id}. Inspect the project file, then choose " +
        "Refresh in the Motif window to acknowledge the warning, before applying.",
        Fact(("proposalId", id)));

    internal static Refusal AppliedNotInProjectRefusal(string id) => new(
        RefusalCodes.ApplyAppliedNotInProject, FailureReason.Refused,
        $"Proposal {id} is recorded as applied, but the project does not hold it (a restored backup or " +
        "a Send/Receive may have reverted it). Its Trial evidence is gone. Next: author a new Proposal " +
        "and run a Trial on it.",
        Fact(("proposalId", id)));

    /// <summary>The first refusal Apply gives from the weighed evidence, or null when it may go on.</summary>
    internal static Refusal? AuthorizationRefusal(ApplyAuthorizationDecision authorization, ProjectLocator project,
        string id, bool applied, bool force)
    {
        if (authorization.PendingRefusal is { } pending) return pending;
        if (!force && authorization.BuildRefusal is { } build) return build;
        if (authorization.GateRefusal is { } heldByGate && (!force || authorization.GateStop is { Unmeasured: true }))
            return heldByGate;
        var candidate = authorization.Candidate;
        var readiness = authorization.Readiness;
        // An applied Proposal's evidence is released at Apply; its repeat records nothing new, so it needs none.
        if (applied || authorization.Authorized(force)) return null;
        var guidance = candidate is null
            ? "Apply requires a Correctness Assessment for this revision. Run a Trial that collects " +
              "approved morphology comparisons; timing-only evidence cannot satisfy this requirement. " +
              "In a project with no stems, inspect the recorded parse results and approved comparisons. " +
              "A Correctness result with zero approved expectations supplies no comparison of approved readings."
            : "Review the Correctness evidence and resolve the reported readiness reasons before applying.";
        return new Refusal(
            readiness.IsRegression ? "apply.regression"
                : readiness.HasDroppedGrammar ? "apply.dropped-grammar" : "apply.not-ready",
            FailureReason.Refused,
            $"Proposal {id} is not ready to apply: {string.Join("; ", readiness.Reasons)}. {guidance}" +
            SIL.Motif.Contract.Review.ReportView.StoppedWayOut(
                Queries.TrialAdvice.ProjectArg(project.FullFwDataPath), id, readiness.RefusedStops.Count,
                readiness.RefusedStops.Count(stop => stop.ExpectCappedExcuses),
                readiness.RefusedStops.Count(stop => stop.AtCompoundDepth)) +
            DescribeCandidate(candidate, authorization.Considered, authorization.Unread,
                authorization.JudgedTogether, authorization.CountsTrials) +
            (readiness.Orphans.Count > 0 ? " Next: " + Readiness.RetireNext + "." : ""),
            readiness.Orphans.Count > 0
                ? Fact(("proposalId", id), ("assessmentId", candidate?.AssessmentId), ("next", Readiness.RetireNext))
                : Fact(("proposalId", id), ("assessmentId", candidate?.AssessmentId)));
    }

    internal static CommandOutcome<ApplyProjection> BuildApplyProjection(
        MotifDatabase database, ProjectLocator project, string proposalId, Actor actor, ProjectApplyLease? lease,
        bool force = false, ApplyAttribution? attribution = null, bool noBackground = false,
        CancellationToken cancellationToken = default, bool gatesPerson = true, OpenedApplyProject? opened = null)
    {
        LcmCache? cache = null;
        var receiptRecorded = false;
        ApplyRestorePoint.Staged? restorePoint = null;
        Exception? restorePointFailure = null;
        attribution ??= new ApplyAttribution();
        if (ApplyAttributionCheck.Refusal(actor, attribution, force) is { } attributionRefusal)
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
            if (ClosedStatusRefusal(record, id) is { } closed)
                return CommandOutcome<ApplyProjection>.Refused(closed);

            // Recover a saved but unrecorded Apply before any preflight judges its changes.
            if (record.Status != ManifestStatus.Applied && ProjectReconciliationMarker.Exists(project.FullFwDataPath))
            {
                return RecoverFromMarker(database, repository, project, id, envelope);
            }

            SIL.Motif.Model.Receipts.TrialGateWaiver? gateWaiver = null;
            (string JobId, string Gate)? checkedTrial = null;
            AutonomousTrialGate.GateStop? admittedGateStop = null;
            var gateAlreadyCheckedOnOpenedCache = false;
            var admissionStarted = Stopwatch.GetTimestamp();
            if (ApplyAdmission.Check(new ApplyAdmissionContext(database, project, record.ProposalId,
                    () => envelope.Operations, actor, record.IsPendingChanges, record.Status == ManifestStatus.Applied,
                    record, envelope, attribution, Cache: opened?.Cache,
                    OnTrialGateChecked: (waived, trial, stop) =>
                    {
                        gateWaiver = waived;
                        checkedTrial = trial;
                        admittedGateStop = stop;
                        gateAlreadyCheckedOnOpenedCache = opened?.Cache is not null;
                    }), ApplyAdmissionPhase.All) is { } admissionRefusal)
                return CommandOutcome<ApplyProjection>.Refused(admissionRefusal);

            var manifest = ProposalRecordMapping.ToManifest(record);

            // ADR 0017 decision 4: a bare apply with no bound DryRun is a hard error, checked before loading the project.
            if (manifest.Anchor is null)
                return CommandOutcome<ApplyProjection>.Refused(DryRunMissingRefusal(id));

            var configuration = new ProjectConfigurationReader().Read(project);
            var assessments = new AssessmentRepository(database);

            // Checked before loading the project; an agent's gate was already judged by the admission rules above.
            var authorization = ApplyAuthorization.Evaluate(database, project, record, envelope, manifest, actor, null, null,
                judgeGate: gatesPerson || actor.IsAgent, gateAlreadyAdmitted: actor.IsAgent, live: opened?.Cache,
                configuration: configuration, admissionAlreadyChecked: true);
            CostTally.RecordStage("apply-admission", Stopwatch.GetTimestamp() - admissionStarted);
            if (AuthorizationRefusal(authorization, project, id, record.Status == ManifestStatus.Applied, force) is { } unauthorized)
                return CommandOutcome<ApplyProjection>.Refused(unauthorized);
            var candidate = authorization.Candidate;
            var readiness = authorization.Readiness;

            FwDataProjectLoader loader;
            string? recordedSource;
            ProgressSourceIdentity? originalIdentity;
            ProgressSidecarIdentity? loadedSidecars;
            PreflightedEnvelope? openedPreflighted = null;
            if (opened is not null)
            {
                loader = opened.Loader;
                recordedSource = opened.RecordedSource;
                originalIdentity = opened.OriginalIdentity;
                loadedSidecars = opened.LoadedSidecars;
                openedPreflighted = opened.Preflighted;
                cache = opened.TakeCache();
            }
            else
            {
                var openedNow = OpenApplyCache(database, project, lease);
                if (!openedNow.Succeeded) return CommandOutcome<ApplyProjection>.Refused(openedNow.Refusal!);
                loader = openedNow.Value!.Loader;
                recordedSource = openedNow.Value.RecordedSource;
                originalIdentity = openedNow.Value.OriginalIdentity;
                loadedSidecars = openedNow.Value.LoadedSidecars;
                cache = openedNow.Value.TakeCache();
            }
            try
            {
                FwDataProjectLoader.RequireProjectPath(cache, project.FullFwDataPath);
                // The skips above trust the store's Applied status; the project's own applied log must agree.
                if (record.Status == ManifestStatus.Applied && ProposalApplier.FindAlreadyApplied(cache, envelope) is null)
                    return CommandOutcome<ApplyProjection>.Refused(AppliedNotInProjectRefusal(id));
                if (record.Status != ManifestStatus.Applied &&
                    RecordAlreadyAppliedFromLog(database, repository, project, id, envelope, cache) is { } recordedFromLog)
                {
                    receiptRecorded = true;
                    return WithWarning(recordedFromLog, ClearMarkerIfNothingOutstanding(database, repository, project, cache));
                }
                // Apply releases a Proposal's Trial evidence, so a repeat of its Apply has no gate Trial to read.
                Refusal? liveGateRefusal = null;
                AutonomousTrialGate.GateStop? liveStop = null;
                if ((actor.IsAgent || authorization.GatesApply) && record.Status != ManifestStatus.Applied)
                {
                    if (opened is not null && gateAlreadyCheckedOnOpenedCache)
                    {
                        liveStop = admittedGateStop;
                    }
                    else if (opened is not null && !authorization.GatesApply)
                    {
                        // Already evaluated against the opened live cache as exempt.
                    }
                    else if (opened is not null && !actor.IsAgent && authorization.GatesApply)
                    {
                        gateWaiver = authorization.GateWaiver;
                        checkedTrial = authorization.CheckedTrial;
                        liveStop = authorization.GateStop;
                    }
                    else
                    {
                        liveGateRefusal = AutonomousTrialGate.Check(database, project, record, out gateWaiver, out checkedTrial,
                            cache, forPerson: !actor.IsAgent, onStop: stop => liveStop = stop);
                    }
                }
                if (liveGateRefusal is not null && (!force || liveStop is { Unmeasured: true }))
                    return CommandOutcome<ApplyProjection>.Refused(liveGateRefusal);
                if (loadedSidecars?.Current(project.FullFwDataPath) != true) loadedSidecars = null;
                var loadedSource = originalIdentity is null ? null
                    : CostTally.Time("source-identity", () => ProgressSourceIdentity.Capture(project.FullFwDataPath));
                if (record.Status != ManifestStatus.Applied)
                {
                    var currentBaseline = new BaselineRepository(database)
                        .GetCurrent(ProjectWorkspaceKey.Compute(project))?.Token;
                    var alreadyPreflighted = openedPreflighted is not null &&
                        openedPreflighted.BaselineToken == currentBaseline &&
                        openedPreflighted.IntentDigest == IntentDigest.Compute(envelope) &&
                        FwDataProjectLoader.HasNoPendingChange(cache);
                    var nonFitting = alreadyPreflighted
                        ? []
                        : CostTally.Time("change-fit-preflight", () => ChangeFitPreflight.Check(cache, envelope, currentBaseline)
                            .Where(change => !change.StillFits).ToArray());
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
                if (ApplyAdmission.Check(new ApplyAdmissionContext(database, project, canonicalId,
                        () => envelope.Operations, actor, Cache: cache), ApplyAdmissionPhase.Standing) is { } beforeMutationRefusal)
                    return CommandOutcome<ApplyProjection>.Refused(beforeMutationRefusal);
                if (record.Status != ManifestStatus.Applied)
                {
                    // The point is written before anything changes and swapped in after the Receipt commits.
                    try { restorePoint = CostTally.Time("restore-point", () => ApplyRestorePoint.Stage(database, project, canonicalId.Value)); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        restorePointFailure = exception;
                        // An older point would otherwise stay the newest and be mistaken for this Apply's.
                        ApplyRestorePoint.DropAll(project.FullFwDataPath);
                    }
                }
                var candidateMatchedBaselineBeforeApply = CostTally.Time("baseline-match",
                    () => LiveMatchesCandidateBaseline(cache, candidate));
                var patternsBefore = CostTally.Time("stale-links-snapshot",
                    () => ApplyStaleLinks.Snapshot(cache));
                // Read before the project changes, or the Trial that admitted this Apply would read as stale.
                var trialAtApply = record.Status == ManifestStatus.Applied ? null : TrialAtApply(database, project, canonicalId, checkedTrial);
                var forced = force && record.Status != ManifestStatus.Applied
                    ? ForcedPast(database, project, canonicalId, envelope, authorization,
                        liveStop ?? authorization.GateStop, cache) : null;
                // The anchored Dry Run's list stays what was reviewed after the Baseline moves.
                var reviewed = authorization.BoundDryRun ?? FindAnchoredDryRun(database, project, manifest);
                var countsBefore = CostTally.Time("progress-event", () => ProgressEventFacts.Count(cache));
                var receipt = CostTally.Time("apply-ops", () => ProposalApplier.Apply(cache, envelope, manifest.Anchor, string.Empty, description,
                    ApplyModes.Of(actor), note, reviewed?.ExpectedEffects,
                    checkAfterState: after => ApplyStaleLinks.Verify(id, patternsBefore, after)));
                if (receipt.AlreadyApplied) { restorePoint?.Discard(); restorePoint = null; }
                var countsAfter = CostTally.Time("progress-event", () => ProgressEventFacts.Count(cache));

                // The core never saves; the host does, only after the unit of work has closed.
                if (!receipt.AlreadyApplied)
                {
                    try
                    {
                        ApplyRestorePoint.FaultForTest.Value?.Invoke("save");
                        CostTally.Time("xml-save", () => loader.Save(cache, project.FullFwDataPath));
                    }
                    catch (Exception ex)
                    {
                        var keptCopy = restorePoint?.Keep();
                        throw new NeedsReconciliationException(
                            ReconciliationBoundary.Save,
                            (keptCopy is null ? "" : $"The project as it was before this Apply is saved in {keptCopy}. ") +
                            $"Proposal {id} committed to the live project, but saving it to the .fwdata " +
                            "file failed partway through. This is not a rollback: the file's on-disk " +
                            "state is not guaranteed intact, and the project's WritingSystemStore (the LDML files) may also " +
                            "have changed, because it is written just before the commit. Do not retry automatically -- inspect the " +
                            "project file before doing anything else with it.",
                            ex);
                    }
                    finally
                    {
                        FileDigestMemo.Invalidate(project.FullFwDataPath);
                    }
                    // The save returned; confirm the file holds the change before anything is recorded.
                    CostTally.Time("save-verify", () => ApplySaveCheck.RequireOnDisk(project.FullFwDataPath, receipt.AppliedLogEntry.ProposalId));
                }

                if (DisposedInApplyForTest.Value is { } disposedFor && IsSamePath(disposedFor, project.FullFwDataPath))
                    throw new ObjectDisposedException("SQLitePCL.sqlite3");

                string? coverageNotice = null;
                try
                {
                    if (ShouldFailReceiptWriteForTest(project.FullFwDataPath))
                        throw new IOException("Injected receipt write failure.", unchecked((int)0x80070020));
                    if (IsTestTarget(TestPoints.BusyReceiptWriteFor, project.FullFwDataPath))
                        throw new Microsoft.Data.Sqlite.SqliteException("database is locked", 5);
                    var progressFacts = CostTally.Time("progress-event", () => ProgressEventFacts.ForApply(database, project, canonicalId, envelope.Operations.Count,
                        countsBefore, countsAfter, trialAtApply?.JobId, IntentDigest.Compute(envelope), receipt.AlreadyApplied,
                        saved: new ProgressEventFacts.AppliedProject(cache, PanGlossExecutable.TryLocate())));
                    coverageNotice = progressFacts.CoverageNotice;
                    CostTally.Time("receipt-write", () => repository.RecordAppliedReceipt(WithFirstTrial(database, project, canonicalId, WithComposers(WithRecordFiles(gateWaiver is null ? receipt : receipt with { TrialGateWaiver = gateWaiver }, envelope, cache), envelope)) with { Trial = trialAtApply, Forced = forced }, progressFacts));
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
                if (coverageNotice is not null) postApplyNotes.Add(coverageNotice);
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
                    try { Contention.RunStore(Contention.Budgets.StoreRetry, work); }
                    catch (Exception exception)
                    {
                        NotePostApplyFailure($"Apply completed, but {action} could not be completed. " +
                            $"The apply succeeded. {next}", exception);
                    }
                }
                if (restorePointFailure is not null)
                    NotePostApplyFailure("Apply completed, but no restore point was written, and the earlier one was removed, so `motif store restore-point` has nothing to restore.", restorePointFailure);
                var quotedProject = "\"" + project.FullFwDataPath + "\"";
                var refreshVerb = $"Finish this stage with `motif baseline capture --project {quotedProject}`.";
                var promoteNext = "The new Assessment was not made current; `motif assess " + quotedProject +
                    "` creates a fresh current one.";
                var bindNext = "The Before Assessment was not bound to the saved project state, so a later Trial of this " +
                    "project may measure its Before state again.";

                if (restorePoint is not null)
                    TryPostApplyStep("writing the restore point", "The earlier restore point was removed, so `motif store restore-point` has nothing to restore.", () =>
                    {
                        try { ApplyRestorePoint.Promote(restorePoint, project.FullFwDataPath); }
                        catch
                        {
                            ApplyRestorePoint.DropAll(project.FullFwDataPath);
                            throw;
                        }
                    });
                TryPostApplyStep("keeping the Answers about words the project does not hold",
                    $"Run `motif apply --proposal {canonicalId.Value} --project <fwdata>` again to keep them.", () =>
                    SIL.Motif.Commands.Answers.AnswerStoreWriter.Carry(database, canonicalId.Value, envelope));
                TryPostApplyStep("Source index queueing", refreshVerb, () =>
                {
                    var sources = SIL.Motif.Scripture.SourceList.Read(cache);
                    // Foreground-only: mark pending, queue nothing; the caller builds it after the lease is released.
                    if (noBackground) SIL.Motif.Worker.Sources.SourceIndexRefresh.MarkPending(database, sources);
                    else SIL.Motif.Worker.Sources.SourceIndexRefresh.Enqueue(database, sources);
                });
                TryPostApplyStep("Progress publication", refreshVerb, () => CostTally.Time("progress-publish", () =>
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
                        progress = CostTally.Time("progress-rebuild", () =>
                        {
                            var textWords = TextWordsProjectionBuilder.Build(cache, CancellationToken.None, includeCoverage: true);
                            return ProgressProjectionBuilder.Build(textWords);
                        });
                        contentRevision = "content/" + pending;
                    }
                    var saved = new DateTimeOffset(File.GetLastWriteTimeUtc(project.FullFwDataPath), TimeSpan.Zero);
                    var savedSource = CostTally.Time("source-identity",
                        () => ProgressSourceIdentity.Capture(project.FullFwDataPath));
                    if (loadedSidecars is null || savedSource?.SidecarDigest != loadedSidecars.Digest) return;
                    ProgressRepository.PublishApplied(database, progress, pending, saved, contentRevision,
                        incremental ? existing.Value.Projection : null, savedSource.Serialize());
                }));

                TryPostApplyStep("post-receipt housekeeping", refreshVerb, () =>
                {
                    if (ShouldFailAfterReceiptForTest(project.FullFwDataPath))
                        throw new IOException("Injected post-receipt failure.");
                });
                BeforeEvidenceReport? beforeEvidence;
                if (candidate is null)
                    beforeEvidence = BeforeEvidenceReport.NotBound("the Apply had no Trial after-evidence to bind")
                        with { NoTrial = true };
                else if (!candidateMatchedBaselineBeforeApply)
                    beforeEvidence = BeforeEvidenceReport.NotBound("the live project differed from the Trial's Baseline before Apply");
                else
                {
                    var bindStarted = Stopwatch.GetTimestamp();
                    var expectedIntentDigest = IntentDigest.Compute(envelope);
                    var bindParserPath = PanGlossExecutable.TryLocate();
                    var runs = VerifyTrialRuns(database, project, assessments, canonicalId, expectedIntentDigest,
                        candidate, cache, bindParserPath, cancellationToken, exception => ProjectDiagnosticLog.Append(
                            project.FullFwDataPath,
                            $"Apply of Proposal {id} completed, but its Before evidence could not be bound.", exception));
                    var verified = runs.Where(run => run.Verified is not null).Select(run => run.Verified!).ToArray();
                    var unbound = runs.Where(run => run.Verified is null)
                        .Select(run => new UnboundBeforeRun(run.AssessmentId, run.Words, run.Reason!)).ToArray();
                    var unboundOrNull = unbound.Length == 0 ? null : unbound;
                    beforeEvidence = BeforeEvidenceReport.NotBound(runs[0].Reason ?? "binding did not complete")
                        with { Unbound = unboundOrNull };
                    if (verified.Length > 0)
                        TryPostApplyStep("Before Assessment binding", bindNext, () =>
                        {
                            if (ShouldFailBindForTest(cache.ProjectId.Path))
                            {
                                beforeEvidence = BeforeEvidenceReport.NotBound("binding failed: Injected before-evidence binding failure.");
                                return;
                            }
                            // One transaction, so a retry after a lock never repeats rows an earlier attempt wrote.
                            new BeforeAssessmentBindingRepository(database).BindAll(
                                verified.SelectMany(run => run.AssessmentIds).ToArray(), verified[0].Identity);
                            beforeEvidence = new BeforeEvidenceReport(true, verified.Sum(run => run.Words),
                                verified[0].PerWordTimeoutMs, verified[0].CoverageAssessmentId, Unbound: unboundOrNull);
                        });
                    if (beforeEvidence.Bound && runs[0].Verified is not null)
                        TryPostApplyStep("Assessment promotion", promoteNext, () =>
                            assessments.PromoteToCurrent(candidate.AssessmentId));
                    CostTally.RecordStage("before-evidence-bind", Stopwatch.GetTimestamp() - bindStarted);
                }
                TryPostApplyStep("release of the Trial evidence and states this Apply superseded",
                    "Run `motif store prune --project " + quotedProject + "`, then repeat it with the plan id and --apply --plan, to release them.", () =>
                    CostTally.Time("store-prune-release", () =>
                {
                    // A busy lease leaves a marker; the project's next Assess or Trial finishes the release.
                    using var releaseLease = Contention.TryAcquireParseLease(database);
                    if (releaseLease is null)
                    {
                        PendingRelease.Mark(RunnerOptions.ResolveRoot(), ProjectWorkspaceKey.Compute(project), rows: true);
                        return;
                    }
                    StorePruneCommand.ReleaseSuperseded(database, project, releaseLease,
                        candidate is null ? [] : [candidate.AssessmentId]);
                }));

                var projectionStarted = Stopwatch.GetTimestamp();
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
                if (!receipt.AlreadyApplied)
                    postApplyNotes.Add("The Baseline is now stale: Apply changed the project. " +
                        $"Capture a new one before the next Trial or Dry Run: motif baseline capture --project {project.FullFwDataPath}");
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
                CostTally.RecordStage("projection-build", Stopwatch.GetTimestamp() - projectionStarted);
                projection = projection with { BeforeEvidence = beforeEvidence, WaivedLosses = gateWaiver?.Losses.Select(loss => loss.Word).ToArray(), DeclaredSets = AutonomousTrialGate.EchoOf(gateWaiver) };
                if (postApplyNotes.Count > 0)
                    projection = projection with { ResultNote = projection.ResultNote + " " +
                        string.Join(" ", postApplyNotes) };
                return CommandOutcome<ApplyProjection>.Success(projection);
            }
            finally
            {
                restorePoint?.Discard();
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
            return CommandOutcome<ApplyProjection>.Refused(AppliedContentMismatchRefusal(project, proposalId, ex));
        }
        catch (ProposalRefusalException ex)
        {
            // Thrown before the unit of work opens, or by the after-state check inside it, which rolls it back.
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

    private static bool ShouldFailReceiptWriteForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailReceiptWriteFor, fwDataPath);

    private static bool ShouldFailCacheDisposeForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailCacheDisposeFor, fwDataPath);

    private static bool ShouldFailAfterReceiptForTest(string fwDataPath) =>
        IsTestTarget(TestPoints.FailAfterReceiptFor, fwDataPath);

    // Per async flow, so a parallel test's fault cannot replace it.
    internal static readonly AsyncLocal<string?> DisposedInApplyForTest = new();

    private static bool IsTestTarget(TestHook<string> hook, string fwDataPath) =>
        hook.Value is { } requestedPath && IsSamePath(requestedPath, fwDataPath);

    private static bool IsSamePath(string requestedPath, string fwDataPath) =>
        string.Equals(MachineScope.FullPath(requestedPath), MachineScope.FullPath(fwDataPath), HostPaths.Comparison);

    /// <summary>The applied-change log one page at a time: as many entries as fit the read budget, or <c>limit</c> from <c>cursor</c>; <c>out</c> writes them all.</summary>
    public static CommandOutcome<AppliedLogProjection> Log(LogRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(actor);
        var whole = BuildAppliedLog(request.FwDataPath);
        if (!whole.Succeeded) return whole;
        var all = whole.Value!;
        return ReadPaging.Page(all, all.Entries.Count, request.Limit, request.Cursor, request.Out, request.Force, request.FwDataPath, actor,
            (page, offset, count) => page.Window(offset, count), (page, step) => page.WithNextStep(step),
            (page, receipt) => page with { Out = receipt }, request.NextStep);
    }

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

    internal static string BuildProposalJson(DraftDocument draft) => draft.ToProposalJson();

    private static string ResolveProjectPath(string fwDataPath) => ProjectOpenCommand.ResolveProjectPath(fwDataPath);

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

    private static bool IsProjectReadFailure(Exception ex) =>
        ex is ProjectWritingSystemsUnavailableException
            or ProjectBaselineBusyException
            or ProjectStartupBusyException
            or WritingSystemLibraryException
            or ProjectSavingException
            or LcmFileLockedException
            or ProjectModelOlderException
            or LcmInitializationException
            or SIL.Motif.Host.Baselines.BaselineFolderMissingException
            or BaselineSummaryMissingException
            or FileNotFoundException;

    private static Refusal? ValidateTarget<TObject>(
        ProjectLocator project, DraftDocument draft, string draftName, CanonicalId targetId,
        string expectedLabel, params string[] createKinds) where TObject : class, ICmObject
    {
        if (draft.Operations.Any(operation =>
                createKinds.Contains(operation.Kind, StringComparer.Ordinal) &&
                operation.EntityId is { } entityId &&
                CanonicalId.TryParse(entityId, out var createdId) &&
                createdId == targetId))
            return null;

        return ProjectReadCache.ReadSaved(project, (_, cache) =>
        {
            if (!cache.ServiceLocator.ObjectRepository.TryGetObject(targetId.ToGuid(), out var found))
                return new Refusal(RefusalCodes.OperationInvalidTarget, FailureReason.InvalidArgument,
                    $"--target '{targetId.Value}' does not name an existing {expectedLabel} in this project or one created earlier in draft '{draftName}'.",
                    Fact(("target", targetId.Value), ("draftName", draftName)));
            if (found is not TObject)
                return new Refusal(RefusalCodes.OperationInvalidTarget, FailureReason.InvalidArgument,
                    $"--target '{targetId.Value}' names a {found.ClassName}, not a {expectedLabel}.",
                    Fact(("target", targetId.Value), ("draftName", draftName), ("actualClass", found.ClassName)));
            return (Refusal?)null;
        });
    }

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

    internal static Dictionary<string, string> Fact(params (string Key, string? Value)[] entries)
    {
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is not null) facts[key] = value;
        }
        return facts;
    }

    private static Refusal ProjectFileRefusal(Exception exception) => ProjectOpenCommand.ProjectFileRefusal(exception);

    /// <summary>
    /// A Proposal load failure, keyed by the same exception shape <see cref="ReasonForProposal"/> reads.
    /// Internal: shared with <see cref="JobCommands"/>'s enqueue path.
    /// </summary>
    internal static Refusal ProposalLoadRefusal(Exception exception) =>
        new(ProposalLoadRefusalCode(exception), ReasonForProposal(exception),
            exception is ContractParseException parse ? UnreadableContentMessage(parse) : exception.Message);

    /// <summary>The bounded message for stored content that does not parse as a Proposal.</summary>
    internal static string UnreadableContentMessage(ContractParseException exception) =>
        ProjectOpenCommand.UnreadableContentMessage(exception);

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

    private static FailureReason ReasonFor(Exception exception) => ProjectOpenCommand.ReasonFor(exception);
}
