using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>
/// Single source of truth for whether an operation or Proposal is parse-neutral and exempt from requiring
/// a Trial or Correctness Assessment. Delegates operation classification to <see cref="ParseImpactRegistry"/>
/// and adds bound-Dry-Run effect matching plus project-read exemption checks.
/// </summary>
/// <remarks>
/// Three intentional differences remain between the Trial gate (no Dry Run) and Readiness (bound Dry Run):
/// <list type="bullet">
/// <item><c>guide/pattern/*</c> stays Trial-gated per ADR 0044 while remaining Readiness-exempt.</item>
/// <item><c>scripture/source/{approveOccurrence,clearOccurrence}</c> (and paired chosen-analysis ops) are
/// analysis changes, so they stay Trial-gated; Readiness exempts them for a person's Apply.</item>
/// <item>Non-Guide <c>text/setParagraphs</c> and <c>text/setRichString</c> (other than
/// <c>MoInflClass.Description</c>) stay Trial-gated unless targeting a Guide section (or one created in
/// the Proposal), while Readiness exempts them when the Dry Run matches the parsed payload's field.</item>
/// </list>
/// </remarks>
internal static class OperationParseImpact
{
    public const string JudgmentExemptionReason =
        "The bound Dry Run shows only Notebook judgment record, owned-text, and reserved-field effects; " +
        "it touches no grammar, lexicon, or FieldWorks Text object.";

    public const string ProseExemptionReason =
        "The bound Dry Run shows only edits of prose fields, which the parser does not read.";

    public const string SourceExemptionReason =
        "The bound Dry Run shows only edits of the Motif Sources list, which the parser does not read.";

    public const string SourceApprovalReason =
        "The bound Dry Run shows only approvals of Source Occurrences and the approved analyses they choose, which " +
        "change no grammar.";

    public const string WritingSystemAddExemptionReason =
        "The bound Dry Run shows only added vernacular writing systems, which the parser does not read until one is made the default.";

    public const string ActiveParserExemptionReason =
        "No Trial is needed, because this Proposal only sets the active parser to HC and a Trial parses with " +
        "HermitCrab whatever that setting says.";

    public const string GuideNotesExemptionReason =
        "Every operation edits the Grammar Guide or the Note of a Text segment, so no word can be lost.";

    public const string MetadataExemptionReason =
        "The bound Dry Run shows only parse-neutral metadata, gloss, bibliography, or grammar display-label edits, " +
        "which no parse reads.";

    public const string SensesExemptionReason =
        "Every operation edits only definitions, sense order, subsenses, or parse-neutral new senses, " +
        "which no parse reads.";

    public const string WordDecisionExemptionReason =
        "The bound Dry Run shows only Motif word-decision text, tag, wordform, candidate analysis, or agent " +
        "evaluation effects, which change no grammar.";

    public const string MixedExemptionReason =
        "Every operation and bound Dry Run effect is parse-neutral, so no parse can change.";

    private enum TrialClassification { NonExempt, ExemptWithoutProject, NeedsProjectRead }

    private sealed record TrialPlan(
        TrialClassification Classification,
        bool NeedsWsCheck,
        IReadOnlyList<CanonicalId> GuideTargets,
        IReadOnlySet<string> CreatedGuides,
        IReadOnlyList<OperationEnvelope> SenseOps);

    private sealed record SlotExpectation(
        string Target,
        string Field,
        Func<ExpectedEffect, bool>? Predicate = null);

    internal static IReadOnlySet<string> AlwaysNeutralKinds => ParseImpactRegistry.AlwaysNeutralExemptionKinds;

    /// <summary>True when a stored Proposal needs no Trial under the autonomous Trial gate.</summary>
    internal static bool IsExemptProposal(ProjectLocator project, ProposalRecord proposal, LcmCache? live = null,
        Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries = null) =>
        proposal.ProposalJson is { } json &&
        IsExempt(project, ProposalJsonParser.Parse(json).Operations, live, gdrSummaries);

    /// <summary>True when every operation is exempt from the Trial gate without reading the project.</summary>
    internal static bool IsExemptWithoutProject(IReadOnlyList<OperationEnvelope> operations) =>
        ClassifyForTrialGate(operations).Classification == TrialClassification.ExemptWithoutProject;

    /// <summary>True when deciding Trial-gate exemption requires reading the project.</summary>
    internal static bool NeedsProjectRead(IReadOnlyList<OperationEnvelope> operations) =>
        ClassifyForTrialGate(operations).Classification == TrialClassification.NeedsProjectRead;

