using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Contract.Responses;

/// <summary>A page of project objects read from a saved Baseline.</summary>
/// <param name="Kind">The kind of objects in the page; null for the counts of every kind.</param>
/// <param name="Total">The number of objects matching the filters.</param>
/// <param name="Limit">The maximum number of objects requested for this page.</param>
/// <param name="Items">The typed objects in this page.</param>
public sealed record GrammarReadResponse(
    GrammarReadKind? Kind,
    int Total,
    int Limit,
    IReadOnlyList<GrammarReadItem> Items)
{
    /// <summary>The Baseline whose saved model supplied these objects.</summary>
    public BaselineToken? Baseline { get; init; }

    /// <summary>When FieldWorks last saved the project state captured by this Baseline.</summary>
    public DateTimeOffset? SourceLastWriteUtc { get; init; }

    /// <summary>When the live project file was last written while this response was made.</summary>
    public DateTimeOffset? ProjectLastWriteUtc { get; init; }

    /// <summary>Whether the live project file has a later save time than this Baseline.</summary>
    public bool IsStale { get; init; }

    /// <summary>What was read: <c>baseline</c>, or <c>after Proposal &lt;id&gt;</c>.</summary>
    public string? At { get; init; }

    /// <summary>For a read at a Proposal: what the copy is, so it is not mistaken for the current Baseline.</summary>
    public string? AtLabel { get; init; }

    /// <summary>
    /// For a bare exact form that also matched marked affix headwords: which ones, and how to match only one kind.
    /// </summary>
    public string? ExactNote { get; init; }

    /// <summary>For a read with no kind: the number of objects of each kind, keyed by kind name.</summary>
    public IReadOnlyDictionary<string, int>? Counts { get; init; }

    /// <summary>The number of objects returned on this page.</summary>
    public int Returned => Items.Count;

    /// <summary>The cursor that starts the next page, or <see langword="null"/> when this page ends the matches.</summary>
    public string? NextCursor { get; init; }
}

/// <summary>One typed object returned by a grammar read.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(GrammarPhonemeRead), "phoneme")]
[JsonDerivedType(typeof(GrammarNaturalClassRead), "natural_class")]
[JsonDerivedType(typeof(GrammarEnvironmentRead), "environment")]
[JsonDerivedType(typeof(GrammarPartOfSpeechRead), "part_of_speech")]
[JsonDerivedType(typeof(GrammarInflectionFeatureRead), "inflection_feature")]
[JsonDerivedType(typeof(GrammarLexicalEntryRead), "lexical_entry")]
[JsonDerivedType(typeof(GrammarPhonologicalRuleRead), "phonological_rule")]
[JsonDerivedType(typeof(GrammarAffixTemplateRead), "affix_template")]
[JsonDerivedType(typeof(GrammarInflectionClassRead), "inflection_class")]
[JsonDerivedType(typeof(GrammarPhonologicalFeatureRead), "phonological_feature")]
[JsonDerivedType(typeof(GrammarStratumRead), "stratum")]
[JsonDerivedType(typeof(GrammarMorphTypeRead), "morph_type")]
public abstract record GrammarReadItem(string Id);

/// <summary>A phoneme and the writing-system representations authored for it.</summary>
/// <param name="Id">The phoneme's canonical id.</param>
/// <param name="Name">The phoneme's name in the best available analysis writing system.</param>
/// <param name="Representations">The stored codes with their writing-system tags.</param>
public sealed record GrammarPhonemeRead(
    string Id,
    string? Name,
    IReadOnlyList<GrammarRepresentationRead> Representations) : GrammarReadItem(Id);

/// <summary>A phoneme's written representation in one writing system.</summary>
/// <param name="Text">The exact stored representation.</param>
/// <param name="WritingSystem">The writing-system tag for the representation.</param>
public sealed record GrammarRepresentationRead(string? Text, string? WritingSystem);

