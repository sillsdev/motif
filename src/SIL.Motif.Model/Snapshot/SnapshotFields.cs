namespace SIL.Motif.Model.Snapshot;

/// <summary>
/// Canonical field-name constants used as keys into <see cref="ObjectSnapshot.AlternativesFields"/>
/// and as the <c>field</c> value of an expected effect. These are exactly the "field" strings the
/// Change Set contract's "Expected effects" section shows (e.g. <c>"lexical/sense/gloss"</c>), so a
/// snapshot field and an effect's field always agree textually.
/// </summary>
/// <remarks>
/// Stage C populated exactly one: the <see cref="LexSenseGloss"/> field behind the in-scope
/// <c>lexical/lexSense/setGloss</c> operation. <c>partial</c> because the remaining
/// in-scope basic <c>set|clear</c> fields are added in a generated sibling file
/// (<c>SnapshotFields.Generated.g.cs</c>, emitted by <c>SIL.Motif.Generator</c>) rather than by
/// hand-editing this one; the snapshot/effect shapes below do not need to change to accommodate them.
/// </remarks>
public static partial class SnapshotFields
{
    /// <summary>A <c>LexSense</c>'s <c>Gloss</c> MultiUnicode field.</summary>
    public const string LexSenseGloss = "lexical/sense/gloss";

    /// <summary>The owning link to an affix allomorph's required grammatical feature structure.</summary>
    public const string MoAffixAllomorphMsEnvFeatures = "grammar/moAffixAllomorph/msEnvFeatures";
    public const string MoInflAffMsaInflFeats = "grammar/moInflAffMsa/inflFeats";

    /// <summary>
    /// A <c>MoStemMsa</c>'s <c>MsFeatures</c> owning/atomic <c>FsFeatStruc</c> field — hand-written
    /// like <see cref="LexSenseGloss"/> above, because <c>owning/atomic</c> beyond one already-built
    /// field still has no generator support (its creation validity is not derivable from the model
    /// file alone).
    /// </summary>
    public const string MoStemMsaMsFeatures = "grammar/moStemMsa/msFeatures";

    /// <summary>The owning link to a derivational affix's required input feature structure (FromMsFeatures).</summary>
    public const string MoDerivAffMsaFromMsFeatures = "grammar/moDerivAffMsa/fromMsFeatures";

    /// <summary>The owning link to a derivational affix's output feature structure (ToMsFeatures).</summary>
    public const string MoDerivAffMsaToMsFeatures = "grammar/moDerivAffMsa/toMsFeatures";

    /// <summary>
    /// An <c>FsFeatStruc</c>'s <c>FeatureSpecs</c> owning/col <c>FsFeatureSpecification</c> field --
    /// hand-written for the same reason as <see cref="MoStemMsaMsFeatures"/>: an owning/col creation
    /// validity decision is not derivable from the model file alone.
    /// </summary>
    public const string FsFeatStrucFeatureSpecs = "grammar/fsFeatStruc/featureSpecs";

    /// <summary>A <c>WfiAnalysis</c>'s evaluation references.</summary>
    public const string WfiAnalysisEvaluations = "analysis/wfiAnalysis/evaluations";

    /// <summary>The fact that decision evidence was recorded for a wordform or analysis; it changes no project data.</summary>
    public const string DecisionEvidenceRecorded = "analysis/decisionEvidence/recorded";
    public const string AnswerRecorded = "analysis/answer/recorded";

    /// <summary>A <c>WfiWordform</c>'s owned analyses.</summary>
    public const string WfiWordformAnalyses = "analysis/wfiWordform/analyses";

    /// <summary>A <c>WfiMorphBundle</c>'s authoritative <c>Morph</c> reference.</summary>
    public const string WfiMorphBundleMorph = "analysis/wfiMorphBundle/morph";

    /// <summary>A <c>WfiMorphBundle</c>'s <c>Msa</c> reference to the grammatical info it was analysed with.</summary>
    public const string WfiMorphBundleMsa = "analysis/wfiMorphBundle/msa";

    /// <summary>A <c>WfiMorphBundle</c>'s <c>Sense</c> reference to the lexical sense it glosses with.</summary>
    public const string WfiMorphBundleSense = "analysis/wfiMorphBundle/sense";

    /// <summary>A <c>WfiMorphBundle</c>'s copied multilingual <c>Form</c> text.</summary>
    public const string WfiMorphBundleForm = "analysis/wfiMorphBundle/form";