    /// <summary>True when every operation is exempt from the Trial gate, reading the project only if needed.</summary>
    internal static bool IsExempt(ProjectLocator project, IReadOnlyList<OperationEnvelope> operations,
        LcmCache? live = null, Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries = null,
        SavedProjectRead? saved = null)
    {
        var plan = ClassifyForTrialGate(operations);
        if (plan.Classification == TrialClassification.NonExempt) return false;
        if (plan.Classification == TrialClassification.ExemptWithoutProject) return true;

        bool CheckAgainstCache(LcmCache cache)
        {
            if (plan.NeedsWsCheck && !cache.ServiceLocator.WritingSystems.CurrentVernacularWritingSystems.Any())
                return false;
            if (plan.SenseOps.Count > 0)
            {
                var createdSenses = CreatedSenseMap.From(operations);
                if (plan.SenseOps.Any(op => !ParseImpactRegistry.Classify(op, cache, createdSenses).IsInert))
                    return false;
            }
            if (plan.GuideTargets.Count == 0) return true;
            var sections = LoadGuideSectionIds(project, cache, gdrSummaries, saved);
            sections.UnionWith(plan.CreatedGuides);
            return plan.GuideTargets.All(target => sections.Contains(OperationSlotRegistry.ByGuid(target).Value));
        }

        if (live is not null) return CheckAgainstCache(live);
        if (!plan.NeedsWsCheck && plan.SenseOps.Count == 0)
        {
            var sections = LoadGuideSectionIds(project, null, gdrSummaries, saved);
            sections.UnionWith(plan.CreatedGuides);
            return plan.GuideTargets.All(target => sections.Contains(OperationSlotRegistry.ByGuid(target).Value));
        }
        return ReadSaved(project, saved, CheckAgainstCache);
    }

    /// <summary>
    /// The operation IDs of project-read-guarded sense operations (<c>lexEntry/createSenses</c> and
    /// <c>lexSense/setMorphoSyntaxAnalysis</c>) that are provably parse-neutral against the project.
    /// </summary>
    internal static IReadOnlySet<string> SafeSenseOperationIds(ProjectLocator project,
        IReadOnlyList<OperationEnvelope> operations, LcmCache? live = null, SavedProjectRead? saved = null)
    {
        var createdSenses = CreatedSenseMap.From(operations);
        var eligible = operations.Where(op =>
        {
            if (op.Target is null) return false;
            if (op.Kind == LexEntrySensesOperationKinds.Create) return true;
            return op.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis &&
                createdSenses.Contains(op.Target.Value) && ParseImpactRegistry.TryParseMsaRef(op, out _);
        }).ToArray();
        if (eligible.Length == 0) return new HashSet<string>(StringComparer.Ordinal);

        HashSet<string> Evaluate(LcmCache cache) => eligible
            .Where(op => ParseImpactRegistry.Classify(op, cache, createdSenses).IsInert)
            .Select(op => op.OperationId.Value)
            .ToHashSet(StringComparer.Ordinal);

        return live is not null ? Evaluate(live) : ReadSaved(project, saved, Evaluate);
    }

