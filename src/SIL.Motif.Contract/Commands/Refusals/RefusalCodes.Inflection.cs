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
    /// <summary>A stem name is owned by a category the entry's stem analysis neither belongs to nor sits under.</summary>
    public const string InflectionStemNameWrongCategory = "inflection.stem-name-wrong-category";
    /// <summary>A stem name was given for an affix form, which cannot carry one.</summary>
    public const string InflectionStemNameOnAffix = "inflection.stem-name-on-affix";
}
