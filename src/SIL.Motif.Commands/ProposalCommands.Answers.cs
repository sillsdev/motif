using SIL.LCModel;
using SIL.Motif.Contract.Parsing;
using System.Text.Json;
using SIL.Motif.Commands.Review;
using SIL.Motif.Projection;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Commands.Decisions;
using SIL.Motif.Commands.Records;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.HandAnalysis;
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
        IReadOnlyList<AnswerIntent> intents, Actor actor, bool autonomous = false)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return ProjectStoreCommand.Run(path, version, (database, project) =>
        {
            var assistant = autonomous || actor.IsAgent;
            var session = new AnswerSession(database, project, draftName, assistant);
            var outcome = ComposeStepsIntoDraft(database, project, draftName, [.. intents.Select(session.Step)], actor, autonomous: assistant);
            if (!outcome.Succeeded) return CommandOutcome<ComposedOperationsResponse>.Refused(outcome.Refusal!);
            var all = outcome.Value!;
            return CommandOutcome<ComposedOperationsResponse>.Success(all[^1] with
            {
                Operations = [.. all.SelectMany(item => item.Operations)],
            });
        });
    }

    // An agent never stages, copies or clears an approval or a spelling status; operation kinds decide.
    internal static Refusal? AgentApprovalRefusal(IEnumerable<OperationEnvelope> operations)
    {
        var spelling = operations.FirstOrDefault(operation => operation.Kind is WfiWordformSpellingStatusOperationKinds.SetSpellingStatus or
            WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus);
        if (spelling is not null)
            return new Refusal(RefusalCodes.ComposeSpellingPersonOnly, FailureReason.Refused,
                "Only a person marks or clears a misspelling in FieldWorks: this call would stage " + spelling.Kind + ". " +
                "Record a word that misspells another with `wordform dispose --draft <name> --as misspelling --intended <form> --evidence <text>` " +
                "(MCP: motif_wordform_dispose), or answer a change of the newest Trial: {\"decision\":\"misspelled\",\"change\":\"<changeId>\"}. " +
                "A person can run this verb without --autonomous.");
        var approval = operations.FirstOrDefault(IsApprovalOperation);
        if (approval is null) return null;
        return new Refusal(RefusalCodes.ComposeApprovePersonOnly, FailureReason.Refused,
            "Only a person approves words: this call would stage " + approval.Kind + ", a change to the default user's approval. " +
            "Run the verb as a person, without --autonomous, or answer a change of the newest Trial: " +
            "{\"decision\":\"approve\",\"change\":\"<changeId>\"}.");
    }

    // The operation kinds only a person stages, approvals and spelling statuses; one in a Proposal is a person's.
    internal static bool IsApprovalOperation(OperationEnvelope operation) =>
        operation.Kind is WfiAnalysisOperationKinds.AddRefEvaluations or WfiAnalysisOperationKinds.RemoveRefEvaluations or
            ScriptureApprovalOperationKinds.Approve or ScriptureApprovalOperationKinds.Clear or SIL.Motif.Runner.Operations.GuidePatternOperationKinds.Approve or
            WfiWordformSpellingStatusOperationKinds.SetSpellingStatus or WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus ||
        WritesApprovalsField(operation) || IsPersonAnswer(operation);

    /// <summary>
    /// A HumanOnly command, run by an agent, is refused from the catalog's own classification. Apply is the named
    /// exception: an agent may apply, except a Proposal holding a person's approvals.
    /// </summary>
    public static Refusal? AgentHumanOnlyRefusal(SIL.Motif.Commands.Catalog.CommandDescriptor command, Actor actor) =>
        AgentHumanOnlyRefusal(command, actor, DeclaredComposerAgent);

    // Either the definition or the catalog makes a composer person-only, whatever a stale index says.
    internal static Refusal? AgentHumanOnlyRefusal(SIL.Motif.Commands.Catalog.CommandDescriptor command, Actor actor,
        Func<string, SIL.Motif.Commands.Catalog.AgentClass?> declaredByDefinition)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.IsAgent || command.Name is "apply --proposal" or "apply --all-pending") return null;
        if (command.Agent != SIL.Motif.Commands.Catalog.AgentClass.HumanOnly &&
            declaredByDefinition(command.Name) != SIL.Motif.Commands.Catalog.AgentClass.HumanOnly) return null;
        return PersonOnlyRefusal(command.Name);
    }

    // Every staged step passes this, whichever command or tool built it.
    private static Refusal? PersonOnlyStepRefusal(IEnumerable<ComposeStep> steps, bool agent) => !agent ? null : steps
        .SelectMany(StepVerbs)
        .Select(verb => PersonOnlyComposerRefusal(verb, agent))
        .FirstOrDefault(refusal => refusal is not null);

    private static IEnumerable<string> StepVerbs(ComposeStep step)
    {
        if (step.Verb is { } verb) yield return verb;
        else if (SIL.Motif.Commands.Catalog.ComposerIndex.All
            .FirstOrDefault(composer => composer.Composer == step.Composer)?.Verb is { } owned)
            yield return owned;
        if (step.RunsComposers is { } runs)
            foreach (var run in runs) yield return run;
    }

    // For a route that knows which composers it runs before it loads or writes anything.
    internal static Refusal? PersonOnlyComposersRefusal(IEnumerable<string> verbs, bool agent) => !agent ? null : verbs
        .Select(verb => PersonOnlyComposerRefusal(verb, agent))
        .FirstOrDefault(refusal => refusal is not null);

    // For a route that knows its composer before it loads or writes anything.
    internal static Refusal? PersonOnlyComposerRefusal(string verb, bool agent) =>
        agent && (DeclaredComposerAgent(verb) == SIL.Motif.Commands.Catalog.AgentClass.HumanOnly ||
            SIL.Motif.Commands.Catalog.ComposerIndex.ByVerb.GetValueOrDefault(verb)?.Agent ==
                SIL.Motif.Commands.Catalog.AgentClass.HumanOnly)
            ? PersonOnlyRefusal(verb)
            : null;

    private static Refusal PersonOnlyRefusal(string name) => new(RefusalCodes.AgentHumanOnly, FailureReason.Refused,
        "'" + name + "' is person-only: an agent (MCP, MOTIF_AUTONOMOUS or --autonomous) never runs it. " +
        "Ask the person to run it without --autonomous.");

    internal static SIL.Motif.Commands.Catalog.AgentClass? DeclaredComposerAgent(string verb) =>
        MadeUpPersonOnlyVerb.Value == verb ? SIL.Motif.Commands.Catalog.AgentClass.HumanOnly
        : SIL.Motif.Commands.Catalog.ComposerIndex.ByVerb.ContainsKey(verb) ? DraftComposers.GetValueOrDefault(verb)?.Exposure?.Agent
        : null;

    // Lets a test make one more composer person-only on its own flow; it cannot lift a real mark.
    internal static readonly AsyncLocal<string?> MadeUpPersonOnlyVerb = new();

    private static void RefuseAgentApprovals(IReadOnlyList<OperationEnvelope> operations)
    {
        if (AgentApprovalRefusal(operations) is { } refusal)
            throw new AnswerRefusal(refusal.Code, refusal.Reason, refusal.Message);
    }

    // A generic write to the approvals field is an approval written by hand; the name compares without case.
    private static bool WritesApprovalsField(OperationEnvelope operation) =>
        operation.Kind.StartsWith("customField/", StringComparison.Ordinal) && operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("field", out var field) && field.ValueKind == JsonValueKind.String &&
        field.GetString()!.EndsWith(SIL.Motif.Runner.Operations.ScriptureApprovalFields.ApprovalsField, StringComparison.OrdinalIgnoreCase);

    // A person's Answer (approve, disapprove or promote) is a person's opinion; Apply stores it as one.
    private static bool IsPersonAnswer(OperationEnvelope operation) =>
        operation.Kind == SIL.Motif.Contract.Model.AnswerOperations.RecordKind && operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("by", out var by) && by.ValueKind == JsonValueKind.String &&
        by.GetString() == SIL.Motif.Contract.Model.AnswerAuthors.Person;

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
        private readonly Lazy<(string ProposalId, IReadOnlyList<TrialChange> Changes)> _trial = new(() =>
        {
            var repository = new ProposalRepository(database);
            if (!TryLoadDraft(repository, draftName, out var draft, out _))
                throw new InvalidOperationException($"No Draft named '{draftName}'.");
            var forms = TrialReadingDelta.NewestTrialForms(database, project, draft.ProposalId)
                ?? throw new AnswerRefusal(RefusalCodes.AnalysisDecisionChangeNotInTrial, FailureReason.Refused,
                    "The Proposal has no Trial to answer. Run: " + SIL.Motif.Commands.Queries.TrialAdvice.Command(project.FullFwDataPath, draft.ProposalId) + ", then answer the changes it reports.",
                    new Dictionary<string, string> { ["draftName"] = draftName });
            return (draft.ProposalId, TrialChange.Of(forms));
        });

        internal bool Assistant => assistant;

        private readonly CorpusWordOpinionRepository _corpus = new(database);
        private readonly string _by = assistant ? AnswerAuthors.Assistant : AnswerAuthors.Person;
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<LcmCache, IReadOnlyDictionary<string, ProjectDisposition>> _dispositions = new();
        private readonly Lazy<AppliedParagraphs> _applied = new(() => new AppliedParagraphs(AppliedParagraphs.ReadFrom(database)));

        internal ComposeStep Step(AnswerIntent intent)
        {
            var selected = new Lazy<IReadOnlyList<TrialChange>>(() => AnswerComposer.Select(_trial.Value.Changes, intent));
            var authored = JsonSerializer.SerializeToElement(new
            {
                by = _by, change = intent.Change, group = intent.Group, answer = intent.Decision ?? AnswerRecord.Promote,
            });
            return new ComposeStep(EditAnalysisDecisionVerb, "AnswerChange",
                (cache, _) =>
                {
                    var built = selected.Value.Select(change => AnswerComposer.Build(cache, change, intent, assistant,
                        item => StoredOpinion(item, CorpusWordOpinionAgents.Person),
                        item => StoredOpinion(item, CorpusWordOpinionAgents.Assistant),
                        null, PendingCorrection, item => StandingDisposition(cache, item), PersonApprovesAny,
                        deferSpellingStatus: true)).ToArray();
                    var operations = built.SelectMany(answer => answer.Operations).ToList();
                    var misspelled = built.Select(answer => answer.Misspelled).OfType<PendingMisspelled>().ToArray();
                    if (misspelled.Length > 0) operations.AddRange(StageMisspelled(cache, misspelled));
                    return (authored, operations);
                },
                ReplacePrevious: (_, operation) => ShouldReplace(operation, selected.Value),
                Authored: authored, Independent: true,
                // An answer records an opinion on a question and changes no grammar, so it cites no Guide section.
                CitesGuide: false);
        }

        // Keeps a shared creation when another unreplaced operation depends on it.
        private bool ShouldReplace(OperationEnvelope operation, IReadOnlyList<TrialChange> changes)
        {
            if (!changes.Any(change => AnswerOperations.ReplacedBy(operation, change.Id, _by))) return false;
            if (operation.Kind is not (LangProjectTextsOperationKinds.Create or LangProjectWordformsOperationKinds.Create))
                return true;
            var id = operation.OperationId;
            return !DraftOperations().Any(other =>
                other.OperationId != id &&
                other.DependsOn.Any(dep => dep.OperationId == id) &&
                !changes.Any(change => AnswerOperations.ReplacedBy(other, change.Id, _by)));
        }

        // The word's standing disposition in the project, read once per cache instance.
        private ProjectDisposition? StandingDisposition(LcmCache cache, TrialChange change) =>
            _dispositions.GetValue(cache, ProjectDispositions.Read).GetValueOrDefault(WordTypeKey.Of(change.Word));

        // Batches misspelled Answers into one intent; marks per-Answer ops and leaves shared ones unmarked.
        private IReadOnlyList<OperationEnvelope> StageMisspelled(LcmCache cache,
            IReadOnlyList<PendingMisspelled> misspelled)
        {
            using var spare = new ComposingScratch(project.FullFwDataPath);
            var ws = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
            var tag = cache.ServiceLocator.WritingSystemManager.Get(cache.WritingSystemFactory.GetWsFromStr(ws)).Id;
            var vernacular = cache.WritingSystemFactory.GetWsFromStr(ws);
            var wordforms = cache.ServiceLocator.GetInstance<IWfiWordformRepository>();
            var unique = misspelled.GroupBy(item => WordTypeKey.Of(item.Change.Word), StringComparer.Ordinal)
                .Select(group => group.First()).ToArray();
            var decisions = unique.Select(item =>
            {
                var reason = item.Rationale ?? $"Answer recorded in Proposal {_trial.Value.ProposalId}.";
                return new MotifDecision(DerivedIdentity.Derive("answer-decision", item.Change.Id, _by).Value,
                    item.Change.Word, MotifTagKind.Misspelled, assistant, DateTimeOffset.UtcNow,
                    IntendedForm: item.Intended, Reason: reason, Source: "project");
            }).ToArray();
            var plan = spare.After([], scratch => MotifDecisionComposer.Build(cache, scratch,
                new MotifDecisionIntent("project", ws, decisions,
                    WrittenBefore: _applied.Value.Written, NotesBefore: _applied.Value.Notes)));
            if (plan.OutsideGenre is { } text)
                throw new AnswerRefusal(RefusalCodes.TextMotifGenreMissing, FailureReason.Refused,
                    $"Decisions Text {text.Value} is no longer in the Genre \"{MotifGenre.Name}\", so nothing was staged.");
            var markerByWordform = new Dictionary<CanonicalId, JsonElement>(CanonicalId.ByGuid);
            foreach (var item in unique)
            {
                var form = MotifNote.Clean(item.Change.Word);
                var id = wordforms.TryGetObject(SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, vernacular), out var found)
                    ? CanonicalId.FromGuid(found.Guid)
                    : AuthorWordformComposer.IdentityOf(tag, form);
                markerByWordform[id] = item.Marker;
            }
            var single = unique.Length == 1 ? unique[0].Marker : (JsonElement?)null;
            return [.. plan.Operations.Select(operation =>
            {
                if (operation.Kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus &&
                    operation.Target is { } target && markerByWordform.TryGetValue(target, out var wordMarker))
                    return AnswerComposer.Marked(operation, wordMarker);
                if (single is { } marker && operation.Kind is LangProjectTextsOperationKinds.Create
                        or LangProjectTextsAppendOperationKinds.Append or LangProjectTextsTagOperationKinds.Add
                        or LangProjectWordformsOperationKinds.Create)
                    return AnswerComposer.Marked(operation, marker);
                return operation;
            })];
        }

        private IReadOnlyList<OperationEnvelope> DraftOperations()
        {
            var record = new ProposalRepository(database).GetDraft(draftName);
            if (record.ProposalJson is not { } json) return [];
            return ProposalJsonParser.Parse(BuildProposalJson(DeserializeDraft(json))).Operations;
        }

        // Whether a person approves any Reading of the word: in the Motif store or an unapplied Answer of this Draft.
        private bool PersonApprovesAny(TrialChange change)
        {
            var key = SIL.Motif.Contract.Dispositions.WordTypeKey.Of(change.Word);
            return _corpus.Standing([key]).GetValueOrDefault(key)?
                .Any(row => row.Agent == CorpusWordOpinionAgents.Person && row.Decision == AnswerDecisions.Approve) == true ||
                DraftAnswers().Any(item => item.By == AnswerAuthors.Person && item.Decision == AnswerDecisions.Approve &&
                    string.Equals(item.Word, change.Word.Normalize(System.Text.NormalizationForm.FormC), StringComparison.Ordinal));
        }

        // The Answers the Draft holds now.
        private IEnumerable<AnswerRecord> DraftAnswers()
        {
            var record = new ProposalRepository(database).GetDraft(draftName);
            if (record.ProposalJson is not { } json) return [];
            return AnswerOperations.Records(ProposalJsonParser.Parse(BuildProposalJson(DeserializeDraft(json))));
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