/// <summary>A natural class and its segment members or feature specifications.</summary>
/// <param name="Id">The natural class's canonical id.</param>
/// <param name="Name">The class's name.</param>
/// <param name="Abbreviation">The class's abbreviation, when present.</param>
/// <param name="ClassKind">The LibLCM natural-class kind.</param>
/// <param name="Members">The phonemes in a segment natural class.</param>
/// <param name="Features">The feature specifications in a feature natural class.</param>
/// <param name="MemberCount">The number of phonemes in a segment natural class; null for a feature class.</param>
/// <param name="Token">What to type in a <c>phon</c> pattern to name the class: its abbreviation, in brackets when that has spaces or pattern characters; null when it has no abbreviation.</param>
public sealed record GrammarNaturalClassRead(
    string Id,
    string? Name,
    string? Abbreviation,
    string ClassKind,
    IReadOnlyList<GrammarNaturalClassMemberRead> Members,
    IReadOnlyList<GrammarFeatureSpecificationRead> Features,
    int? MemberCount = null,
    string? Token = null) : GrammarReadItem(Id);

/// <summary>A phoneme in a segment natural class.</summary>
/// <param name="Id">The phoneme's canonical id.</param>
/// <param name="Name">The phoneme's name.</param>
/// <param name="Symbol">The first non-empty representation of the phoneme's codes, as written in the project.</param>
public sealed record GrammarNaturalClassMemberRead(string Id, string? Name, string? Symbol);

/// <summary>A linked project object identified by its canonical id and display name.</summary>
/// <param name="Id">The linked object's canonical id.</param>
/// <param name="Name">The linked object's name.</param>
public sealed record GrammarNamedObjectRead(string Id, string? Name);

/// <summary>A feature specification and its optional symbolic value.</summary>
/// <param name="Feature">The feature definition.</param>
/// <param name="Value">The symbolic value, when the specification selects one.</param>
public sealed record GrammarFeatureSpecificationRead(
    GrammarNamedObjectRead Feature,
    GrammarNamedObjectRead? Value);

/// <summary>A phonological environment and the notation FieldWorks stores for it.</summary>
/// <param name="Id">The environment's canonical id.</param>
/// <param name="Name">The environment's name.</param>
/// <param name="Notation">The stored environment notation.</param>
public sealed record GrammarEnvironmentRead(string Id, string? Name, string? Notation) : GrammarReadItem(Id);

/// <summary>A part of speech and the category that contains it.</summary>
/// <param name="Id">The part of speech's canonical id.</param>
/// <param name="Name">The category's name.</param>
/// <param name="Abbreviation">The category's abbreviation, when present.</param>
/// <param name="Parent">The parent category, or <see langword="null"/> for a top-level category.</param>
public sealed record GrammarPartOfSpeechRead(
    string Id,
    string? Name,
    string? Abbreviation,
    GrammarNamedObjectRead? Parent) : GrammarReadItem(Id)
{
    /// <summary>The category's default inflection class (FieldWorks DefaultInflectionClassRA), when present.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GrammarNamedObjectRead? DefaultInflectionClass { get; init; }
}

/// <summary>An inflection feature and its closed values when it declares them.</summary>
/// <param name="Id">The feature's canonical id.</param>
/// <param name="Name">The feature's name.</param>
/// <param name="Abbreviation">The feature's abbreviation, when present.</param>
/// <param name="FeatureKind">The LibLCM feature kind.</param>
/// <param name="Values">The feature's declared symbolic values.</param>
public sealed record GrammarInflectionFeatureRead(
    string Id,
    string? Name,
    string? Abbreviation,
    string FeatureKind,
    IReadOnlyList<GrammarNamedObjectRead> Values) : GrammarReadItem(Id);

/// <summary>A phonological feature and its closed values when it declares them.</summary>
/// <param name="Id">The feature's canonical id.</param>
/// <param name="Name">The feature's name.</param>
/// <param name="Abbreviation">The feature's abbreviation, when present.</param>
/// <param name="FeatureKind">The LibLCM feature kind.</param>
/// <param name="Values">The feature's declared symbolic values.</param>
public sealed record GrammarPhonologicalFeatureRead(
    string Id,
    string? Name,
    string? Abbreviation,
    string FeatureKind,
    IReadOnlyList<GrammarNamedObjectRead> Values) : GrammarReadItem(Id);