    /// <summary>
    /// Why a bound Dry Run shows that a Proposal needs no Correctness Assessment, or null when it needs one.
    /// </summary>
    internal static string? ExemptionReasonFor(Proposal proposal, IReadOnlyList<ExpectedEffect> expected,
        Func<OperationEnvelope, bool>? isGdrTitle = null,
        Func<OperationEnvelope, bool>? isParseSafeSenseOp = null)
    {
        var operations = proposal.Operations;
        if (operations.Count == 0) return null;
        var effects = expected.Where(effect => !ParseImpactRegistry.IsReportOnlyEffect(effect)).ToArray();
        var hasApprove = operations.Any(operation => operation.Kind == ScriptureApprovalOperationKinds.Approve);
        var createdGuides = CreatedGuideSectionIds(operations);
        var createdSenses = CreatedSenseMap.From(operations);

        var families = ParseNeutralFamily.None;
        var judgmentOps = new List<OperationEnvelope>();
        var expectations = new List<SlotExpectation>();

        foreach (var operation in operations)
        {
            if (ParseImpactRegistry.JudgmentOperationFieldMap.ContainsKey(operation.Kind))
            {
                judgmentOps.Add(operation);
                families |= ParseNeutralFamily.Judgment;
                continue;
            }
            if (operation.Target is not { } target) return null;
            var targetKey = OperationSlotRegistry.ByGuid(target).Value;

            if (hasApprove && TryChosenAnalysisField(operation, out var analysisField))
            {
                expectations.Add(new(targetKey, analysisField));
                families |= ParseNeutralFamily.SourceApproval;
                continue;
            }

            if (TryProseEffectField(operation, isGdrTitle, createdGuides, out var proseField, out var proseFamily))
            {
                expectations.Add(new(targetKey, proseField));
                families |= proseFamily;
                continue;
            }

            var impact = ParseImpactRegistry.Classify(operation, createdSenses: createdSenses);
            if (impact.Exemption == TrialExemption.None) return null;

            if (impact.Condition == ParseInertCondition.ActiveParserHermitCrab)
            {
                expectations.Add(new(targetKey, impact.EffectField!, ParseImpactRegistry.SetsActiveParserToHc));
                families |= impact.Family;
                continue;
            }
            if (impact.Condition == ParseInertCondition.WritingSystemAddedAfterFirst)
            {
                expectations.Add(new(targetKey, impact.EffectField!, ParseImpactRegistry.LandsAfterTheFirst));
                families |= impact.Family;
                continue;
            }
            if (impact.Condition == ParseInertCondition.MotifGenreText)
            {
                expectations.Add(new(targetKey, impact.EffectField!, ParseImpactRegistry.HasMotifGenreEffect));
                families |= impact.Family;
                continue;
            }
            if (impact.Condition is ParseInertCondition.SenseWithoutVariantToggle or ParseInertCondition.NewSenseMsaWithoutMergeShift)
            {
                if (isParseSafeSenseOp?.Invoke(operation) != true) return null;
                expectations.Add(new(targetKey, impact.EffectField!));
                families |= impact.Family;
                continue;
            }
            if (impact.Exemption is TrialExemption.BothTrialAndReadiness or TrialExemption.ReadinessOnly &&
                impact.EffectField is { } effectField)
            {
                expectations.Add(new(targetKey, effectField));
                families |= impact.Family;
                continue;
            }
            return null;
        }

        // Pure ActiveParser = HC preserves its historical exemption even when a synthetic test passes no effects.
        if (families == ParseNeutralFamily.ActiveParser && effects.Length == 0)
            return ActiveParserExemptionReason;
        if (effects.Length == 0) return null;
        effects = ParseImpactRegistry.WithoutRenameNotation(operations, effects);

        if (judgmentOps.Count > 0)
        {
            if (!ParseImpactRegistry.ValidateJudgmentRecords(judgmentOps, out var judgmentSlots)) return null;
            expectations.AddRange(judgmentSlots.Select(slot => new SlotExpectation(slot.Target, slot.Field)));
        }

        return MatchExactEffects(expectations, effects) ? ReasonFor(families) : null;
    }

    private static TrialPlan ClassifyForTrialGate(IReadOnlyList<OperationEnvelope> operations)
    {
        var nonExempt = new TrialPlan(TrialClassification.NonExempt, false, [], new HashSet<string>(StringComparer.Ordinal), []);
        if (operations.Count == 0) return nonExempt;

        var judgment = new List<OperationEnvelope>();
        var needsWsCheck = false;
        var guideTargets = new List<CanonicalId>();
        var senseOps = new List<OperationEnvelope>();
        var created = CreatedGuideSectionIds(operations);
        var createdSenses = CreatedSenseMap.From(operations);

        foreach (var operation in operations)
        {
            if (ParseImpactRegistry.JudgmentOperationFieldMap.ContainsKey(operation.Kind))
            {
                judgment.Add(operation);
                continue;
            }
            if (operation.Target is not { } target) return nonExempt;

            var impact = ParseImpactRegistry.Classify(operation, createdSenses: createdSenses);
            if (impact.Exemption == TrialExemption.BothTrialAndReadiness) continue;
            if (impact.Exemption == TrialExemption.ProjectReadRequired)
            {
                switch (impact.Condition)
                {
                    case ParseInertCondition.WritingSystemAddedAfterFirst:
                        needsWsCheck = true;
                        continue;
                    case ParseInertCondition.SenseWithoutVariantToggle:
                    case ParseInertCondition.NewSenseMsaWithoutMergeShift:
                        senseOps.Add(operation);
                        continue;
                    case ParseInertCondition.GuideSectionTarget:
                    case ParseInertCondition.ProseField:
                        if (!created.Contains(OperationSlotRegistry.ByGuid(target).Value))
                            guideTargets.Add(target);
                        continue;
                }
            }
            // Non-prose text/setParagraphs or text/setRichString payloads remain Guide-target dependent.
            if (operation.Kind is TextRichStringOperationKinds.Set or TextParagraphsOperationKinds.Set)
            {
                if (!created.Contains(OperationSlotRegistry.ByGuid(target).Value))
                    guideTargets.Add(target);
                continue;
            }
            return nonExempt;
        }
        if (judgment.Count > 0 && !ParseImpactRegistry.ValidateJudgmentRecords(judgment, out _)) return nonExempt;
        var classification = needsWsCheck || guideTargets.Count > 0 || senseOps.Count > 0
            ? TrialClassification.NeedsProjectRead
            : TrialClassification.ExemptWithoutProject;
        return new TrialPlan(classification, needsWsCheck, guideTargets, created, senseOps);
    }