    /// <summary>The full live incoming-reference census bound to allomorph retargeting.</summary>
    public const string AllomorphRetargetCensus = "retirement/allomorph/referenceCensus";

    /// <summary>The complete owned object graph removed by redundant zero-affix retirement.</summary>
    public const string RetireRedundantZeroAffixGraph = "retirement/redundantZeroAffix/graph";

    /// <summary>The semantic context read by a retained-form retarget operation.</summary>
    public const string AllomorphRetargetContext = "retirement/allomorph/retargetContext";

    /// <summary>Whether one lexical entry exists in the lexicon; never the whole entry list.</summary>
    public const string LexDbEntries = "lexical/lexDb/entries";

    /// <summary>Whether one wordform exists in the project and the form it was authored with; never the whole inventory.</summary>
    public const string LangProjectWordforms = "analysis/langProject/wordforms";

    /// <summary>One wordform's spelling in each writing system; never the rest of the wordform.</summary>
    public const string WfiWordformForm = "analysis/wfiWordform/form";

    /// <summary>One Text's identity, name, paragraph, segment and occurrence bindings; never every Text.</summary>
    public const string LangProjectTexts = "texts/langProject/texts";

    /// <summary>The class (word-forming or punctuation) of the named characters in one writing system, as its LDML character sets and Unicode give it; never the rest of the writing system.</summary>
    public const string LangProjectWritingSystemCharacterClass = "writingSystems/langProject/characterClass";

    /// <summary>Whether one writing system is among the project's vernacular writing systems; never the rest of the list.</summary>
    public const string LangProjectWritingSystemVernacular = "writingSystems/langProject/vernacular";

    /// <summary>Whether one writing system is among the project's analysis writing systems; never the rest of the list.</summary>
    public const string LangProjectWritingSystemAnalysis = "writingSystems/langProject/analysis";

    /// <summary>Which vernacular writing system is first in the project's current vernacular list, the default the parser reads; never the rest of the list.</summary>
    public const string LangProjectWritingSystemDefaultVernacular = "writingSystems/langProject/defaultVernacular";

    /// <summary>The writing system tag <c>LanguageProject.HomographWs</c> uses to compute homograph numbers.</summary>
    public const string LangProjectHomographWs = "writingSystems/langProject/homographWs";

    /// <summary>One Segment's ordered Notes: each Note's identity and its text per writing system.</summary>
    public const string TextSegmentNotes = "texts/segment/notes";

    /// <summary>One Segment's occurrence assignments in <c>AnalysesRS</c>.</summary>
    public const string TextSegmentAnalyses = "texts/segment/analyses";

    /// <summary>The default vernacular writing system's LDML main and punctuation character sets, each sorted and NFC, which Hermit Crab (valid characters) and PanGloss (exemplar characters) read; only the Baseline digest projects it.</summary>
    public const string LangProjectWritingSystemDefaultVernacularCharacters = "writingSystems/langProject/defaultVernacularCharacters";

    /// <summary>The project's current vernacular and analysis writing system tags in list order, which the parser reads default-first; only the Baseline digest projects it.</summary>
    public const string LangProjectWritingSystemCurrentOrder = "writingSystems/langProject/currentOrder";

    /// <summary>The project's whole ParserParameters XML, the Hermit Crab settings every parse reads; only the Baseline digest projects it, so a change anywhere in it defeats before-parse reuse.</summary>
    public const string MoMorphDataParserParameters = "grammar/moMorphData/parserParameters";

    /// <summary>Whether the parser's built-in default compounding is switched off in ParserParameters; never the rest of that XML.</summary>
    public const string MoMorphDataNoDefaultCompounding = "grammar/moMorphData/noDefaultCompounding";

    /// <summary>How many times one affix rule may apply to a word, keyed by its affix MSA, as ParserParameters holds it under HC/AffixRules; never the rest of that XML.</summary>
    public const string MoMorphDataAffixMaxApps = "grammar/moMorphData/affixMaxApps";

    /// <summary>How many stems one word may hold, as ParserParameters holds it under HC/MaxRoots; never the rest of that XML.</summary>
    public const string MoMorphDataMaxRoots = "grammar/moMorphData/maxRoots";