/// <summary>A morphological stratum.</summary>
/// <param name="Id">The stratum's canonical id.</param>
/// <param name="Name">The stratum's name.</param>
/// <param name="Abbreviation">The stratum's abbreviation, when present.</param>
public sealed record GrammarStratumRead(string Id, string? Name, string? Abbreviation) : GrammarReadItem(Id);

/// <summary>A morph type and the markers FieldWorks writes before and after a form of that type.</summary>
/// <param name="Id">The morph type's canonical id.</param>
/// <param name="Name">The morph type's name.</param>
/// <param name="Abbreviation">The morph type's abbreviation, when present.</param>
/// <param name="Prefix">The marker written before a form of this type, such as a hyphen for a suffix.</param>
/// <param name="Postfix">The marker written after a form of this type, such as a hyphen for a prefix.</param>
public sealed record GrammarMorphTypeRead(
    string Id,
    string? Name,
    string? Abbreviation,
    string? Prefix,
    string? Postfix) : GrammarReadItem(Id);

/// <summary>A lexical entry with its lexeme form, senses and alternate forms.</summary>
/// <param name="Id">The entry's canonical id.</param>
/// <param name="Headword">The stored headword.</param>
/// <param name="MorphType">The lexeme form's morph type, when present.</param>
/// <param name="MorphTypeId">The morph type's canonical id, when present.</param>
/// <param name="LexemeForm">The entry's lexeme form, when present.</param>
/// <param name="Senses">The entry's senses.</param>
/// <param name="AlternateForms">The entry's alternate forms.</param>
public sealed record GrammarLexicalEntryRead(
    string Id,
    string? Headword,
    string? MorphType,
    string? MorphTypeId,
    GrammarFormRead? LexemeForm,
    IReadOnlyList<GrammarSenseRead> Senses,
    IReadOnlyList<GrammarFormRead> AlternateForms) : GrammarReadItem(Id)
{
    /// <summary>
    /// Every morpho-syntactic analysis of the entry, whether or not a sense uses it; present only when one entry is
    /// read by id.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarGrammaticalInfoRead>? Msas { get; init; }
}

/// <summary>An inflectional affix template: its category, finality and slots in order from the stem outward.</summary>
/// <param name="Id">The template's canonical id.</param>
/// <param name="Name">The template's name.</param>
/// <param name="PartOfSpeech">The category that owns the template.</param>
/// <param name="Final">Whether a word may end after this template.</param>
/// <param name="PrefixSlots">The prefix slots, in template order.</param>
/// <param name="SuffixSlots">The suffix slots, in template order.</param>
public sealed record GrammarAffixTemplateRead(
    string Id,
    string? Name,
    GrammarNamedObjectRead? PartOfSpeech,
    bool Final,
    IReadOnlyList<GrammarAffixSlotRead> PrefixSlots,
    IReadOnlyList<GrammarAffixSlotRead> SuffixSlots) : GrammarReadItem(Id);

/// <summary>One slot of a template and the affix analyses that name it.</summary>
/// <param name="Id">The slot's canonical id.</param>
/// <param name="Name">The slot's name.</param>
/// <param name="Optional">Whether a word may leave the slot empty.</param>
/// <param name="Affixes">The inflectional affix analyses that fill the slot.</param>
public sealed record GrammarAffixSlotRead(
    string Id,
    string? Name,
    bool Optional,
    IReadOnlyList<GrammarSlotAffixRead> Affixes);

/// <summary>An inflectional affix analysis that fills a slot, with its entry.</summary>
/// <param name="EntryId">The entry's canonical id.</param>
/// <param name="Headword">The entry's headword.</param>
/// <param name="MorphType">The lexeme form's morph type.</param>
/// <param name="MsaId">The analysis's canonical id.</param>
/// <param name="PartOfSpeech">The analysis's part of speech, when present.</param>
public sealed record GrammarSlotAffixRead(
    string EntryId,
    string? Headword,
    string? MorphType,
    string MsaId,
    GrammarNamedObjectRead? PartOfSpeech);

