using SIL.Motif.Projection;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Answers;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Retirement;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Retirement;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Projection.Retirement;
using SIL.Motif.Projection.Store;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Commands.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

public static partial class ProposalCommands
{
    /// <summary>
    /// Stages one human decision about an existing analysis or wordform in a Draft: approve, disapprove, return to
    /// unknown, or mark the spelling incorrect.
    /// </summary>
    /// <remarks>
    /// Closed input is <c>{ "decision": "approve|disapprove|unknown", "analysis": "&lt;id&gt;" }</c> or
    /// <c>{ "decision": "misspelled", "wordform": "&lt;id&gt;" }</c>, or
    /// <c>{ "decision": "add-reading", "wordform": "&lt;id&gt;", "morphs": [ { "form", "msa", "inflType" } ] }</c>,
    /// whose <see cref="ComposedOperationsResponse.CreatedObjects"/> entry names the new analysis for a later decision.
    /// </remarks>
    public static CommandOutcome<ComposedOperationsResponse> ComposeEditAnalysisDecision(
        ComposeEditAnalysisDecisionRequest request, Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (PersonOnlyComposerRefusal(EditAnalysisDecisionVerb, request.Autonomous || actor.IsAgent) is { } personOnly)
            return CommandOutcome<ComposedOperationsResponse>.Refused(personOnly);
        IReadOnlyList<AnswerIntent> answers;
        try
        {
            if (request.ChangesTsv is { } tsv) answers = AnswerTsv.Parse(tsv);
            else
            {
                using var document = JsonDocument.Parse(request.IntentJson);
                if (!AnswerIntentParser.IsAnswer(document.RootElement))
                    return ComposeIntentCore(new ComposeIntentRequest(request.FwDataPath, request.ProductVersion,
                        request.DraftName, EditAnalysisDecisionVerb, request.IntentJson, Autonomous: request.Autonomous), actor);
                answers = [AnswerIntentParser.Parse(document.RootElement)];
            }
        }
        catch (Exception ex) when (ex is JsonException or SIL.Motif.Contract.Parsing.ContractParseException)
        {
            return CommandOutcome<ComposedOperationsResponse>.Refused(DraftInvalid(ex.Message, ("draftName", request.DraftName)));
        }
        return ComposeAnswers(request.FwDataPath, request.ProductVersion, request.DraftName, answers, actor, request.Autonomous);
    }

