using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Dispositions;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.HandAnalysis;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;

namespace SIL.Motif.Commands.Answers;

/// <summary>A <c>misspelled</c> Answer's decision awaiting batched staging into <c>Motif · Decisions · project</c>.</summary>
/// <param name="Change">The Trial's change.</param>
/// <param name="Intended">The person's standing intended form to preserve, or null.</param>
/// <param name="Rationale">The Answer's rationale, or null.</param>
/// <param name="Marker">The <c>extensions.answer</c> marker that ties per-Answer operations to this Answer.</param>
internal sealed record PendingMisspelled(TrialChange Change, string? Intended, string? Rationale, JsonElement Marker);

/// <summary>What composing one change's Answer produced.</summary>
/// <param name="Operations">The record operation and the FieldWorks operations that carry the Answer, all marked as the Answer's.</param>
/// <param name="Record">The Answer the record operation holds.</param>
/// <param name="Misspelled">When the Answer needs a Decisions Text paragraph, the details to batch through <c>MotifDecisionComposer</c>.</param>
internal sealed record ComposedAnswer(IReadOnlyList<OperationEnvelope> Operations, AnswerRecord Record,
    PendingMisspelled? Misspelled = null);

/// <summary>
/// Composes an Answer to one change of a Trial. A person's Answer becomes the default user's evaluation; the assistant's becomes
/// an evaluation by the Motif assistant agent. An Answer that overturns a person's decision is a Correction: it needs a rationale
/// and, from the assistant, writes nothing until a person records it.
/// </summary>
internal static class AnswerComposer
{
    private static readonly ConditionalWeakTable<LcmCache, Dictionary<string, IWfiWordform>> Wordforms = new();

    /// <summary>The changes of the Trial an Answer names, or the refusal that says the Trial holds none of them.</summary>
    internal static IReadOnlyList<TrialChange> Select(IReadOnlyList<TrialChange> trial, AnswerIntent intent)
    {
        var selected = intent.Change is { } change
            ? trial.Where(item => item.Id == change).ToArray()
            : trial.Where(item => item.Group == intent.Group).ToArray();
        if (selected.Length > 0) return selected;
        var named = intent.Change ?? intent.Group!;
        throw new AnswerRefusal(RefusalCodes.AnalysisDecisionChangeNotInTrial, FailureReason.Refused,
            $"The Proposal's newest Trial holds no {(intent.Change is null ? "signature group" : "change")} '{named}'. " +
            "Read the Trial's readings for the ids it does hold, or run a Trial.",
            new Dictionary<string, string> { [intent.Change is null ? "group" : "change"] = named });
    }

