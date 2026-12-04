using SIL.LCModel;
using SIL.Motif.Contract.Parsing;
using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Projection;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    private const string EditAnalysisDecisionVerb = "compose-edit-analysis-decision";

    /// <summary>
    /// Records Answers about changes of the Proposal's newest Trial in a Draft. A person's Answer becomes the default user's
    /// evaluation at Apply; the assistant's becomes an evaluation by the Motif assistant agent.
    /// </summary>
    internal static CommandOutcome<ComposedOperationsResponse> ComposeAnswers(string path, string version, string draftName,
        IReadOnlyList<AnswerIntent> intents, bool assistant) =>
        ProjectStoreCommand.Run(path, version, (database, project) =>
        {
            assistant |= IsAgentCall;
            var session = new AnswerSession(database, project, draftName, assistant);
            var outcome = ComposeStepsIntoDraft(database, project, draftName, [.. intents.Select(session.Step)], agent: assistant);
            if (!outcome.Succeeded) return CommandOutcome<ComposedOperationsResponse>.Refused(outcome.Refusal!);
            var all = outcome.Value!;
            return CommandOutcome<ComposedOperationsResponse>.Success(all[^1] with
            {
                Operations = [.. all.SelectMany(item => item.Operations)],
            });
        });

    /// <summary>Whether an agent is calling: over MCP, or at the CLI with --autonomous.</summary>
    private static bool IsAgentCall => SIL.Motif.Host.CallerIdentity.IsAgent;

    // An agent never stages or copies the default user's evaluation or a Source occurrence approval.
    internal static Refusal? AgentApprovalRefusal(IEnumerable<OperationEnvelope> operations, LcmCache? cache)
    {
        var approval = operations.FirstOrDefault(operation => operation.Kind is WfiAnalysisOperationKinds.AddRefEvaluations or
            WfiAnalysisOperationKinds.RemoveRefEvaluations or ScriptureApprovalOperationKinds.Approve ||
            WritesApprovalsField(operation) || IsPersonAnswer(operation) ||
            cache is not null && WritesApprovalsItem(operation, cache));
        if (approval is null) return null;
        return new Refusal(RefusalCodes.ComposeApprovePersonOnly, FailureReason.Refused,
            "Only a person approves words: this call would stage " + approval.Kind + ", the default user's approval. " +
            "Run the verb as a person, without --autonomous, or answer a change of the newest Trial: " +
            "{\"decision\":\"approve\",\"change\":\"<changeId>\"}.");
    }

    private static void RefuseAgentApprovals(IReadOnlyList<OperationEnvelope> operations, LcmCache cache)
    {
        if (AgentApprovalRefusal(operations, cache) is { } refusal)
            throw new AnswerRefusal(refusal.Code, refusal.Reason, refusal.Message);
    }

    // A generic write to the approvals field is an approval written by hand.
    private static bool WritesApprovalsField(OperationEnvelope operation) =>
        operation.Kind.StartsWith("customField/", StringComparison.Ordinal) && operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("field", out var field) && field.ValueKind == JsonValueKind.String &&
        field.GetString()!.EndsWith(SIL.Motif.Runner.Operations.ScriptureApprovalFields.ApprovalsField, StringComparison.Ordinal);

    // A person's Answer (approve, disapprove or endorse) is a person's opinion; Apply stores it as one.
    private static bool IsPersonAnswer(OperationEnvelope operation) =>
        operation.Kind == SIL.Motif.Contract.Model.AnswerOperations.RecordKind && operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("by", out var by) && by.ValueKind == JsonValueKind.String &&
        by.GetString() == SIL.Motif.Contract.Model.AnswerAuthors.Person;

    // An operation on an approvals sub-item (an Item in the approvals list) edits an approval.
    private static bool WritesApprovalsItem(OperationEnvelope operation, LcmCache cache)
    {
        foreach (var id in new[] { operation.Target, operation.EntityId })
            if (id is { } known && cache.ServiceLocator.ObjectRepository.TryGetObject(known.ToGuid(), out var found) &&
                found is ICmPossibility { Description: { } description } &&
                description.get_String(cache.DefaultAnalWs).Text == SIL.Motif.Runner.Operations.ScriptureApprovalFields.ItemDescription)
                return true;
        return false;
    }

    // An Answer intent of the decision verb becomes an Answer step; any other intent goes to its composer.
    private static bool TryAnswerStep(AnswerSession? answers, string verb, JsonElement intent, out ComposeStep step)
    {
        step = null!;
        if (answers is null || verb != EditAnalysisDecisionVerb || !AnswerIntentParser.IsAnswer(intent)) return false;
        step = answers.Step(AnswerIntentParser.Parse(intent));
        return true;
    }

    /// <summary>The Trial an Answer is judged against, read once and only when a step runs.</summary>
    private sealed class AnswerSession(MotifDatabase database, ProjectLocator project, string draftName, bool assistant)
    {

        private readonly Lazy<IReadOnlyList<TrialChange>> _trial = new(() =>
        {
            var repository = new ProposalRepository(database);
            if (!TryLoadDraft(repository, draftName, out var draft, out _))
                throw new InvalidOperationException($"No Draft named '{draftName}'.");
            var forms = TrialReadingDelta.NewestTrialForms(database, project, draft.ProposalId)
                ?? throw new AnswerRefusal(RefusalCodes.AnalysisDecisionChangeNotInTrial, FailureReason.Refused,
                    "The Proposal has no Trial to answer. Run a Trial, then answer the changes it reports.",
                    new Dictionary<string, string> { ["draftName"] = draftName });
            return TrialChange.Of(forms);
        });

        internal bool Assistant => assistant;

        private readonly CorpusWordOpinionRepository _corpus = new(database);
        private readonly string _by = assistant ? AnswerAuthors.Assistant : AnswerAuthors.Person;

        internal ComposeStep Step(AnswerIntent intent)
        {
            var selected = new Lazy<IReadOnlyList<TrialChange>>(() => AnswerComposer.Select(_trial.Value, intent));
            var authored = JsonSerializer.SerializeToElement(new
            {
                by = _by, change = intent.Change, group = intent.Group, answer = intent.Decision ?? AnswerRecord.Endorse,
            });
            return new ComposeStep(EditAnalysisDecisionVerb, "AnswerChange",
                (cache, _) => (authored, [.. selected.Value.SelectMany(change => AnswerComposer.Build(cache, change, intent, assistant,
                    item => StoredOpinion(item, CorpusWordOpinionAgents.Person), item => StoredOpinion(item, CorpusWordOpinionAgents.Assistant), null, PendingCorrection, StandingDisposition, PersonApprovesAny).Operations)]),
                ReplacePrevious: (_, operation) => selected.Value.Any(change => AnswerOperations.ReplacedBy(operation, change.Id, _by)),
                Authored: authored, Independent: true);
        }

        // The word's standing disposition in the Motif store.
        private WordTypeDisposition? StandingDisposition(TrialChange change) => new WordTypeDispositionRepository(database).Get(change.Word);

        // Whether a person's standing decision approves any Reading of the change's word in the Motif store.
        private bool PersonApprovesAny(TrialChange change)
        {
            var key = SIL.Motif.Contract.Dispositions.WordTypeKey.Of(change.Word);
            return _corpus.Standing([key]).GetValueOrDefault(key)?
                .Any(row => row.Agent == CorpusWordOpinionAgents.Person && row.Decision == AnswerDecisions.Approve) == true;
        }

        // The assistant's pending Correction of a change in the Draft as it stands, which a person's Answer settles.
        private AnswerRecord? PendingCorrection(TrialChange change)
        {
            var record = new ProposalRepository(database).GetDraft(draftName);
            if (record.ProposalJson is not { } json) return null;
            var envelope = ProposalJsonParser.Parse(BuildProposalJson(DeserializeDraft(json)));
            return AnswerOperations.Records(envelope).FirstOrDefault(item => item.Change == change.Id && item.By == AnswerAuthors.Assistant && item.Correction);
        }

        // The standing decision of one agent on a word the project does not hold, from the Motif store.
        private string? StoredOpinion(TrialChange change, string agent)
        {
            var key = SIL.Motif.Contract.Dispositions.WordTypeKey.Of(change.Word);
            var signature = JsonSerializer.Serialize(change.Signature);
            return _corpus.Standing([key]).GetValueOrDefault(key)?
                .FirstOrDefault(row => row.Agent == agent && row.Signature == signature)?.Decision;
        }
    }
}
