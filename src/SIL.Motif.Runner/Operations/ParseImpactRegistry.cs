using System.Globalization;
using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Snapshotting;

namespace SIL.Motif.Runner.Operations;

/// <summary>How an operation can affect a HermitCrab / PanGloss parse.</summary>
public enum ParseImpactKind
{
    /// <summary>No parse ever reads it (unconditional).</summary>
    AlwaysInert,

    /// <summary>Inert iff <see cref="ParseImpact.Condition"/> holds against pre-apply cache, batch, or Strata state.</summary>
    ConditionallyInert,

    /// <summary>Can change parses; see <see cref="ParseImpact.MarkAction"/>.</summary>
    AffectsGrammar,

    /// <summary>Unbounded (alphabet, stratum, maxRoots, etc., or unknown kind).</summary>
    Unmarkable,
}

/// <summary>Reason-string grouping for parse-neutral operations.</summary>
[Flags]
public enum ParseNeutralFamily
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

/// <summary>Why a <see cref="ParseImpactKind.ConditionallyInert"/> operation needs a context check before treating it as inert.</summary>
public enum ParseInertCondition
{
    None = 0,
    ActiveParserHermitCrab,
    WritingSystemAddedAfterFirst,
    JudgmentNotebookRecord,
    GuideSectionTarget,
    MotifGenreText,
    SenseWithoutVariantToggle,
    NewSenseMsaWithoutMergeShift,
    StratumGuardedName,
    ProseField,
}

/// <summary>Which grammar-marking strategy <c>Affected/MarkRules</c> uses when not treated as inert.</summary>
public enum GrammarMarkAction
{
    Inert,
    Follow,
    Unmarkable,
    DirectWords,
    RuleOrder,
    SourceApproval,
    AppendedText,
}

/// <summary>Orthogonal Trial/Readiness exemption policy (keeps MarkRules-only inert ops Trial-gated).</summary>
public enum TrialExemption
{
    /// <summary>Stays Trial- and Readiness-gated (includes citationForm, etymology, etc.).</summary>
    None,

    /// <summary>Readiness-exempt, Trial-gated (<c>guide/pattern/*</c> per ADR 0044, <c>scripture/source/{approve,clear}Occurrence</c>).</summary>
    ReadinessOnly,

    /// <summary>Exempt from both Trial gate and Readiness without reading the project.</summary>
    BothTrialAndReadiness,

    /// <summary>Trial exemption requires checking pre-apply cache (WS, Guide targets, sense carve-outs).</summary>
    ProjectReadRequired,
}

/// <summary>Classification of one operation across parse invariance, marking strategy, and exemption policy.</summary>
public sealed record ParseImpact(
    ParseImpactKind Kind,
    GrammarMarkAction MarkAction,
    TrialExemption Exemption = TrialExemption.None,
    ParseNeutralFamily Family = ParseNeutralFamily.None,
    string? EffectField = null,
    ParseInertCondition Condition = ParseInertCondition.None,
    string? Reason = null,
    bool ConditionSatisfied = false)
{
    /// <summary>True when provably parse-inert without needing further context evaluation.</summary>
    public bool IsInert =>
        Kind == ParseImpactKind.AlwaysInert ||
        (Kind == ParseImpactKind.ConditionallyInert && ConditionSatisfied);
}

/// <summary>Tracks senses created within an enclosing Proposal or operation batch.</summary>
public sealed class CreatedSenseMap
{
    private readonly Dictionary<string, CanonicalId> _entrySenses;
    private readonly Dictionary<string, CanonicalId> _subsenseParents;

    private CreatedSenseMap(
        Dictionary<string, CanonicalId> entrySenses,
        Dictionary<string, CanonicalId> subsenseParents)
    {
        _entrySenses = entrySenses;
        _subsenseParents = subsenseParents;
    }

    public static CreatedSenseMap Empty { get; } = new([], []);

    public static CreatedSenseMap From(IReadOnlyList<OperationEnvelope> operations)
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
        return entrySenses.Count == 0 && subsenseParents.Count == 0
            ? Empty
            : new CreatedSenseMap(entrySenses, subsenseParents);
    }

    public bool Contains(CanonicalId senseId)
    {
        var key = OperationSlotRegistry.ByGuid(senseId).Value;
        return _entrySenses.ContainsKey(key) || _subsenseParents.ContainsKey(key);
    }

    public ILexEntry? ResolveOwningEntry(LcmCache cache, CanonicalId senseId)
    {
        var repository = cache.ServiceLocator.ObjectRepository;
        var currentKey = OperationSlotRegistry.ByGuid(senseId).Value;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Add(currentKey))
        {
            if (_entrySenses.TryGetValue(currentKey, out var entryId))
                return repository.TryGetObject(entryId.ToGuid(), out var entryObj) ? entryObj as ILexEntry : null;
            if (_subsenseParents.TryGetValue(currentKey, out var parentId))
            {
                currentKey = OperationSlotRegistry.ByGuid(parentId).Value;
                if (!_entrySenses.ContainsKey(currentKey) && !_subsenseParents.ContainsKey(currentKey))
                    return repository.TryGetObject(parentId.ToGuid(), out var parentObj) && parentObj is ILexSense parentSense
                        ? parentSense.OwnerOfClass<ILexEntry>()
                        : null;
                continue;
            }
            return null;
        }
        return null;
    }
}