    // One-to-one multiset match: every expected slot consumes one effect matching target, field, and predicate.
    private static bool MatchExactEffects(List<SlotExpectation> expectations, ExpectedEffect[] effects)
    {
        if (expectations.Count != effects.Length) return false;
        var remaining = effects.ToList();
        foreach (var expectation in expectations)
        {
            var index = remaining.FindIndex(effect =>
                OperationSlotRegistry.ByGuid(effect.CanonicalId).Value == expectation.Target &&
                effect.Field == expectation.Field &&
                (expectation.Predicate is null || expectation.Predicate(effect)));
            if (index < 0) return false;
            remaining.RemoveAt(index);
        }
        return remaining.Count == 0;
    }

    private static string? ReasonFor(ParseNeutralFamily families) => families switch
    {
        ParseNeutralFamily.None => null,
        ParseNeutralFamily.Judgment => JudgmentExemptionReason,
        ParseNeutralFamily.Prose => ProseExemptionReason,
        ParseNeutralFamily.Source => SourceExemptionReason,
        ParseNeutralFamily.SourceApproval => SourceApprovalReason,
        ParseNeutralFamily.Source | ParseNeutralFamily.SourceApproval => SourceApprovalReason,
        ParseNeutralFamily.WritingSystemAdd => WritingSystemAddExemptionReason,
        ParseNeutralFamily.ActiveParser => ActiveParserExemptionReason,
        ParseNeutralFamily.GuideNotes => GuideNotesExemptionReason,
        ParseNeutralFamily.Metadata => MetadataExemptionReason,
        ParseNeutralFamily.Senses => SensesExemptionReason,
        ParseNeutralFamily.WordDecision => WordDecisionExemptionReason,
        _ => MixedExemptionReason,
    };

    private static bool TryChosenAnalysisField(OperationEnvelope operation, out string field)
    {
        if (operation.Kind == WfiAnalysisOperationKinds.CreateAnalysis)
        {
            field = SnapshotFields.WfiWordformAnalyses;
            return true;
        }
        if (operation.Kind == WfiAnalysisOperationKinds.AddRefEvaluations &&
            operation.After is { ValueKind: JsonValueKind.Object } after &&
            after.TryGetProperty("member", out var member) && member.GetString() == HumanEvaluationPayload.Approves)
        {
            field = SnapshotFields.WfiAnalysisEvaluations;
            return true;
        }
        field = "";
        return false;
    }

    private static bool TryProseEffectField(OperationEnvelope operation, Func<OperationEnvelope, bool>? isGdrTitle,
        ISet<string> createdGuides, out string field, out ParseNeutralFamily family)
    {
        field = "";
        family = ParseNeutralFamily.Prose;
        if (operation.After is not { } after) return false;
        try
        {
            if (operation.Kind is CmPossibilityNameOperationKinds.SetName or CmPossibilityNameOperationKinds.ClearName)
            {
                if (operation.Target is not { } target) return false;
                if (!createdGuides.Contains(OperationSlotRegistry.ByGuid(target).Value) &&
                    isGdrTitle?.Invoke(operation) != true)
                    return false;
                field = SnapshotFields.CmPossibilityName;
                return true;
            }
            if (operation.Kind == TextParagraphsOperationKinds.Set)
            {
                field = TextParagraphsOperationKinds.FieldPrefix + TextParagraphsPayload.Parse(after).Field;
                return true;
            }
            if (operation.Kind == TextRichStringOperationKinds.Set)
            {
                var payload = TextRichStringPayload.Parse(after);
                field = TextRichStringOperationKinds.EffectField(payload.Field, payload.Ws);
                if (payload.Field == "MoInflClass.Description") family = ParseNeutralFamily.Metadata;
                return true;
            }
            return false;
        }
        catch (ContractParseException)
        {
            return false;
        }
    }

    private static HashSet<string> CreatedGuideSectionIds(IReadOnlyList<OperationEnvelope> operations)
    {
        var created = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            if (operation.Kind == GdrSectionOperationKinds.Create && operation.EntityId is not null)
                created.Add(OperationSlotRegistry.ByGuid(operation.EntityId.Value).Value);
        }
        return created;
    }

    private static T ReadSaved<T>(ProjectLocator project, SavedProjectRead? saved, Func<LcmCache, T> read) =>
        saved is not null ? saved.Read((_, cache) => read(cache))
            : ProjectReadCache.ReadSaved(project, (_, cache) => read(cache));

    private static HashSet<string> LoadGuideSectionIds(ProjectLocator project, LcmCache? live,
        Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries, SavedProjectRead? saved = null)
    {
        var items = gdrSummaries is not null
            ? gdrSummaries.Value
            : live is not null
                ? GdrReader.List(live)
                : ReadSaved(project, saved, GdrReader.List);
        return items
            .Select(item => OperationSlotRegistry.ByGuid(CanonicalId.Parse(item.Id)).Value)
            .ToHashSet(StringComparer.Ordinal);
    }
}
