using System.Text.Json;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Resolution;
using SIL.LCModel;

namespace SIL.Motif.Host.Analysis;

/// <summary>One action a person collected for a word and a chosen analysis.</summary>
/// <param name="Kind">The operation kind to compose.</param>
/// <param name="WordformId">The wordform that owns the analysis.</param>
/// <param name="Reading">The selected parser reading, when the action uses one.</param>
/// <param name="StoredAnalysisId">The exact stored analysis selected by the person.</param>
/// <param name="ChangeId">The pending change identity carried into operation metadata.</param>
/// <param name="CreatedInProposal">
/// Entities the same Proposal creates, each mapped to its creating operation. A reading morph that names one is not
/// looked up in the project, and the composed analysis declares a dependency on the creating operation.
/// </param>
/// <param name="IsTaken">
/// Says whether an id names an object outside the live project: a Draft id, or one an applied Proposal created and later
/// deleted. A new analysis never takes such an id. Inside a compose scope its predicate applies too.
/// </param>
/// <param name="MorphSenses">Optional lexical sense id per morph in <paramref name="Reading"/>, aligned by index.</param>
public sealed record AnalysisChangeIntent(string Kind, CanonicalId WordformId, ParseAnalysis? Reading,
    CanonicalId? StoredAnalysisId = null, string? ChangeId = null,
    IReadOnlyDictionary<CanonicalId, CanonicalId>? CreatedInProposal = null,
    Func<CanonicalId, bool>? IsTaken = null,
    IReadOnlyList<CanonicalId?>? MorphSenses = null);

/// <summary>Actions that a collected word change can request.</summary>
public static class AnalysisChangeKinds
{
    /// <summary>Approve the selected analysis.</summary>
    public const string Approve = "approve";
    /// <summary>Disapprove the selected analysis.</summary>
    public const string Reject = "reject";
    /// <summary>Return the selected analysis to Unknown.</summary>
    public const string Candidate = "candidate";
    /// <summary>Add the selected parser reading as Unknown.</summary>
    public const string AddCandidate = "add-candidate";
    /// <summary>Mark the wordform spelling as incorrect.</summary>
    public const string IncorrectSpelling = "incorrect-spelling";
    public const string RemoveAnalysis = "remove-analysis";
}