    /// <summary>How many extra times a deletion rule may reapply, as ParserParameters holds it under HC/DelReapps; never the rest of that XML.</summary>
    public const string MoMorphDataDelReapps = "grammar/moMorphData/delReapps";

    /// <summary>The catalog source identifier (e.g. GOLD/UniMorph tag) on a PartOfSpeech, FsFeatDefn, FsFeatStrucType, or FsSymFeatVal.</summary>
    public const string CatalogSourceId = "grammar/catalogSourceId";

    /// <summary>How many times one compound rule may apply to a word, keyed by the rule, as ParserParameters holds it under CompoundRules; never the rest of that XML.</summary>
    public const string MoMorphDataCompoundRuleMaxApps = "grammar/moMorphData/compoundRuleMaxApps";

    /// <summary>Which parser engine FieldWorks runs for the project, XAmple or HC, as ParserParameters holds it; never the rest of that XML.</summary>
    public const string MoMorphDataActiveParser = "grammar/moMorphData/activeParser";

    /// <summary>Whether one compound rule lets its non-head carry inflection before compounding (FieldWorks LT-22721), keyed by the rule, as ParserParameters holds it under CompoundRules; never the rest of that XML.</summary>
    public const string MoMorphDataCompoundRuleInflectBeforeCompounding = "grammar/moMorphData/compoundRuleInflectBeforeCompounding";

    /// <summary>Whether one compound rule lets its non-head carry derivation before compounding (sillsdev/machine#676), keyed by the rule, as ParserParameters holds it under CompoundRules; never the rest of that XML.</summary>
    public const string MoMorphDataCompoundRuleDeriveBeforeCompounding = "grammar/moMorphData/compoundRuleDeriveBeforeCompounding";

    /// <summary>Whether the parser's phonological rules stay off the clitic stratum, as ParserParameters holds it; never the rest of that XML.</summary>
    public const string MoMorphDataNotOnClitics = "grammar/moMorphData/notOnClitics";

    /// <summary>The project's Description text per writing system; never the rest of the project.</summary>
    public const string LangProjectDescription = "project/langProject/description";

    /// <summary>The ordered sub-senses owned by a lexical sense.</summary>
    public const string LexSenseSubsenses = "lexical/lexSense/senses";

    /// <summary>The ordered example sentences owned by a lexical sense.</summary>
    public const string LexSenseExamples = "lexical/lexSense/examples";

    /// <summary>The ordered alternate forms owned by a lexical entry.</summary>
    public const string LexEntryAlternateForms = "lexical/lexEntry/alternateForms";

    /// <summary>The ordered etymologies owned by a lexical entry.</summary>
    public const string LexEntryEtymology = "lexical/lexEntry/etymology";

    /// <summary>The ordered pronunciations owned by a lexical entry.</summary>
    public const string LexEntryPronunciations = "lexical/lexEntry/pronunciations";

    /// <summary>The source languages referenced by an etymology.</summary>
    public const string LexEtymologyLanguage = "lexical/lexEtymology/language";

    /// <summary>The publications from which a pronunciation is excluded.</summary>
    public const string LexPronunciationDoNotPublishIn = "lexical/lexPronunciation/doNotPublishIn";

    /// <summary>The location referenced by a pronunciation.</summary>
    public const string LexPronunciationLocation = "lexical/lexPronunciation/location";

    /// <summary>The ad hoc prohibitions (morpheme and allomorph co-occurrence rules) owned by the project's morphology data; only creation is staged.</summary>
    public const string MoMorphDataAdhocCoProhibitions = "grammar/moMorphData/adhocCoProhibitions";

    /// <summary>The compound rules owned by the project's morphology data, in the order they apply; only creation is staged.</summary>
    public const string MoMorphDataCompoundRules = "grammar/moMorphData/compoundRules";

    /// <summary>The variant and complex-form references owned by a lexical entry; only creation of a variant or complex-form reference is staged.</summary>
    public const string LexEntryEntryRefs = "lexical/lexEntry/entryRefs";

    /// <summary>
    /// The Canonical Semantic Snapshot / expected-effect projection shape version, recorded on
    /// <see cref="SIL.Motif.Model.DryRun.BoundDryRunAnchor.ProjectionVersion"/>. Bump this
    /// only when the snapshot/effect shape changes in a way that could alter a digest for otherwise
    /// unchanged content.
    /// </summary>
    public const string ProjectionVersion = "10";
}