/// <summary>A form and the authored environments that constrain it.</summary>
/// <param name="Id">The form's canonical id.</param>
/// <param name="Form">The stored form text.</param>
/// <param name="WritingSystem">The form's writing-system tag.</param>
/// <param name="FormKind">The LibLCM form kind.</param>
/// <param name="MorphType">The form's morph type, when present.</param>
/// <param name="MorphTypeId">The morph type's canonical id, when present.</param>
/// <param name="Environments">The environments the form references.</param>
/// <param name="InflectionClasses">The inflection classes an affix form is restricted to (FieldWorks InflectionClassesRC); empty means unrestricted, and a stem allomorph has none.</param>
/// <param name="StemName">The stem name a stem allomorph carries (FieldWorks StemNameRA), when present.</param>
public sealed record GrammarFormRead(
    string Id,
    string? Form,
    string? WritingSystem,
    string FormKind,
    string? MorphType,
    string? MorphTypeId,
    IReadOnlyList<GrammarEnvironmentReferenceRead> Environments,
    IReadOnlyList<GrammarNamedObjectRead> InflectionClasses,
    GrammarNamedObjectRead? StemName);

/// <summary>An environment referenced by a form.</summary>
/// <param name="Id">The environment's canonical id.</param>
/// <param name="Name">The environment's name.</param>
/// <param name="Notation">The stored environment notation.</param>
public sealed record GrammarEnvironmentReferenceRead(string Id, string? Name, string? Notation);

/// <summary>A sense with its gloss, definition and grammatical-information link.</summary>
/// <param name="Id">The sense's canonical id.</param>
/// <param name="Gloss">The gloss in the best analysis writing system.</param>
/// <param name="GlossWritingSystem">The gloss's writing-system tag.</param>
/// <param name="Definition">The definition in the best analysis writing system.</param>
/// <param name="DefinitionWritingSystem">The definition's writing-system tag.</param>
/// <param name="GrammaticalInfo">The linked grammatical information, when present.</param>
public sealed record GrammarSenseRead(
    string Id,
    string? Gloss,
    string? GlossWritingSystem,
    string? Definition,
    string? DefinitionWritingSystem,
    GrammarGrammaticalInfoRead? GrammaticalInfo);

/// <summary>Grammatical information linked to a lexical sense.</summary>
/// <param name="Id">The grammatical-information object's canonical id.</param>
/// <param name="Kind">The LibLCM grammatical-information kind.</param>
/// <param name="PartOfSpeech">The linked source or main part of speech, when present.</param>
/// <param name="ResultPartOfSpeech">The linked result part of speech, when present.</param>
public sealed record GrammarGrammaticalInfoRead(
    string Id,
    string Kind,
    GrammarNamedObjectRead? PartOfSpeech,
    GrammarNamedObjectRead? ResultPartOfSpeech)
{
    /// <summary>The inflection class a stem analysis belongs to or a derivational analysis takes (FromInflectionClassRA), when it names one.</summary>
    public GrammarNamedObjectRead? InflectionClass { get; init; }

    /// <summary>The result inflection class a derivational analysis produces (ToInflectionClassRA); absent when unset.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GrammarNamedObjectRead? ResultInflectionClass { get; init; }

    /// <summary>
    /// The exception features of a stem analysis (FieldWorks ProdRestrict), or the exception features an inflectional or
    /// derivational affix analysis requires of its stems (FromProdRestrict); absent when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarNamedObjectRead>? ExceptionFeatures { get; init; }

    /// <summary>The exception features a derivational affix analysis gives its derived stem (ToProdRestrict); absent when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarNamedObjectRead>? ResultExceptionFeatures { get; init; }

    /// <summary>
    /// The inflection features a stem or derivational-step analysis carries (MsFeatures), an inflectional affix analysis sets
    /// (InflFeats), or a derivational affix analysis requires (FromMsFeatures), each with its value; absent when there are none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarFeatureSpecificationRead>? InflectionFeatures { get; init; }

    /// <summary>The inflection features a derivational affix analysis gives its derived stem (ToMsFeatures); absent when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarFeatureSpecificationRead>? ResultInflectionFeatures { get; init; }

    /// <summary>The affix slots an inflectional affix analysis fills; absent when it fills none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarNamedObjectRead>? Slots { get; init; }
}