/// <summary>Composes a collected word change into closed analysis operations against a live project.</summary>
public static class AnalysisChangeComposer
{
    /// <summary>Composes one collected analysis decision into closed operations for the live project.</summary>
    /// <param name="cache">The caller-owned project cache.</param>
    /// <param name="intent">The selected decision and its analysis identity.</param>
    /// <returns>The operations that implement the decision.</returns>
    public static IReadOnlyList<OperationEnvelope> Build(LcmCache cache, AnalysisChangeIntent intent)
    {
        // A wordform the same Proposal creates has no analyses yet, and only an addition can name it.
        var creator = default(CanonicalId?);
        if (intent.Kind == AnalysisChangeKinds.AddCandidate &&
            intent.CreatedInProposal?.TryGetValue(intent.WordformId, out var created) == true) creator = created;
        var wordform = creator is null ? Resolve<IWfiWordform>(cache, intent.WordformId) : null;
        if (intent.Kind == AnalysisChangeKinds.IncorrectSpelling)
            return [new OperationEnvelope(DerivedId(intent, "spelling-operation", intent.WordformId), WfiWordformSpellingStatusOperationKinds.SetSpellingStatus,
                target: intent.WordformId, after: JsonSerializer.SerializeToElement(new { value = 2 }),
                extensions: ChangeExtension(intent.ChangeId))];

        if (intent.Kind == AnalysisChangeKinds.RemoveAnalysis)
        {
            if (intent.StoredAnalysisId is not { } storedAnalysisId ||
                !wordform!.AnalysesOC.Any(analysis => analysis.Guid == storedAnalysisId.ToGuid()))
                throw new InvalidOperationException("Choose one stored analysis under this wordform to remove.");
            return [new OperationEnvelope(DerivedId(intent, "delete-operation", storedAnalysisId), WfiAnalysisOperationKinds.DeleteAnalysis,
                target: storedAnalysisId,
                after: JsonSerializer.SerializeToElement(new { }),
                extensions: ChangeExtension(intent.ChangeId))];
        }

        var reading = intent.Reading;
        IWfiAnalysis[] existing;
        if (reading is null && intent.StoredAnalysisId is { } decided &&
            intent.Kind is AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or AnalysisChangeKinds.Candidate)
        {
            // A person deciding on an analysis already stored needs no parser reading to find it.
            existing = wordform!.AnalysesOC.Where(analysis => analysis.Guid == decided.ToGuid()).ToArray();
            if (existing.Length != 1)
                throw new InvalidOperationException("Choose one stored analysis under this wordform.");
        }
        else
        {
            reading ??= intent.Reading ?? throw new InvalidOperationException(
                $"'{intent.Kind}' requires an Assessment with a parser reading for this word.");
            if (reading.Morphs.Count == 0)
                throw new InvalidOperationException("A parser reading requires at least one morph.");
            var matched = reading;
            existing = (wordform?.AnalysesOC ?? Enumerable.Empty<IWfiAnalysis>()).Where(analysis => Matches(analysis, matched) &&
                (intent.StoredAnalysisId is null || analysis.Guid == intent.StoredAnalysisId.Value.ToGuid())).ToArray();
            if (intent.StoredAnalysisId is not null && existing.Length != 1)
                throw new InvalidOperationException("The chosen stored analysis does not match the reading.");
        }
        if (intent.Kind is AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or AnalysisChangeKinds.Candidate &&
            existing.Length > 1)
            throw new InvalidOperationException("Several stored analyses match this reading. Choose one by its stored identity.");

        if (intent.Kind == AnalysisChangeKinds.Candidate)
        {
            if (existing.Length == 0)
                throw new InvalidOperationException("The parser reading has no stored analysis to return to candidate.");
            return existing.Select(analysis => (Analysis: analysis,
                    Opinion: analysis.GetAgentOpinion(cache.LangProject.DefaultUserAgent)))
                .Where(item => item.Opinion != Opinions.noopinion)
                .Select(item => OpinionOperation(intent, item.Analysis, item.Opinion == Opinions.approves))
                .ToArray();
        }

        if (intent.Kind == AnalysisChangeKinds.AddCandidate && existing.Length > 0)
            throw new InvalidOperationException("The parser reading already has a stored analysis.");
        if (intent.Kind is not (AnalysisChangeKinds.Approve or AnalysisChangeKinds.Reject or AnalysisChangeKinds.AddCandidate))
            throw new InvalidOperationException($"Unknown collected change kind '{intent.Kind}'.");

        var operations = new List<OperationEnvelope>();
        CanonicalId analysisId;
        CanonicalId? creationId = null;
        if (existing.Length == 0)
        {
            var prerequisites = creator is { } wordformCreate
                ? new List<OperationDependency> { new(wordformCreate) } : [];
            for (var index = 0; index < reading!.Morphs.Count; index++)
            {
                var morph = reading.Morphs[index];
                var formId = morph.Form is { } form ? FromGuid(form) : (CanonicalId?)null;
                var msaId = morph.Msa is { } msa ? FromGuid(msa) : (CanonicalId?)null;
                var formCreated = formId is { } fid && Created(fid);
                var msaCreated = msaId is { } mid && Created(mid);
                if (formId is { } checkForm && !formCreated)
                    Resolve<IMoForm>(cache, checkForm);
                if (msaId is { } checkMsa && !msaCreated)
                    Resolve<IMoMorphSynAnalysis>(cache, checkMsa);
                if (morph.InflType is { } infl && !Created(FromGuid(infl)))
                    Resolve<ILexEntryInflType>(cache, FromGuid(infl));
                if (intent.MorphSenses is { } senses && index < senses.Count && senses[index] is { } senseId &&
                    !Created(senseId))
                {
                    MorphBundleSenseValidation.ValidateEntryMatch(
                        cache, senseId, formId, msaId, !formCreated, !msaCreated,
                        nameof(AnalysisChangeComposer));
                }
            }
            creationId = DerivedId(intent, "creation-operation", intent.WordformId);
            analysisId = FreshAnalysisId(cache, intent);
            operations.Add(new OperationEnvelope(creationId.Value, WfiAnalysisOperationKinds.CreateAnalysis,
                entityId: analysisId, target: intent.WordformId,
                after: MorphPayload(reading!, intent.MorphSenses),
                dependsOn: prerequisites, extensions: ChangeExtension(intent.ChangeId)));

            bool Created(CanonicalId id)
            {
                if (intent.CreatedInProposal is null || !intent.CreatedInProposal.TryGetValue(id, out var creator))
                    return false;
                if (!prerequisites.Any(item => item.OperationId == creator))
                    prerequisites.Add(new OperationDependency(creator));
                return true;
            }
        }
        else
            analysisId = CanonicalId.FromGuid(existing[0].Guid);

        if (intent.Kind != AnalysisChangeKinds.AddCandidate)
        {
            IEnumerable<CanonicalId> targets = creationId is null ? existing.Select(analysis => CanonicalId.FromGuid(analysis.Guid)) :
                [analysisId];
            foreach (var target in targets)
                operations.Add(new OperationEnvelope(DerivedId(intent, "evaluation-operation", target), WfiAnalysisOperationKinds.AddRefEvaluations,
                    target: target,
                    after: JsonSerializer.SerializeToElement(new
                {
                    member = intent.Kind == AnalysisChangeKinds.Approve ? HumanEvaluationPayload.Approves : HumanEvaluationPayload.Disapproves,
                }),
                dependsOn: creationId is { } prerequisite ? [new OperationDependency(prerequisite)] : [],
                extensions: ChangeExtension(intent.ChangeId)));
        }
        return operations;
    }

