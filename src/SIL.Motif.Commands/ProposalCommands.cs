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
                if (keepsAnothers)
                {
                    MergePendingMetadata(previous!, previous!.Provenance, previous.Extensions, citation, guideRefs);
                }
                else
                {
                    (previous ?? authored).Cite(citation);
                    (previous ?? authored).CiteGuides(guideRefs);
                    RecordStagingComposer(draft, ComposerVerbNames.AddSetGlossComposer, operationId.Value, stager);
                }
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
                    FinalizeWarnings(database, project, envelope))
                {
                    SizeGuidance = ProposalSizeGuidance.Read(database, project, draft.ProposalId, intentDigest: intentDigest),
                });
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
        try { warnings.AddRange(GuideLinkWarningsForProposal(database, project, envelope.Operations)); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            warnings.Add($"Grammar Guide links were not checked against the project: {exception.Message}");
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
                if (!wasReopened)
                {
                    Review.ReviewMarks.ClearAll(database, draft.ProposalId.Value);
                    if (emptyDraftId is null)
                        IssueCommands.CloseTracked(request.FwDataPath, request.ProductVersion, draft.ProposalId.Value,
                            SIL.Motif.LiveHost.Issues.MotifIssueStatuses.Dropped,
                            $"Draft '{request.DraftName}' for Proposal {draft.ProposalId.Value} was discarded.", actor);
                }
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
                if (closed is not null)
                {
                    var closeNote = closed == ManifestStatus.Superseded
                        ? $"Proposal {id} was superseded by {relatedProposalId}."
                        : $"Proposal {id} was {closed}.";
                    IssueCommands.CloseTracked(fwDataPath, productVersion, id,
                        SIL.Motif.LiveHost.Issues.MotifIssueStatuses.Dropped, closeNote, actor);
                }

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

        var operationsById = draft.Operations.ToDictionary(operation => operation.OperationId, StringComparer.Ordinal);
        draft.Operations = draft.Operations.Where(o => !toRemove.Contains(o.OperationId)).ToList();
        // A composer entry whose every operation is gone describes nothing and would mislead a later replacement.
        draft.ComposerProvenance.RemoveAll(entry => ProvenanceOperationIds(entry) is { Length: > 0 } ids &&
                                                    ids.All(toRemove.Contains));
        for (var index = 0; index < draft.ComposerProvenance.Count; index++)
            draft.ComposerProvenance[index] = PendingActorCheck.PruneRemovedMembers(
                draft.ComposerProvenance[index], operationsById, toRemove);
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
            OperationId = operation.OperationId.Value,
            Kind = operation.Kind,
            Target = operation.Target?.Value,
            EntityId = operation.EntityId?.Value,
            Extensions = operation.Extensions,
            After = operation.After is { ValueKind: JsonValueKind.Object } after
                ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(after.GetRawText()) ?? new()
                : new Dictionary<string, JsonElement>(),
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
        string? status) =>
        BuildProposalList(new ProposalRepository(database).ListWithoutContent, all, status);

    internal static CommandOutcome<ProposalListProjection> BuildProposalList(
        Func<ProposalListFilter, IReadOnlyList<ProposalListing>> listWithoutContent, bool all, string? status)
    {
        if (status is not null && !ListedStatuses.Contains(status, StringComparer.Ordinal))
            return CommandOutcome<ProposalListProjection>.Refused(new Refusal("proposal.unknown-status",
                FailureReason.InvalidArgument,
                $"'{status}' is not a Proposal status. Use one of: {string.Join(", ", ListedStatuses)}.",
                Fact(("status", status))));
        try
        {
            var items = listWithoutContent(new ProposalListFilter(status, IncludeArchived: all || status is not null))
                .Select(listing => new ProposalListItem(listing.ProposalId.Value, listing.Status ?? "", listing.Label))
                .ToList();
            return CommandOutcome<ProposalListProjection>.Success(new ProposalListProjection(items));
        }
        // Running out of memory says nothing about the stored Proposals, so it goes to the host's own refusal.
        catch (Exception ex) when (ex is not (ProjectWritingSystemsUnavailableException or OutOfMemoryException))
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
            {
                var record = ProposalAppliedRecord.Read(database, detail.ProposalId);
                if (record is not null && CanonicalId.TryParse(detail.ProposalId, out var canonical) &&
                    AppliedLogFileCheck.TryContainsProposal(project.FullFwDataPath, canonical.ToGuid()) == false)
                    record = record with { InProject = false };
                detail = detail with { AppliedRecord = record };
            }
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
    public static CommandOutcome<ApplyProjection> Apply(ApplyRequest request) =>
        ProposalApplyRunner.Apply(request);

    internal static CommandOutcome<ProposalApplyRunner.OpenedApplyProject> OpenApplyCache(
        MotifDatabase database, ProjectLocator project, ProjectApplyLease? lease) =>
        ProposalApplyRunner.OpenApplyCache(database, project, lease);

    internal static CommandOutcome<ApplyProjection> ApplyWithinLease(ApplyRequest request, ProjectApplyLease? lease,
        CancellationToken cancellationToken = default, ApplyDryRunSource dryRunSource = ApplyDryRunSource.Trial,
        ProposalApplyRunner.OpenedApplyProject? opened = null, ApplyPreloaded? preloaded = null) =>
        ProposalApplyRunner.ApplyWithinLease(request, lease, cancellationToken, dryRunSource, opened, preloaded);

    internal static Action<Exception> ProgressFailure(ProjectLocator project) =>
        ProposalApplyRunner.ProgressFailure(project);

    internal static AsyncLocal<Func<FwDataProjectLoader>?> ApplyLoaderOverride => ProposalApplyRunner.ApplyLoaderOverride;
    internal static AsyncLocal<Action?> BeforeProgressPublication => ProposalApplyRunner.BeforeProgressPublication;
    internal static AsyncLocal<string?> DisposedInApplyForTest => ProposalApplyRunner.DisposedInApplyForTest;

    /// <summary>What one pass over a project's unrecorded Applies did.</summary>
    /// <param name="Recorded">Proposals whose Receipt was recorded from the project's applied log.</param>
    /// <param name="Unresolved">Proposals the log holds for different content, which stay unrecorded.</param>
    public sealed record UnrecordedAppliesResult(int Recorded, int Unresolved);

    public static CommandOutcome<UnrecordedAppliesResult> RecordUnrecordedApplies(
        string fwDataPath, string productVersion) =>
        ProposalApplyRunner.RecordUnrecordedApplies(fwDataPath, productVersion);

    internal static IReadOnlyList<string> CandidateAssessmentIds(
        IReadOnlyList<AssessmentRecord> headers, string intentDigest) =>
        ProposalApplyRunner.CandidateAssessmentIds(headers, intentDigest);

    internal static IReadOnlyList<ProposalApplyRunner.CandidateTrial> GroupByTrial(IReadOnlyList<string> idsNewestFirst,
        IReadOnlyList<Trials.RecordedTrial> trials, IReadOnlySet<string> storedIds) =>
        ProposalApplyRunner.GroupByTrial(idsNewestFirst, trials, storedIds);

    internal const int MaxCandidatesRead = ProposalApplyRunner.MaxCandidatesRead;

    internal static ProposalApplyRunner.CandidateChoice ChooseCandidate(
        IReadOnlyList<ProposalApplyRunner.CandidateTrial> trialsNewestFirst,
        Func<string, AssessmentRecord> load,
        Func<AssessmentRecord?, IReadOnlyCollection<string>, Readiness.Decision> evaluate,
        IReadOnlyCollection<string> changedWords) =>
        ProposalApplyRunner.ChooseCandidate(trialsNewestFirst, load, evaluate, changedWords);

    internal static string DescribeCandidate(AssessmentRecord? candidate, int considered, int unread = 0,
        int judgedTogether = 1, bool countsTrials = false) =>
        ProposalApplyRunner.DescribeCandidate(candidate, considered, unread, judgedTogether, countsTrials);

    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRun(
        MotifDatabase database, ProjectLocator project, string proposalJson, ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal) =>
        ProposalApplyRunner.FindCurrentBoundDryRun(database, project, proposalJson, manifest, proposal);

    internal static bool EffectDigestIsStale(SIL.Motif.Model.DryRun.DryRun dryRun) =>
        ProposalApplyRunner.EffectDigestIsStale(dryRun);

    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRun(
        MotifDatabase database, ProjectLocator project, string proposalJson, ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal, out bool digestStale, ICollection<string>? unreadable = null) =>
        ProposalApplyRunner.FindCurrentBoundDryRun(database, project, proposalJson, manifest, proposal, out digestStale, unreadable);

    internal static SIL.Motif.Model.DryRun.DryRun? FindCurrentBoundDryRunByDigest(
        MotifDatabase database, ProjectLocator project, string? expectedContentDigest, ManifestDocument manifest,
        SIL.Motif.Contract.Model.Proposal proposal, out bool digestStale, ICollection<string>? unreadable = null) =>
        ProposalApplyRunner.FindCurrentBoundDryRunByDigest(database, project, expectedContentDigest, manifest, proposal, out digestStale, unreadable);

    internal static SIL.Motif.Model.DryRun.DryRun? FindNewestDryRun(
        MotifDatabase database, ProjectLocator project, string proposalId, string currentIntentDigest,
        string? proposalJson, SIL.Motif.Model.DryRun.BoundDryRunAnchor? boundAnchor,
        out bool digestStale, ICollection<string>? unreadable = null, Func<string, string?>? readDryRunJson = null) =>
        ProposalApplyRunner.FindNewestDryRun(database, project, proposalId, currentIntentDigest, proposalJson,
            boundAnchor, out digestStale, unreadable, readDryRunJson);

    internal static SIL.Motif.Model.DryRun.DryRun? FindAnchoredDryRun(
        MotifDatabase database, ProjectLocator project, ManifestDocument manifest) =>
        ProposalApplyRunner.FindAnchoredDryRun(database, project, manifest);

    internal static SIL.Motif.Model.DryRun.DryRun? FindTrialBoundDryRun(
        MotifDatabase database, ProjectLocator project, CanonicalId proposalId, ManifestDocument manifest,
        string? parserPath = null, Trials.TrialRead? known = null) =>
        ProposalApplyRunner.FindTrialBoundDryRun(database, project, proposalId, manifest, parserPath, known);

    internal static SIL.Motif.Model.DryRun.DryRun? TrialDryRun(
        MotifDatabase database, ProjectLocator project, CanonicalId proposalId, string? parserPath = null) =>
        ProposalApplyRunner.TrialDryRun(database, project, proposalId, parserPath);

    internal static SIL.Motif.Model.DryRun.DryRun? BoundDryRunOf(Trials.TrialRead read) =>
        ProposalApplyRunner.BoundDryRunOf(read);

    internal static bool AssessmentUsesCurrentBaseline(BaselineRepository baselines, string projectKey,
        AssessmentRecord? assessment) =>
        ProposalApplyRunner.AssessmentUsesCurrentBaseline(baselines, projectKey, assessment);

    internal static string? ReadAppliedDigest(string parserPath, string path, string label,
        CancellationToken cancellationToken) =>
        ProposalApplyRunner.ReadAppliedDigest(parserPath, path, label, cancellationToken);

    internal static IReadOnlyCollection<string> ChangedWords(SIL.Motif.Contract.Model.Proposal proposal) =>
        ProposalApplyRunner.ChangedWords(proposal);

    internal static IEnumerable<string> ChangedWords(JsonElement? extension) =>
        ProposalApplyRunner.ChangedWords(extension);

    internal static IReadOnlyCollection<string> TrialScopeWords(SIL.Motif.Contract.Model.Proposal proposal) =>
        ProposalApplyRunner.TrialScopeWords(proposal);

    internal static Refusal? ClosedStatusRefusal(ProposalRecord record, string id) =>
        ProposalApplyRunner.ClosedStatusRefusal(record, id);

    internal static Refusal AppliedContentMismatchRefusal(ProjectLocator project, string id,
        AppliedContentMismatchException mismatch) =>
        ProposalApplyRunner.AppliedContentMismatchRefusal(project, id, mismatch);

    internal static Refusal DryRunMissingRefusal(string id) =>
        ProposalApplyRunner.DryRunMissingRefusal(id);

    internal static Refusal ReconciliationNeededRefusal(ProjectLocator project, string id) =>
        ProposalApplyRunner.ReconciliationNeededRefusal(project, id);

    internal static Refusal AppliedNotInProjectRefusal(string id) =>
        ProposalApplyRunner.AppliedNotInProjectRefusal(id);

    internal static Refusal? AuthorizationRefusal(ApplyAuthorizationDecision authorization, ProjectLocator project,
        string id, bool applied, bool force) =>
        ProposalApplyRunner.AuthorizationRefusal(authorization, project, id, applied, force);

    internal static CommandOutcome<ApplyProjection> BuildApplyProjection(
        MotifDatabase database, ProjectLocator project, string proposalId, Actor actor, ProjectApplyLease? lease,
        bool force = false, ApplyAttribution? attribution = null, bool noBackground = false,
        CancellationToken cancellationToken = default, ApplyDryRunSource dryRunSource = ApplyDryRunSource.Trial,
        ProposalApplyRunner.OpenedApplyProject? opened = null, ApplyPreloaded? preloaded = null) =>
        ProposalApplyRunner.Commit(database, project, proposalId, actor, lease, force, attribution,
            noBackground, cancellationToken, dryRunSource, opened, preloaded);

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

    // Lets a test fail deterministically right after a Draft save succeeds.
    internal static readonly AsyncLocal<Action<string>?> AfterDraftSave = new();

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

    internal static FailureReason ReasonFor(Exception exception) => ProjectOpenCommand.ReasonFor(exception);
}