    /// <summary>Composes the Answer to one change.</summary>
    /// <param name="cache">The project the Answer is checked against.</param>
    /// <param name="change">The Trial's change.</param>
    /// <param name="intent">The Answer asked for.</param>
    /// <param name="assistant">Whether the Motif assistant, not a person, is answering.</param>
    /// <param name="storedPerson">A person's standing decision on the change's word and Reading in the Motif store, or null.</param>
    /// <param name="storedAssistant">The assistant's standing decision on the change's word and Reading in the Motif store, or null.</param>
    /// <param name="isTaken">Says whether an id is already used outside the project.</param>
    /// <param name="standing">The word's standing disposition in the project, or null.</param>
    /// <param name="personApprovesAny">Whether a person's standing decision in the Motif store approves any Reading of the change's word, or null.</param>
    /// <param name="pendingCorrection">The assistant's pending Correction of the change in the Draft, which a person's Answer settles and records.</param>
    /// <param name="deferSpellingStatus">When true, <c>MotifDecisionComposer</c> emits the person's <c>SetSpellingStatus</c> in the batched Decisions Text step instead of here.</param>
    internal static ComposedAnswer Build(LcmCache cache, TrialChange change, AnswerIntent intent, bool assistant,
        Func<TrialChange, string?> storedPerson, Func<TrialChange, string?> storedAssistant, Func<CanonicalId, bool>? isTaken,
        Func<TrialChange, AnswerRecord?>? pendingCorrection = null, Func<TrialChange, ProjectDisposition?>? standing = null,
        Func<TrialChange, bool>? personApprovesAny = null, bool deferSpellingStatus = false)
    {
        var by = assistant ? AnswerAuthors.Assistant : AnswerAuthors.Person;
        var wordform = FindWordform(cache, change.Word);
        var reading = ToReading(change.Signature);
        var signature = JsonSerializer.Serialize(change.Signature);
        if (intent.Promote) return Promote(cache, change, intent, assistant, wordform, reading, signature, storedAssistant, isTaken, pendingCorrection);

        var decision = intent.Decision!;
        var held = wordform is not null;
        var operations = new List<OperationEnvelope>();
        var correction = false;
        (string? Intended, string? Rationale)? pendingMisspelled = null;
        if (decision == AnswerDecisions.Misspelled)
        {
            // When staging into a Decisions Text, MotifDecisionComposer emits the person's SetSpellingStatus too.
            if (held && !assistant && !deferSpellingStatus)
                operations.AddRange(AnalysisChangeComposer.Build(cache,
                    new AnalysisChangeIntent(AnalysisChangeKinds.IncorrectSpelling, CanonicalId.FromGuid(wordform!.Guid), null)));
            var standingRow = standing?.Invoke(change);
            var personRow = standingRow is { ByAgent: false } ? standingRow : null;
            if (assistant)
            {
                // A person's other disposition of the word, or approval of any Reading, makes it a Correction.
                var human = HumanDecision(cache, wordform, reading) ?? (held ? null : storedPerson(change));
                var approvesOther = human is null && ((held && HumanApprovesAny(cache, wordform!)) || personApprovesAny?.Invoke(change) == true);
                correction = (personRow is not null && personRow.Category != DispositionCategories.Wire(DispositionCategory.Misspelling) &&
                    personRow.Category != DispositionCategories.Wire(DispositionCategory.NonWord)) || human == AnswerDecisions.Approve || approvesOther;
                if (correction) RequireRationale(intent, change, human ?? (approvesOther ? AnswerDecisions.Approve : personRow!.Category));
            }
            if (!(assistant && correction) && deferSpellingStatus)
            {
                var intended = !assistant && personRow?.Category == DispositionCategories.Wire(DispositionCategory.Misspelling)
                    ? personRow.Intended : null;
                pendingMisspelled = (intended, intent.Rationale);
            }
        }
        else
        {
            var human = HumanDecision(cache, wordform, reading) ?? (held ? null : storedPerson(change));
            var approves = decision == AnswerDecisions.Approve;
            correction = human is not null && human != decision;
            if (correction) RequireRationale(intent, change, human!);
            if (held && !(assistant && correction))
                operations.AddRange(assistant ? AssistantEvaluation(cache, wordform!, reading, approves, change, isTaken)
                    : PersonEvaluation(cache, wordform!, reading, approves, change, isTaken));
        }

        var record = new AnswerRecord(change.Word.Normalize(NormalizationForm.FormC), change.Id, intent.Group, decision, by, held, signature,
            intent.Rationale, correction);
        if (!assistant) record = Settled(record, change, pendingCorrection);
        return Finish(cache, change, record, wordform, operations, pendingMisspelled);
    }

    private static void RequireRationale(AnswerIntent intent, TrialChange change, string standing)
    {
        if (!string.IsNullOrWhiteSpace(intent.Rationale)) return;
        var said = standing switch
        {
            AnswerDecisions.Approve => "approved",
            AnswerDecisions.Disapprove => "disapproved",
            _ => $"recorded '{standing}' for",
        };
        throw new AnswerRefusal(RefusalCodes.AnalysisDecisionRationaleRequired, FailureReason.InvalidArgument,
            $"A person {said} '{change.Word}' and this Answer overturns that, so it needs a rationale: say why in 'rationale'.",
            new Dictionary<string, string> { ["change"] = change.Id, ["word"] = change.Word });
    }

