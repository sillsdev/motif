using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>An inflection-authoring intent names a category the project does not contain.</summary>
    public const string InflectionUnknownCategory = "inflection.unknown-category";
    /// <summary>An inflection-authoring intent names a stem name the project does not contain.</summary>
    public const string InflectionUnknownStemName = "inflection.unknown-stem-name";
    /// <summary>An inflection-authoring intent names a closed feature the project does not contain.</summary>
    public const string InflectionUnknownFeature = "inflection.unknown-feature";
    /// <summary>An inflection-authoring intent names a feature value the named feature does not have.</summary>
    public const string InflectionUnknownFeatureValue = "inflection.unknown-feature-value";
    /// <summary>The slot named by copyAssignmentsFrom belongs to a category unrelated to the new slot's category.</summary>
    public const string InflectionSlotCopySourceWrongCategory = "inflection.slot-copy-source-wrong-category";
    /// <summary>A stem name is owned by a category the entry's stem analysis neither belongs to nor sits under.</summary>
    public const string InflectionStemNameWrongCategory = "inflection.stem-name-wrong-category";
    /// <summary>A stem name was given for an affix form, which cannot carry one.</summary>
    public const string InflectionStemNameOnAffix = "inflection.stem-name-on-affix";
    /// <summary>A stem-name paradigm names an allomorph the project does not contain, or one that is not a stem allomorph.</summary>
    public const string InflectionUnknownAllomorph = "inflection.unknown-allomorph";
    /// <summary>A stem-name paradigm names an affix analysis the project does not contain, or one that is not inflectional.</summary>
    public const string InflectionUnknownAffixMsa = "inflection.unknown-affix-msa";
    /// <summary>An inflectional affix analysis already requires a different value of a feature than the paradigm sets.</summary>
    public const string InflectionFeatureConflict = "inflection.feature-conflict";
    /// <summary>A stem allomorph already carries a different stem name than the paradigm sets.</summary>
    public const string InflectionStemNameConflict = "inflection.stem-name-conflict";
    /// <summary>A listed affix gives the word no feature value any region of the stem name accepts.</summary>
    public const string InflectionAffixOutsideStemName = "inflection.affix-outside-stem-name";
    /// <summary>A stem-name paradigm names the same stem allomorph more than once.</summary>
    public const string InflectionRepeatedAllomorph = "inflection.repeated-allomorph";
    /// <summary>A stem-name paradigm gives one affix the same feature more than once.</summary>
    public const string InflectionRepeatedFeature = "inflection.repeated-feature";
    /// <summary>A listed affix requires a value of a feature that every stem analysis of the allomorphs holds with another value.</summary>
    public const string InflectionAffixConflictsWithStem = "inflection.affix-conflicts-with-stem";
    /// <summary>A stem-name paradigm names an allomorph that belongs to no lexical entry.</summary>
    public const string InflectionAllomorphWithoutEntry = "inflection.allomorph-without-entry";
    /// <summary>A stem-name paradigm reuses a stem name for an entry that has no stem analysis with a part of speech.</summary>
    public const string InflectionEntryWithoutStemCategory = "inflection.entry-without-stem-category";
    /// <summary>A stem name cannot be deleted while a stem allomorph, a derivational affix or another stem name still uses it.</summary>
    public const string InflectionStemNameInUse = "inflection.stem-name-in-use";
    /// <summary>A stem name no longer carries the name the intent expected, so it changed since the intent was written.</summary>
    public const string InflectionStemNameChanged = "inflection.stem-name-changed";
    /// <summary>A stem-name edit removes a region the stem name does not have, or leaves the stem name without a region.</summary>
    public const string InflectionStemNameRegionInvalid = "inflection.stem-name-region-invalid";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsInflection() =>
    [
        Spec(RefusalCodes.InflectionAffixOutsideStemName, FailureReason.Refused),
        Spec(RefusalCodes.InflectionAffixConflictsWithStem, FailureReason.Refused),
        Spec(RefusalCodes.InflectionAllomorphWithoutEntry, FailureReason.Refused),
        Spec(RefusalCodes.InflectionEntryWithoutStemCategory, FailureReason.Refused),
        Spec(RefusalCodes.InflectionFeatureConflict, FailureReason.Refused),
        Spec(RefusalCodes.InflectionRepeatedAllomorph, FailureReason.Refused),
        Spec(RefusalCodes.InflectionRepeatedFeature, FailureReason.Refused),
        Spec(RefusalCodes.InflectionSlotCopySourceWrongCategory, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameChanged, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameConflict, FailureReason.Refused),
        Spec(RefusalCodes.InflectionStemNameInUse, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameRegionInvalid, FailureReason.Refused, Command("query objects", Caller("project"))),
        Spec(RefusalCodes.InflectionStemNameOnAffix, FailureReason.Refused),
        Spec(RefusalCodes.InflectionStemNameWrongCategory, FailureReason.Refused, NextStep.Repeat()),
        Spec(RefusalCodes.InflectionUnknownAffixMsa, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownAllomorph, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownCategory, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownFeature, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownFeatureValue, FailureReason.Refused),
        Spec(RefusalCodes.InflectionUnknownStemName, FailureReason.Refused, NextStep.Repeat()),
    ];
}