    internal static CommandOutcome<ComposedOperationsResponse> ComposeRecordParsimonyDispositionFromFinding(
        MotifDatabase database,
        ProjectLocator project,
        RecordParsimonyDispositionFromFindingRequest request,
        ParsimonyReportResponse report,
        ParsimonyFinding finding,
        bool evidenceIsCurrent,
        Actor actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var repository = new ProposalRepository(database);
        if (!TryLoadDraft(repository, request.DraftName, out var draft, out _))
            return CommandOutcome<ComposedOperationsResponse>.Refused(DraftNotFound(request.DraftName));
        try
        {
            var staged = ProposalJsonParser.Parse(BuildProposalJson(draft)).Operations;
            var (intent, state) = ProjectReadCache.ReadSaved(project, (_, cache) =>
            {
                var created = ParsimonyFindingDispositionComposer.Create(cache, report, finding,
                    CanonicalId.Parse(request.RecordTypeId), request.Disposition,
                    request.Reason, request.Question);
                var projectId = CanonicalId.FromGuid(cache.LangProject.Guid).Value;
                if (actor.IsAgent && (ParsimonyDecisionIdentity.HasPersonRuling(cache, created) ||
                        ParsimonyDecisionIdentity.HasStagedPersonRuling(staged, projectId, created)))
                    return (created, DecisionState.PersonRulingProtected);
                var key = ParsimonyDecisionIdentity.KeyOf(created, projectId,
                    SIL.Motif.Contract.HumanJudgments.JudgmentActor.From(actor));
                if (ParsimonyDecisionIdentity.IsRecorded(cache, key)) return (created, DecisionState.Recorded);
                if (ParsimonyDecisionIdentity.IsStaged(staged, projectId, key)) return (created, DecisionState.Staged);
                return (created, DecisionState.New);
            });
            if (state == DecisionState.PersonRulingProtected)
                return CommandOutcome<ComposedOperationsResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.PersonRulingProtected, FailureReason.Refused,
                    "A person's Ruling already stands for this finding; an agent cannot override, revise, or retract it."));
            if (state == DecisionState.Recorded)
                return CommandOutcome<ComposedOperationsResponse>.Success(new ComposedOperationsResponse(
                    request.DraftName, "RecordParsimonyDisposition", [], draft.Operations.Count,
                    Outcome: "already-recorded"));
            if (!evidenceIsCurrent)
                return CommandOutcome<ComposedOperationsResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.ReportBaselineMismatch, FailureReason.Refused, ParsimonyCommands.ReportBaselineMismatch));
            if (state == DecisionState.Staged)
                return CommandOutcome<ComposedOperationsResponse>.Refused(new Refusal(
                    ParsimonyRefusalCodes.DecisionAlreadyStaged, FailureReason.Refused,
                    $"This decision is already staged in Draft '{request.DraftName}'."));

            return ComposeIntoDraft(database, project, request.DraftName, "RecordParsimonyDisposition", actor,
                (cache, proposalId) =>
                {
                    var input = ParsimonyDispositionAuthoring.ToAuthored(intent);
                    return (input, RecordParsimonyDispositionComposer.Build(cache, intent, proposalId,
                        SIL.Motif.Contract.HumanJudgments.JudgmentActor.From(actor)));
                });
        }
        catch (Exception exception) when (SqliteConnections.IsBusy(exception))
        {
            return CommandOutcome<ComposedOperationsResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(request.FwDataPath));
        }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)        {
            return CommandOutcome<ComposedOperationsResponse>.Refused(
                DraftInvalid(exception.Message, ("draftName", request.DraftName)));
        }
    }

    private enum DecisionState { New, Staged, Recorded, PersonRulingProtected }

    internal static CommandOutcome<ComposedOperationsResponse> ComposeRecordReviewedNegative(
        MotifDatabase database, ProjectLocator project, string draftName, string intentJson, Actor actor) =>
        ComposeJudgment(database, project, draftName, intentJson, "RecordReviewedNegative", actor,
            (cache, input, proposalId) => RecordReviewedNegativeComposer.Build(cache,
                RecordReviewedNegativeIntentParser.Parse(input), proposalId));

    internal static CommandOutcome<ComposedOperationsResponse> ComposeRetractReviewedNegative(
        MotifDatabase database, ProjectLocator project, string draftName, string intentJson, Actor actor) =>
        ComposeJudgment(database, project, draftName, intentJson, "RetractReviewedNegative", actor,
            (cache, input, proposalId) => RetractReviewedNegativeComposer.Build(cache,
                RetractReviewedNegativeIntentParser.Parse(input), proposalId));

    internal static CommandOutcome<ComposedOperationsResponse> ComposeReviseParsimonyDisposition(
        MotifDatabase database, ProjectLocator project, string draftName, string intentJson, Actor actor) =>
        ComposeJudgment(database, project, draftName, intentJson, "ReviseParsimonyDisposition", actor,
            (cache, input, proposalId) => ParsimonyDispositionRevisionComposer.BuildRevision(cache,
                ReviseParsimonyDispositionIntentParser.Parse(input), proposalId, actor));

    internal static CommandOutcome<ComposedOperationsResponse> ComposeRetractParsimonyDisposition(
        MotifDatabase database, ProjectLocator project, string draftName, string intentJson, Actor actor) =>
        ComposeJudgment(database, project, draftName, intentJson, "RetractParsimonyDisposition", actor,
            (cache, input, proposalId) => ParsimonyDispositionRevisionComposer.BuildRetraction(cache,
                RetractParsimonyDispositionIntentParser.Parse(input), proposalId, actor));

    private static CommandOutcome<ComposedOperationsResponse> ComposeJudgment(
        MotifDatabase database, ProjectLocator project, string draftName, string intentJson, string composer, Actor actor,
        Func<LcmCache, JsonElement, CanonicalId, IReadOnlyList<OperationEnvelope>> build)
    {
        ArgumentNullException.ThrowIfNull(actor);
        try
        {
            using var document = JsonDocument.Parse(intentJson);
            return ComposeIntoDraft(database, project, draftName, composer, actor, (cache, proposalId) =>
                (document.RootElement.Clone(), build(cache, document.RootElement, proposalId)));
        }
        catch (PersonRulingProtectedException exception)
        {
            return CommandOutcome<ComposedOperationsResponse>.Refused(new Refusal(
                ParsimonyRefusalCodes.PersonRulingProtected, FailureReason.Refused, exception.Message));
        }
        catch (Exception exception) when (SqliteConnections.IsBusy(exception))
        {
            return CommandOutcome<ComposedOperationsResponse>.Refused(ProjectStoreCommand.BusyBeforeSave(project.FullFwDataPath));
        }
        catch (Exception exception) when (exception is not ProjectWritingSystemsUnavailableException)        {
            return CommandOutcome<ComposedOperationsResponse>.Refused(
                DraftInvalid(exception.Message, ("draftName", draftName)));
        }
    }

    private static bool EditsCreatedNaturalClass(ComposeStep step, JsonElement input, HashSet<Guid> created) =>
        step.Verb == "compose-edit-natural-class" && input.ValueKind == JsonValueKind.Object &&
        input.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.String &&
        CanonicalId.TryParse(target.GetString(), out var id) && created.Contains(id.ToGuid());

    private static bool ReplacesNamedNaturalClassEdit(LcmCache cache, ComposeStep step, OperationEnvelope operation)
    {
        if (step.Verb != "compose-edit-natural-class" || step.Authored is not { } input ||
            input.ValueKind != JsonValueKind.Object || !input.TryGetProperty("target", out var target) ||
            target.ValueKind != JsonValueKind.String || CanonicalId.TryParse(target.GetString(), out _) ||
            operation.Target is not { } id || !EditNaturalClassDefinition.MatchesAuthoredSection(input, operation))
            return false;
        var naturalClass = cache.LangProject.PhonologicalDataOA.NaturalClassesOS
            .FirstOrDefault(candidate => candidate.Guid == id.ToGuid());
        return naturalClass is not null &&
            (SameReferenceName(naturalClass.Name.BestAnalysisAlternative.Text, target.GetString()!) ||
                SameReferenceName(naturalClass.Abbreviation.BestAnalysisAlternative.Text, target.GetString()!));
    }

    private static JsonElement ResolveSoundObjectNames(LcmCache cache, string verb, JsonElement authored)
    {
        if (verb is not ("compose-author-environment" or "compose-author-phonological-rule" or
            "compose-author-metathesis-rule" or "compose-edit-natural-class" or "compose-relink-natural-class") ||
            HasDuplicateSoundIntentProperties(authored) ||
            JsonNode.Parse(authored.GetRawText()) is not JsonObject intent) return authored;
        switch (verb)
        {
            case "compose-author-environment":
            case "compose-author-metathesis-rule":
                ResolveContextNaturalClassNames(cache, intent, "left", "right");
                foreach (var part in new[] { "leftSwitch", "middle", "rightSwitch" })
                    if (intent[part] is JsonObject switchItem)
                        ResolveReference(cache, switchItem, "naturalClass", NaturalClassReference);
                break;
            case "compose-author-phonological-rule":
                ResolveContextNaturalClassNames(cache, intent, "left", "right");
                if (intent["rightHandSides"] is JsonArray outcomes)
                    foreach (var outcome in outcomes.OfType<JsonObject>())
                        ResolveContextNaturalClassNames(cache, outcome, "left", "right");
                break;
            case "compose-edit-natural-class":
                ResolveReference(cache, intent, "target", NaturalClassReference);
                break;
            case "compose-relink-natural-class":
                ResolveReference(cache, intent, "source", NaturalClassReference);
                ResolveReference(cache, intent, "replacement", NaturalClassReference);
                ResolveEnvironmentNames(cache, intent);
                break;
        }
        using var normalized = JsonDocument.Parse(intent.ToJsonString());
        return normalized.RootElement.Clone();
    }

    private static bool HasDuplicateSoundIntentProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(HasDuplicateSoundIntentProperties);
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().Any(property => !names.Add(property.Name) ||
            HasDuplicateSoundIntentProperties(property.Value));
    }

    private static void ResolveContextNaturalClassNames(LcmCache cache, JsonObject intent, params string[] properties)
    {
        foreach (var property in properties)
            if (intent[property] is JsonArray contexts)
                foreach (var context in contexts.OfType<JsonObject>())
                    ResolveReference(cache, context, "naturalClass", NaturalClassReference);
    }

    private static void ResolveEnvironmentNames(LcmCache cache, JsonObject intent)
    {
        if (intent["environments"] is not JsonArray environments) return;
        foreach (var environment in environments.OfType<JsonObject>())
        {
            ResolveReference(cache, environment, "target", ResolveEnvironmentReference);
            ResolveContextNaturalClassNames(cache, environment, "expectedLeft", "expectedRight");
        }
    }

    private static void ResolveReference(LcmCache cache, JsonObject authored, string property,
        Func<LcmCache, string, string> resolver)
    {
        if (authored[property] is not JsonValue value || !value.TryGetValue<string>(out var reference) ||
            CanonicalId.TryParse(reference, out _)) return;
        authored[property] = resolver(cache, reference);
    }

    private static string NaturalClassReference(LcmCache cache, string reference) =>
        EditNaturalClassComposer.ResolveNaturalClassReference(cache, reference).Value;

    private static string ResolveEnvironmentReference(LcmCache cache, string reference)
    {
        var environments = cache.LangProject.PhonologicalDataOA.EnvironmentsOS.ToArray();
        var matches = environments.Where(environment => SameReferenceName(
            environment.Name.BestAnalysisAlternative.Text, reference)).ToArray();
        if (matches.Length == 1) return CanonicalId.FromGuid(matches[0].Guid).Value;

        var candidates = matches.Length > 0 ? matches : environments.Where(environment =>
            ContainsReferenceName(environment.Name.BestAnalysisAlternative.Text, reference)).ToArray();
        var fallback = candidates.Length == 0;
        if (fallback) candidates = environments;
        var ordered = candidates.OrderBy(environment => EnvironmentDisplayName(environment), StringComparer.Ordinal)
            .ThenBy(environment => environment.Guid);
        var candidateText = string.Join(", ", (fallback ? ordered.Take(12) : ordered)
            .Select(environment => $"{EnvironmentDisplayName(environment)} [{CanonicalId.FromGuid(environment.Guid).Value}]"));
        if (candidateText.Length == 0) candidateText = "none";
        var status = matches.Length == 0 ? "was not found" : "is ambiguous";
        var guidance = fallback ? $" Total: {candidates.Length}. Use motif_query(from=objects, where=class is environment) for the full list." : "";
        throw new InvalidOperationException(
            $"Environment reference '{reference}' {status}. Candidates: {candidateText}.{guidance}");
    }

    private static string EnvironmentDisplayName(IPhEnvironment environment)
    {
        var name = environment.Name.BestAnalysisAlternative.Text;
        return string.IsNullOrWhiteSpace(name) || name == "***"
            ? CanonicalId.FromGuid(environment.Guid).Value
            : name;
    }

    private static bool SameReferenceName(string? name, string reference) =>
        !string.IsNullOrWhiteSpace(name) && name != "***" && string.Equals(name.Normalize(NormalizationForm.FormD),
            reference.Normalize(NormalizationForm.FormD), StringComparison.OrdinalIgnoreCase);

    private static bool ContainsReferenceName(string? name, string reference) =>
        name is not null && name.Normalize(NormalizationForm.FormD).Contains(
            reference.Normalize(NormalizationForm.FormD), StringComparison.OrdinalIgnoreCase);

    // Canonical, so spacing and property order leave ids alone.
    private static string CanonicalOrRaw(JsonElement input)
    {
        try { return CanonicalJson.Canonicalize(input.GetRawText()); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException)
        { return input.GetRawText(); }
    }

    // A replay needs the intent as authored: its @labels seed the ids a step mints.
    private static JsonElement? AuthoredWhenChanged(ComposeStep step, JsonElement input) =>
        step.Authored is { } authored && CanonicalOrRaw(authored) != CanonicalOrRaw(input) ? authored : null;

    private static CommandOutcome<ComposedOperationsResponse> ComposeIntoDraft(
        MotifDatabase database,
        ProjectLocator project,
        string draftName,
        string composer,
        Actor actor,
        Func<LcmCache, CanonicalId, (JsonElement Input, IReadOnlyList<OperationEnvelope> Operations)> build) =>
        Single(ComposeStepsIntoDraft(database, project, draftName, [new ComposeStep(null, composer, build)], actor));

    private static CommandOutcome<ComposedOperationsResponse> Single(
        CommandOutcome<ComposedOperationsResponse[]> outcome) =>
        outcome.Succeeded
            ? CommandOutcome<ComposedOperationsResponse>.Success(outcome.Value![0])
            : CommandOutcome<ComposedOperationsResponse>.Refused(outcome.Refusal!);

    private static readonly JsonSerializerOptions ComposerProvenanceOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>One intent composed into a Draft; an Independent step bridges what it replaces.</summary>
    internal sealed record ComposeStep(
        string? Verb,
        string Composer,
        Func<LcmCache, CanonicalId, (JsonElement Input, IReadOnlyList<OperationEnvelope> Operations)> Build,
        Action<IReadOnlyList<OperationEnvelope>, JsonElement, IReadOnlyList<OperationEnvelope>>? ValidateAppend = null,
        Func<JsonElement, OperationEnvelope, bool>? ReplacePrevious = null,
        Func<LcmCache, JsonElement, IReadOnlyList<ComposedRelatedObject>?>? RelatedObjects = null,
        JsonElement? Authored = null,
        OperationCitation? Citation = null,
        string? Label = null,
        IComposerDefinition? Definition = null,
        bool ResolvePlacementLabels = false,
        bool Independent = false,
        PendingRowSpec? PendingRow = null,
        int? ExpandedFrom = null,
        string? Target = null,
        IReadOnlyList<string>? Guides = null,
        bool CitesGuide = false,
        IReadOnlyList<string>? RunsComposers = null)
    {
        // Guides replace the call's default sections; CitesGuide marks a grammar change.
        internal static ComposeStep From(IComposerDefinition composer, JsonElement authored,
            OperationCitation? citation = null, string? label = null, bool resolvePlacementLabels = false,
            IReadOnlyList<string>? guides = null) =>
            new(composer.Verb, composer.Composer,
                (cache, proposalId) => (authored, composer.Compose(cache, authored, proposalId, () => CanonicalId.Mint())),
                composer.ValidateAppend, composer.CanReplacePrevious ? composer.ReplacePrevious : null,
                composer.RelatedObjects, authored, citation, label, composer, resolvePlacementLabels,
                Guides: guides, CitesGuide: !GuideExemptComposers.Contains(composer.Verb, StringComparer.Ordinal));
    }

    private class ComposeStepException(int index, Exception inner) : Exception(inner.Message, inner)
    {
        public int Index { get; } = index;
    }

    // Every failed step of a batch, so one bad item does not hide the others.
    private sealed class ComposeStepFailures(IReadOnlyList<ComposeStepException> failures)
        : ComposeStepException(failures[0].Index, failures[0].InnerException!)
    {
        public IReadOnlyList<ComposeStepException> Failures { get; } = failures;
    }

    private static string DescribeStepFailure(IReadOnlyList<ComposeStep> steps, ComposeStepException failure) =>
        steps[failure.Index] is { ExpandedFrom: { } origin, Target: { } target } step
            ? $"Intent {failure.Index} ({step.Verb}, target '{target}' of forEach intent {origin}): {failure.Message}"
            : $"Intent {failure.Index} ({steps[failure.Index].Verb}): {failure.Message}";

    private static IReadOnlyList<PendingEntry> PendingEntriesOf(ProposalRecord other)
    {
        try
        {
            return DuplicateEntryGuard.PendingFrom(ProposalJsonParser.Parse(JobCommands.CanonicalProposalJson(other)).Operations,
                other.DraftName is { } name ? $"Draft '{name}'" : $"Proposal {other.ProposalId.Value}", other.ProposalId.Value);
        }
        catch (ContractParseException)
        {
            // A Proposal this build cannot read adds no entries to compare against.
            return [];
        }
    }

    private static HashSet<string> IdsOf(IEnumerable<OperationEnvelope> operations) =>
        operations.SelectMany(operation => new[] { operation.OperationId.Value, operation.EntityId?.Value, operation.Target?.Value }
            .OfType<string>()).ToHashSet(StringComparer.Ordinal);

    // Lets a test assert how many retained Draft operations are replayed into the scratch cache.
    internal static readonly AsyncLocal<Action<int>?> OnPreparedOperations = new();

    /// <summary>Composes every step from one copy and one cache load; saves all of them or none.</summary>
    internal static CommandOutcome<ComposedOperationsResponse[]> ComposeStepsIntoDraft(
        MotifDatabase? database, ProjectLocator project, string draftName, IReadOnlyList<ComposeStep> steps,
        Actor actor,
        bool describeBatchFailure = false, IReadOnlyList<string>? remove = null, List<ComposeAdvisory>? advisories = null,
        bool validateOnly = false, bool autonomous = false, List<ComposeAdvisory>? entryWarnings = null,
        bool unsaved = false, Func<OperationEnvelope, bool>? prepareFilter = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var isAgent = autonomous || actor.IsAgent;
        if (PersonOnlyStepRefusal(steps, isAgent) is { } personOnly)
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(personOnly);
        // Only an unsaved compose can run without a store: it reads a project that has none yet as an empty one.
        if (database is null && !unsaved) throw new ArgumentNullException(nameof(database));
        using var composeScope = database is null ? null : ComposeProjectScope.Ensure(database, project);
        var saved = false;
        var savedOperationCount = 0;
        try
        {
            var repository = database is null ? null : new ProposalRepository(database);
            // An unsaved Draft is an empty one that nothing keeps, so a report passes the checks a Draft would.
            DraftDocument draft;
            var loadedJson = "";
            if (unsaved)
            {
                validateOnly = true;
                draft = new DraftDocument
                {
                    ProposalId = CanonicalId.Mint().Value,
                    ContractVersions = new Dictionary<string, string>(),
                    Requires = new List<string>(),
                    Operations = new List<DraftOperation>(),
                };
            }
            else if (!TryLoadDraft(repository!, draftName, out draft, out loadedJson))
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(DraftNotFound(draftName));
            // A removed operation's ids stay taken, so a step re-added in the same call never gets them back.
            var removedIds = remove is { Count: > 0 }
                ? ProposalJsonParser.Parse(BuildProposalJson(draft)).Operations
                    .SelectMany(operation => new[] { operation.OperationId.Value, operation.EntityId?.Value }.OfType<string>())
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            var pendingChanges = !unsaved && IsPendingChanges(repository!, draft);
            // The removal is made on the loaded copy, so the one save below keeps it or drops it with the steps.
            string[]? unknownAuthor = null;
            if (remove is { Count: > 0 } && RemoveFromDraft(
                    draft, draftName, remove, false, isAgent, pendingChanges, project, out _, out _, out unknownAuthor) is { } removal)
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(removal);
            var previous = ProposalJsonParser.Parse(BuildProposalJson(draft));
            var proposalId = CanonicalId.Parse(draft.ProposalId);
            var createdNaturalClasses = previous.Operations
                .Where(operation => operation.Kind == PhPhonDataNaturalClassesOperationKinds.Create)
                .Select(operation => operation.EntityId!.Value.ToGuid()).ToHashSet();
            var cancelledCreationMembers = new HashSet<string>(StringComparer.Ordinal);
            var declaredLabels = steps.Select((step, index) => (step.Label, index))
                .Where(item => item.Label is not null)
                .ToDictionary(item => item.Label!, item => item.index, StringComparer.Ordinal);
            var earlierProvenance = draft.ComposerProvenance.ToArray();
            var recordedIdentities = new RecordedIdentities(steps, draft.ComposerProvenance);
            var identityReplaced = steps.Where(recordedIdentities.MayShare).SelectMany(step => draft.ComposerProvenance
                    .Where(provenance => SharesIdentity(provenance, step))
                    .SelectMany(provenance => ProvenanceOperationIds(provenance) ?? []))
                .Concat(steps.Where(step => step.Independent).SelectMany(step =>
                    step.Authored is { } authored && step.ReplacePrevious is { } replaces
                        ? previous.Operations.Where(operation => replaces(authored, operation)).Select(operation => operation.OperationId.Value)
                        : []))
                .ToHashSet(StringComparer.Ordinal);
            var stepReplacedOps = Enumerable.Range(0, steps.Count).Select(_ => new List<OperationEnvelope>()).ToArray();
            for (var stepIndex = 0; stepIndex < steps.Count; stepIndex++)
            {
                var step = steps[stepIndex];
                if (step.Authored is not { } authored || step.ReplacePrevious is not { } replaces) continue;
                foreach (var operation in previous.Operations)
                {
                    if (!replaces(authored, operation)) continue;
                    if (step.Verb == "compose-edit-natural-class" &&
                        operation.Target is { } target && createdNaturalClasses.Contains(target.ToGuid()))
                        continue;
                    stepReplacedOps[stepIndex].Add(operation);
                }
            }
            var replacedSet = stepReplacedOps
                .SelectMany(list => list)
                .Select(operation => operation.OperationId.Value)
                .Concat(identityReplaced)
                .ToHashSet(StringComparer.Ordinal);
            var previousById = previous.Operations.ToDictionary(operation => operation.OperationId.Value, StringComparer.Ordinal);
            var naturalClassProvenance = BuildNaturalClassProvenanceIndex(earlierProvenance);
            SweepDependentEnvironmentRewrites(previous.Operations, previousById, naturalClassProvenance, stepReplacedOps, replacedSet);
            var detachedMemberDeps = CollectDetachedMemberDependencies(previous.Operations, previousById, naturalClassProvenance, replacedSet);
            // A record replaced by identity is independent, so an edge to it passes through to what it waited on.
            var bridged = previous.Operations.Where(operation => identityReplaced.Contains(operation.OperationId.Value))
                .ToDictionary(operation => operation.OperationId.Value,
                    operation => operation.DependsOn.Select(dependency => dependency.OperationId.Value).ToArray(),
                    StringComparer.Ordinal);
            var retained = previous.Operations.Where(operation => !replacedSet.Contains(operation.OperationId.Value))
                .Select(operation =>
                    detachedMemberDeps.TryGetValue(operation.OperationId.Value, out var dropMemberDeps)
                        ? WithDependencies(operation, operation.DependsOn.Select(item => item.OperationId.Value)
                            .Where(id => !dropMemberDeps.Contains(id)))
                        : operation)
                .Select(operation => operation.DependsOn.Any(dependency => bridged.ContainsKey(dependency.OperationId.Value))
                    ? WithDependencies(operation, BridgeDependencies(
                        operation.DependsOn.Select(item => item.OperationId.Value), bridged))
                    : operation)
                .ToArray();
            foreach (var kept in draft.Operations)
            {
                if (detachedMemberDeps.TryGetValue(kept.OperationId, out var dropMemberDeps))
                    kept.DependsOn = kept.DependsOn.Where(id => !dropMemberDeps.Contains(id)).ToList();
                if (kept.DependsOn.Any(bridged.ContainsKey))
                    kept.DependsOn = BridgeDependencies(kept.DependsOn, bridged).ToList();
            }
            IReadOnlyList<ComposeAdvisory> scratchAdvisories = [];
            IReadOnlyList<ComposeAdvisory> entryAdvisories = [];
            var stepGuides = new OperationGuideRefs?[steps.Count];
            string? shadowedUnreadable = null;
            var shadowedReport = advisories is null ? null : StoredShadowedReport(database!, project, out shadowedUnreadable);
            var checkedAgainstDraft = new bool[steps.Count];
            var deferredVerifySteps = new HashSet<int>();
            static bool ReferencesDeclaredLabel(JsonElement element, IReadOnlyDictionary<string, int> labels, bool textual = false) =>
                element.ValueKind switch
                {
                    JsonValueKind.String when !textual && element.GetString() is { } text &&
                        text.StartsWith('@') && ParseBatchReference(text) is { } reference =>
                        labels.ContainsKey(reference.Label),
                    JsonValueKind.Array => element.EnumerateArray().Any(item => ReferencesDeclaredLabel(item, labels, textual)),
                    JsonValueKind.Object => element.EnumerateObject().Any(prop =>
                        ReferencesDeclaredLabel(prop.Value, labels, textual || LookupReferences.IsTextField(prop.Name))),
                    _ => false,
                };
            var stepsToInspect = Enumerable.Range(0, steps.Count)
                .Where(index => !steps[index].Independent && steps[index].Definition is not null &&
                    stepReplacedOps[index].Count > 0)
                .ToArray();
            if (stepsToInspect.Length > 0)
            {
                // Verify expected lists against the full Draft before dropping replaced operations.
                ProjectReadCache.ReadSaved(project, (_, draftCache) =>
                {
                    var handler = draftCache.ServiceLocator.GetInstance<IActionHandler>();
                    using var unit = new NonUndoableUnitOfWorkHelper(handler);
                    unit.RollBack = false;
                    using var writes = DeferredWrites.Begin(draftCache);
                    foreach (var operation in OperationExecutionOrder.Sort(previous.Operations))
                        OperationHandlerRegistry.Resolve(operation.Kind, "Draft expected-state check")
                            .ApplyAndCaptureEffect(draftCache, operation, new List<CanonicalId>());
                    var verifyFailures = new List<ComposeStepException>();
                    foreach (var index in stepsToInspect)
                    {
                        var step = steps[index];
                        if (declaredLabels.Count > 0 && step.Authored is { } candidate &&
                            ReferencesDeclaredLabel(candidate, declaredLabels))
                        {
                            deferredVerifySteps.Add(index);
                            continue;
                        }
                        try
                        {
                            var looked = step.Authored is { } toLook
                                ? LookupReferences.Resolve(draftCache, toLook)
                                : step.Authored;
                            var normalized = looked is { } raw && step.Verb is { } verb
                                ? ResolveSoundObjectNames(draftCache, verb, raw)
                                : looked;
                            if (normalized is not { } authoredInput ||
                                EditsCreatedNaturalClass(step, authoredInput, createdNaturalClasses))
                                continue;
                            step.Definition!.Compose(draftCache, authoredInput, proposalId, () => CanonicalId.Mint());
                            checkedAgainstDraft[index] = true;
                        }
                        catch (Exception exception) when (exception is not
                            (ProjectWritingSystemsUnavailableException or OutOfMemoryException or
                            PersonRulingProtectedException))
                        {
                            if (!describeBatchFailure && step.ExpandedFrom is null)
                                throw new ComposeStepException(index, exception);
                            verifyFailures.Add(new ComposeStepException(index, exception));
                        }
                    }
                    if (verifyFailures.Count > 0) throw new ComposeStepFailures(verifyFailures);
                    return true;
                });
            }
            var composed = ProjectReadCache.ReadSaved(project, (_, cache) =>
            {
                if (retained.Any(operation => operation.DependsOn.Any(dependency =>
                        replacedSet.Contains(dependency.OperationId.Value))))
                    throw new InvalidOperationException(
                        "An existing Draft operation depends on an edit this intent would replace.");
                var handler = cache.ServiceLocator.GetInstance<IActionHandler>();
                using var unit = new NonUndoableUnitOfWorkHelper(handler);
                unit.RollBack = false;
                using var writes = DeferredWrites.Begin(cache);
                var toPrepare = prepareFilter is null ? retained : SelectForPreparation(retained, prepareFilter);
                OnPreparedOperations.Value?.Invoke(toPrepare.Count);
                foreach (var operation in OperationExecutionOrder.Sort(toPrepare))
                {
                    // Names become available as their creators run; replacement edits must stay out of the scratch.
                    if (!(operation.Target is { } target && createdNaturalClasses.Contains(target.ToGuid())))
                    {
                        var matched = false;
                        for (var stepIndex = 0; stepIndex < steps.Count; stepIndex++)
                        {
                            if (!ReplacesNamedNaturalClassEdit(cache, steps[stepIndex], operation)) continue;
                            if (stepReplacedOps[stepIndex].All(existing => existing.OperationId != operation.OperationId))
                                stepReplacedOps[stepIndex].Add(operation);
                            replacedSet.Add(operation.OperationId.Value);
                            matched = true;
                        }
                        if (matched) continue;
                        if (TrySweepNamedEnvironmentRewrite(operation, previousById, naturalClassProvenance, stepReplacedOps, replacedSet))
                            continue;
                    }
                    var prepared = operation;
                    if (operation.DependsOn.Any(dependency => replacedSet.Contains(dependency.OperationId.Value)))
                    {
                        var dropMemberDeps = ComputeDetachedMemberDependencies(operation, previousById, naturalClassProvenance, replacedSet);
                        if (dropMemberDeps is not null)
                        {
                            detachedMemberDeps[operation.OperationId.Value] = dropMemberDeps;
                            var kept = draft.Operations.FirstOrDefault(item => item.OperationId == operation.OperationId.Value);
                            if (kept is not null)
                                kept.DependsOn = kept.DependsOn.Where(id => !dropMemberDeps.Contains(id)).ToList();
                            prepared = WithDependencies(operation, operation.DependsOn.Select(item => item.OperationId.Value)
                                .Where(id => !dropMemberDeps.Contains(id)));
                        }
                        else
                            throw new InvalidOperationException(
                                "An existing Draft operation depends on an edit this intent would replace.");
                    }
                    OperationHandlerRegistry.Resolve(prepared.Kind, "Draft composer preparation")
                        .ApplyAndCaptureEffect(cache, prepared, new List<CanonicalId>());
                }
                retained = retained.Where(operation => !replacedSet.Contains(operation.OperationId.Value))
                    .Select(operation =>
                        detachedMemberDeps.TryGetValue(operation.OperationId.Value, out var dropMemberDeps)
                            ? WithDependencies(operation, operation.DependsOn.Select(item => item.OperationId.Value)
                                .Where(id => !dropMemberDeps.Contains(id)))
                            : operation)
                    .ToArray();
                var staged = new StagedDependencyIndex(retained);
                // Ids applied Proposals created stay taken after deletion; read once, only if a step mints.
                var appliedEntityIds = new Lazy<IReadOnlySet<string>>(() => repository?.ListAppliedEntityIds() ?? new HashSet<string>());
                // A replaced edit leaves before its replacement arrives, so it cannot conflict with it.
                var validated = new List<OperationEnvelope>(retained);
                // Rebuilding this per step is quadratic, so it follows validated and is dropped when validated shrinks.
                HashSet<string>? draftIdSet = null;
                var slotIndex = new ProposalSlotIndex(retained);
                var batchAdded = new List<OperationEnvelope>();
                var entryLookup = new EntryLookup();
                var batchIdentities = new HashSet<(string Composer, string Identity)>();
                var editedNaturalClasses = new HashSet<Guid>();
                var availableLabels = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
                var labelObjects = new Dictionary<string, IReadOnlyList<CreatedObject>>(StringComparer.Ordinal);
                var labelRoots = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
                var labelRoles = new Dictionary<string, IReadOnlyList<(string Role, string Id)>>(StringComparer.Ordinal);
                var results = new List<(JsonElement Input, OperationEnvelope[] Added,
                    IReadOnlyList<ComposedRelatedObject>? Related)>();
                var expansionFailures = new List<ComposeStepException>();
                // Entries the project's other open Drafts and Proposals would add, read only when an entry is authored.
                var otherEntries = new Lazy<IReadOnlyList<PendingEntry>>(() => (repository?.List(new ProposalListFilter()) ?? [])
                    .Where(other => other.ProposalId.Value != draft.ProposalId && other.ProposalJson is not null &&
                        other.Status is not (ManifestStatus.Applied or ManifestStatus.Rejected or ManifestStatus.Superseded or ManifestStatus.Withdrawn))
                    .SelectMany(other => PendingEntriesOf(other)).ToArray());
                var keptApartAdvisories = new List<ComposeAdvisory>();
                var nearDuplicateAdvisories = new List<ComposeAdvisory>();
                var simultaneousOverlapAdvisories = new List<ComposeAdvisory>();
                var freeVariationAdvisories = new List<ComposeAdvisory>();
                var categoryMoveDropAdvisories = new List<ComposeAdvisory>();
                var nothingStagedAdvisories = new List<ComposeAdvisory>();
                for (var index = 0; index < steps.Count; index++)
                {
                    var step = steps[index];
                    Guid? editedHere = null;
                    (string Composer, string Identity)? identityHere = null;
                    Action? undoCancel = null;
                    try
                    {
                        var placementResolved = step.Authored is { } ruleInput && step.ResolvePlacementLabels &&
                            step.Verb == PhonologicalRuleComposerVerb
                            ? ResolveRulePlacementLabels(ruleInput, availableLabels, declaredLabels, index)
                            : step.Authored;
                        var labeled = placementResolved is { } unlabeled && declaredLabels.Count > 0
                            ? ResolveBatchLabelReferences(cache, unlabeled, labelObjects, labelRoots, labelRoles, declaredLabels, index)
                            : placementResolved;
                        var looked = labeled is { } toLook ? LookupReferences.Resolve(cache, toLook) : labeled;
                        var normalized = looked is { } raw && step.Verb is { } verb
                            ? ResolveSoundObjectNames(cache, verb, raw)
                            : looked;
                        if (step.Verb == "compose-edit-natural-class" && normalized is { } naturalClassInput &&
                            naturalClassInput.ValueKind == JsonValueKind.Object &&
                            naturalClassInput.TryGetProperty("target", out var naturalClassTarget) &&
                            naturalClassTarget.ValueKind == JsonValueKind.String &&
                            CanonicalId.TryParse(naturalClassTarget.GetString(), out var naturalClassId) &&
                            (editedHere = naturalClassId.ToGuid()) is not null &&
                            !editedNaturalClasses.Add(naturalClassId.ToGuid()))
                            throw new InvalidOperationException(
                                "An earlier intent in this batch already edits the same target; author one edit.");
                        // Two edits of one slot cannot both stand, so a batch never replaces its own edit.
                        if (normalized is { } authored && step.ReplacePrevious is { } replaces &&
                            batchAdded.Any(operation => replaces(authored, operation)))
                            throw new InvalidOperationException(
                                "An earlier intent in this batch already edits the same target; author one edit.");
                        if (IdentityOf(step) is { } identity && !batchIdentities.Add((identityHere = (step.Composer, identity)).Value))
                            throw new InvalidOperationException(step.Definition!.Replaces!.DuplicateMessage);
                        JsonElement input;
                        IReadOnlyList<OperationEnvelope> operations;
                        // Authored steps mint ids from verb, input and place; a taken id is re-derived with a salt.
                        var projectObjects = cache.ServiceLocator.GetInstance<ICmObjectRepository>();
                        var draftIds = draftIdSet ??= IdsOf(validated);
                        using var duplicateScope = DuplicateEntryGuard.Begin(
                            () => otherEntries.Value, guid => draftIds.Contains(CanonicalId.FromGuid(guid).Value) ? $"Draft '{draftName}'" : null,
                            entryLookup);
                        using (step.Authored is { } scopedInput ? DerivedIdScope.Begin(string.Join("\n", step.Verb,
                                   CanonicalOrRaw(scopedInput), index.ToString(CultureInfo.InvariantCulture)),
                                   id => draftIds.Contains(id.Value) || removedIds.Contains(id.Value) ||
                                         appliedEntityIds.Value.Contains(id.Value) ||
                                         projectObjects.TryGetObject(id.ToGuid(), out ICmObject? _taken)) : null)
                        {
                            if (step.Definition is { } definition && normalized is { } authoredInput)
                            {
                                input = step.ResolvePlacementLabels && definition.Verb == PhonologicalRuleComposerVerb
                                    ? ResolveRulePlacementLabels(authoredInput, availableLabels, declaredLabels, index)
                                    : authoredInput;
                                if (deferredVerifySteps.Contains(index) &&
                                    !EditsCreatedNaturalClass(step, input, createdNaturalClasses))
                                {
                                    // Batch labels are now resolved; check expected lists against the full Draft.
                                    var priorOps = previous.Operations.Concat(batchAdded).ToArray();
                                    ProjectReadCache.ReadSaved(project, (_, draftCache) =>
                                    {
                                        var draftHandler = draftCache.ServiceLocator.GetInstance<IActionHandler>();
                                        using var draftUnit = new NonUndoableUnitOfWorkHelper(draftHandler);
                                        draftUnit.RollBack = false;
                                        using var draftWrites = DeferredWrites.Begin(draftCache);
                                        foreach (var operation in OperationExecutionOrder.Sort(priorOps))
                                            OperationHandlerRegistry.Resolve(operation.Kind, "Draft expected-state check")
                                                .ApplyAndCaptureEffect(draftCache, operation, new List<CanonicalId>());
                                        definition.Compose(draftCache, input, proposalId, () => CanonicalId.Mint());
                                        return true;
                                    });
                                    checkedAgainstDraft[index] = true;
                                }
                                operations = checkedAgainstDraft[index]
                                    ? definition.ComposeReplacing(cache, input, proposalId, () => CanonicalId.Mint())
                                    : definition.Compose(cache, input, proposalId, () => CanonicalId.Mint());
                            }
                            else
                            {
                                (input, operations) = step.Build(cache, proposalId);
                            }
                        }
                        if (isAgent) RefuseAgentApprovals(operations);
                        CheckStoredSourcePaths(operations, project.FullFwDataPath,
                            isAgent && !actor.IsAgent ? Actor.Agent(actor.Identity) : actor);
                        if (database is not null && TextDeletionSelections.Refusal(database, operations) is { } selected)
                            throw new AnswerRefusal(selected.Code, selected.Reason, selected.Message, selected.Facts);
                        // A change that needs no citation still records the one it was given.
                        if (step.CitesGuide || step.Verb is { } cited && GuideExemptComposers.Contains(cited, StringComparer.Ordinal) &&
                                (step.Guides ?? SIL.Motif.Host.GuideCitation.Default) is { Count: > 0 })
                            stepGuides[index] = ResolveGuideCitation(cache, step.Guides, isAgent);
                        CanonicalId? labeledEntity = null;
                        if (step.Label is { } labelForPrincipal && step.Verb == PhonologicalRuleComposerVerb)
                        {
                            var principals = operations.Where(operation =>
                                operation.Kind == CreatePhonologicalRuleKind).ToArray();
                            if (principals.Length != 1 || principals[0].EntityId is not { } principal)
                                throw new InvalidOperationException(
                                    $"Label '{labelForPrincipal}' requires exactly one {CreatePhonologicalRuleKind} creation.");
                            labeledEntity = principal;
                        }
                        IReadOnlyList<OperationEnvelope> creationMemberRemovals = [];
                        if (EditsCreatedNaturalClass(step, input, createdNaturalClasses))
                        {
                            var removedMembers = operations
                                .Where(operation => operation.Kind == PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments)
                                .Select(operation => PhNCSegmentsSegmentsMemberPayload.Parse(operation.After!.Value,
                                    operation.Kind).ToGuid()).ToHashSet();
                            var targetId = CanonicalId.Parse(input.GetProperty("target").GetString()!).ToGuid();
                            var cancelled = retained.Where(operation =>
                                    operation.Kind == PhNCSegmentsSegmentsOperationKinds.AddRefSegments &&
                                    operation.Target!.Value.ToGuid() == targetId &&
                                    removedMembers.Contains(PhNCSegmentsSegmentsMemberPayload.Parse(
                                        operation.After!.Value, operation.Kind).ToGuid()))
                                .Select(operation => operation.OperationId.Value).ToHashSet(StringComparer.Ordinal);
                            if (validated.Any(operation => !cancelled.Contains(operation.OperationId.Value) &&
                                    operation.DependsOn.Any(dependency => cancelled.Contains(dependency.OperationId.Value))))
                                throw new InvalidOperationException(
                                    "An existing Draft operation depends on an edit this intent would replace.");
                            if (cancelled.Count != removedMembers.Count)
                                throw new InvalidOperationException("A removed member has no pending creation membership.");
                            // A removed new-object member cancels its pending addition, keeping one write to its slot.
                            creationMemberRemovals = operations.Where(operation =>
                                operation.Kind == PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments).ToArray();
                            // A step that fails after this point gives back every share of state it changed.
                            var priorRetained = retained;
                            var priorValidated = validated.ToList();
                            var priorStaged = staged;
                            var priorSlots = slotIndex;
                            var newlyCancelled = cancelled.Where(id => !cancelledCreationMembers.Contains(id)).ToArray();
                            var newlyReplaced = cancelled.Where(id => !replacedSet.Contains(id)).ToArray();
                            undoCancel = () =>
                            {
                                retained = priorRetained;
                                validated.Clear();
                                validated.AddRange(priorValidated);
                                draftIdSet = null;
                                staged = priorStaged;
                                slotIndex = priorSlots;
                                foreach (var id in newlyCancelled) cancelledCreationMembers.Remove(id);
                                foreach (var id in newlyReplaced) replacedSet.Remove(id);
                            };
                            cancelledCreationMembers.UnionWith(cancelled);
                            replacedSet.UnionWith(cancelled);
                            retained = retained.Where(operation => !cancelled.Contains(operation.OperationId.Value)).ToArray();
                            validated.RemoveAll(operation => cancelled.Contains(operation.OperationId.Value));
                            draftIdSet = null;
                            staged = new StagedDependencyIndex(validated);
                            slotIndex = new ProposalSlotIndex(validated);
                            operations = operations.Where(operation =>
                                operation.Kind != PhNCSegmentsSegmentsOperationKinds.RemoveRefSegments).ToArray();
                        }
                        var related = step.RelatedObjects?.Invoke(cache, input);
                        step.ValidateAppend?.Invoke(validated, input, operations);
                        var dependencyContext = staged;
                        if (EditsCreatedNaturalClass(step, input, createdNaturalClasses))
                        {
                            var targetId = CanonicalId.Parse(input.GetProperty("target").GetString()!).ToGuid();
                            // Initial member writes are independent, so a kept member must not require a cancelled sibling.
                            dependencyContext = new StagedDependencyIndex(staged.Operations.Where(operation =>
                                operation.Kind != PhNCSegmentsSegmentsOperationKinds.AddRefSegments ||
                                operation.Target!.Value.ToGuid() != targetId));
                        }
                        var added = DeclareDependencies(input, operations, dependencyContext,
                            scopeToOperation: step.Definition?.ScopeDependenciesToOperation == true,
                            extraReferences: step.Definition?.ScopeDependenciesToOperation == true
                                ? operation => step.Definition.ExtraDependencyReferences(cache, operation)
                                : null);
                        slotIndex.Append(added);
                        if (NothingStagedAdvisory(index, step.Verb, added) is { } unchanged)
                            nothingStagedAdvisories.Add(unchanged);
                        if (advisories is not null)
                            keptApartAdvisories.AddRange(KeptApartAdvisories(cache, index, added));
                        nearDuplicateAdvisories.AddRange(NearDuplicateAdvisories(index, DuplicateEntryGuard.TakeNearMatches()));
                        if (step.Verb == "compose-author-lexical-entry")
                            nearDuplicateAdvisories.AddRange(SameComponentsAdvisories(cache, index, added));
                        if (SimultaneousOverlapAdvisory(cache, index, step.Verb, input) is { } overlapAdvisory)
                            simultaneousOverlapAdvisories.Add(overlapAdvisory);
                        if (AlternateFormBreaksFreeVariationAdvisory(cache, index, step.Verb, added) is { } freeVarAdvisory)
                            freeVariationAdvisories.Add(freeVarAdvisory);
                        categoryMoveDropAdvisories.AddRange(CategoryMoveDropsAdvisories(cache, index, step.Verb, added));
                        // Later steps read the project as a later single call would, after this step's changes.
                        if (index < steps.Count - 1)
                        {
                            ApplyToScratch(cache, creationMemberRemovals);
                            ApplyToScratch(cache, added);
                            // Only these are known to change no lexeme form of an entry they do not name.
                            if (step.Verb is "compose-author-lexical-entry" or "compose-author-part-of-speech")
                                entryLookup.Changed(cache, NamedObjects(added));
                            else
                                entryLookup.Reset();
                        }
                        staged.Add(added);
                        validated.AddRange(added);
                        if (draftIdSet is not null) foreach (var id in IdsOf(added)) draftIdSet.Add(id);
                        batchAdded.AddRange(added);
                        results.Add((input, added, related));
                        if (step.Label is { } label)
                        {
                            // Without a kind, a label means the one object nothing else in the step was created under.
                            var createdHere = added.Where(operation => operation.EntityId is not null).ToArray();
                            var roots = createdHere.Where(operation => operation.Target is not { } under ||
                                createdHere.All(other => other.EntityId!.Value != under)).Select(operation => operation.EntityId!.Value)
                                .Distinct().ToArray();
                            if (labeledEntity is { } entityId)
                            {
                                availableLabels.Add(label, entityId);
                                labelRoots.Add(label, entityId);
                            }
                            else if (roots.Length == 1) labelRoots.Add(label, roots[0]);
                            labelRoles.Add(label, AlternateFormRoles(added));
                            labelObjects.Add(label, CreatedObjectsForOperations(added.Select(operation =>
                                new OperationSummary(operation.OperationId.Value, operation.Kind, operation.EntityId?.Value))
                                .ToArray()));
                        }
                    }
                    catch (Exception exception) when (exception is not
                        (ProjectWritingSystemsUnavailableException or OutOfMemoryException or
                            PersonRulingProtectedException))
                    {
                        // A refused item is reported with the others; later items see the state without it.
                        if (!describeBatchFailure && step.ExpandedFrom is null) throw new ComposeStepException(index, exception);
                        undoCancel?.Invoke();
                        entryLookup.Reset();
                        if (editedHere is { } editedGuid) editedNaturalClasses.Remove(editedGuid);
                        if (identityHere is { } failedIdentity) batchIdentities.Remove(failedIdentity);
                        expansionFailures.Add(new ComposeStepException(index, exception));
                    }
                }
                if (expansionFailures.Count > 0) throw new ComposeStepFailures(expansionFailures);
                // Assigned, not appended, so a retried read leaves one copy.
                var lastApplied = false;
                var composedResults = results.Select(result => (result.Input, result.Added)).ToArray();
                if (advisories is not null)
                {
                    scratchAdvisories = [.. ScratchAdvisories(cache, steps, composedResults, ref lastApplied),
                        .. ShadowedAlternateAdvisories(shadowedReport, shadowedUnreadable, steps, composedResults),
                        .. keptApartAdvisories];
                }
                var stemClassAdvisories = (advisories is not null || entryWarnings is not null)
                    ? StemClassFeatureConflictAdvisories(cache, steps, composedResults, ref lastApplied)
                    : [];
                entryAdvisories = [.. nearDuplicateAdvisories, .. simultaneousOverlapAdvisories, .. freeVariationAdvisories,
                    .. categoryMoveDropAdvisories,
                    .. stemClassAdvisories,
                    .. UnslottedInflectionalAffixAdvisories(steps, composedResults),
                    .. SlotlessTemplateAdvisories(composedResults),
                    .. SourcePathAdvisories(cache, composedResults), .. nothingStagedAdvisories];
                writes.Complete();
                return results;
            });
            advisories?.AddRange(scratchAdvisories);
            advisories?.AddRange(entryAdvisories);
            entryWarnings?.AddRange(entryAdvisories);
            if (isAgent && pendingChanges && OverwriteRefusal(
                    project, draftName, draft, earlierProvenance, replacedSet, steps, composed) is { } overwrite)
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(overwrite);
            var replacedDraftOps = isAgent && pendingChanges
                ? draft.Operations.Where(operation => replacedSet.Contains(operation.OperationId))
                    .ToDictionary(operation => operation.OperationId, StringComparer.Ordinal)
                : null;
            draft.Operations = draft.Operations.Where(operation => !replacedSet.Contains(operation.OperationId)).ToList();
            var composeCall = draft.ComposerProvenance
                .Select(recorded => recorded.TryGetProperty("composeCall", out var earlier) && earlier.ValueKind == JsonValueKind.Number ? earlier.GetInt32() + 1 : 0)
                .DefaultIfEmpty(0).Max();
            foreach (var (step, result, stepPosition) in steps.Zip(composed, (step, result) => (step, result)).Select((pair, at) => (pair.step, pair.result, at)))
            {
                // An edit an agent makes over a person's pending one stays the person's to remove and keeps its metadata.
                var overPersons = pendingChanges && (stepReplacedOps[stepPosition].Any(operation =>
                        !StagedByAgent(earlierProvenance, operation)) ||
                    recordedIdentities.MayShare(step) && draft.ComposerProvenance.Any(provenance =>
                        SharesIdentity(provenance, step) && !IsAgentStaged(provenance)));
                var identityPriorIds = isAgent && overPersons && recordedIdentities.MayShare(step)
                    ? earlierProvenance
                        .Where(provenance => SharesIdentity(provenance, step) && !IsAgentStaged(provenance))
                        .SelectMany(provenance => ProvenanceOperationIds(provenance) ?? [])
                    : [];
                var stepReplacedIds = isAgent && overPersons
                    ? stepReplacedOps[stepPosition].Select(operation => operation.OperationId.Value)
                        .Concat(identityPriorIds)
                        .ToHashSet(StringComparer.Ordinal)
                    : null;
                var reusablePrior = isAgent && overPersons && replacedDraftOps is not null
                    ? GroupReplacedByWhat(stepReplacedOps[stepPosition]
                        .Where(operation => !StagedByAgent(earlierProvenance, operation))
                        .Select(operation => operation.OperationId.Value)
                        .Concat(identityPriorIds)
                        .Distinct(StringComparer.Ordinal)
                        .Select(id => replacedDraftOps.GetValueOrDefault(id))
                        .OfType<DraftOperation>())
                    : null;
                var priorProvenanceDetails = isAgent && overPersons
                    ? ExtractPreservedProvenance(draft.ComposerProvenance, entry =>
                        !IsAgentStaged(entry) &&
                        (recordedIdentities.MayShare(step) && SharesIdentity(entry, step) ||
                         (ProvenanceOperationIds(entry) ?? []).Any(stepReplacedIds!.Contains)))
                    : null;
                // A step that is a row of the pending list tags its operations with the change and its fit check.
                var changeId = result.Added.Length == 0 ? null
                    : (isAgent && overPersons ? priorProvenanceDetails?.ChangeId : null) ??
                      (step.PendingRow is null ? null : CanonicalId.Mint().Value);
                var recordsStager = step.PendingRow is not null || pendingChanges;
                var tracksMemberAuthors = recordsStager && step.Composer == "EditNaturalClass" &&
                    !EditsCreatedNaturalClass(step, result.Input, createdNaturalClasses) && result.Added.Length > 0;
                Dictionary<(string Kind, string MemberKey), PendingActorCheck.MemberAuthor>? priorMemberAuthors = null;
                if (tracksMemberAuthors && stepReplacedOps[stepPosition].Count > 0)
                {
                    priorMemberAuthors = new Dictionary<(string, string), PendingActorCheck.MemberAuthor>();
                    foreach (var prior in stepReplacedOps[stepPosition])
                    {
                        var priorDraft = ToDraftOperation(prior);
                        if (PendingActorCheck.NaturalClassMemberKey(priorDraft) is not { } memberKey) continue;
                        var key = (priorDraft.Kind, memberKey);
                        var author = PendingActorCheck.MemberAuthorOf(earlierProvenance, priorDraft);
                        if (!priorMemberAuthors.TryGetValue(key, out var existing))
                            priorMemberAuthors[key] = author;
                        else
                        {
                            var combined = PendingActorCheck.CombinedStagedByAgent([existing, author]);
                            var by = combined == false ? (existing.StagedByAgent == false ? existing.StagedBy : author.StagedBy)
                                : existing.StagedBy ?? author.StagedBy;
                            priorMemberAuthors[key] = new PendingActorCheck.MemberAuthor(by, combined);
                        }
                    }
                }
                SortedDictionary<string, object>? memberAuthors = null;
                List<PendingActorCheck.MemberAuthor>? recordedMemberAuthors = null;
                if (tracksMemberAuthors)
                {
                    memberAuthors = new SortedDictionary<string, object>(StringComparer.Ordinal);
                    recordedMemberAuthors = new List<PendingActorCheck.MemberAuthor>(result.Added.Length);
                }
                foreach (var declared in result.Added)
                {
                    var authored = ToDraftOperation(declared);
                    if (tracksMemberAuthors && PendingActorCheck.NaturalClassMemberKey(authored) is { } memberKey)
                    {
                        var memberAuthor = priorMemberAuthors is not null &&
                            priorMemberAuthors.TryGetValue((authored.Kind, memberKey), out var priorAuthor)
                            ? priorAuthor
                            : new PendingActorCheck.MemberAuthor(actor.Identity, isAgent);
                        recordedMemberAuthors!.Add(memberAuthor);
                        memberAuthors![memberKey] = new
                        {
                            stagedBy = memberAuthor.StagedBy,
                            stagedByAgent = memberAuthor.StagedByAgent,
                        };
                    }
                    var preserved = reusablePrior is not null ? TakeMatchingPrior(reusablePrior, authored) : null;
                    if (preserved is not null)
                        MergePendingMetadata(authored, preserved.Provenance, preserved.Extensions,
                            step.Citation, stepGuides[stepPosition]);
                    else
                    {
                        authored.Cite(step.Citation);
                        if (stepGuides[stepPosition] is { } guideRefs) authored.CiteGuides(guideRefs);
                    }
                    if (authored.Extensions is null && changeId is not null && step.PendingRow is not null)
                        authored.Extensions = JsonSerializer.SerializeToElement(new
                        {
                            changeId,
                            changeFit = new { generic = new GenericChangeFit(step.PendingRow!.Domain, step.PendingRow.Subject) },
                        });
                    draft.Operations.Add(authored);
                    EnsureContractVersion(draft, declared.Kind);
                }
                if (result.Added.Length > 0 && ComposerVerbNames.Of(step.Composer) is null)
                    throw new InvalidOperationException(
                        $"Composer '{step.Composer}' stages operations but names no verb. Add it to ComposerVerbNames.StagingPathVerbs so Apply can name who made them.");
                if (recordedIdentities.MayShare(step))
                    draft.ComposerProvenance.RemoveAll(provenance => SharesIdentity(provenance, step));
                // An independent step drops only the provenance of the edits it replaced, not its target's other edits.
                if (step is { Independent: true, Authored: { } independentInput, ReplacePrevious: { } replacesPrevious })
                {
                    var replacedByStep = previous.Operations.Where(operation => replacesPrevious(independentInput, operation))
                        .Select(operation => operation.OperationId.Value).ToHashSet(StringComparer.Ordinal);
                    if (replacedByStep.Count > 0)
                        draft.ComposerProvenance.RemoveAll(provenance =>
                            (ProvenanceOperationIds(provenance) ?? []).Any(replacedByStep.Contains));
                }
                else if (step.ReplacePrevious is not null && !EditsCreatedNaturalClass(step, result.Input, createdNaturalClasses) &&
                    result.Input.ValueKind == JsonValueKind.Object &&
                    result.Input.TryGetProperty("target", out var replacementTarget) &&
                    replacementTarget.ValueKind == JsonValueKind.String)
                {
                    if (step.Definition?.Replaces?.Filter is not null && step.ReplacePrevious is { } replacesFiltered)
                        PruneReplacedProvenance(draft.ComposerProvenance, step.Composer, replacementTarget.GetString(),
                            previous.Operations.Where(operation => replacesFiltered(result.Input, operation))
                                .Select(operation => operation.OperationId.Value)
                                .Concat(stepReplacedOps[stepPosition].Select(operation => operation.OperationId.Value))
                                .ToHashSet(StringComparer.Ordinal));
                    else
                        draft.ComposerProvenance.RemoveAll(provenance => ReplacesComposerIntent(provenance,
                            step.Composer, replacementTarget.GetString()));
                }
                if (result.Added.Length > 0 || EditsCreatedNaturalClass(step, result.Input, createdNaturalClasses))
                {
                    recordedIdentities.Add(step.Composer, result.Input);
                    var mergedGuides = isAgent && overPersons
                        ? MergeGuideIdLists(priorProvenanceDetails?.Guides, stepGuides[stepPosition]?.Sections)
                        : stepGuides[stepPosition] is { Sections.Count: > 0 } cited
                            ? cited.Sections.Select(section => section.ToString("D")).ToArray() : null;
                    var hasMemberAuthors = recordedMemberAuthors is { Count: > 0 };
                    var stagedByAgent = hasMemberAuthors
                        ? PendingActorCheck.CombinedStagedByAgent(recordedMemberAuthors!)
                        : recordsStager ? isAgent && !overPersons : (bool?)null;
                    draft.ComposerProvenance.Add(JsonSerializer.SerializeToElement(new
                        {
                            composer = step.Composer,
                            input = result.Input,
                            operationIds = result.Added.Select(operation => operation.OperationId.Value).ToArray(),
                            changeId,
                            kind = step.PendingRow?.Kind ?? (isAgent && overPersons ? priorProvenanceDetails?.Kind : null),
                            word = step.PendingRow?.Subject ?? (isAgent && overPersons ? priorProvenanceDetails?.Word : null),
                            displayReading = step.PendingRow?.Summary ?? (isAgent && overPersons ? priorProvenanceDetails?.DisplayReading : null),
                            stagedBy = isAgent && overPersons && priorProvenanceDetails?.StagedBy is not null
                                ? priorProvenanceDetails.StagedBy
                                : recordsStager ? actor.Identity : null,
                            stagedByAgent,
                            memberAuthors = hasMemberAuthors ? memberAuthors : null,
                            expandedFrom = step.ExpandedFrom ?? (isAgent && overPersons ? priorProvenanceDetails?.ExpandedFrom : null),
                            target = step.Target ?? (isAgent && overPersons ? priorProvenanceDetails?.Target : null),
                            guides = mergedGuides,
                            label = step.Label ?? (isAgent && overPersons ? priorProvenanceDetails?.Label : null),
                            authored = AuthoredWhenChanged(step, result.Input),
                            composeCall,
                            position = stepPosition,
                        }, ComposerProvenanceOptions));
                }
            }
            if (cancelledCreationMembers.Count > 0)
                for (var index = 0; index < draft.ComposerProvenance.Count; index++)
                {
                    var provenance = draft.ComposerProvenance[index];
                    var recorded = ProvenanceOperationIds(provenance);
                    if (recorded is null || !recorded.Any(cancelledCreationMembers.Contains)) continue;
                    var updated = JsonNode.Parse(provenance.GetRawText())!.AsObject();
                    updated["operationIds"] = JsonSerializer.SerializeToNode(
                        recorded.Where(id => !cancelledCreationMembers.Contains(id)).ToArray());
                    draft.ComposerProvenance[index] = JsonSerializer.SerializeToElement(updated);
                }
            foreach (var group in draft.ContractVersions.Keys.ToArray())
                if (!draft.Operations.Any(operation =>
                        SIL.Motif.Contract.Model.OperationKind.GetGroup(operation.Kind) == group))
                    draft.ContractVersions.Remove(group);
            RequireWholeProposal(draft);
            // A validate-only run reports what a real run would stage and leaves the stored Draft as it was.
            if (!validateOnly &&
                SaveAfterRemoval(database!, repository!, draftName, loadedJson, draft, unknownAuthor) is { } notSaved)
                return CommandOutcome<ComposedOperationsResponse[]>.Refused(notSaved);
            saved = !validateOnly;
            savedOperationCount = draft.Operations.Count;
            if (saved) AfterDraftSave.Value?.Invoke(draftName);
            return CommandOutcome<ComposedOperationsResponse[]>.Success(steps.Zip(composed, (step, result) => (step, result))
                .Select((pair, stepIndex) =>
            {
                var (step, result) = pair;
                var operations = result.Added.Select(operation => new OperationSummary(
                    operation.OperationId.Value, operation.Kind, operation.EntityId?.Value)).ToArray();
                var related = result.Related?.Where(item => item.Kind is not (MergePhonemeComposer.NewlyMetRuleKind or MergePhonemeComposer.UncheckedRuleKind))
                    .ToArray();
                var newlyMet = result.Related?.Where(item => item.Kind == MergePhonemeComposer.NewlyMetRuleKind)
                    .Select(item => new NewlyMetRule(item.Id, item.Name, item.Where ?? [])).ToArray();
                var unchecked_ = result.Related?.Where(item => item.Kind == MergePhonemeComposer.UncheckedRuleKind)
                    .Select(item => new UncheckedRule(item.Id, item.Name, item.Where?.FirstOrDefault() ?? "")).ToArray();
                var listed = operations.Length > ComposedOperationsResponse.ListedOperationLimit
                    ? operations[..ComposedOperationsResponse.ListedOperationLimit] : operations;
                var replaced = stepReplacedOps[stepIndex].Count > 0
                    ? stepReplacedOps[stepIndex].Select(operation => new OperationSummary(
                        operation.OperationId.Value, operation.Kind, operation.EntityId?.Value)).ToArray()
                    : null;
                return new ComposedOperationsResponse(draftName, step.Composer, listed,
                    draft.Operations.Count, related)
                {
                    OperationTotal = listed.Length < operations.Length ? operations.Length : null,
                    NewlyMetRules = newlyMet is { Length: > 0 } ? newlyMet : null,
                    UncheckedRules = unchecked_ is { Length: > 0 } ? unchecked_ : null,
                    CreatedObjects = CreatedObjectsForOperations(operations),
                    ReplacedOperations = replaced,
                };
            }).ToArray());
        }
        // Once saved, the Draft has changed: never tell the caller that nothing changed or to repeat it.
        catch (Exception exception) when (saved)
        {
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(
                DraftSavedButFollowUpFailed(draftName, savedOperationCount, RanOutOfMemory(exception), exception.Message, actor));
        }
        catch (Exception exception) when (RanOutOfMemory(exception))
        {
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(ComposeOutOfMemory(draftName, steps.Count, actor));
        }
        catch (ComposeStepFailures exception) when (describeBatchFailure)
        {
            var first = exception.Failures.OrderBy(item => item.Index).First();
            var lines = exception.Failures.OrderBy(item => item.Index).Select(item => DescribeStepFailure(steps, item)).ToArray();
            var items = exception.Failures.OrderBy(item => item.Index).Select(item =>
            {
                var itemRefusal = DraftInvalidFrom(item);
                return new RefusedItem(item.Index, steps[item.Index].Verb, itemRefusal.Code, itemRefusal.Message,
                    exception.Failures.Any(earlier => earlier.Index < item.Index) ? true : null);
            }).ToArray();
            (string Key, string? Value)[] facts =
            [
                ("draftName", draftName), ("intentIndex", first.Index.ToString(CultureInfo.InvariantCulture)),
                ("verb", steps[first.Index].Verb),
                ("problemCount", lines.Length.ToString(CultureInfo.InvariantCulture)),
                ("problemIntents", string.Join(",", exception.Failures.Select(item => item.Index).Order())),
                .. RefusedItemFacts(items),
            ];
            var failure = DraftInvalidFrom(first, facts);
            var allExpanded = exception.Failures.All(item => steps[item.Index].ExpandedFrom is not null);
            var shown = lines.Take(RefusedItemsInMessage).ToArray();
            var message = lines.Length == 1
                ? lines[0]
                : $"{lines.Length} {(allExpanded ? "forEach targets were" : "intents were")} refused" +
                  (shown.Length < lines.Length ? $"; the first {shown.Length}:" : ":") +
                  string.Concat(shown.Select(line => Environment.NewLine + "  " + line)) +
                  (shown.Length < lines.Length ? Environment.NewLine + "  Every refused intent is listed in items (detail.items of a --json failure)." : "") +
                  (items.Any(item => item.AfterFailedItem == true)
                      ? Environment.NewLine + "  Each intent was checked with the refused ones skipped, so a later refusal may follow from an earlier one (afterFailedItem in items)."
                      : "");
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(new Refusal(failure.Code, failure.Reason,
                message + (validateOnly ? " Nothing was changed (validate only)." : " Nothing in this batch was added."), failure.Facts));
        }
        catch (ComposeStepException exception) when (describeBatchFailure)
        {
            var verb = steps[exception.Index].Verb;
            var failure = DraftInvalidFrom(exception,
                ("draftName", draftName), ("intentIndex", exception.Index.ToString(CultureInfo.InvariantCulture)),
                ("verb", verb));
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(new Refusal(failure.Code, failure.Reason,
                $"Intent {exception.Index} ({verb}): {exception.Message} Nothing in this batch was added.",
                failure.Facts));
        }
        catch (Exception exception) when (SqliteConnections.IsBusy(exception))
        {
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(ProjectStoreCommand.BusyBeforeSave(project.FullFwDataPath));
        }
        catch (Exception exception) when (exception is not (ProjectWritingSystemsUnavailableException or OutOfMemoryException or
            PersonRulingProtectedException))
        {
            return CommandOutcome<ComposedOperationsResponse[]>.Refused(
                DraftInvalidFrom(exception, ("draftName", draftName)));
        }
    }

    // Its own method, so the rendered document is garbage before the Draft is saved.
    private static void RequireWholeProposal(DraftDocument draft) => ProposalJsonParser.Validate(draft.ToProposalUtf8());

    private static bool RanOutOfMemory(Exception exception) =>
        exception is OutOfMemoryException || exception.InnerException is { } inner && RanOutOfMemory(inner);

    private static Refusal ComposeOutOfMemory(string draftName, int batchSize, Actor actor)
    {
        var budget = (MemoryBudget.LimitBytes >> 20).ToString(CultureInfo.InvariantCulture);
        var raiseBudget = actor.McpCaller is not null
            ? "or ask a person to set MOTIF_MEMORY_BUDGET to a larger size such as 4G and restart the MCP server."
            : "or set MOTIF_MEMORY_BUDGET to a larger size such as 4G before trying again.";
        return new Refusal(RefusalCodes.DraftOutOfMemory, FailureReason.Refused,
            $"Composing {batchSize} {(batchSize == 1 ? "intent" : "intents")} into Draft '{draftName}' needs more than the " +
            $"memory budget of {budget} MB. Nothing was changed. Do not repeat this request unchanged: compose a smaller batch " +
            $"(or start a new Draft if this one is already large), {raiseBudget}",
            Fact(("draftName", draftName), ("batchSize", batchSize.ToString(CultureInfo.InvariantCulture)),
                ("budgetMegabytes", budget)));
    }

    internal static Refusal DraftSavedButFollowUpFailed(string draftName, int operationCount,
        bool ranOutOfMemory, string detail, Actor actor)
    {
        var ops = $"{operationCount} {(operationCount == 1 ? "operation" : "operations")}";
        var budget = (MemoryBudget.LimitBytes >> 20).ToString(CultureInfo.InvariantCulture);
        var what = ranOutOfMemory
            ? $"The command ran out of memory ({budget} MB budget) while preparing the answer."
            : $"Preparing the answer failed: {detail}";
        var raiseBudget = ranOutOfMemory
            ? (actor.McpCaller is not null
                ? " If needed, ask a person to set MOTIF_MEMORY_BUDGET to a larger size such as 4G and restart the MCP server."
                : " If needed, set MOTIF_MEMORY_BUDGET to a larger size such as 4G.")
            : string.Empty;
        var message = $"Draft '{draftName}' was saved and now holds {ops}. {what} " +
            $"Do not repeat this call unchanged; read Draft '{draftName}' with `show` before composing again.{raiseBudget}";
        return new Refusal(
            ranOutOfMemory ? RefusalCodes.DraftOutOfMemory : RefusalCodes.DraftInvalid,
            FailureReason.Refused,
            message,
            ranOutOfMemory
                ? Fact(("draftName", draftName),
                    ("operationCount", operationCount.ToString(CultureInfo.InvariantCulture)),
                    ("budgetMegabytes", budget),
                    ("saved", "true"))
                : Fact(("draftName", draftName),
                    ("operationCount", operationCount.ToString(CultureInfo.InvariantCulture)),
                    ("saved", "true")));
    }

    /// <summary>Names each created alternate form by its morph type, such as prefix or suffix.</summary>
    private static IReadOnlyList<(string Role, string Id)> AlternateFormRoles(IEnumerable<OperationEnvelope> added)
    {
        var roles = new List<(string Role, string Id)>();
        foreach (var operation in added.Where(item =>
                     item.Kind == LexEntryAlternateFormsCreateOperationKinds.CreateAlternateForms && item.EntityId is not null &&
                     item.After is { ValueKind: JsonValueKind.Object } after && after.TryGetProperty("morphType", out _)))
        {
            var morphType = operation.After!.Value.GetProperty("morphType").GetString();
            var role = AlternateFormRoleNames.FirstOrDefault(pair =>
                CanonicalId.FromGuid(pair.Key).Value == morphType).Value;
            if (role is not null) roles.Add((role, operation.EntityId!.Value.Value));
        }
        return roles;
    }

    private static readonly IReadOnlyDictionary<Guid, string> AlternateFormRoleNames = new Dictionary<Guid, string>
    {
        [MoMorphTypeTags.kguidMorphPrefix] = "prefix",
        [MoMorphTypeTags.kguidMorphSuffix] = "suffix",
        [MoMorphTypeTags.kguidMorphInfix] = "infix",
        [MoMorphTypeTags.kguidMorphProclitic] = "proclitic",
        [MoMorphTypeTags.kguidMorphEnclitic] = "enclitic",
        [MoMorphTypeTags.kguidMorphStem] = "stem",
    };

    private static IReadOnlyList<CreatedObject> CreatedObjectsForOperations(
        IReadOnlyList<OperationSummary> operations) => operations
        .Where(operation => operation.EntityId is not null)
        .Select(operation => new CreatedObject(operation.EntityId!, operation.Kind))
        .ToArray();

    /// <summary>Adds an ordering edge from each new operation to every staged one that made what it names.</summary>
    internal static OperationEnvelope[] DeclareDependencies(JsonElement input,
        IReadOnlyList<OperationEnvelope> operations, StagedDependencyIndex staged,
        bool scopeToOperation = false,
        Func<OperationEnvelope, IReadOnlyCollection<Guid>?>? extraReferences = null)
    {
        var authoredReferences = new HashSet<Guid>();
        if (!scopeToOperation) CollectIds(input, authoredReferences);
        return operations.Select(operation =>
        {
            var references = scopeToOperation ? new HashSet<Guid>() : new HashSet<Guid>(authoredReferences);
            if (extraReferences?.Invoke(operation) is { } extra) references.UnionWith(extra);
            if (operation.Target is { } target) references.Add(target.ToGuid());
            if (operation.Placement?.After is { } left) references.Add(left.ToGuid());
            if (operation.Placement?.Before is { } right) references.Add(right.ToGuid());
            if (operation.After is { } after) CollectIds(after, references);
            var creatorPositions = staged.PositionsMatching(staged.ByCreated, references);
            var creators = creatorPositions.Select(position => staged.Operations[position].OperationId).ToArray();
            var creatorSet = creators.ToHashSet();
            var editors = staged.EditorsMatching(operation, references)
                .Select(position => staged.Operations[position].OperationId).Except(creatorSet).ToArray();
            var clearing = operation.Kind == AffixProcessDeleteOperationKinds.Delete
                ? staged.ClearingPositions(operation).Select(position => staged.Operations[position].OperationId)
                : Enumerable.Empty<CanonicalId>();
            var dependencies = operation.DependsOn.Select(dependency => dependency.OperationId)
                .Concat(clearing)
                .Concat(creators)
                .Concat(staged.WithoutImplied(creators.Concat(editors).ToArray(), editors))
                .Distinct().Select(id => new OperationDependency(id)).ToArray();
            return new OperationEnvelope(operation.OperationId, operation.Kind, operation.EntityId,
                operation.Target, operation.After, operation.Placement, dependencies, rationale: operation.Rationale, provenance: operation.Provenance,
                extensions: operation.Extensions);
        }).ToArray();
    }

    /// <summary>Staged operations and their lookups, kept across steps.</summary>
    internal sealed class StagedDependencyIndex
    {
        public List<OperationEnvelope> Operations { get; } = new();
        public Dictionary<CanonicalId, int> Positions { get; } = new();
        public Dictionary<Guid, List<int>> ByCreated { get; } = new();
        public Dictionary<Guid, List<int>> ByTarget { get; } = new();

        // Approvals at different Occurrences of one Source commute, so they wait on the Source's other edits only.
        private readonly Dictionary<Guid, List<int>> _approvalsByTarget = new();
        // Unrelated entries created in one LexDb commute, so they wait on the LexDb's other edits only.
        private readonly Dictionary<Guid, List<int>> _createEntriesByTarget = new();
        // Affix template slot edits and per-writing-system name edits touch disjoint properties and commute.
        private readonly Dictionary<Guid, List<int>> _templateSlotsByTarget = new();
        private readonly Dictionary<Guid, List<int>> _templateNamesByTarget = new();
        // Natural-class member edits, WS names, and abbreviations are disjoint and commute.
        private readonly Dictionary<Guid, List<int>> _naturalClassMembersByTarget = new();
        private readonly Dictionary<Guid, List<int>> _naturalClassNamesByTarget = new();
        private readonly Dictionary<Guid, List<int>> _naturalClassAbbreviationsByTarget = new();
        private Dictionary<Guid, List<int>>? _byAfterReference;
        private Dictionary<string, List<int>>? _deletesByEntry;
        private int _clearingIndexedCount;

        // Past this many editors that something waits on, one walk is cheaper than asking about each.
        private const int FewEditors = 8;

        // An operation something waits on, and whether one is a proper ancestor of another; neither is ever undone.
        private readonly HashSet<int> _waitedOn = new();
        private readonly Dictionary<(int Node, int Ancestor), bool> _follows = new();
        // False once an operation waits on one not staged before it, as an edited Draft may; nothing is then skipped.
        private bool _inOrder = true;

        /// <summary>How many ancestry answers are held, which stays within a multiple of the staged operations.</summary>
        internal int RememberedAnswers => _follows.Count;

        public StagedDependencyIndex(IEnumerable<OperationEnvelope> retained) => Add(retained);

        public void Add(IEnumerable<OperationEnvelope> added)
        {
            var batch = added as IReadOnlyList<OperationEnvelope> ?? added.ToArray();
            if (_inOrder && !WaitsOnlyOnEarlier(batch))
            {
                _inOrder = false;
                // The editors an earlier operation waited out of the list come back.
                ByTarget.Clear();
                _approvalsByTarget.Clear();
                _createEntriesByTarget.Clear();
                _templateSlotsByTarget.Clear();
                _templateNamesByTarget.Clear();
                _naturalClassMembersByTarget.Clear();
                _naturalClassNamesByTarget.Clear();
                _naturalClassAbbreviationsByTarget.Clear();
                for (var prior = 0; prior < Operations.Count; prior++) IndexTarget(Operations[prior], prior);
            }
            foreach (var operation in batch)
            {
                var position = Operations.Count;
                Operations.Add(operation);
                Positions[operation.OperationId] = position;
                foreach (var dependency in operation.DependsOn)
                    if (Positions.TryGetValue(dependency.OperationId, out var prior)) _waitedOn.Add(prior);
                if (operation.EntityId is { } created) Index(ByCreated, created.ToGuid(), position);
                IndexTarget(operation, position);
            }
        }

        private bool WaitsOnlyOnEarlier(IReadOnlyList<OperationEnvelope> batch)
        {
            var earlier = new HashSet<CanonicalId>();
            foreach (var operation in batch)
            {
                foreach (var dependency in operation.DependsOn)
                    if (!Positions.ContainsKey(dependency.OperationId) && !earlier.Contains(dependency.OperationId))
                        return false;
                earlier.Add(operation.OperationId);
            }
            return true;
        }

        private void IndexTarget(OperationEnvelope operation, int position)
        {
            if (operation.Target is not { } modified) return;
            var index = IsApproval(operation)
                ? _approvalsByTarget
                : IsCreateEntry(operation)
                    ? _createEntriesByTarget
                    : EditAffixTemplateDefinition.IsSlotOperation(operation.Kind)
                        ? _templateSlotsByTarget
                        : EditAffixTemplateDefinition.IsNameOperation(operation.Kind)
                            ? _templateNamesByTarget
                            : EditNaturalClassDefinition.IsMemberOperation(operation.Kind)
                                ? _naturalClassMembersByTarget
                                : EditNaturalClassDefinition.IsNameOperation(operation.Kind)
                                    ? _naturalClassNamesByTarget
                                    : EditNaturalClassDefinition.IsAbbreviationOperation(operation.Kind)
                                        ? _naturalClassAbbreviationsByTarget
                                        : ByTarget;
            // An editor this one waits on would only be dropped again as implied, so it leaves the list.
            if (_inOrder && index == ByTarget && operation.DependsOn.Count > 0 &&
                ByTarget.TryGetValue(modified.ToGuid(), out var earlier))
            {
                var waited = operation.DependsOn.Select(dependency => dependency.OperationId).ToHashSet();
                earlier.RemoveAll(prior => waited.Contains(Operations[prior].OperationId));
            }
            Index(index, modified.ToGuid(), position);
        }

        /// <summary>Drops each editor another predecessor already follows, so edits of one owner chain.</summary>
        public IEnumerable<CanonicalId> WithoutImplied(IReadOnlyList<CanonicalId> candidates,
            IReadOnlyList<CanonicalId> editors)
        {
            if (candidates.Count < 2) return editors;
            var waited = _inOrder ? editors.Count(editor => _waitedOn.Contains(Positions[editor])) : 0;
            if (!_inOrder || waited > FewEditors)
            {
                var implied = Ancestors(candidates);
                return editors.Where(editor => !implied.Contains(editor));
            }
            // Dropping every answer costs one walk down again, so the answers held stay linear in the operations.
            if (_follows.Count > 4 * Operations.Count) _follows.Clear();
            return editors.Where(editor =>
            {
                var ancestor = Positions[editor];
                return !_waitedOn.Contains(ancestor) ||
                    !candidates.Any(candidate => Follows(Positions[candidate], ancestor));
            }).ToArray();
        }

        /// <summary>Every operation any candidate already follows, down to the earliest candidate.</summary>
        private HashSet<CanonicalId> Ancestors(IReadOnlyList<CanonicalId> candidates)
        {
            // Stopping below the earliest candidate can only keep a redundant edge, never drop a needed one.
            var earliest = candidates.Min(candidate => Positions[candidate]);
            var implied = new HashSet<CanonicalId>();
            var pending = new Stack<CanonicalId>();
            foreach (var candidate in candidates)
                foreach (var parent in Operations[Positions[candidate]].DependsOn)
                    pending.Push(parent.OperationId);
            while (pending.Count > 0)
            {
                var next = pending.Pop();
                if (!Positions.TryGetValue(next, out var position) || position < earliest || !implied.Add(next))
                    continue;
                foreach (var parent in Operations[position].DependsOn) pending.Push(parent.OperationId);
            }
            return implied;
        }

        // Asked only while dependencies are staged before what waits on them: the walk goes down, answers are final.
        private bool Follows(int node, int ancestor)
        {
            if (node <= ancestor) return false;
            var open = new Stack<int>();
            open.Push(node);
            while (open.TryPeek(out var next))
            {
                var found = false;
                var unknown = -1;
                if (!_follows.ContainsKey((next, ancestor)))
                {
                    foreach (var parent in Operations[next].DependsOn)
                    {
                        if (!Positions.TryGetValue(parent.OperationId, out var position) ||
                            position < ancestor) continue;
                        if (position == ancestor) found = true;
                        else if (!_follows.TryGetValue((position, ancestor), out var known)) unknown = position;
                        else found = known;
                        if (found) break;
                    }
                    if (!found && unknown >= 0)
                    {
                        open.Push(unknown);
                        continue;
                    }
                    _follows[(next, ancestor)] = found;
                }
                open.Pop();
            }
            return _follows[(node, ancestor)];
        }

        /// <summary>The positions, in staged order, of prior operations touching a deleted affix process graph or entry.</summary>
        public IReadOnlyList<int> ClearingPositions(OperationEnvelope deletion)
        {
            EnsureClearingIndex();
            var deleted = new HashSet<Guid>();
            CollectIds(deletion.After!.Value.GetProperty("members"), deleted, reference: true);
            var found = new HashSet<int>();
            foreach (var guid in deleted)
                if (_byAfterReference!.TryGetValue(guid, out var positions))
                    foreach (var position in positions) found.Add(position);
            var entry = deletion.After!.Value.GetProperty("entry").GetString();
            if (entry is not null && _deletesByEntry!.TryGetValue(entry, out var sameEntry))
                foreach (var position in sameEntry) found.Add(position);
            if (found.Count == 0) return Array.Empty<int>();
            var ordered = found.ToArray();
            Array.Sort(ordered);
            return ordered;
        }

        private void EnsureClearingIndex()
        {
            _byAfterReference ??= new Dictionary<Guid, List<int>>();
            _deletesByEntry ??= new Dictionary<string, List<int>>(StringComparer.Ordinal);
            if (_clearingIndexedCount == Operations.Count) return;
            var references = new HashSet<Guid>();
            for (var position = _clearingIndexedCount; position < Operations.Count; position++)
            {
                var prior = Operations[position];
                if (prior.After is not { } priorAfter) continue;
                references.Clear();
                CollectIds(priorAfter, references);
                foreach (var guid in references) Index(_byAfterReference, guid, position);
                if (prior.Kind == AffixProcessDeleteOperationKinds.Delete &&
                    priorAfter.GetProperty("entry").GetString() is { } entry)
                {
                    if (!_deletesByEntry.TryGetValue(entry, out var list)) _deletesByEntry[entry] = list = [];
                    list.Add(position);
                }
            }
            _clearingIndexedCount = Operations.Count;
        }

        /// <summary>The positions, in staged order, of the earlier edits of a referenced object the operation waits on.</summary>
        public IReadOnlyList<int> EditorsMatching(OperationEnvelope operation, HashSet<Guid> references)
        {
            if (IsApproval(operation) || IsCreateEntry(operation)) return PositionsMatching(ByTarget, references);
            var found = new List<int>(PositionsMatching(ByTarget, references));
            found.AddRange(PositionsMatching(_approvalsByTarget, references));
            found.AddRange(PositionsMatching(_createEntriesByTarget, references));
            if (EditAffixTemplateDefinition.IsSlotOperation(operation.Kind))
                found.AddRange(PositionsMatching(_templateSlotsByTarget, references));
            else if (EditAffixTemplateDefinition.IsNameOperation(operation.Kind))
            {
                var ws = EditAffixTemplateDefinition.NameWritingSystem(operation);
                foreach (var position in PositionsMatching(_templateNamesByTarget, references))
                    if (ws is null || EditAffixTemplateDefinition.NameWritingSystem(Operations[position]) is not { } priorWs ||
                        string.Equals(priorWs, ws, StringComparison.OrdinalIgnoreCase))
                        found.Add(position);
            }
            else if (EditNaturalClassDefinition.IsMemberOperation(operation.Kind))
                found.AddRange(PositionsMatching(_naturalClassMembersByTarget, references));
            else if (EditNaturalClassDefinition.IsNameOperation(operation.Kind))
            {
                var ws = EditNaturalClassDefinition.LabelWritingSystem(operation);
                foreach (var position in PositionsMatching(_naturalClassNamesByTarget, references))
                    if (ws is null || EditNaturalClassDefinition.LabelWritingSystem(Operations[position]) is not { } priorWs ||
                        string.Equals(priorWs, ws, StringComparison.OrdinalIgnoreCase))
                        found.Add(position);
            }
            else if (EditNaturalClassDefinition.IsAbbreviationOperation(operation.Kind))
            {
                var ws = EditNaturalClassDefinition.LabelWritingSystem(operation);
                foreach (var position in PositionsMatching(_naturalClassAbbreviationsByTarget, references))
                    if (ws is null || EditNaturalClassDefinition.LabelWritingSystem(Operations[position]) is not { } priorWs ||
                        string.Equals(priorWs, ws, StringComparison.OrdinalIgnoreCase))
                        found.Add(position);
            }
            else
            {
                found.AddRange(PositionsMatching(_templateSlotsByTarget, references));
                found.AddRange(PositionsMatching(_templateNamesByTarget, references));
                found.AddRange(PositionsMatching(_naturalClassMembersByTarget, references));
                found.AddRange(PositionsMatching(_naturalClassNamesByTarget, references));
                found.AddRange(PositionsMatching(_naturalClassAbbreviationsByTarget, references));
            }
            found.Sort();
            return found;
        }

        private static bool IsApproval(OperationEnvelope operation) =>
            operation.Kind is ScriptureApprovalOperationKinds.Approve or ScriptureApprovalOperationKinds.Clear;

        private static bool IsCreateEntry(OperationEnvelope operation) =>
            operation.Kind == LexDbEntriesOperationKinds.Create;

        /// <summary>The positions, in staged order, of the operations indexed under any of the references.</summary>
        public IReadOnlyList<int> PositionsMatching(Dictionary<Guid, List<int>> index, HashSet<Guid> references)
        {
            var found = new List<int>();
            foreach (var reference in references)
                if (index.TryGetValue(reference, out var positions)) found.AddRange(positions);
            found.Sort();
            return found;
        }

        private static void Index(Dictionary<Guid, List<int>> index, Guid key, int position)
        {
            if (!index.TryGetValue(key, out var positions)) index[key] = positions = new List<int>();
            positions.Add(position);
        }
    }

    /// <summary>The ids of the objects the operations create, change or name.</summary>
    private static IEnumerable<Guid> NamedObjects(IEnumerable<OperationEnvelope> operations)
    {
        var named = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            if (operation.EntityId is { } created) named.Add(created.ToGuid());
            if (operation.StorageIdOverride is { } stored) named.Add(stored.ToGuid());
            if (operation.Target is { } target) named.Add(target.ToGuid());
            if (operation.After is { } after) CollectIds(after, named);
        }
        return named;
    }

    /// <summary>
    /// Returns the subset of <paramref name="operations"/> matching <paramref name="seed"/>, closed transitively
    /// over <see cref="OperationEnvelope.DependsOn"/> so <see cref="OperationExecutionOrder.Sort"/> sees every
    /// prerequisite of every kept operation while unrelated operations are skipped during scratch replay.
    /// </summary>
    internal static IReadOnlyList<OperationEnvelope> SelectForPreparation(
        IReadOnlyList<OperationEnvelope> operations, Func<OperationEnvelope, bool> seed)
    {
        var kept = new HashSet<CanonicalId>();
        var queue = new Queue<OperationEnvelope>();
        foreach (var operation in operations)
        {
            if (!seed(operation)) continue;
            if (kept.Add(operation.OperationId)) queue.Enqueue(operation);
        }
        if (kept.Count == 0) return [];
        if (kept.Count == operations.Count) return operations;
        var byId = new Dictionary<CanonicalId, OperationEnvelope>(operations.Count);
        foreach (var operation in operations) byId.TryAdd(operation.OperationId, operation);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var dependency in current.DependsOn)
            {
                if (kept.Add(dependency.OperationId) && byId.TryGetValue(dependency.OperationId, out var prerequisite))
                    queue.Enqueue(prerequisite);
            }
        }
        var selected = new List<OperationEnvelope>(kept.Count);
        foreach (var operation in operations)
            if (kept.Contains(operation.OperationId)) selected.Add(operation);
        return selected;
    }

    /// <summary>Applies one step's operations to the scratch cache, honouring the edges among them.</summary>
    private static void ApplyToScratch(LcmCache cache, IReadOnlyList<OperationEnvelope> added)
    {
        var own = added.Select(operation => operation.OperationId).ToHashSet();
        var internalOnly = added.Select(operation => new OperationEnvelope(operation.OperationId, operation.Kind,
            operation.EntityId, operation.Target, operation.After, operation.Placement,
            operation.DependsOn.Where(dependency => own.Contains(dependency.OperationId)).ToArray(),
            rationale: operation.Rationale)).ToArray();
        var byId = added.ToDictionary(operation => operation.OperationId);
        foreach (var ordered in OperationExecutionOrder.Sort(internalOnly))
            OperationHandlerRegistry.Resolve(ordered.Kind, "Draft composer preparation")
                .ApplyAndCaptureEffect(cache, byId[ordered.OperationId], new List<CanonicalId>());
    }

    private static bool ReplacesTarget(JsonElement authored, OperationEnvelope operation, params string[] kinds) =>
        ReplacementRule.SameTarget(kinds).Matches(authored, operation);

    private static OperationEnvelope WithDependencies(OperationEnvelope operation, IEnumerable<string> dependencies) =>
        new(operation.OperationId, operation.Kind, operation.EntityId, operation.Target, operation.After,
            operation.Placement, dependencies.Select(id => new OperationDependency(CanonicalId.Parse(id))).ToArray(),
            operation.StorageIdOverride, operation.Rationale, operation.Confidence, operation.Provenance,
            operation.Extensions);

    private static IEnumerable<string> BridgeDependencies(
        IEnumerable<string> dependencies, IReadOnlyDictionary<string, string[]> bridged) => dependencies
        .SelectMany(id => bridged.TryGetValue(id, out var through) ? BridgeDependencies(through, bridged) : [id])
        .Distinct(StringComparer.Ordinal);

    // The identity a step gives the object it edits, for a composer that replaces its earlier intents by identity.
    private static string? IdentityOf(ComposeStep step) =>
        step.Authored is { } authored && step.Definition?.Replaces?.Identity is { } identity ? identity(authored) : null;

    // The identities the recorded intents give, so a step whose identity none gives skips the scan for one.
    private sealed class RecordedIdentities
    {
        private readonly Dictionary<string, Func<JsonElement, string?>> _identityOf = new(StringComparer.Ordinal);
        private readonly HashSet<(string Composer, string Identity)> _recorded = new();

        public RecordedIdentities(IEnumerable<ComposeStep> steps, IEnumerable<JsonElement> provenance)
        {
            foreach (var step in steps)
                if (step.Definition?.Replaces?.Identity is { } identity) _identityOf.TryAdd(step.Composer, identity);
            foreach (var entry in provenance)
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("composer", out var composer) &&
                    composer.ValueKind == JsonValueKind.String && entry.TryGetProperty("input", out var input))
                    Add(composer.GetString()!, input);
        }

        public void Add(string composer, JsonElement input)
        {
            if (input.ValueKind == JsonValueKind.Object && _identityOf.TryGetValue(composer, out var identityOf) &&
                identityOf(input) is { } identity)
                _recorded.Add((composer, identity));
        }

        public bool MayShare(ComposeStep step) =>
            IdentityOf(step) is { } identity && _recorded.Contains((step.Composer, identity));
    }

    // Whether a recorded intent is an earlier one of the step's composer that gave the same identity.
    private static bool SharesIdentity(JsonElement provenance, ComposeStep step)
    {
        if (IdentityOf(step) is not { } identity ||
            provenance.ValueKind != JsonValueKind.Object ||
            !provenance.TryGetProperty("composer", out var composer) ||
            composer.ValueKind != JsonValueKind.String || composer.GetString() != step.Composer ||
            !provenance.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object)
            return false;
        return step.Definition!.Replaces!.Identity!(input) == identity;
    }

    private static bool ReplacesComposerIntent(JsonElement provenance, string composer, string? target)
    {
        if (provenance.ValueKind != JsonValueKind.Object ||
            !provenance.TryGetProperty("composer", out var composerValue) ||
            composerValue.ValueKind != JsonValueKind.String ||
            composerValue.GetString() != composer ||
            !provenance.TryGetProperty("input", out var input) || input.ValueKind != JsonValueKind.Object ||
            !input.TryGetProperty("target", out var targetValue) || targetValue.ValueKind != JsonValueKind.String)
            return false;
        return CanonicalId.TryParse(targetValue.GetString(), out var recorded) &&
               CanonicalId.TryParse(target, out var replacing) && CanonicalId.ByGuid.Equals(recorded, replacing);
    }

    private static Dictionary<string, HashSet<string>> BuildNaturalClassProvenanceIndex(
        IReadOnlyList<JsonElement> provenances)
    {
        var index = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var provenance in provenances)
        {
            if (provenance.ValueKind != JsonValueKind.Object ||
                !provenance.TryGetProperty("composer", out var composer) ||
                composer.ValueKind != JsonValueKind.String ||
                composer.GetString() is not ("EditNaturalClass" or "EditNaturalClassFeatures"))
                continue;
            var ids = ProvenanceOperationIds(provenance);
            if (ids is null || ids.Length == 0) continue;
            var siblings = ids.ToHashSet(StringComparer.Ordinal);
            foreach (var id in siblings) index[id] = siblings;
        }
        return index;
    }

    private static void SweepDependentEnvironmentRewrites(
        IReadOnlyList<OperationEnvelope> previousOperations,
        Dictionary<string, OperationEnvelope> previousById,
        Dictionary<string, HashSet<string>> naturalClassProvenance,
        List<OperationEnvelope>[] stepReplacedOps,
        HashSet<string> replacedSet)
    {
        for (var stepIndex = 0; stepIndex < stepReplacedOps.Length; stepIndex++)
        {
            var replacedAbbrevIds = stepReplacedOps[stepIndex]
                .Where(op => EditNaturalClassDefinition.IsAbbreviationOperation(op.Kind))
                .Select(op => op.OperationId.Value)
                .ToHashSet(StringComparer.Ordinal);
            if (replacedAbbrevIds.Count == 0) continue;
            foreach (var candidate in previousOperations)
            {
                if (candidate.Kind != PhEnvironmentStringRepresentationOperationKinds.Set ||
                    replacedSet.Contains(candidate.OperationId.Value) ||
                    !naturalClassProvenance.TryGetValue(candidate.OperationId.Value, out var siblings))
                    continue;
                var dependsOnReplacedAbbrev = candidate.DependsOn.Any(dep =>
                    replacedAbbrevIds.Contains(dep.OperationId.Value) &&
                    siblings.Contains(dep.OperationId.Value) &&
                    previousById.ContainsKey(dep.OperationId.Value));
                if (!dependsOnReplacedAbbrev) continue;
                stepReplacedOps[stepIndex].Add(candidate);
                replacedSet.Add(candidate.OperationId.Value);
            }
        }
    }

    private static bool TrySweepNamedEnvironmentRewrite(
        OperationEnvelope candidate,
        Dictionary<string, OperationEnvelope> previousById,
        Dictionary<string, HashSet<string>> naturalClassProvenance,
        List<OperationEnvelope>[] stepReplacedOps,
        HashSet<string> replacedSet)
    {
        if (candidate.Kind != PhEnvironmentStringRepresentationOperationKinds.Set ||
            !naturalClassProvenance.TryGetValue(candidate.OperationId.Value, out var siblings))
            return false;
        for (var stepIndex = 0; stepIndex < stepReplacedOps.Length; stepIndex++)
        {
            var dependsOnReplacedAbbrev = candidate.DependsOn.Any(dep =>
                replacedSet.Contains(dep.OperationId.Value) &&
                siblings.Contains(dep.OperationId.Value) &&
                previousById.TryGetValue(dep.OperationId.Value, out var depOp) &&
                EditNaturalClassDefinition.IsAbbreviationOperation(depOp.Kind) &&
                stepReplacedOps[stepIndex].Any(replaced => replaced.OperationId == dep.OperationId));
            if (!dependsOnReplacedAbbrev) continue;
            if (stepReplacedOps[stepIndex].All(existing => existing.OperationId != candidate.OperationId))
                stepReplacedOps[stepIndex].Add(candidate);
            replacedSet.Add(candidate.OperationId.Value);
            return true;
        }
        return false;
    }

    private static Dictionary<string, HashSet<string>> CollectDetachedMemberDependencies(
        IReadOnlyList<OperationEnvelope> previousOperations,
        Dictionary<string, OperationEnvelope> previousById,
        Dictionary<string, HashSet<string>> naturalClassProvenance,
        HashSet<string> replacedSet)
    {
        var detached = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var candidate in previousOperations)
        {
            if (replacedSet.Contains(candidate.OperationId.Value)) continue;
            var drop = ComputeDetachedMemberDependencies(candidate, previousById, naturalClassProvenance, replacedSet);
            if (drop is not null) detached[candidate.OperationId.Value] = drop;
        }
        return detached;
    }

    private static HashSet<string>? ComputeDetachedMemberDependencies(
        OperationEnvelope candidate,
        Dictionary<string, OperationEnvelope> previousById,
        Dictionary<string, HashSet<string>> naturalClassProvenance,
        HashSet<string> replacedSet)
    {
        if (candidate.Kind != PhEnvironmentStringRepresentationOperationKinds.Set ||
            !naturalClassProvenance.TryGetValue(candidate.OperationId.Value, out var siblings))
            return null;
        var hasRetainedAbbrev = candidate.DependsOn.Any(dep =>
            !replacedSet.Contains(dep.OperationId.Value) &&
            siblings.Contains(dep.OperationId.Value) &&
            previousById.TryGetValue(dep.OperationId.Value, out var depOp) &&
            EditNaturalClassDefinition.IsAbbreviationOperation(depOp.Kind));
        if (!hasRetainedAbbrev) return null;
        HashSet<string>? drop = null;
        foreach (var dep in candidate.DependsOn)
        {
            var depId = dep.OperationId.Value;
            if (!replacedSet.Contains(depId)) continue;
            if (!siblings.Contains(depId) ||
                !previousById.TryGetValue(depId, out var depOp) ||
                !EditNaturalClassDefinition.IsMemberOperation(depOp.Kind))
                return null;
            (drop ??= new HashSet<string>(StringComparer.Ordinal)).Add(depId);
        }
        return drop;
    }

    private static void PruneReplacedProvenance(
        List<JsonElement> provenances, string composer, string? target, HashSet<string> replacedIds)
    {
        if (replacedIds.Count == 0) return;
        for (var index = provenances.Count - 1; index >= 0; index--)
        {
            var provenance = provenances[index];
            if (!ReplacesComposerIntent(provenance, composer, target)) continue;
            var recorded = ProvenanceOperationIds(provenance);
            if (recorded is null || !recorded.Any(replacedIds.Contains)) continue;
            var remaining = recorded.Where(id => !replacedIds.Contains(id)).ToArray();
            if (remaining.Length == 0)
                provenances.RemoveAt(index);
            else
            {
                var updated = JsonNode.Parse(provenance.GetRawText())!.AsObject();
                updated["operationIds"] = JsonSerializer.SerializeToNode(remaining);
                provenances[index] = JsonSerializer.SerializeToElement(updated);
            }
        }
    }

    internal static void CollectIds(JsonElement value, HashSet<Guid> ids, bool reference = false)
    {
        if (reference && value.ValueKind == JsonValueKind.String && CanonicalId.TryParse(value.GetString(), out var id))
            ids.Add(id.ToGuid());
        else if (value.ValueKind == JsonValueKind.Object)
            foreach (var property in value.EnumerateObject())
                CollectIds(property.Value, ids, property.Name is "msa" or "featStruc" or "feature" or "value" or
                    "entry" or "form" or "inflType" or "morphType" or "sense" or "recordTypeId" or "wordformId" or
                    "analysisId" or "words" or "environments" or "members" or "phoneme" or
                    "naturalClass" or "ref" or "member" or "variant" or "component" or "components" or "primaryLexemes" or "variantType" or "first" or "rest" or "replacement" or "allomorphs" or "left" or "right" or "result" or "rule");
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) CollectIds(item, ids, reference);
    }
}
