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
}