    // Derived from the decision and its subject, so every copy composes the same ids.
    private static CanonicalId DerivedId(AnalysisChangeIntent intent, string role, CanonicalId subject) =>
        DerivedIdentity.Derive($"analysis-change-{role}",
            JsonSerializer.Serialize(new
            {
                intent.Kind, wordform = intent.WordformId.Value, stored = intent.StoredAnalysisId?.Value,
                intent.ChangeId,
                morphs = intent.Reading is null ? null : MorphPayload(intent.Reading, intent.MorphSenses).GetRawText(),
            }), subject.Value);

    // The derived id, salted while the project, the Draft or applied history already holds that id.
    private static CanonicalId FreshAnalysisId(LcmCache cache, AnalysisChangeIntent intent)
    {
        var id = DerivedId(intent, "analysis", intent.WordformId);
        for (var salt = 1; cache.ServiceLocator.GetInstance<ICmObjectRepository>().TryGetObject(id.ToGuid(), out _) ||
                   intent.IsTaken?.Invoke(id) == true || DerivedIdScope.IsTakenInScope(id); salt++)
        {
            if (salt > DerivedIdScope.MaxSalt) throw new InvalidOperationException(DerivedIdScope.SaltRefusal);
            id = DerivedId(intent, "analysis#" + salt, intent.WordformId);
        }
        return id;
    }

    private static OperationEnvelope OpinionOperation(AnalysisChangeIntent intent, IWfiAnalysis analysis, bool approves) =>
        new(DerivedId(intent, approves ? "remove-approval-operation" : "remove-disapproval-operation",
                CanonicalId.FromGuid(analysis.Guid)), WfiAnalysisOperationKinds.RemoveRefEvaluations,
            target: CanonicalId.FromGuid(analysis.Guid),
            after: JsonSerializer.SerializeToElement(new
            {
                member = approves ? HumanEvaluationPayload.Approves : HumanEvaluationPayload.Disapproves,
            }), extensions: ChangeExtension(intent.ChangeId));

    private static JsonElement? ChangeExtension(string? changeId) => changeId is null
        ? null : JsonSerializer.SerializeToElement(new { changeId });

    /// <summary>Tests whether a live stored analysis has the selected parser reading's morphology.</summary>
    /// <param name="analysis">The stored analysis in the caller-owned project.</param>
    /// <param name="reading">The parser reading to compare.</param>
    /// <returns>Whether the ordered morph identities and guessed forms match.</returns>
    public static bool Matches(IWfiAnalysis analysis, ParseAnalysis reading) =>
        AnalysisMorphologyMatcher.Matches(reading, new ApprovedMorphology(analysis.MorphBundlesOS
            .Select(bundle => new ApprovedMorph(bundle.MorphRA?.Guid.ToString("D"), bundle.MsaRA?.Guid.ToString("D"),
                bundle.InflTypeRA?.Guid.ToString("D"), bundle.Form.AvailableWritingSystemIds
                    .Select(ws => bundle.Form.get_String(ws)?.Text)
                    .Where(text => text is not null).Cast<string>().ToArray()))
            .ToArray()));

    private static TRef Resolve<TRef>(LcmCache cache, CanonicalId id) where TRef : ICmObject
    {
        var resolved = CanonicalIdResolver.Resolve(cache, id);
        if (resolved is TRef typed) return typed;
        var expectedName = typeof(TRef).Name.StartsWith("I", StringComparison.Ordinal)
            ? typeof(TRef).Name[1..] : typeof(TRef).Name;
        throw new InvalidOperationException(
            $"'{nameof(AnalysisChangeComposer)}' operation: referenced object '{id.Value}' is not a {expectedName} " +
            $"(it is a {resolved.GetType().Name}).");
    }

    private static CanonicalId FromGuid(string value) => CanonicalId.FromGuid(Guid.Parse(value));

    private static JsonElement MorphPayload(ParseAnalysis reading, IReadOnlyList<CanonicalId?>? morphSenses = null)
    {
        var morphs = reading.Morphs.Select((morph, index) =>
        {
            var fields = new Dictionary<string, string>();
            if (morph.Form is { } form) fields["form"] = FromGuid(form).Value;
            if (morph.Msa is { } msa) fields["msa"] = FromGuid(msa).Value;
            if (morph.InflType is { } infl) fields["inflType"] = FromGuid(infl).Value;
            if (morphSenses is not null && index < morphSenses.Count && morphSenses[index] is { } sense)
                fields["sense"] = sense.Value;
            if (morph.GuessedString is { } guessed) fields["guessedString"] = guessed;
            return fields;
        }).ToArray();
        return JsonSerializer.SerializeToElement(new { morphs });
    }
}