    private static ComposedAnswer Promote(LcmCache cache, TrialChange change, AnswerIntent intent, bool assistant, IWfiWordform? wordform,
        ParseAnalysis reading, string signature, Func<TrialChange, string?> storedAssistant, Func<CanonicalId, bool>? isTaken,
        Func<TrialChange, AnswerRecord?>? pendingCorrection)
    {
        if (assistant)
            throw new AnswerRefusal(RefusalCodes.AnalysisDecisionPromotePersonOnly, FailureReason.Refused,
                "Only a person promotes: run the verb as a person, without --autonomous.");
        if (wordform is null)
        {
            // The assistant's Agent Approval on a word the project lacks is in the store; promoting makes it a person's.
            var stored = storedAssistant(change) ?? throw NothingToPromote(change);
            return Finish(cache, change, Settled(new AnswerRecord(change.Word.Normalize(NormalizationForm.FormC), change.Id, intent.Group, stored,
                AnswerAuthors.Person, false, signature, intent.Rationale), change, pendingCorrection), null, []);
        }
        var agent = cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(
            MotifAssistantAgent.IdentityOf(cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version), out var found) ? found as ICmAgent : null;
        var operations = new List<OperationEnvelope>();
        foreach (var analysis in wordform.AnalysesOC.Where(item => AnalysisChangeComposer.Matches(item, reading)))
        {
            var opinion = agent is null ? Opinions.noopinion : analysis.GetAgentOpinion(agent);
            if (opinion == Opinions.noopinion) continue;
            operations.AddRange(AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
                opinion == Opinions.approves ? AnalysisChangeKinds.Approve : AnalysisChangeKinds.Reject,
                CanonicalId.FromGuid(wordform.Guid), reading, CanonicalId.FromGuid(analysis.Guid), null, null, isTaken)));
        }
        if (operations.Count == 0)
            throw NothingToPromote(change);
        var record = new AnswerRecord(change.Word.Normalize(NormalizationForm.FormC), change.Id, intent.Group, AnswerRecord.Promote,
            AnswerAuthors.Person, true, signature, intent.Rationale);
        return Finish(cache, change, Settled(record, change, pendingCorrection), wordform, operations);
    }

    // A person's Answer that settles the assistant's pending Correction keeps what it settled.
    private static AnswerRecord Settled(AnswerRecord record, TrialChange change, Func<TrialChange, AnswerRecord?>? pendingCorrection) =>
        pendingCorrection?.Invoke(change) is { } settled
            ? record with { ResolvedDecision = settled.Decision, ResolvedRationale = settled.Rationale } : record;

    private static AnswerRefusal NothingToPromote(TrialChange change) =>
        new(RefusalCodes.AnalysisDecisionNothingToPromote, FailureReason.Refused,
            $"The assistant has no Agent Approval of '{change.Word}' for this change, so there is nothing to promote.",
            new Dictionary<string, string> { ["change"] = change.Id, ["word"] = change.Word });

    private static ComposedAnswer Finish(LcmCache cache, TrialChange change, AnswerRecord record, IWfiWordform? wordform,
        List<OperationEnvelope> operations, (string? Intended, string? Rationale)? pendingMisspelled = null)
    {
        var marker = JsonSerializer.SerializeToElement(new
        {
            answer = new { change = change.Id, by = record.By, correction = record.Correction },
        });
        var target = wordform is null
            ? DerivedIdentity.Derive("answer-word", change.Word.Normalize(NormalizationForm.FormD), string.Empty)
            : CanonicalId.FromGuid(wordform.Guid);
        var recordOperation = new OperationEnvelope(DerivedIdentity.Derive("answer-record", change.Id, record.By + "\n" + record.Decision),
            AnswerOperationKinds.Record, target: target, after: record.ToPayload(),
            dependsOn: [], extensions: marker);
        var deferred = pendingMisspelled is { } item
            ? new PendingMisspelled(change, item.Intended, item.Rationale, marker) : null;
        return new ComposedAnswer([recordOperation, .. operations.Select(operation => Marked(operation, marker))], record, deferred);
    }

    internal static OperationEnvelope Marked(OperationEnvelope operation, JsonElement marker) =>
        new(operation.OperationId, operation.Kind, operation.EntityId, operation.Target, operation.After, operation.Placement,
            operation.DependsOn, operation.StorageIdOverride, operation.Rationale, operation.Confidence, operation.Provenance, marker);

    private static IReadOnlyList<OperationEnvelope> PersonEvaluation(LcmCache cache, IWfiWordform wordform, ParseAnalysis reading,
        bool approves, TrialChange change, Func<CanonicalId, bool>? isTaken)
    {
        var wordformId = CanonicalId.FromGuid(wordform.Guid);
        var kind = approves ? AnalysisChangeKinds.Approve : AnalysisChangeKinds.Reject;
        var matching = wordform.AnalysesOC.Where(analysis => AnalysisChangeComposer.Matches(analysis, reading)).ToArray();
        if (matching.Length == 0)
            return AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(kind, wordformId, reading, null, null, null, isTaken));
        return [.. matching.SelectMany(analysis => AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
            kind, wordformId, reading, CanonicalId.FromGuid(analysis.Guid), null, null, isTaken)))];
    }

    private static IReadOnlyList<OperationEnvelope> AssistantEvaluation(LcmCache cache, IWfiWordform wordform, ParseAnalysis reading,
        bool approves, TrialChange change, Func<CanonicalId, bool>? isTaken)
    {
        var wordformId = CanonicalId.FromGuid(wordform.Guid);
        var matching = wordform.AnalysesOC.Where(analysis => AnalysisChangeComposer.Matches(analysis, reading)).ToArray();
        var operations = new List<OperationEnvelope>();
        OperationEnvelope? creation = null;
        CanonicalId[] targets;
        if (matching.Length == 0)
        {
            creation = AnalysisChangeComposer.Build(cache, new AnalysisChangeIntent(
                AnalysisChangeKinds.AddCandidate, wordformId, reading, null, null, null, isTaken)).Single();
            operations.Add(creation);
            targets = [creation.EntityId!.Value];
        }
        else targets = [.. matching.Select(analysis => CanonicalId.FromGuid(analysis.Guid))];
        foreach (var target in targets)
            operations.Add(AgentEvaluation(cache,
                DerivedIdentity.Derive("answer-agent-evaluation", change.Id + "\n" + approves, target.Value), target, approves,
                creation is null ? [] : [new OperationDependency(creation.OperationId)]));
        return operations;
    }

    /// <summary>The operation that records, or takes back, the Motif assistant agent's evaluation of one analysis.</summary>
    internal static OperationEnvelope AgentEvaluation(LcmCache cache, CanonicalId operationId, CanonicalId analysis, bool approves,
        IReadOnlyList<OperationDependency> dependsOn, string kind = WfiAnalysisAgentEvaluationOperationKinds.Add)
    {
        var agent = new
        {
            id = CanonicalId.FromGuid(MotifAssistantAgent.IdentityOf(cache.LangProject.Guid, MotifAssistantAgent.Name, MotifAssistantAgent.Version)).Value,
            name = MotifAssistantAgent.Name,
            version = MotifAssistantAgent.Version,
        };
        return new OperationEnvelope(operationId, kind, target: analysis,
            after: JsonSerializer.SerializeToElement(new { agent, member = approves ? "approves" : "disapproves" }),
            dependsOn: dependsOn);
    }

    // The decision a person already made about this Reading in the project, or null when none stands.
    private static string? HumanDecision(LcmCache cache, IWfiWordform? wordform, ParseAnalysis reading)
    {
        if (wordform is null) return null;
        foreach (var analysis in wordform.AnalysesOC.Where(item => AnalysisChangeComposer.Matches(item, reading)))
            foreach (var user in HumanAgents(cache))
                switch (analysis.GetAgentOpinion(user))
                {
                    case Opinions.approves: return AnswerDecisions.Approve;
                    case Opinions.disapproves: return AnswerDecisions.Disapprove;
                }
        return null;
    }

    // Whether a person approved any Reading of the word in the project.
    private static bool HumanApprovesAny(LcmCache cache, IWfiWordform wordform)
    {
        var users = HumanAgents(cache);
        return wordform.AnalysesOC.Any(analysis => users.Any(user => analysis.GetAgentOpinion(user) == Opinions.approves));
    }

    // A person's agents: the default user first, then every other human agent of the project.
    private static IReadOnlyList<ICmAgent> HumanAgents(LcmCache cache) =>
        [cache.LangProject.DefaultUserAgent, .. cache.LangProject.AnalyzingAgentsOC.Where(agent => agent.Human && agent != cache.LangProject.DefaultUserAgent)];

    internal static ParseAnalysis ToReading(ReadingSignature signature) => new(signature.Morphemes
        .Select(morpheme => new ParseMorph(Guided(morpheme.AllomorphId), Guided(morpheme.MsaId), Guided(morpheme.InflectionTypeId), null)).ToArray());

    // The parse reading names objects by Guid; a signature may hold a canonical id.
    private static string? Guided(string? id) => id is null ? null
        : Guid.TryParse(id, out var guid) ? guid.ToString("D") : CanonicalId.Parse(id).ToGuid().ToString("D");

    private static IWfiWordform? FindWordform(LcmCache cache, string word)
    {
        var index = Wordforms.GetValue(cache, project =>
        {
            var byText = new Dictionary<string, IWfiWordform>(StringComparer.Ordinal);
            foreach (var wordform in project.ServiceLocator.GetInstance<IWfiWordformRepository>().AllInstances())
                foreach (var ws in wordform.Form.AvailableWritingSystemIds)
                    if (wordform.Form.get_String(ws)?.Text is { Length: > 0 } text)
                        byText.TryAdd(text.Normalize(NormalizationForm.FormD), wordform);
            return byText;
        });
        return index.GetValueOrDefault(word.Normalize(NormalizationForm.FormD));
    }
}
