namespace SIL.Motif.Contract.Responses;

/// <summary>Stable codes for Motif findings projected from recorded parser evidence.</summary>
public static class GrammarFindingCodes
{
    /// <summary>An allomorph the parser could not segment while importing the grammar for Parse all words.</summary>
    public const string ParseAllomorphUnsegmentable = "parse.allomorph.unsegmentable";

    /// <summary>A required inflectional slot has no assigned inflectional affixes.</summary>
    public const string RequiredSlotEmpty = "grammar.required-slot-empty";

    /// <summary>A stored negated feature value, which FieldWorks' own parser loader cannot read.</summary>
    public const string NegatedFeatureValue = "grammar.negated-feature-value";

    /// <summary>A derivational affix with a From Inflection Class and no To Inflection Class, so derived stems keep the From class.</summary>
    public const string DerivedStemKeepsFromClass = "grammar.derived-stem-keeps-from-class";

    /// <summary>An affix template with no slot, which the parser cannot use.</summary>
    public const string TemplateHasNoSlots = "grammar.template-has-no-slots";

    /// <summary>A stem or affix form holding a character no phoneme spells, which FieldWorks's HermitCrab drops.</summary>
    public const string FormDroppedByHermitCrab = "grammar.form-dropped-by-hermitcrab";

    /// <summary>A phoneme spelling that other phonemes' spellings add up to, which the parser reads as the longest one.</summary>
    public const string PhonemeSpellingAmbiguous = "grammar.phoneme-spelling-ambiguous";

    /// <summary>A featured lowercase phoneme missing an explicit titlecase or uppercase representation.</summary>
    public const string PhonemeCaseAliasMissing = "grammar.phoneme-case-alias-missing";

    /// <summary>A natural class that holds a phoneme without a usable vernacular code, so the parser drops the whole class.</summary>
    public const string NaturalClassMemberWithoutCode = "grammar.natural-class-member-without-code";

    /// <summary>A phoneme that no form, wordform, rule, natural class or environment uses.</summary>
    public const string PhonemeNeverUsed = "grammar.phoneme-never-used";

    /// <summary>A form's environment the parser cannot read, which it drops, leaving the form unrestricted by it.</summary>
    public const string AllomorphEnvironmentIgnoredByParser = "grammar.allomorph-environment-ignored-by-parser";

    /// <summary>A form that already spells the material its environment asks of its neighbour, which may be a mistake.</summary>
    public const string AllomorphRepeatsEnvironmentMaterial = "grammar.allomorph-repeats-environment-material";

    /// <summary>An earlier restricted solid full-copy form competing with a later unrestricted hyphenated copy.</summary>
    public const string RestrictedSolidBlocksHyphen = "grammar.restricted-solid-blocks-hyphen";

    /// <summary>A Noun, Verb or Adjective stem whose form is one letter or whose gloss marks it as a stub, letter or function word.</summary>
    public const string StemTypedAsContentWord = "lexicon.stem-typed-as-content-word";

    /// <summary>Two or more entries with the same lexeme form and the same first gloss.</summary>
    public const string DuplicateEntry = "lexicon.duplicate-entry";

    /// <summary>A prefix form written with its hyphen after it on the wrong side, or a suffix form with its hyphen before the wrong side.</summary>
    public const string AffixHyphenOnWrongSide = "lexicon.affix-hyphen-on-wrong-side";

    /// <summary>An approved analysis with a morph bundle that has no morph or no MSA (or no bundle at all), which no parse can match.</summary>
    public const string StoredAnalysisBundleIncomplete = "grammar.stored-analysis.bundle-incomplete";

    /// <summary>A feature-defined natural class that matches phonemes only because they have no value for a feature only some phonemes carry.</summary>
    public const string NaturalClassMatchesUnspecifiedPhonemes = "grammar.natural-class-matches-unspecified-phonemes";

    /// <summary>A compound rule whose non-head side no root entry can fill, which HermitCrab needs because it drops a non-head that is not a root.</summary>
    public const string CompoundNonHeadNoRoot = "grammar.compound-nonhead-no-root";

    /// <summary>
    /// An active regular rewrite rule with <c>simultaneous</c> direction whose multi-token focus sites may overlap,
    /// causing PanGloss's Affected Set screen to fall back to whole-corpus Trial parsing
    /// (<c>construct.overlapping-simultaneous-multi-token-focus</c>), pinned by
    /// <c>GrammarCheckWarnsOnlyForEnabledSimultaneousOverlappingMultiTokenRules</c>.
    /// </summary>
    public const string OverlappingSimultaneousMultiTokenFocus = "grammar.overlapping-simultaneous-multi-token-focus";
}
