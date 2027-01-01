using System.Globalization;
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
/// a Trial or Correctness Assessment. A Proposal is exempt iff every operation in it is parse-neutral,
/// so mixed parse-neutral Proposals (for example Guide edits, glosses, and grammar label renames) work
/// across both <see cref="AutonomousTrialGate"/> and <see cref="ApplyAuthorization"/> / Readiness.
/// </summary>
/// <remarks>
/// Three intentional differences remain between the Trial gate (no Dry Run) and Readiness (bound Dry Run):
/// <list type="bullet">
/// <item><c>guide/pattern/*</c> stays Trial-gated per ADR 0044 while remaining Readiness-exempt.</item>
/// <item><c>scripture/source/{approveOccurrence,clearOccurrence}</c>, paired chosen-analysis ops, and human
/// word-decision gate-membership ops (<c>analysis/wfiAnalysis/{add,remove}RefEvaluations</c>,
/// <c>analysis/wfiWordform/setSpellingStatus</c>) stay Trial-gated; Readiness exempts them for a person's Apply.</item>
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

    [Flags]
    private enum Family
    {
        None = 0,
        Judgment = 1,
        Prose = 2,
        Source = 4,
        SourceApproval = 8,
        WritingSystemAdd = 16,
        ActiveParser = 32,
        GuideNotes = 64,
        Metadata = 128,
        Senses = 256,
        WordDecision = 512,
    }

    private enum TrialClassification { NonExempt, ExemptWithoutProject, NeedsProjectRead }

    private sealed record NeutralSpec(string EffectField, Family Family);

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

    private static readonly IReadOnlyDictionary<string, NeutralSpec> AlwaysNeutralSpecs =
        new Dictionary<string, NeutralSpec>(StringComparer.Ordinal)
        {
            // Motif Sources metadata
            [ScriptureSourceOperationKinds.Create] = new(SnapshotFields.ScriptureSourceItems, Family.Source),
            [ScriptureSourceOperationKinds.SetName] = new(SnapshotFields.CmPossibilityName, Family.Source),
            [ScriptureSourceOperationKinds.SetContext] = new(SnapshotFields.CmPossibilityDescription, Family.Source),
            [ScriptureSourceOperationKinds.SetVersification] = new(SnapshotFields.CmPossibilityMotifSourceVersification, Family.Source),
            [ScriptureSourceOperationKinds.SetStatus] = new(SnapshotFields.CmPossibilityMotifSourceStatus, Family.Source),
            [ScriptureSourceOperationKinds.SetPath] = new(SnapshotFields.CmPossibilityMotifSourcePath, Family.Source),

            // Metadata, glosses, bibliography
            [AttributionOperationKinds.AppendToBibliography] = new(SnapshotFields.LexEntryBibliography, Family.Metadata),
            [LexEntryBibliographyOperationKinds.SetBibliography] = new(SnapshotFields.LexEntryBibliography, Family.Metadata),
            [LexEntryBibliographyOperationKinds.ClearBibliography] = new(SnapshotFields.LexEntryBibliography, Family.Metadata),
            [CatalogSourceIdOperationKinds.Set] = new(SnapshotFields.CatalogSourceId, Family.Metadata),
            [CatalogSourceIdOperationKinds.Clear] = new(SnapshotFields.CatalogSourceId, Family.Metadata),
            [LexicalSenseOperationKinds.SetGloss] = new(SnapshotFields.LexSenseGloss, Family.Metadata),
            [LexicalSenseOperationKinds.ClearGloss] = new(SnapshotFields.LexSenseGloss, Family.Metadata),

            // Grammar labels, without rule and affix template names: FieldWorks places those in strata by name.
            [MoInflClassNameOperationKinds.SetName] = new(SnapshotFields.MoInflClassName, Family.Metadata),
            [MoInflClassNameOperationKinds.ClearName] = new(SnapshotFields.MoInflClassName, Family.Metadata),
            [MoInflClassAbbreviationOperationKinds.SetAbbreviation] = new(SnapshotFields.MoInflClassAbbreviation, Family.Metadata),
            [MoInflClassAbbreviationOperationKinds.ClearAbbreviation] = new(SnapshotFields.MoInflClassAbbreviation, Family.Metadata),
            [MoInflAffixSlotNameOperationKinds.SetName] = new(SnapshotFields.MoInflAffixSlotName, Family.Metadata),
            [MoInflAffixSlotNameOperationKinds.ClearName] = new(SnapshotFields.MoInflAffixSlotName, Family.Metadata),
            [MoStemNameNameOperationKinds.SetName] = new(SnapshotFields.MoStemNameName, Family.Metadata),
            [MoStemNameNameOperationKinds.ClearName] = new(SnapshotFields.MoStemNameName, Family.Metadata),
            [MoStemNameAbbreviationOperationKinds.SetAbbreviation] = new(SnapshotFields.MoStemNameAbbreviation, Family.Metadata),
            [MoStemNameAbbreviationOperationKinds.ClearAbbreviation] = new(SnapshotFields.MoStemNameAbbreviation, Family.Metadata),
            [PhEnvironmentNameOperationKinds.SetName] = new(SnapshotFields.PhEnvironmentName, Family.Metadata),
            [PhEnvironmentNameOperationKinds.ClearName] = new(SnapshotFields.PhEnvironmentName, Family.Metadata),
            [PhNaturalClassNameOperationKinds.SetName] = new(SnapshotFields.PhNaturalClassName, Family.Metadata),
            [PhNaturalClassNameOperationKinds.ClearName] = new(SnapshotFields.PhNaturalClassName, Family.Metadata),
            [FsFeatDefnNameOperationKinds.SetName] = new(SnapshotFields.FsFeatDefnName, Family.Metadata),
            [FsFeatDefnNameOperationKinds.ClearName] = new(SnapshotFields.FsFeatDefnName, Family.Metadata),
            [FsSymFeatValNameOperationKinds.SetName] = new(SnapshotFields.FsSymFeatValName, Family.Metadata),
            [FsSymFeatValNameOperationKinds.ClearName] = new(SnapshotFields.FsSymFeatValName, Family.Metadata),

            // Segment notes and Guide-owned structural/style/source operations
            [EditTextNotesOperationKinds.Set] = new(SnapshotFields.TextSegmentNotes, Family.GuideNotes),
            [GdrSectionOperationKinds.Create] = new(SnapshotFields.GuideSections, Family.Prose),
            [GdrSectionOperationKinds.Move] = new(SnapshotFields.GuideSections, Family.Prose),
            [GuideSourceOperationKinds.Create] = new(SnapshotFields.GuideSections, Family.Prose),
            [StyleCreateOperationKinds.Create] = new(SnapshotFields.StyleDefinitions, Family.Prose),

            // Parse-neutral sense edits (definitions, subsenses, and sense order)
            [LexSenseDefinitionOperationKinds.SetDefinition] = new(SnapshotFields.LexSenseDefinition, Family.Senses),
            [LexSenseDefinitionOperationKinds.ClearDefinition] = new(SnapshotFields.LexSenseDefinition, Family.Senses),
            [LexSenseSensesOperationKinds.Create] = new(SnapshotFields.LexSenseSubsenses, Family.Senses),
            [LexEntrySensesMoveOperationKinds.MoveSenses] = new(SnapshotFields.LexEntrySenses, Family.Senses),
        };

    // Trial-exempt word-decision ops (kept off AlwaysNeutralSpecs since MarkRules marks them DirectWords).
    private static readonly IReadOnlyDictionary<string, NeutralSpec> WordDecisionSpecs =
        new Dictionary<string, NeutralSpec>(StringComparer.Ordinal)
        {
            [LangProjectTextsTagOperationKinds.Add] = new(LangProjectTextsTagOperationKinds.Field, Family.WordDecision),
            [LangProjectWordformsOperationKinds.Create] = new(SnapshotFields.LangProjectWordforms, Family.WordDecision),
            [WfiAnalysisOperationKinds.CreateAnalysis] = new(SnapshotFields.WfiWordformAnalyses, Family.WordDecision),
            [WfiAnalysisAgentEvaluationOperationKinds.Add] = new(SnapshotFields.WfiAnalysisEvaluations, Family.WordDecision),
            [WfiAnalysisAgentEvaluationOperationKinds.Remove] = new(SnapshotFields.WfiAnalysisEvaluations, Family.WordDecision),
        };

    // Per ADR 0044, guide/pattern/* is exempt from Readiness Assessment but remains Trial-gated.
    private static readonly IReadOnlyDictionary<string, NeutralSpec> ReadinessOnlyGuidePatternSpecs =
        new Dictionary<string, NeutralSpec>(StringComparer.Ordinal)
        {
            [GuidePatternOperationKinds.Create] = new(SnapshotFields.GuideSections, Family.Prose),
            [GuidePatternOperationKinds.Retire] = new(SnapshotFields.GuideSections, Family.Prose),
            [GuidePatternOperationKinds.Approve] = new(SnapshotFields.GuideSections, Family.Prose),
            [GuidePatternOperationKinds.Reaffirm] = new(SnapshotFields.GuideSections, Family.Prose),
        };

    private static readonly IReadOnlyDictionary<string, string> JudgmentOperationFields =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RnResearchNbkRecordsOperationKinds.Create] = SnapshotFields.RnResearchNbkRecords,
            [RnGenericRecDescriptionOperationKinds.Create] = SnapshotFields.RnGenericRecDescription,
            [StTextParagraphsOperationKinds.Create] = SnapshotFields.StTextParagraphs,
            [RnGenericRecTypeOperationKinds.SetType] = SnapshotFields.RnGenericRecType,
            [RnGenericRecTitleOperationKinds.Set] = SnapshotFields.RnGenericRecTitle,
            [StTxtParaContentsOperationKinds.Set] = SnapshotFields.StTxtParaContents,
            [HumanJudgmentCustomFieldOperationKinds.Set] = SnapshotFields.RnGenericRecMotifHumanJudgment,
        };

    // Record create, type, title, Description create and the judgment data write; paragraphs add two each.
    private const int FixedJudgmentOperationsPerRecord = 5;

    internal static IReadOnlySet<string> AlwaysNeutralKinds => AlwaysNeutralSpecs.Keys.ToHashSet(StringComparer.Ordinal);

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
        LcmCache? live = null, Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries = null)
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
                var (entrySenses, subsenseParents) = CreatedSenseMaps(operations);
                if (plan.SenseOps.Any(op => !IsParseSafeSenseOperation(cache, op, entrySenses, subsenseParents)))
                    return false;
            }
            if (plan.GuideTargets.Count == 0) return true;
            var sections = LoadGuideSectionIds(project, cache, gdrSummaries);
            sections.UnionWith(plan.CreatedGuides);
            return plan.GuideTargets.All(target => sections.Contains(OperationSlotRegistry.ByGuid(target).Value));
        }

        if (live is not null) return CheckAgainstCache(live);
        if (!plan.NeedsWsCheck && plan.SenseOps.Count == 0)
        {
            var sections = LoadGuideSectionIds(project, null, gdrSummaries);
            sections.UnionWith(plan.CreatedGuides);
            return plan.GuideTargets.All(target => sections.Contains(OperationSlotRegistry.ByGuid(target).Value));
        }
        return ProjectReadCache.ReadSaved(project, (_, cache) => CheckAgainstCache(cache));
    }

    /// <summary>
    /// The operation IDs of project-read-guarded sense operations (<c>lexEntry/createSenses</c> and
    /// <c>lexSense/setMorphoSyntaxAnalysis</c>) that are provably parse-neutral against the project.
    /// </summary>
    internal static IReadOnlySet<string> SafeSenseOperationIds(ProjectLocator project,
        IReadOnlyList<OperationEnvelope> operations, LcmCache? live = null)
    {
        var candidates = operations.Where(NeedsSenseCheck).ToArray();
        if (candidates.Length == 0) return new HashSet<string>(StringComparer.Ordinal);
        var (entrySenses, subsenseParents) = CreatedSenseMaps(operations);
        var eligible = candidates.Where(op =>
            op.Target is not null &&
            (op.Kind == LexEntrySensesOperationKinds.Create ||
             (IsCreatedSenseKey(op.Target.Value, entrySenses, subsenseParents) && TryParseMsaRef(op, out _))))
            .ToArray();
        if (eligible.Length == 0) return new HashSet<string>(StringComparer.Ordinal);

        HashSet<string> Evaluate(LcmCache cache) => eligible
            .Where(op => IsParseSafeSenseOperation(cache, op, entrySenses, subsenseParents))
            .Select(op => op.OperationId.Value)
            .ToHashSet(StringComparer.Ordinal);

        return live is not null ? Evaluate(live) : ProjectReadCache.ReadSaved(project, (_, cache) => Evaluate(cache));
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
        // What a Dry Run lists only for a person to see never decides whether the parser must measure the change.
        var effects = expected.Where(effect => !IsReportOnly(effect)).ToArray();
        var hasApprove = operations.Any(operation => operation.Kind == ScriptureApprovalOperationKinds.Approve);
        var createdGuides = CreatedGuideSectionIds(operations);

        var families = Family.None;
        var judgmentOps = new List<OperationEnvelope>();
        var expectations = new List<SlotExpectation>();

        foreach (var operation in operations)
        {
            if (JudgmentOperationFields.ContainsKey(operation.Kind))
            {
                judgmentOps.Add(operation);
                families |= Family.Judgment;
                continue;
            }
            if (operation.Target is not { } target) return null;
            var targetKey = OperationSlotRegistry.ByGuid(target).Value;
            if (SetsHermitCrab(operation))
            {
                expectations.Add(new(targetKey, SnapshotFields.MoMorphDataActiveParser, SetsActiveParserToHc));
                families |= Family.ActiveParser;
                continue;
            }
            if (IsWritingSystemAdd(operation))
            {
                expectations.Add(new(targetKey, SnapshotFields.LangProjectWritingSystemVernacular, LandsAfterTheFirst));
                families |= Family.WritingSystemAdd;
                continue;
            }
            if (operation.Kind is ScriptureApprovalOperationKinds.Approve or ScriptureApprovalOperationKinds.Clear)
            {
                expectations.Add(new(targetKey, SnapshotFields.ScriptureOccurrenceApproval));
                families |= operation.Kind == ScriptureApprovalOperationKinds.Approve ? Family.SourceApproval : Family.Source;
                continue;
            }
            if (hasApprove && TryChosenAnalysisField(operation, out var analysisField))
            {
                expectations.Add(new(targetKey, analysisField));
                families |= Family.SourceApproval;
                continue;
            }
            if (IsMotifGenreTextOp(operation, out var motifTextField))
            {
                expectations.Add(new(targetKey, motifTextField, HasMotifGenreEffect));
                families |= Family.WordDecision;
                continue;
            }
            if (AlwaysNeutralSpecs.TryGetValue(operation.Kind, out var spec) ||
                ReadinessOnlyGuidePatternSpecs.TryGetValue(operation.Kind, out spec))
            {
                expectations.Add(new(targetKey, spec.EffectField));
                families |= spec.Family;
                continue;
            }
            if (WordDecisionSpecs.TryGetValue(operation.Kind, out var wordDecisionSpec))
            {
                expectations.Add(new(targetKey, wordDecisionSpec.EffectField));
                families |= wordDecisionSpec.Family;
                continue;
            }
            if (TryHumanWordDecisionField(operation, out var humanField))
            {
                expectations.Add(new(targetKey, humanField));
                families |= Family.SourceApproval;
                continue;
            }
            if (NeedsSenseCheck(operation))
            {
                if (isParseSafeSenseOp?.Invoke(operation) != true) return null;
                var senseField = operation.Kind == LexEntrySensesOperationKinds.Create
                    ? SnapshotFields.LexEntrySenses
                    : SnapshotFields.LexSenseMorphoSyntaxAnalysis;
                expectations.Add(new(targetKey, senseField));
                families |= Family.Senses;
                continue;
            }
            if (TryProseEffectField(operation, isGdrTitle, createdGuides, out var proseField, out var proseFamily))
            {
                expectations.Add(new(targetKey, proseField));
                families |= proseFamily;
                continue;
            }
            return null;
        }

        // Pure ActiveParser = HC preserves its historical exemption even when a synthetic test passes no effects.
        if (families == Family.ActiveParser && effects.Length == 0)
            return ActiveParserExemptionReason;
        if (effects.Length == 0) return null;
        effects = WithoutRenameNotation(operations, effects);

        if (judgmentOps.Count > 0)
        {
            if (!ValidateJudgmentRecords(judgmentOps, out var judgmentSlots)) return null;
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
        var (entrySenses, subsenseParents) = CreatedSenseMaps(operations);
        foreach (var operation in operations)
        {
            if (JudgmentOperationFields.ContainsKey(operation.Kind))
            {
                judgment.Add(operation);
                continue;
            }
            if (TryAlwaysNeutralFamily(operation, out _)) continue;
            if (operation.Target is not null && WordDecisionSpecs.ContainsKey(operation.Kind)) continue;
            if (operation.Target is not null && IsMotifGenreTextOp(operation, out _)) continue;
            if (IsWritingSystemAdd(operation))
            {
                if (operation.Target is null) return nonExempt;
                needsWsCheck = true;
                continue;
            }
            if (NeedsSenseCheck(operation))
            {
                if (operation.Target is not { } target) return nonExempt;
                if (operation.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis &&
                    (!IsCreatedSenseKey(target, entrySenses, subsenseParents) || !TryParseMsaRef(operation, out _)))
                    return nonExempt;
                senseOps.Add(operation);
                continue;
            }
            if (IsGuideTargetDependent(operation))
            {
                if (!created.Contains(OperationSlotRegistry.ByGuid(operation.Target!.Value).Value))
                    guideTargets.Add(operation.Target.Value);
                continue;
            }
            return nonExempt;
        }
        if (judgment.Count > 0 && !ValidateJudgmentRecords(judgment, out _)) return nonExempt;
        var classification = needsWsCheck || guideTargets.Count > 0 || senseOps.Count > 0
            ? TrialClassification.NeedsProjectRead
            : TrialClassification.ExemptWithoutProject;
        return new TrialPlan(classification, needsWsCheck, guideTargets, created, senseOps);
    }

    // Sets aside each rule's notation effect that a rename here explains; any other fails the exact match.
    private static ExpectedEffect[] WithoutRenameNotation(IReadOnlyList<OperationEnvelope> operations,
        ExpectedEffect[] effects)
    {
        var classes = RenamedTargets(operations,
            PhNaturalClassNameOperationKinds.SetName, PhNaturalClassNameOperationKinds.ClearName);
        var features = RenamedTargets(operations,
            FsFeatDefnNameOperationKinds.SetName, FsFeatDefnNameOperationKinds.ClearName);
        if (classes.Count + features.Count == 0) return effects;

        var explained = new HashSet<string>(StringComparer.Ordinal);
        return effects.Where(effect =>
        {
            if (effect.Field != PhonologicalRuleTextEffects.Field) return true;
            var rule = OperationSlotRegistry.ByGuid(effect.CanonicalId).Value;
            if (!effect.Before.TryGetValue("name", out var oldName) || !effect.After.TryGetValue("name", out var newName) ||
                !effect.Before.TryGetValue("notation", out var oldText) || !effect.After.TryGetValue("notation", out var newText) ||
                oldName != newName)
                return true;
            foreach (var target in classes)
                MaskLabels(ref oldText, ref newText, effects, target, SnapshotFields.PhNaturalClassName, "[", "]");
            foreach (var target in features)
            {
                MaskLabels(ref oldText, ref newText, effects, target, SnapshotFields.FsFeatDefnName, "{+", "}");
                MaskLabels(ref oldText, ref newText, effects, target, SnapshotFields.FsFeatDefnName, "{-", "}");
            }
            return oldText != newText || !explained.Add(rule);
        }).ToArray();
    }

    private static HashSet<string> RenamedTargets(IReadOnlyList<OperationEnvelope> operations, params string[] kinds) =>
        operations.Where(operation => operation.Target is not null && kinds.Contains(operation.Kind))
            .Select(operation => OperationSlotRegistry.ByGuid(operation.Target!.Value).Value)
            .ToHashSet(StringComparer.Ordinal);

    // Writes every label the renamed object had or gets as one placeholder, so only other differences remain.
    private static void MaskLabels(ref string oldText, ref string newText, ExpectedEffect[] effects, string target,
        string field, string open, string close)
    {
        var labels = effects
            .Where(effect => effect.Field == field && OperationSlotRegistry.ByGuid(effect.CanonicalId).Value == target)
            .SelectMany(effect => effect.Before.Values.Concat(effect.After.Values))
            // A natural class with no label shows its GUID, and a feature with none shows LibLCM's "***".
            .Append(CanonicalId.Parse(target).ToGuid().ToString("D"))
            .Append("***")
            .Distinct(StringComparer.Ordinal);
        var placeholder = open + "\u0001" + target + close;
        foreach (var label in labels)
        {
            oldText = oldText.Replace(open + label + close, placeholder, StringComparison.Ordinal);
            newText = newText.Replace(open + label + close, placeholder, StringComparison.Ordinal);
        }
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

    private static string? ReasonFor(Family families) => families switch
    {
        Family.None => null,
        Family.Judgment => JudgmentExemptionReason,
        Family.Prose => ProseExemptionReason,
        Family.Source => SourceExemptionReason,
        Family.SourceApproval => SourceApprovalReason,
        Family.Source | Family.SourceApproval => SourceApprovalReason,
        Family.WritingSystemAdd => WritingSystemAddExemptionReason,
        Family.ActiveParser => ActiveParserExemptionReason,
        Family.GuideNotes => GuideNotesExemptionReason,
        Family.Metadata => MetadataExemptionReason,
        Family.Senses => SensesExemptionReason,
        Family.WordDecision => WordDecisionExemptionReason,
        _ => MixedExemptionReason,
    };

    private static bool TryAlwaysNeutralFamily(OperationEnvelope operation, out Family family)
    {
        family = Family.None;
        if (operation.Target is null) return false;
        if (AlwaysNeutralSpecs.TryGetValue(operation.Kind, out var spec))
        {
            family = spec.Family;
            return true;
        }
        if (IsValidInflClassDescription(operation))
        {
            family = Family.Metadata;
            return true;
        }
        if (SetsHermitCrab(operation))
        {
            family = Family.ActiveParser;
            return true;
        }
        return false;
    }

    private static bool IsValidInflClassDescription(OperationEnvelope operation)
    {
        if (operation.Kind != TextRichStringOperationKinds.Set || operation.After is not { } after)
            return false;
        try
        {
            return TextRichStringPayload.Parse(after).Field == "MoInflClass.Description";
        }
        catch (ContractParseException)
        {
            return false;
        }
    }

    private static bool SetsHermitCrab(OperationEnvelope operation) =>
        operation.Kind == MoMorphDataActiveParserOperationKinds.Set &&
        operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() == ActiveParserParameters.HermitCrab;

    private static bool SetsActiveParserToHc(ExpectedEffect effect) =>
        effect.After.TryGetValue("value", out var value) && value == ActiveParserParameters.HermitCrab;

    private static bool IsWritingSystemAdd(OperationEnvelope operation) =>
        operation.Kind == LangProjectVernacularWritingSystemOperationKinds.AddVernacular;

    private static bool IsGuideTargetDependent(OperationEnvelope operation) =>
        operation.Kind is CmPossibilityNameOperationKinds.SetName or CmPossibilityNameOperationKinds.ClearName or
            TextRichStringOperationKinds.Set or TextParagraphsOperationKinds.Set &&
        operation.Target is not null;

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

    private static bool TryHumanWordDecisionField(OperationEnvelope operation, out string field)
    {
        if (operation.Kind is WfiAnalysisOperationKinds.AddRefEvaluations or WfiAnalysisOperationKinds.RemoveRefEvaluations)
        {
            field = SnapshotFields.WfiAnalysisEvaluations;
            return true;
        }
        if (operation.Kind == WfiWordformSpellingStatusOperationKinds.SetSpellingStatus)
        {
            field = SnapshotFields.WfiWordformSpellingStatus;
            return true;
        }
        field = "";
        return false;
    }

    private static bool IsMotifGenreTextOp(OperationEnvelope operation, out string field)
    {
        field = "";
        if (operation.After is not { } after) return false;
        try
        {
            if (operation.Kind == LangProjectTextsOperationKinds.Create)
            {
                if (!LangProjectTextsCreatePayload.Parse(after).MotifGenre) return false;
                field = SnapshotFields.LangProjectTexts;
                return true;
            }
            if (operation.Kind == LangProjectTextsAppendOperationKinds.Append)
            {
                if (!TextAppendPayload.Parse(after).MotifGenre) return false;
                field = LangProjectTextsAppendOperationKinds.Field;
                return true;
            }
            return false;
        }
        catch (ContractParseException)
        {
            return false;
        }
    }

    private static bool HasMotifGenreEffect(ExpectedEffect effect) =>
        effect.After.TryGetValue("genre", out var genre) && genre == MotifGenre.Name;

    private static bool NeedsSenseCheck(OperationEnvelope operation) =>
        operation.Kind is LexEntrySensesOperationKinds.Create or
            LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis;

    private static (Dictionary<string, CanonicalId> EntrySenses, Dictionary<string, CanonicalId> SubsenseParents)
        CreatedSenseMaps(IReadOnlyList<OperationEnvelope> operations)
    {
        var entrySenses = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
        var subsenseParents = new Dictionary<string, CanonicalId>(StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            if (operation.EntityId is not { } entityId || operation.Target is not { } target) continue;
            var key = OperationSlotRegistry.ByGuid(entityId).Value;
            if (operation.Kind == LexEntrySensesOperationKinds.Create)
                entrySenses[key] = target;
            else if (operation.Kind == LexSenseSensesOperationKinds.Create)
                subsenseParents[key] = target;
        }
        return (entrySenses, subsenseParents);
    }

    private static bool IsCreatedSenseKey(CanonicalId senseId,
        Dictionary<string, CanonicalId> entrySenses, Dictionary<string, CanonicalId> subsenseParents)
    {
        var key = OperationSlotRegistry.ByGuid(senseId).Value;
        return entrySenses.ContainsKey(key) || subsenseParents.ContainsKey(key);
    }

    private static bool TryParseMsaRef(OperationEnvelope operation, out CanonicalId msaId)
    {
        msaId = default;
        if (operation.After is not { } after) return false;
        try
        {
            msaId = LexSenseMorphoSyntaxAnalysisSetPayload.Parse(after);
            return true;
        }
        catch (ContractParseException)
        {
            return false;
        }
    }

    private static bool IsParseSafeSenseOperation(LcmCache cache, OperationEnvelope operation,
        Dictionary<string, CanonicalId> entrySenses, Dictionary<string, CanonicalId> subsenseParents)
    {
        if (operation.Target is not { } target) return false;
        var repository = cache.ServiceLocator.ObjectRepository;
        if (operation.Kind == LexEntrySensesOperationKinds.Create)
        {
            if (!repository.TryGetObject(target.ToGuid(), out var obj) || obj is not ILexEntry entry)
                return false;
            // Senseless entries with EntryRefsOS toggle variant inheritance when their first sense is added.
            return entry.SensesOS.Count > 0 || entry.EntryRefsOS.Count == 0;
        }
        if (operation.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis)
        {
            if (!IsCreatedSenseKey(target, entrySenses, subsenseParents) || !TryParseMsaRef(operation, out var msaId))
                return false;
            var owningEntry = ResolveOwningEntry(cache, target, entrySenses, subsenseParents);
            if (owningEntry is null) return false;
            if (!repository.TryGetObject(msaId.ToGuid(), out var msaObj) || msaObj is not IMoMorphSynAnalysis msa)
                return false;
            if (msa.OwnerOfClass<ILexEntry>() is not { } msaOwner || msaOwner.Guid != owningEntry.Guid)
                return false;
            // Under HC MergeMSAs, adding a first sense beside an equal sibling shifts RepresentativeMSA.
            return !AffixMaxApps.MergesAnalyses(cache)
                || owningEntry.SenseWithMsa(msa) is not null
                || !owningEntry.MorphoSyntaxAnalysesOC.Any(other =>
                    other.Guid != msa.Guid && other.ClassID == msa.ClassID && (other.EqualsMsa(msa) || msa.EqualsMsa(other)));
        }
        return false;
    }

    private static ILexEntry? ResolveOwningEntry(LcmCache cache, CanonicalId senseId,
        Dictionary<string, CanonicalId> entrySenses, Dictionary<string, CanonicalId> subsenseParents)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var currentKey = OperationSlotRegistry.ByGuid(senseId).Value;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(currentKey))
        {
            if (entrySenses.TryGetValue(currentKey, out var entryId))
                return repository.TryGetObject(entryId.ToGuid(), out var entryObj) ? entryObj as ILexEntry : null;
            if (subsenseParents.TryGetValue(currentKey, out var parentId))
            {
                currentKey = OperationSlotRegistry.ByGuid(parentId).Value;
                if (!entrySenses.ContainsKey(currentKey) && !subsenseParents.ContainsKey(currentKey))
                    return repository.TryGetObject(parentId.ToGuid(), out var parentObj) && parentObj is ILexSense parentSense
                        ? parentSense.OwnerOfClass<ILexEntry>()
                        : null;
                continue;
            }
            return null;
        }
        return null;
    }

    private static bool TryProseEffectField(OperationEnvelope operation, Func<OperationEnvelope, bool>? isGdrTitle,
        ISet<string> createdGuides, out string field, out Family family)
    {
        field = "";
        family = Family.Prose;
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
                if (payload.Field == "MoInflClass.Description") family = Family.Metadata;
                return true;
            }
            return false;
        }
        catch (ContractParseException)
        {
            return false;
        }
    }

    /// <summary>Whether the effect shows the added system after position 0 of the current list.</summary>
    private static bool LandsAfterTheFirst(ExpectedEffect effect) =>
        effect.After.Count > 0 && effect.After.Values.All(value =>
            value.StartsWith("current@", StringComparison.Ordinal) &&
            int.TryParse(value.AsSpan("current@".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var position) &&
            position > 0);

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

    private static HashSet<string> LoadGuideSectionIds(ProjectLocator project, LcmCache? live,
        Lazy<IReadOnlyList<GdrSummary>>? gdrSummaries)
    {
        var items = gdrSummaries is not null
            ? gdrSummaries.Value
            : live is not null
                ? GdrReader.List(live)
                : ProjectReadCache.ReadSaved(project, (_, cache) => GdrReader.List(cache));
        return items
            .Select(item => OperationSlotRegistry.ByGuid(CanonicalId.Parse(item.Id)).Value)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool ValidateJudgmentRecords(IReadOnlyList<OperationEnvelope> operations,
        out List<(string Target, string Field)> slots)
    {
        slots = [];
        if (operations.Count == 0 || operations.Any(operation => operation.Target is null)) return false;

        var judgmentWrites = operations
            .Where(operation => operation.Kind == HumanJudgmentCustomFieldOperationKinds.Set)
            .ToArray();
        if (judgmentWrites.Length == 0) return false;

        var recordCreates = operations
            .Where(operation => operation.Kind == RnResearchNbkRecordsOperationKinds.Create)
            .ToArray();
        if (recordCreates.Length != judgmentWrites.Length ||
            recordCreates.Any(operation => operation.EntityId is null || operation.Target is null) ||
            recordCreates.Select(operation => operation.EntityId!.Value.Value)
                .Distinct(StringComparer.Ordinal).Count() != recordCreates.Length ||
            recordCreates.Select(operation => operation.Target!.Value.Value)
                .Distinct(StringComparer.Ordinal).Count() != 1)
            return false;

        var byTarget = operations.ToLookup(operation => (operation.Kind, operation.Target!.Value.Value));
        var expectedCount = 0;
        foreach (var recordCreate in recordCreates)
        {
            var recordId = recordCreate.EntityId!.Value.Value;
            var descriptions = byTarget[(RnGenericRecDescriptionOperationKinds.Create, recordId)].ToArray();
            var titles = byTarget[(RnGenericRecTitleOperationKinds.Set, recordId)].ToArray();
            var types = byTarget[(RnGenericRecTypeOperationKinds.SetType, recordId)].ToArray();
            var values = byTarget[(HumanJudgmentCustomFieldOperationKinds.Set, recordId)].ToArray();
            if (descriptions.Length != 1 || descriptions[0].EntityId is null ||
                titles.Length != 1 || types.Length != 1 || values.Length != 1)
                return false;

            var paragraphs = byTarget[(StTextParagraphsOperationKinds.Create, descriptions[0].EntityId!.Value.Value)].ToArray();
            if (paragraphs.Length == 0 || paragraphs.Any(paragraph => paragraph.EntityId is null))
                return false;

            // The sentence is the first paragraph; every further paragraph is a line of the reason.
            foreach (var paragraph in paragraphs)
            {
                if (byTarget[(StTxtParaContentsOperationKinds.Set, paragraph.EntityId!.Value.Value)].Count() != 1)
                    return false;
            }
            expectedCount += FixedJudgmentOperationsPerRecord + 2 * paragraphs.Length;
        }

        if (operations.Count != expectedCount) return false;
        foreach (var operation in operations)
            slots.Add((OperationSlotRegistry.ByGuid(operation.Target!.Value).Value, JudgmentOperationFields[operation.Kind]));
        return true;
    }

    private static bool IsReportOnly(ExpectedEffect effect) =>
        effect.Field is RemovedObjectViews.Field or RemovedSegmentViews.Field or ParagraphAnnotationViews.LostWordChoices or
            ParagraphAnnotationViews.RemovedTextTags or ParagraphAnnotationViews.RemovedChartCells or
            ParagraphAnnotationViews.ChangedTextTags or ParagraphAnnotationViews.ChangedChartCells ||
        effect.Field == ExpectedEffect.WarningField && effect.After.TryGetValue("warning", out var warning) &&
        (warning.StartsWith(DryRunWarningMarkers.RemovedSegmentWork, StringComparison.Ordinal) ||
            warning.StartsWith(DryRunWarningMarkers.RemovedWordWork, StringComparison.Ordinal) ||
            warning.StartsWith(DryRunWarningMarkers.TextDeletion, StringComparison.Ordinal));
}