/// <summary>Result of classifying an ordered operation batch against the pre-apply cache.</summary>
public sealed record BatchParseImpact(
    IReadOnlyList<OperationEnvelope> Operations,
    IReadOnlyList<ParseImpact> Impacts,
    bool HasPrerequisites,
    bool StrataPresent,
    bool JudgmentRecordsValid,
    CreatedSenseMap CreatedSenses)
{
    /// <summary>True when there are no prerequisites and every operation in the batch is provably parse-inert pre-apply.</summary>
    public bool AllParseNeutral =>
        !HasPrerequisites &&
        Impacts.All(impact => impact.IsInert);

    /// <summary>True when any operation in the batch is statically unmarkable (or unknown kind).</summary>
    public OperationEnvelope? FirstUnmarkable =>
        Operations.Zip(Impacts)
            .FirstOrDefault(pair => !pair.Second.IsInert && pair.Second.MarkAction == GrammarMarkAction.Unmarkable)
            .First;

    /// <summary>True when every operation in the batch is inert (ignoring prerequisite flag; used for screen skipping).</summary>
    public bool AllInert =>
        Impacts.All(impact => impact.IsInert);

    /// <summary>True when any operation carries a <see cref="ParseInertCondition.StratumGuardedName"/> guard.</summary>
    public bool HasStratumGuardedName =>
        Impacts.Any(impact => impact.Condition == ParseInertCondition.StratumGuardedName);

    /// <summary>
    /// True when any non-inert operation can still resolve to <c>Inert</c> during the grammar walk
    /// (disabled template / empty slot, unreferenced context, MSA-less sense, or unused grammar object).
    /// </summary>
    public bool MayHaveWalkTimeInert
    {
        get
        {
            for (var i = 0; i < Operations.Count; i++)
            {
                if (Impacts[i].IsInert) continue;
                if (ParseImpactRegistry.MayResolveInertDuringWalk(Operations[i].Kind)) return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Unambiguous mark class for pre-build screen cost checks, or null when operations mix lexical and grammar marks
    /// or depend on runtime object resolution.
    /// </summary>
    public string? UnambiguousScreenClass
    {
        get
        {
            var hasLexical = false;
            var hasGrammar = false;
            for (var i = 0; i < Operations.Count; i++)
            {
                var impact = Impacts[i];
                if (impact.IsInert) continue;
                var kind = Operations[i].Kind;
                if (ParseImpactRegistry.IsLexicalScreenClassKind(kind))
                {
                    hasLexical = true;
                    continue;
                }
                if (ParseImpactRegistry.IsGrammarScreenClassKind(kind))
                {
                    hasGrammar = true;
                    continue;
                }
                return null;
            }
            if (hasLexical && !hasGrammar) return "lexical";
            if (hasGrammar && !hasLexical) return "grammar";
            return null;
        }
    }
}

/// <summary>
/// Single source of truth for operation parse impact, marking strategy, and Trial/Readiness exemption metadata.
/// Parse invariance (<see cref="ParseImpactKind"/>) is kept orthogonal to <see cref="TrialExemption"/> so unifying
/// tables never widens autonomous Trial exemptions.
/// </summary>
public static class ParseImpactRegistry
{
    private const string AlphabetReason =
        "alphabet: a change to the sound inventory or a writing system changes how every word segments";

    private const string UnlistedNameReason =
        "a name is read by a parse only through Strata, which is checked for the whole Proposal";

    private const string SafeSenseReason =
        "a sense on an entry that cannot toggle variant inheritance is read by no parse";

    private const string SafeNewSenseMsaReason =
        "a new sense's same-entry MSA cannot shift RepresentativeMSA";

    private const string MotifTextReason =
        "a Text Motif writes itself is not evidence";

    private const string ProseFieldReason =
        "the text of this field is read by no parse";

    private const string ActiveParserHcReason =
        "sets active parser to HermitCrab, which a Trial parses with regardless";

    private const string NotebookJudgmentReason =
        "a notebook judgment record is read by no parse";

    // Record create, type, title, Description create and the judgment data write; paragraphs add two each.
    private const int FixedJudgmentOperationsPerRecord = 5;

    private sealed record ClassRule(
        GrammarMarkAction MarkAction,
        string? Reason = null,
        IReadOnlySet<string>? InertFields = null);

    private sealed record KindSpec(
        ParseImpactKind Kind,
        GrammarMarkAction MarkAction,
        TrialExemption Exemption = TrialExemption.None,
        ParseNeutralFamily Family = ParseNeutralFamily.None,
        string? EffectField = null,
        ParseInertCondition Condition = ParseInertCondition.None,
        string? Reason = null);

    private static ClassRule Follow(params string[] inertFields) => new(
        GrammarMarkAction.Follow,
        null,
        inertFields.Length == 0 ? null : inertFields.ToHashSet(StringComparer.Ordinal));

    private static ClassRule Inert(string reason) => new(GrammarMarkAction.Inert, reason);

    private static ClassRule Unmarkable(string reason) => new(GrammarMarkAction.Unmarkable, reason);

    private static ClassRule Direct() => new(GrammarMarkAction.DirectWords);

    private static KindSpec AlwaysNeutral(string effectField, ParseNeutralFamily family, string reason) =>
        new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, TrialExemption.BothTrialAndReadiness, family, effectField, Reason: reason);

    private static readonly IReadOnlyDictionary<string, ClassRule> Classes =
        new Dictionary<string, ClassRule>(StringComparer.Ordinal)
        {
            // Lexicon. Glosses, notes and examples are read by no parse; StratumNames covers headwords that Strata lists.
            ["lexical/lexEntry"] = Follow("bibliography", "citationForm", "comment", "summaryDefinition", "literalMeaning",
                "restrictions", "dialectLabels", "doNotPublishIn", "doNotShowMainEntryIn", "etymology", "pronunciations"),
            // A sense reaches HC through its MSA; only glosses, notes and classifications are listed as read by no parse.
            ["lexical/lexSense"] = Follow("anthroCodes", "anthroNote", "definition", "dialectLabels", "discourseNote", "doNotPublishIn",
                "domainTypes", "examples", "generalNote", "gloss", "grammarNote", "phonologyNote", "semanticDomains",
                "semanticsNote", "senseType", "socioLinguisticsNote", "status", "usageTypes"),
            ["lexical/lexDb"] = Follow(),
            ["lexical/lexEntryRef"] = Follow(),
            ["lexical/lexEntryInflType"] = Follow("glossAppend", "glossPrepend"),
            ["lexical/moAffixProcess"] = Follow(),
            ["lexical/lexEtymology"] = Inert("an etymology is read by no parse"),
            ["lexical/lexPronunciation"] = Inert("a pronunciation is read by no parse"),
            ["lexical/lexExampleSentence"] = Inert("an example sentence is read by no parse"),
            ["lexical/reversalIndexEntry"] = Inert("a reversal index entry is read by no parse"),

            // Morphology.
            ["grammar/moForm"] = Follow(),
            ["grammar/moAffixForm"] = Follow(),
            ["grammar/moAffixAllomorph"] = Follow(),
            ["grammar/moStemAllomorph"] = Follow(),
            ["grammar/moAffixProcess"] = Follow(),
            ["grammar/moCopyFromInput"] = Follow(),
            ["grammar/moInsertNC"] = Follow(),
            ["grammar/moInsertPhones"] = Follow(),
            ["grammar/moModifyFromInput"] = Follow(),
            ["grammar/moStemMsa"] = Follow(),
            ["grammar/moDerivAffMsa"] = Follow(),
            ["grammar/moInflAffMsa"] = Follow(),
            ["grammar/moUnclassifiedAffixMsa"] = Follow(),
            ["grammar/moAdhocProhib"] = Follow(),
            ["grammar/moAlloAdhocProhib"] = Follow(),
            ["grammar/moMorphAdhocProhib"] = Follow(),
            ["grammar/moCompoundRule"] = Follow(),
            ["grammar/moEndoCompound"] = Follow(),
            ["grammar/moInflClass"] = Follow("name", "abbreviation"),
            ["grammar/moInflAffixSlot"] = Follow("name"),
            ["grammar/moInflAffixTemplate"] = Follow(),
            ["grammar/moStemName"] = Follow("name", "abbreviation"),
            ["grammar/moMorphData"] = Follow(),
            ["grammar/partOfSpeech"] = Follow("name", "abbreviation", "inflectableFeats"),
            ["grammar/moStratum"] = Unmarkable("stratum: a stratum's rules and order bound no referrer"),

            // Phonology, other than the alphabet.
            ["grammar/phPhonData"] = Follow(),
            ["grammar/phEnvironment"] = Follow("name"),
            ["grammar/phNaturalClass"] = Follow("name"),
            ["grammar/phNCSegments"] = Follow(),
            ["grammar/phNCFeatures"] = Follow(),
            ["grammar/phSegmentRule"] = Follow(),
            ["grammar/phRegularRule"] = Follow(),
            ["grammar/phMetathesisRule"] = Follow(),
            ["grammar/phSegRuleRHS"] = Follow(),
            ["grammar/phPhonRuleFeat"] = Follow(),
            ["grammar/phFeatureConstraint"] = Follow(),
            ["grammar/phIterationContext"] = Follow(),
            ["grammar/phSequenceContext"] = Follow(),
            ["grammar/phSimpleContextNC"] = Follow(),
            ["grammar/phSimpleContextSeg"] = Follow(),
            ["grammar/phSimpleContextBdry"] = Follow(),
            ["grammar/phPhoneme"] = Unmarkable(AlphabetReason),
            ["grammar/phPhonemeSet"] = Unmarkable(AlphabetReason),
            ["grammar/phCode"] = Unmarkable(AlphabetReason),
            ["grammar/phTerminalUnit"] = Unmarkable(AlphabetReason),
            ["writingSystems/langProject"] = Unmarkable(AlphabetReason),

            // Features.
            ["grammar/fsFeatureSystem"] = Follow(),
            ["grammar/phFeatureSystem"] = Follow(),
            ["grammar/fsFeatDefn"] = Follow("name"),
            ["grammar/fsClosedFeature"] = Follow(),
            ["grammar/fsSymFeatVal"] = Follow("name"),
            ["grammar/fsFeatStruc"] = Follow(),
            ["grammar/fsFeatStrucType"] = Follow(),
            ["grammar/fsClosedValue"] = Follow(),
            ["grammar/fsFeatureSpecification"] = Follow(),

            // Lists. A list item reaches a parse only as an exception feature.
            ["lists/cmPossibility"] = Follow("name", "abbreviation", "description", "motifSourceKind", "motifSourceStatus",
                "motifSourceVersification"),
            ["lists/cmPossibilityList"] = Follow("abbreviation"),

            // Words and texts name their words directly.
            ["analysis/answer"] = Inert("an Answer record changes nothing a parse reads"),
            ["analysis/decisionEvidence"] = Direct(),
            ["analysis/langProject"] = Direct(),
            ["analysis/stTxtPara"] = Direct(),
            ["analysis/wfiAnalysis"] = Direct(),
            ["analysis/wfiMorphBundle"] = Direct(),
            ["analysis/wfiWordform"] = Direct(),
            ["texts/langProject"] = Direct(),
            ["system/stText"] = Direct(),
            ["text/setParagraphs"] = Direct(),
            ["text/setRichString"] = Direct(),
            ["texts/segment"] = Inert("a text note is read by no parse"),

            // Sources and everything else a parse does not read.
            ["customField/addReference"] = Inert("HC reads no custom field"),
            ["customField/clearAlternative"] = Inert("HC reads no custom field"),
            ["customField/clearInteger"] = Inert("HC reads no custom field"),
            ["customField/clearReference"] = Inert("HC reads no custom field"),
            ["customField/clearString"] = Inert("HC reads no custom field"),
            ["customField/removeReference"] = Inert("HC reads no custom field"),
            ["customField/setAlternative"] = Inert("HC reads no custom field"),
            ["customField/setInteger"] = Inert("HC reads no custom field"),
            ["customField/setReference"] = Inert("HC reads no custom field"),
            ["customField/setString"] = Inert("HC reads no custom field"),
            ["guide/section"] = Inert("a Grammar Guide section is read by no parse"),
            ["guide/pattern"] = Inert("an ambiguity pattern in the Grammar Guide is read by no parse"),
            ["guide/source"] = Inert("a typed source in the Grammar Guide Sources list is read by no parse"),
            ["project/langProject"] = Inert("a project description is read by no parse"),
            ["styles/style"] = Inert("a style is read by no parse"),
            ["system/rnGenericRec"] = Inert(NotebookJudgmentReason),
            ["system/rnResearchNbk"] = Inert(NotebookJudgmentReason),
        };

    private static readonly IReadOnlyDictionary<string, KindSpec> ExactKinds =
        new Dictionary<string, KindSpec>(StringComparer.Ordinal)
        {
            // Motif Sources metadata (AlwaysNeutral + BothTrialAndReadiness)
            [ScriptureSourceOperationKinds.Create] = AlwaysNeutral(SnapshotFields.ScriptureSourceItems, ParseNeutralFamily.Source, "a Source's metadata is read by no parse"),
            [ScriptureSourceOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.CmPossibilityName, ParseNeutralFamily.Source, "a Source's metadata is read by no parse"),
            [ScriptureSourceOperationKinds.SetContext] = AlwaysNeutral(SnapshotFields.CmPossibilityDescription, ParseNeutralFamily.Source, "a Source's metadata is read by no parse"),
            [ScriptureSourceOperationKinds.SetVersification] = AlwaysNeutral(SnapshotFields.CmPossibilityMotifSourceVersification, ParseNeutralFamily.Source, "a Source's metadata is read by no parse"),
            [ScriptureSourceOperationKinds.SetStatus] = AlwaysNeutral(SnapshotFields.CmPossibilityMotifSourceStatus, ParseNeutralFamily.Source, "a Source's metadata is read by no parse"),
            [ScriptureSourceOperationKinds.SetPath] = AlwaysNeutral(SnapshotFields.CmPossibilityMotifSourcePath, ParseNeutralFamily.Source, "a Source's metadata is read by no parse"),

            // Metadata, glosses, bibliography (AlwaysNeutral + BothTrialAndReadiness)
            [AttributionOperationKinds.AppendToBibliography] = AlwaysNeutral(SnapshotFields.LexEntryBibliography, ParseNeutralFamily.Metadata, "bibliography is read by no parse"),
            [AttributionOperationKinds.ReplaceInBibliography] = AlwaysNeutral(SnapshotFields.LexEntryBibliography, ParseNeutralFamily.Metadata, "bibliography is read by no parse"),
            [LexEntryBibliographyOperationKinds.SetBibliography] = AlwaysNeutral(SnapshotFields.LexEntryBibliography, ParseNeutralFamily.Metadata, "bibliography is read by no parse"),
            [LexEntryBibliographyOperationKinds.ClearBibliography] = AlwaysNeutral(SnapshotFields.LexEntryBibliography, ParseNeutralFamily.Metadata, "bibliography is read by no parse"),
            [CatalogSourceIdOperationKinds.Set] = AlwaysNeutral(SnapshotFields.CatalogSourceId, ParseNeutralFamily.Metadata, "catalogSourceId is glossing and export metadata read by no parse"),
            [CatalogSourceIdOperationKinds.Clear] = AlwaysNeutral(SnapshotFields.CatalogSourceId, ParseNeutralFamily.Metadata, "catalogSourceId is glossing and export metadata read by no parse"),
            [LexicalSenseOperationKinds.SetGloss] = AlwaysNeutral(SnapshotFields.LexSenseGloss, ParseNeutralFamily.Metadata, "gloss is read by no parse"),
            [LexicalSenseOperationKinds.ClearGloss] = AlwaysNeutral(SnapshotFields.LexSenseGloss, ParseNeutralFamily.Metadata, "gloss is read by no parse"),
            [LangProjectAnalysisWritingSystemOperationKinds.AddAnalysis] = AlwaysNeutral(SnapshotFields.LangProjectWritingSystemAnalysis, ParseNeutralFamily.Metadata, "analysis writing systems carry glosses and labels read by no parse"),

            // Grammar display labels, excluding rule and affix template names which Strata reads by name.
            [MoInflClassNameOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.MoInflClassName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [MoInflClassNameOperationKinds.ClearName] = AlwaysNeutral(SnapshotFields.MoInflClassName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [MoInflClassAbbreviationOperationKinds.SetAbbreviation] = AlwaysNeutral(SnapshotFields.MoInflClassAbbreviation, ParseNeutralFamily.Metadata, "abbreviation is read by no parse"),
            [MoInflClassAbbreviationOperationKinds.ClearAbbreviation] = AlwaysNeutral(SnapshotFields.MoInflClassAbbreviation, ParseNeutralFamily.Metadata, "abbreviation is read by no parse"),
            [MoInflAffixSlotNameOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.MoInflAffixSlotName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [MoInflAffixSlotNameOperationKinds.ClearName] = AlwaysNeutral(SnapshotFields.MoInflAffixSlotName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [MoStemNameNameOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.MoStemNameName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [MoStemNameNameOperationKinds.ClearName] = AlwaysNeutral(SnapshotFields.MoStemNameName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [MoStemNameAbbreviationOperationKinds.SetAbbreviation] = AlwaysNeutral(SnapshotFields.MoStemNameAbbreviation, ParseNeutralFamily.Metadata, "abbreviation is read by no parse"),
            [MoStemNameAbbreviationOperationKinds.ClearAbbreviation] = AlwaysNeutral(SnapshotFields.MoStemNameAbbreviation, ParseNeutralFamily.Metadata, "abbreviation is read by no parse"),
            [PhEnvironmentNameOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.PhEnvironmentName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [PhEnvironmentNameOperationKinds.ClearName] = AlwaysNeutral(SnapshotFields.PhEnvironmentName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [PhNaturalClassNameOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.PhNaturalClassName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [PhNaturalClassNameOperationKinds.ClearName] = AlwaysNeutral(SnapshotFields.PhNaturalClassName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [FsFeatDefnNameOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.FsFeatDefnName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [FsFeatDefnNameOperationKinds.ClearName] = AlwaysNeutral(SnapshotFields.FsFeatDefnName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [FsSymFeatValNameOperationKinds.SetName] = AlwaysNeutral(SnapshotFields.FsSymFeatValName, ParseNeutralFamily.Metadata, "name is read by no parse"),
            [FsSymFeatValNameOperationKinds.ClearName] = AlwaysNeutral(SnapshotFields.FsSymFeatValName, ParseNeutralFamily.Metadata, "name is read by no parse"),

            // Segment notes and Guide-owned structural/style/source operations
            [EditTextNotesOperationKinds.Set] = AlwaysNeutral(SnapshotFields.TextSegmentNotes, ParseNeutralFamily.GuideNotes, "a text note is read by no parse"),
            [GdrSectionOperationKinds.Create] = AlwaysNeutral(SnapshotFields.GuideSections, ParseNeutralFamily.Prose, "a Grammar Guide section is read by no parse"),
            [GdrSectionOperationKinds.Move] = AlwaysNeutral(SnapshotFields.GuideSections, ParseNeutralFamily.Prose, "a Grammar Guide section is read by no parse"),
            [GuideSourceOperationKinds.Create] = AlwaysNeutral(SnapshotFields.GuideSections, ParseNeutralFamily.Prose, "a typed source in the Grammar Guide Sources list is read by no parse"),
            [StyleCreateOperationKinds.Create] = AlwaysNeutral(SnapshotFields.StyleDefinitions, ParseNeutralFamily.Prose, "a style is read by no parse"),

            // Parse-neutral sense edits (definitions, subsenses, and sense order)
            [LexSenseDefinitionOperationKinds.SetDefinition] = AlwaysNeutral(SnapshotFields.LexSenseDefinition, ParseNeutralFamily.Senses, "definition is read by no parse"),
            [LexSenseDefinitionOperationKinds.ClearDefinition] = AlwaysNeutral(SnapshotFields.LexSenseDefinition, ParseNeutralFamily.Senses, "definition is read by no parse"),
            [LexSenseSensesOperationKinds.Create] = AlwaysNeutral(SnapshotFields.LexSenseSubsenses, ParseNeutralFamily.Senses, "a subsense belongs to an existing sense, so it cannot alter variant inheritance or MSA presence"),
            [LexEntrySensesMoveOperationKinds.MoveSenses] = AlwaysNeutral(SnapshotFields.LexEntrySenses, ParseNeutralFamily.Senses, "sense order changes display only, not parsing"),

            // Readiness-only Guide pattern ops (ADR 0044: Trial-gated)
            [GuidePatternOperationKinds.Create] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, TrialExemption.ReadinessOnly, ParseNeutralFamily.Prose, SnapshotFields.GuideSections, Reason: "an ambiguity pattern in the Grammar Guide is read by no parse"),
            [GuidePatternOperationKinds.Retire] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, TrialExemption.ReadinessOnly, ParseNeutralFamily.Prose, SnapshotFields.GuideSections, Reason: "an ambiguity pattern in the Grammar Guide is read by no parse"),
            [GuidePatternOperationKinds.Approve] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, TrialExemption.ReadinessOnly, ParseNeutralFamily.Prose, SnapshotFields.GuideSections, Reason: "an ambiguity pattern in the Grammar Guide is read by no parse"),
            [GuidePatternOperationKinds.Reaffirm] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, TrialExemption.ReadinessOnly, ParseNeutralFamily.Prose, SnapshotFields.GuideSections, Reason: "an ambiguity pattern in the Grammar Guide is read by no parse"),

            // Word-decision ops stay Trial-exempt; only addTags is parse-inert.
            [LangProjectTextsTagOperationKinds.Add] = AlwaysNeutral(LangProjectTextsTagOperationKinds.Field, ParseNeutralFamily.WordDecision, "a Text tag is read by no parse"),
            [LangProjectWordformsOperationKinds.Create] = new(ParseImpactKind.AffectsGrammar, GrammarMarkAction.DirectWords, TrialExemption.BothTrialAndReadiness, ParseNeutralFamily.WordDecision, SnapshotFields.LangProjectWordforms),
            [WfiAnalysisOperationKinds.CreateAnalysis] = new(ParseImpactKind.AffectsGrammar, GrammarMarkAction.DirectWords, TrialExemption.BothTrialAndReadiness, ParseNeutralFamily.WordDecision, SnapshotFields.WfiWordformAnalyses),
            [WfiAnalysisAgentEvaluationOperationKinds.Add] = new(ParseImpactKind.AffectsGrammar, GrammarMarkAction.DirectWords, TrialExemption.BothTrialAndReadiness, ParseNeutralFamily.WordDecision, SnapshotFields.WfiAnalysisEvaluations),
            [WfiAnalysisAgentEvaluationOperationKinds.Remove] = new(ParseImpactKind.AffectsGrammar, GrammarMarkAction.DirectWords, TrialExemption.BothTrialAndReadiness, ParseNeutralFamily.WordDecision, SnapshotFields.WfiAnalysisEvaluations),

            // Source approvals: Readiness-exempt for a person's Apply only, Trial-gated.
            [ScriptureApprovalOperationKinds.Approve] = new(ParseImpactKind.AffectsGrammar, GrammarMarkAction.SourceApproval, TrialExemption.ReadinessOnly, ParseNeutralFamily.SourceApproval, SnapshotFields.ScriptureOccurrenceApproval),
            [ScriptureApprovalOperationKinds.Clear] = new(ParseImpactKind.Unmarkable, GrammarMarkAction.Unmarkable, TrialExemption.ReadinessOnly, ParseNeutralFamily.Source, SnapshotFields.ScriptureOccurrenceApproval, Reason: "a cleared Source approval names no word"),

            // Stratum-guarded names (Trial-gated; inert only when Strata cannot move).
            [LexEntryCitationFormOperationKinds.SetCitationForm] = new(ParseImpactKind.ConditionallyInert, GrammarMarkAction.Inert, TrialExemption.None, EffectField: SnapshotFields.LexEntryCitationForm, Condition: ParseInertCondition.StratumGuardedName, Reason: UnlistedNameReason),
            [LexEntryCitationFormOperationKinds.ClearCitationForm] = new(ParseImpactKind.ConditionallyInert, GrammarMarkAction.Inert, TrialExemption.None, EffectField: SnapshotFields.LexEntryCitationForm, Condition: ParseInertCondition.StratumGuardedName, Reason: UnlistedNameReason),
            ["grammar/moInflAffixTemplate/setName"] = new(ParseImpactKind.ConditionallyInert, GrammarMarkAction.Inert, TrialExemption.None, EffectField: SnapshotFields.MoInflAffixTemplateName, Condition: ParseInertCondition.StratumGuardedName, Reason: UnlistedNameReason),
            ["grammar/moInflAffixTemplate/clearName"] = new(ParseImpactKind.ConditionallyInert, GrammarMarkAction.Inert, TrialExemption.None, EffectField: SnapshotFields.MoInflAffixTemplateName, Condition: ParseInertCondition.StratumGuardedName, Reason: UnlistedNameReason),
            ["grammar/phSegmentRule/setName"] = new(ParseImpactKind.ConditionallyInert, GrammarMarkAction.Inert, TrialExemption.None, EffectField: SnapshotFields.PhSegmentRuleName, Condition: ParseInertCondition.StratumGuardedName, Reason: UnlistedNameReason),
            ["grammar/phSegmentRule/clearName"] = new(ParseImpactKind.ConditionallyInert, GrammarMarkAction.Inert, TrialExemption.None, EffectField: SnapshotFields.PhSegmentRuleName, Condition: ParseInertCondition.StratumGuardedName, Reason: UnlistedNameReason),
            ["writingSystems/langProject/setHomographWs"] = new(ParseImpactKind.ConditionallyInert, GrammarMarkAction.Inert, TrialExemption.None, EffectField: SnapshotFields.LangProjectHomographWs, Condition: ParseInertCondition.StratumGuardedName, Reason: "homograph numbers reach a parse only through Strata, which is checked for the whole Proposal"),

            // MarkRules-only exact overrides (Trial-gated).
            ["grammar/moMorphData/setNoDefaultCompounding"] = new(ParseImpactKind.Unmarkable, GrammarMarkAction.Unmarkable, Reason: "noDefaultCompounding: the setting turns the default compounding rules on or off, and no query member names it"),
            ["grammar/moMorphData/setMaxRoots"] = new(ParseImpactKind.Unmarkable, GrammarMarkAction.Unmarkable, Reason: "maxRoots: the setting bounds how many stems any word holds, and no query member names it"),
            ["grammar/moMorphData/setDelReapps"] = new(ParseImpactKind.Unmarkable, GrammarMarkAction.Unmarkable, Reason: "delReapps: the setting bounds how many extra times a deletion rule may reapply, and no query member names it"),
            ["grammar/moMorphData/setCompoundRuleMaxApps"] = new(ParseImpactKind.Unmarkable, GrammarMarkAction.Unmarkable, Reason: "compoundRuleMaxApps: the count bounds how often a rule applies inside one word, and no query member asks that"),
            [TextOccurrenceAnalysisOperationKinds.Set] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, Reason: "setting a Segment occurrence's analysis or gloss changes interlinear display and is read by no parse"),
            [WfiMorphBundleSenseOperationKinds.Set] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, Reason: "a morph bundle's sense link changes interlinear glossing and is read by no parse"),
            ["grammar/partOfSpeech/moveAffixTemplates"] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, Reason: "template list order is read by no parse"),
            ["grammar/phPhonData/movePhonRules"] = new(ParseImpactKind.AffectsGrammar, GrammarMarkAction.RuleOrder),
            ["grammar/phPhonData/createPhonemeSets"] = new(ParseImpactKind.Unmarkable, GrammarMarkAction.Unmarkable, Reason: AlphabetReason),
            [LangProjectTextsAppendOperationKinds.Append] = new(ParseImpactKind.AffectsGrammar, GrammarMarkAction.AppendedText),
            [LangProjectTextsGenreOperationKinds.Restore] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, Reason: "a Text's Genre is read by no parse"),
            [LangProjectTextsNameOperationKinds.Set] = AlwaysNeutral(LangProjectTextsNameOperationKinds.Field, ParseNeutralFamily.Metadata, "a Text's title and abbreviation are read by no parse"),
            [LexicalRelationOperationKinds.Create] = AlwaysNeutral(LexicalRelationOperationKinds.MembersField, ParseNeutralFamily.Metadata, "a lexical relation is read by no parse"),
            [LexicalRelationOperationKinds.RemoveLink] = AlwaysNeutral(LexicalRelationOperationKinds.TargetsField, ParseNeutralFamily.Metadata, "a lexical relation is read by no parse"),
            [LexicalRelationOperationKinds.Delete] = AlwaysNeutral(LexicalRelationOperationKinds.MembersField, ParseNeutralFamily.Metadata, "a lexical relation is read by no parse"),
            [LangProjectTextsDeleteOperationKinds.Delete] = new(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, Reason: "a Text is no grammar"),
        };

    // Exact kinds exposed as MarkRules.KindKeys (must stay aligned with OperationHandlerRegistry.RegisteredKinds).
    private static readonly string[] MarkRuleKindKeys =
    [
        "grammar/moMorphData/setNoDefaultCompounding",
        "grammar/moMorphData/setMaxRoots",
        "grammar/moMorphData/setDelReapps",
        CatalogSourceIdOperationKinds.Set,
        CatalogSourceIdOperationKinds.Clear,
        TextOccurrenceAnalysisOperationKinds.Set,
        WfiMorphBundleSenseOperationKinds.Set,
        "grammar/moMorphData/setCompoundRuleMaxApps",
        "writingSystems/langProject/setHomographWs",
        LexEntrySensesMoveOperationKinds.MoveSenses,
        LexSenseSensesOperationKinds.Create,
        "grammar/partOfSpeech/moveAffixTemplates",
        "grammar/moInflAffixTemplate/setName",
        "grammar/moInflAffixTemplate/clearName",
        "grammar/phSegmentRule/setName",
        "grammar/phSegmentRule/clearName",
        "grammar/phPhonData/movePhonRules",
        "grammar/phPhonData/createPhonemeSets",
        LangProjectTextsAppendOperationKinds.Append,
        LangProjectTextsTagOperationKinds.Add,
        LangProjectTextsGenreOperationKinds.Restore,
        LangProjectTextsNameOperationKinds.Set,
        LexicalRelationOperationKinds.Create,
        LexicalRelationOperationKinds.RemoveLink,
        LexicalRelationOperationKinds.Delete,
        LangProjectTextsDeleteOperationKinds.Delete,
        ScriptureApprovalOperationKinds.Approve,
        ScriptureApprovalOperationKinds.Clear,
        ScriptureSourceOperationKinds.Create,
        ScriptureSourceOperationKinds.SetName,
        ScriptureSourceOperationKinds.SetContext,
        ScriptureSourceOperationKinds.SetPath,
        ScriptureSourceOperationKinds.SetStatus,
        ScriptureSourceOperationKinds.SetVersification,
    ];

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

    private static readonly string[] VerbPrefixes =
        ["addRef", "removeRef", "replaceRef", "retarget", "append", "create", "delete", "clear", "move", "set"];

    private static readonly HashSet<string> AlwaysNeutralKindSet = ExactKinds
        .Where(pair => pair.Value is { Kind: ParseImpactKind.AlwaysInert, Exemption: TrialExemption.BothTrialAndReadiness }
            && pair.Key != LangProjectTextsTagOperationKinds.Add)
        .Select(pair => pair.Key)
        .ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> WordDecisionKindSet = ExactKinds
        .Where(pair => pair.Value.Family == ParseNeutralFamily.WordDecision)
        .Select(pair => pair.Key)
        .ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> ReadinessOnlyGuidePatternKindSet = ExactKinds
        .Where(pair => pair.Value is { Exemption: TrialExemption.ReadinessOnly, Family: ParseNeutralFamily.Prose })
        .Select(pair => pair.Key)
        .ToHashSet(StringComparer.Ordinal);

    private static readonly HashSet<string> LexicalScreenClasses =
    [
        "lexical/lexSense",
        "lexical/lexDb",
        "lexical/lexEntryRef",
        "grammar/moStemMsa",
        "grammar/moDerivAffMsa",
        "grammar/moUnclassifiedAffixMsa",
    ];

    private static readonly HashSet<string> WalkTimeInertClasses =
    [
        "lexical/lexSense",
        "grammar/moInflClass",
        "grammar/moStemName",
        "grammar/moInflAffixSlot",
        "grammar/moInflAffixTemplate",
        "grammar/phEnvironment",
        "grammar/phNaturalClass",
        "grammar/phIterationContext",
        "grammar/phSequenceContext",
        "grammar/phSimpleContextNC",
        "grammar/phSimpleContextSeg",
        "grammar/phSimpleContextBdry",
        "grammar/fsFeatDefn",
        "grammar/fsSymFeatVal",
        "grammar/fsFeatStrucType",
        "grammar/partOfSpeech",
        "lists/cmPossibility",
    ];

    private static readonly HashSet<string> GrammarScreenClasses =
    [
        "grammar/moCompoundRule",
        "grammar/moEndoCompound",
        "grammar/moInflClass",
        "grammar/moInflAffixSlot",
        "grammar/moInflAffixTemplate",
        "grammar/moStemName",
        "grammar/phPhonData",
        "grammar/phEnvironment",
        "grammar/phNaturalClass",
        "grammar/phNCSegments",
        "grammar/phNCFeatures",
        "grammar/phSegmentRule",
        "grammar/phRegularRule",
        "grammar/phMetathesisRule",
        "grammar/phSegRuleRHS",
        "grammar/phPhonRuleFeat",
        "grammar/phFeatureConstraint",
        "grammar/phIterationContext",
        "grammar/phSequenceContext",
        "grammar/phSimpleContextNC",
        "grammar/phSimpleContextSeg",
        "grammar/phSimpleContextBdry",
        "grammar/fsFeatureSystem",
        "grammar/phFeatureSystem",
        "grammar/fsFeatDefn",
        "grammar/fsClosedFeature",
        "grammar/fsSymFeatVal",
        "grammar/fsFeatStruc",
        "grammar/fsFeatStrucType",
        "grammar/fsClosedValue",
        "grammar/fsFeatureSpecification",
        "grammar/partOfSpeech",
    ];

    /// <summary>The <c>group/class</c> keys registered in the class rule table.</summary>
    public static IEnumerable<string> ClassKeys => Classes.Keys;

    /// <summary>The exact kind keys that override class rules in <c>MarkRules</c>.</summary>
    public static IEnumerable<string> KindKeys => MarkRuleKindKeys;

    /// <summary>Exact kinds that are always parse-neutral and Trial+Readiness exempt (excluding word-decision ops).</summary>
    public static IReadOnlySet<string> AlwaysNeutralExemptionKinds => AlwaysNeutralKindSet;

    /// <summary>Exact kinds that are Trial+Readiness exempt word-decision operations.</summary>
    public static IReadOnlySet<string> WordDecisionExemptionKinds => WordDecisionKindSet;

    /// <summary>Exact kinds that are Readiness-exempt only (<c>guide/pattern/*</c> per ADR 0044).</summary>
    public static IReadOnlySet<string> ReadinessOnlyGuidePatternKinds => ReadinessOnlyGuidePatternKindSet;

    /// <summary>Exact kinds that participate in a notebook judgment record.</summary>
    public static IReadOnlyDictionary<string, string> JudgmentOperationFieldMap => JudgmentOperationFields;

    /// <summary>Static kind-only lookup. Returns null when <paramref name="kind"/> has no registered rule.</summary>
    public static ParseImpact? ForKindOrNull(string kind)
    {
        if (ExactKinds.TryGetValue(kind, out var exact))
            return new ParseImpact(exact.Kind, exact.MarkAction, exact.Exemption, exact.Family, exact.EffectField,
                exact.Condition, exact.Reason);
        var (key, verb) = Split(kind);
        if (!Classes.TryGetValue(key, out var rule)) return null;
        var field = Field(verb);
        if (rule.MarkAction == GrammarMarkAction.Follow && rule.InertFields is { } inert && inert.Contains(field))
            return new ParseImpact(ParseImpactKind.AlwaysInert, GrammarMarkAction.Inert, Reason: field + " is read by no parse");
        var impactKind = rule.MarkAction switch
        {
            GrammarMarkAction.Inert => ParseImpactKind.AlwaysInert,
            GrammarMarkAction.Unmarkable => ParseImpactKind.Unmarkable,
            _ => ParseImpactKind.AffectsGrammar,
        };
        return new ParseImpact(impactKind, rule.MarkAction, Reason: rule.Reason);
    }

    /// <summary>Static kind-only lookup; unknown kinds return <see cref="ParseImpactKind.Unmarkable"/>.</summary>
    public static ParseImpact ForKind(string kind) =>
        ForKindOrNull(kind) ?? new ParseImpact(
            ParseImpactKind.Unmarkable,
            GrammarMarkAction.Unmarkable,
            Reason: "no mark rule for operation kind " + kind);

    /// <summary>
    /// Classifies one operation by kind and payload, optionally evaluating preconditions against the PRE-APPLY
    /// <paramref name="beforeCache"/>. Never pass a post-apply mutated cache.
    /// </summary>
    public static ParseImpact Classify(
        OperationEnvelope op,
        LcmCache? beforeCache = null,
        CreatedSenseMap? createdSenses = null,
        IReadOnlySet<string>? guideSectionIds = null,
        bool? strataCanMove = null)
    {
        var kind = op.Kind;
        if (kind == MoMorphDataActiveParserOperationKinds.Set && SetsHermitCrab(op))
            return new ParseImpact(
                ParseImpactKind.ConditionallyInert,
                GrammarMarkAction.Follow,
                TrialExemption.BothTrialAndReadiness,
                ParseNeutralFamily.ActiveParser,
                SnapshotFields.MoMorphDataActiveParser,
                ParseInertCondition.ActiveParserHermitCrab,
                ActiveParserHcReason,
                ConditionSatisfied: true);

        if (IsWritingSystemAdd(op))
            return new ParseImpact(
                ParseImpactKind.ConditionallyInert,
                GrammarMarkAction.Unmarkable,
                TrialExemption.ProjectReadRequired,
                ParseNeutralFamily.WritingSystemAdd,
                SnapshotFields.LangProjectWritingSystemVernacular,
                ParseInertCondition.WritingSystemAddedAfterFirst,
                AlphabetReason,
                ConditionSatisfied: false);

        if (IsMotifGenreTextOp(op, out var motifTextField))
            return new ParseImpact(
                ParseImpactKind.ConditionallyInert,
                GrammarMarkAction.Inert,
                TrialExemption.BothTrialAndReadiness,
                ParseNeutralFamily.WordDecision,
                motifTextField,
                ParseInertCondition.MotifGenreText,
                MotifTextReason,
                ConditionSatisfied: true);

        if (op.Kind == LexEntrySensesOperationKinds.Create)
        {
            var safe = op.Target is not null && beforeCache is not null &&
                IsSafeEntryCreateSense(beforeCache, op.Target.Value);
            return new ParseImpact(
                ParseImpactKind.ConditionallyInert,
                safe ? GrammarMarkAction.Inert : GrammarMarkAction.Follow,
                op.Target is null ? TrialExemption.None : TrialExemption.ProjectReadRequired,
                ParseNeutralFamily.Senses,
                SnapshotFields.LexEntrySenses,
                ParseInertCondition.SenseWithoutVariantToggle,
                safe ? SafeSenseReason : null,
                ConditionSatisfied: safe);
        }

        if (op.Kind == LexSenseMorphoSyntaxAnalysisOperationKinds.SetMorphoSyntaxAnalysis)
        {
            var senses = createdSenses ?? CreatedSenseMap.Empty;
            var eligible = op.Target is { } target && senses.Contains(target) && TryParseMsaRef(op, out _);
            if (!eligible)
                return new ParseImpact(
                    ParseImpactKind.AffectsGrammar,
                    GrammarMarkAction.Follow,
                    TrialExemption.None,
                    EffectField: SnapshotFields.LexSenseMorphoSyntaxAnalysis);
            var safe = beforeCache is not null && IsSafeNewSenseMsa(beforeCache, op, senses);
            return new ParseImpact(
                ParseImpactKind.ConditionallyInert,
                safe ? GrammarMarkAction.Inert : GrammarMarkAction.Follow,
                TrialExemption.ProjectReadRequired,
                ParseNeutralFamily.Senses,
                SnapshotFields.LexSenseMorphoSyntaxAnalysis,
                ParseInertCondition.NewSenseMsaWithoutMergeShift,
                safe ? SafeNewSenseMsaReason : null,
                ConditionSatisfied: safe);
        }

        if (IsValidInflClassDescription(op, out var inflDescField))
            return new ParseImpact(
                ParseImpactKind.AlwaysInert,
                GrammarMarkAction.Inert,
                TrialExemption.BothTrialAndReadiness,
                ParseNeutralFamily.Metadata,
                inflDescField,
                Reason: ProseFieldReason);

        if (TryGetKnownProseField(op, out var proseField))
        {
            var targetExists = op.Target is { } owner && beforeCache is not null &&
                beforeCache.ServiceLocator.ObjectRepository.TryGetObject(owner.ToGuid(), out _);
            var isGuide = op.Target is { } guideTarget && guideSectionIds is not null &&
                guideSectionIds.Contains(OperationSlotRegistry.ByGuid(guideTarget).Value);
            return new ParseImpact(
                ParseImpactKind.ConditionallyInert,
                GrammarMarkAction.DirectWords,
                TrialExemption.ProjectReadRequired,
                ParseNeutralFamily.Prose,
                proseField,
                isGuide ? ParseInertCondition.GuideSectionTarget : ParseInertCondition.ProseField,
                ProseFieldReason,
                ConditionSatisfied: targetExists);
        }

        if (op.Kind is CmPossibilityNameOperationKinds.SetName or CmPossibilityNameOperationKinds.ClearName)
        {
            var isGuide = op.Target is { } target && guideSectionIds is not null &&
                guideSectionIds.Contains(OperationSlotRegistry.ByGuid(target).Value);
            return new ParseImpact(
                ParseImpactKind.AlwaysInert,
                GrammarMarkAction.Inert,
                op.Target is null ? TrialExemption.None : TrialExemption.ProjectReadRequired,
                isGuide ? ParseNeutralFamily.Prose : ParseNeutralFamily.None,
                SnapshotFields.CmPossibilityName,
                ParseInertCondition.GuideSectionTarget,
                "name is read by no parse");
        }

        var baseImpact = ForKind(kind);
        if (baseImpact.Condition == ParseInertCondition.StratumGuardedName)
        {
            var satisfied = strataCanMove == false;
            return baseImpact with { ConditionSatisfied = satisfied };
        }

        return baseImpact;
    }

    /// <summary>Classifies an entire ordered operation batch against the PRE-APPLY cache.</summary>
    public static BatchParseImpact ClassifyBatch(
        IReadOnlyList<OperationEnvelope> operations,
        LcmCache? beforeCache,
        bool hasPrerequisites = false,
        IReadOnlySet<string>? guideSectionIds = null)
    {
        var createdSenses = CreatedSenseMap.From(operations);
        var strataPresent = beforeCache is null || StratumNames.HasStrata(beforeCache);
        var strataCanMove = beforeCache is null ? (bool?)null : strataPresent;

        var judgmentOps = operations.Where(op => JudgmentOperationFields.ContainsKey(op.Kind)).ToArray();
        var judgmentValid = judgmentOps.Length > 0 && ValidateJudgmentRecords(judgmentOps, out _);
        var judgmentSet = judgmentValid
            ? judgmentOps.Select(op => op.OperationId.Value).ToHashSet(StringComparer.Ordinal)
            : null;

        var impacts = new ParseImpact[operations.Count];
        for (var i = 0; i < operations.Count; i++)
        {
            var op = operations[i];
            if (judgmentSet is not null && judgmentSet.Contains(op.OperationId.Value))
            {
                impacts[i] = new ParseImpact(
                    ParseImpactKind.ConditionallyInert,
                    JudgmentOperationFields.TryGetValue(op.Kind, out var field) && op.Kind is StTextParagraphsOperationKinds.Create or StTxtParaContentsOperationKinds.Set
                        ? GrammarMarkAction.DirectWords
                        : GrammarMarkAction.Inert,
                    TrialExemption.BothTrialAndReadiness,
                    ParseNeutralFamily.Judgment,
                    JudgmentOperationFields[op.Kind],
                    ParseInertCondition.JudgmentNotebookRecord,
                    NotebookJudgmentReason,
                    ConditionSatisfied: true);
                continue;
            }
            impacts[i] = Classify(op, beforeCache, createdSenses, guideSectionIds, strataCanMove);
        }

        return new BatchParseImpact(operations, impacts, hasPrerequisites, strataPresent, judgmentValid, createdSenses);
    }

    /// <summary>
    /// Verifies an already-computed pre-apply batch classification against post-apply Strata state and Dry Run effects.
    /// </summary>
    public static bool IsUnchangedAfterApply(
        BatchParseImpact preApply,
        IReadOnlyList<ExpectedEffect> expectedEffects,
        StratumNames.StratumSnapshot? stratumBefore,
        LcmCache? afterCache)
    {
        if (!preApply.AllParseNeutral) return false;
        if (stratumBefore is not null && afterCache is not null && stratumBefore.MovedSince(afterCache))
            return false;

        var effects = expectedEffects
            .Where(effect => effect.Field != ExpectedEffect.WarningField && !IsReportOnlyEffect(effect))
            .ToArray();
        if (effects.Length == 0) return true;

        effects = WithoutRenameNotation(preApply.Operations, effects);

        var allowed = new HashSet<(string Target, string Field)>();
        var requiresHc = false;
        var hasWsAdd = false;
        var motifTextTargets = new HashSet<(string Target, string Field)>();
        for (var i = 0; i < preApply.Operations.Count; i++)
        {
            var op = preApply.Operations[i];
            var impact = preApply.Impacts[i];
            if (impact.Condition == ParseInertCondition.ActiveParserHermitCrab) requiresHc = true;
            if (impact.Condition == ParseInertCondition.WritingSystemAddedAfterFirst) hasWsAdd = true;
            if (impact.Condition == ParseInertCondition.MotifGenreText && op.Target is { } mt && impact.EffectField is { } mf)
                motifTextTargets.Add((OperationSlotRegistry.ByGuid(mt).Value, mf));
            if (op.Target is { } target && impact.EffectField is { } field)
                allowed.Add((OperationSlotRegistry.ByGuid(target).Value, field));
        }

        foreach (var effect in effects)
        {
            var targetKey = OperationSlotRegistry.ByGuid(effect.CanonicalId).Value;
            if (effect.Field == SnapshotFields.MoMorphDataActiveParser)
            {
                if (!requiresHc || !SetsActiveParserToHc(effect)) return false;
                continue;
            }
            if (effect.Field == SnapshotFields.LangProjectWritingSystemVernacular)
            {
                if (!hasWsAdd || !LandsAfterTheFirst(effect)) return false;
                continue;
            }
            if (motifTextTargets.Contains((targetKey, effect.Field)))
            {
                if (!HasMotifGenreEffect(effect)) return false;
                continue;
            }
            if (allowed.Contains((targetKey, effect.Field))) continue;
            if (preApply.JudgmentRecordsValid && IsNotebookEffect(effect, afterCache)) continue;
            if (IsInertEffectField(effect.Field)) continue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// Fallback check when only post-apply Dry Run effects are available (no operation list).
    /// Matches historical <c>TrialJobHandler.IsGrammarUnchanged</c> semantics.
    /// </summary>
    public static bool AreEffectsOutsideGrammar(
        IReadOnlyList<ExpectedEffect> expectedEffects,
        LcmCache? cache,
        bool hasPrerequisites)
    {
        if (hasPrerequisites) return false;
        foreach (var effect in expectedEffects)
        {
            if (effect.Field == ExpectedEffect.WarningField) continue;
            if (IsNotebookEffect(effect, cache)) continue;
            return false;
        }
        return true;
    }

    /// <summary>True when a Dry Run effect field is always outside any parse regardless of target.</summary>
    private static bool IsInertEffectField(string field)
    {
        var slash = field.LastIndexOf('/');
        if (slash <= 0 || slash >= field.Length - 1) return false;
        var classKey = field[..slash];
        var fieldName = field[(slash + 1)..];
        if (!Classes.TryGetValue(classKey, out var rule)) return false;
        if (rule.MarkAction == GrammarMarkAction.Inert) return true;
        if (rule.MarkAction == GrammarMarkAction.Follow && rule.InertFields is { } inert && inert.Contains(fieldName))
            return true;
        return false;
    }

    /// <summary>True when the effect belongs to Research Notebook judgment records (or notebook-owned text when cache is available).</summary>
    public static bool IsNotebookEffect(ExpectedEffect effect, LcmCache? cache)
    {
        if (effect.Field.StartsWith("system/rnGenericRec/", StringComparison.Ordinal) ||
            effect.Field.StartsWith("system/rnResearchNbk/", StringComparison.Ordinal))
            return true;
        if (cache is not null &&
            effect.Field is SnapshotFields.StTextParagraphs or SnapshotFields.StTextRightToLeft or SnapshotFields.StTxtParaContents &&
            cache.ServiceLocator.ObjectRepository.TryGetObject(effect.CanonicalId.ToGuid(), out var obj))
        {
            for (var current = obj; current is not null; current = current.Owner)
                if (current is IRnGenericRec or IRnResearchNbk) return true;
        }
        return false;
    }

    /// <summary>True for report-only Dry Run effects that never affect parsing.</summary>
    public static bool IsReportOnlyEffect(ExpectedEffect effect) =>
        effect.Field is RemovedObjectViews.Field or RemovedSegmentViews.Field or ParagraphAnnotationViews.LostWordChoices or
            ParagraphAnnotationViews.RemovedTextTags or ParagraphAnnotationViews.RemovedChartCells or
            ParagraphAnnotationViews.ChangedTextTags or ParagraphAnnotationViews.ChangedChartCells ||
        effect.Field == ExpectedEffect.WarningField && effect.After.TryGetValue("warning", out var warning) &&
        (warning.StartsWith(DryRunWarningMarkers.RemovedSegmentWork, StringComparison.Ordinal) ||
            warning.StartsWith(DryRunWarningMarkers.RemovedWordWork, StringComparison.Ordinal) ||
            warning.StartsWith(DryRunWarningMarkers.TextDeletion, StringComparison.Ordinal));

    /// <summary>Sets aside each rule's notation effect explained solely by natural-class or feature renames in <paramref name="operations"/>.</summary>
    public static ExpectedEffect[] WithoutRenameNotation(IReadOnlyList<OperationEnvelope> operations,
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

    /// <summary>Validates that judgment operations form complete Research Notebook records and returns their expected effect slots.</summary>
    public static bool ValidateJudgmentRecords(IReadOnlyList<OperationEnvelope> operations,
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

    public static bool SetsHermitCrab(OperationEnvelope operation) =>
        operation.Kind == MoMorphDataActiveParserOperationKinds.Set &&
        operation.After is { ValueKind: JsonValueKind.Object } after &&
        after.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() == ActiveParserParameters.HermitCrab;

    public static bool SetsActiveParserToHc(ExpectedEffect effect) =>
        effect.After.TryGetValue("value", out var value) && value == ActiveParserParameters.HermitCrab;

    public static bool IsWritingSystemAdd(OperationEnvelope operation) =>
        operation.Kind == LangProjectVernacularWritingSystemOperationKinds.AddVernacular;

    public static bool HasMotifGenreEffect(ExpectedEffect effect) =>
        effect.After.TryGetValue("genre", out var genre) && genre == MotifGenre.Name;

    public static bool LandsAfterTheFirst(ExpectedEffect effect) =>
        effect.After.Count > 0 && effect.After.Values.All(value =>
            value.StartsWith("current@", StringComparison.Ordinal) &&
            int.TryParse(value.AsSpan("current@".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var position) &&
            position > 0);

    public static bool IsMotifGenreTextOp(OperationEnvelope operation, out string field)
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

    public static bool TryParseMsaRef(OperationEnvelope operation, out CanonicalId msaId)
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

    public static bool IsValidInflClassDescription(OperationEnvelope operation, out string effectField)
    {
        effectField = "";
        if (operation.Kind != TextRichStringOperationKinds.Set || operation.After is not { } after)
            return false;
        try
        {
            var payload = TextRichStringPayload.Parse(after);
            if (payload.Field != "MoInflClass.Description") return false;
            effectField = TextRichStringOperationKinds.EffectField(payload.Field, payload.Ws);
            return true;
        }
        catch (ContractParseException)
        {
            return false;
        }
    }

    public static bool IsKnownProseField(OperationEnvelope operation) => TryGetKnownProseField(operation, out _);

    private static bool TryGetKnownProseField(OperationEnvelope operation, out string effectField)
    {
        effectField = "";
        if (operation.After is not { } after) return false;
        try
        {
            if (operation.Kind == TextParagraphsOperationKinds.Set)
            {
                var payload = TextParagraphsPayload.Parse(after);
                var known = TextParagraphFields.Names.Contains(payload.Field) ||
                    payload.Field.StartsWith(TextParagraphFields.CustomPrefix, StringComparison.Ordinal);
                if (!known) return false;
                effectField = TextParagraphsOperationKinds.FieldPrefix + payload.Field;
                return true;
            }
            if (operation.Kind == TextRichStringOperationKinds.Set)
            {
                var payload = TextRichStringPayload.Parse(after);
                if (!TextRichStringFields.Names.Contains(payload.Field)) return false;
                effectField = TextRichStringOperationKinds.EffectField(payload.Field, payload.Ws);
                return true;
            }
            return false;
        }
        catch (ContractParseException)
        {
            return false;
        }
    }

    internal static bool IsLexicalScreenClassKind(string kind)
    {
        var (classKey, _) = Split(kind);
        return LexicalScreenClasses.Contains(classKey);
    }

    internal static bool IsGrammarScreenClassKind(string kind)
    {
        var (classKey, _) = Split(kind);
        return GrammarScreenClasses.Contains(classKey);
    }

    internal static bool MayResolveInertDuringWalk(string kind)
    {
        if (kind == "grammar/phPhonData/createContexts") return true;
        var (classKey, _) = Split(kind);
        return WalkTimeInertClasses.Contains(classKey);
    }

    private static bool IsSafeEntryCreateSense(LcmCache beforeCache, CanonicalId entryId)
    {
        var repository = beforeCache.ServiceLocator.ObjectRepository;
        if (!repository.TryGetObject(entryId.ToGuid(), out var obj) || obj is not ILexEntry entry)
            return false;
        // Senseless entries with EntryRefsOS toggle variant inheritance when their first sense is added.
        return entry.SensesOS.Count > 0 || entry.EntryRefsOS.Count == 0;
    }

    private static bool IsSafeNewSenseMsa(LcmCache beforeCache, OperationEnvelope operation, CreatedSenseMap createdSenses)
    {
        if (operation.Target is not { } target || !createdSenses.Contains(target) || !TryParseMsaRef(operation, out var msaId))
            return false;
        var owningEntry = createdSenses.ResolveOwningEntry(beforeCache, target);
        if (owningEntry is null) return false;
        var repository = beforeCache.ServiceLocator.ObjectRepository;
        if (!repository.TryGetObject(msaId.ToGuid(), out var msaObj) || msaObj is not IMoMorphSynAnalysis msa)
            return false;
        if (msa.OwnerOfClass<ILexEntry>() is not { } msaOwner || msaOwner.Guid != owningEntry.Guid)
            return false;
        // Under HC MergeMSAs, adding a first sense beside an equal sibling shifts RepresentativeMSA.
        return !AffixMaxApps.MergesAnalyses(beforeCache)
            || owningEntry.SenseWithMsa(msa) is not null
            || !owningEntry.MorphoSyntaxAnalysesOC.Any(other =>
                other.Guid != msa.Guid && other.ClassID == msa.ClassID && (other.EqualsMsa(msa) || msa.EqualsMsa(other)));
    }

    private static HashSet<string> RenamedTargets(IReadOnlyList<OperationEnvelope> operations, params string[] kinds) =>
        operations.Where(operation => operation.Target is not null && kinds.Contains(operation.Kind))
            .Select(operation => OperationSlotRegistry.ByGuid(operation.Target!.Value).Value)
            .ToHashSet(StringComparer.Ordinal);

    private static void MaskLabels(ref string oldText, ref string newText, ExpectedEffect[] effects, string target,
        string field, string open, string close)
    {
        var labels = effects
            .Where(effect => effect.Field == field && OperationSlotRegistry.ByGuid(effect.CanonicalId).Value == target)
            .SelectMany(effect => effect.Before.Values.Concat(effect.After.Values))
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

    private static (string Key, string Verb) Split(string kind)
    {
        var parts = kind.Split('/');
        return parts.Length >= 3 ? (parts[0] + "/" + parts[1], string.Join('/', parts[2..])) : (kind, "");
    }

    private static string Field(string verb)
    {
        foreach (var prefix in VerbPrefixes)
            if (verb.StartsWith(prefix, StringComparison.Ordinal) && verb.Length > prefix.Length && char.IsUpper(verb[prefix.Length]))
                return char.ToLowerInvariant(verb[prefix.Length]) + verb[(prefix.Length + 1)..];
        return verb;
    }
}