/// <summary>A phonological rule and the authoring intent its edit guard copies.</summary>
/// <param name="Id">The rule's canonical id.</param>
/// <param name="Name">The rule's name.</param>
/// <param name="Position">The rule's 1-based place in the project's application order.</param>
/// <param name="RuleKind">The LibLCM rule class.</param>
/// <param name="Disabled">Whether the rule is switched off.</param>
/// <param name="RightHandSideCount">The number of outcomes of a regular rule.</param>
/// <param name="Notation">The rule as <c>input → output / left _ right</c>, every right-hand side written, so it reads without decoding the intent.</param>
/// <param name="Intent">
/// The rule's intent as the edit verbs read it, or <see langword="null"/> when a context or applicability
/// reference has a shape the composer cannot express.
/// </param>
public sealed record GrammarPhonologicalRuleRead(
    string Id,
    string? Name,
    int Position,
    string RuleKind,
    bool Disabled,
    int? RightHandSideCount,
    JsonNode? Intent,
    string? Notation = null) : GrammarReadItem(Id);

/// <summary>An inflection class with its place in the class tree, its stems and the affix forms restricted to it.</summary>
/// <param name="Id">The class's canonical id.</param>
/// <param name="Name">The class's name.</param>
/// <param name="Abbreviation">The class's abbreviation, when present.</param>
/// <param name="Category">The part of speech that owns the class tree.</param>
/// <param name="Parent">The class this one is a subclass of, or <see langword="null"/> for a top-level class.</param>
/// <param name="Subclasses">The class's direct subclasses.</param>
/// <param name="StemCount">The stem analyses that name the class (and its subclasses, for a recursive read).</param>
/// <param name="RestrictedAffixFormCount">The affix forms restricted to the class (and its subclasses, for a recursive read).</param>
public sealed record GrammarInflectionClassRead(
    string Id,
    string? Name,
    string? Abbreviation,
    GrammarNamedObjectRead? Category,
    GrammarNamedObjectRead? Parent,
    IReadOnlyList<GrammarNamedObjectRead> Subclasses,
    int StemCount,
    int RestrictedAffixFormCount) : GrammarReadItem(Id)
{
    /// <summary>This page of stems; present only on a stems read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarClassStemRead>? Stems { get; init; }

    /// <summary>This page of affix forms restricted to the class; present only on a stems read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<GrammarClassAffixFormRead>? RestrictedAffixForms { get; init; }
}

/// <summary>A stem whose stem analysis names an inflection class.</summary>
/// <param name="EntryId">The entry's canonical id.</param>
/// <param name="Headword">The entry's headword.</param>
/// <param name="Gloss">The gloss of the sense that uses the analysis, else of the entry's first sense.</param>
/// <param name="DoNotUseForParsing">Whether the entry is kept out of parsing.</param>
/// <param name="Msa">The stem analysis, with the class it names, its exception features and inflection features.</param>
/// <param name="Allomorphs">The entry's lexeme form and alternate forms, as a lexical entry read gives them.</param>
public sealed record GrammarClassStemRead(
    string EntryId,
    string? Headword,
    string? Gloss,
    bool DoNotUseForParsing,
    GrammarGrammaticalInfoRead Msa,
    IReadOnlyList<GrammarFormRead> Allomorphs);

/// <summary>An affix form restricted to an inflection class, with the slots its entry's analyses fill.</summary>
/// <param name="EntryId">The entry's canonical id.</param>
/// <param name="Headword">The entry's headword.</param>
/// <param name="Form">The restricted form, as a lexical entry read gives it.</param>
/// <param name="Slots">The slots the entry's inflectional analyses fill.</param>
public sealed record GrammarClassAffixFormRead(
    string EntryId,
    string? Headword,
    GrammarFormRead Form,
    IReadOnlyList<GrammarNamedObjectRead> Slots);
