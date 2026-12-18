using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A named left, right or result category is not a part of speech in the project.</summary>
    public const string CompoundRuleInvalidCategory = "compound-rule.invalid-category";
    /// <summary>The same compound rule already exists in the project or earlier in the Draft.</summary>
    public const string CompoundRuleDuplicate = "compound-rule.duplicate";
    /// <summary>The project has no morphology data to own the compound rule.</summary>
    public const string CompoundRuleNoMorphologyData = "compound-rule.no-morphology-data";
    /// <summary>A member's exception feature is not in the project's Exception Features list.</summary>
    public const string CompoundRuleInvalidExceptionFeature = "compound-rule.invalid-exception-feature";
    /// <summary>The compound's inflection class is unknown or does not belong to the category the compound has.</summary>
    public const string CompoundRuleInvalidInflectionClass = "compound-rule.invalid-inflection-class";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsCompoundRule() =>
    [
        Spec(RefusalCodes.CompoundRuleInvalidCategory, FailureReason.Refused),
        Spec(RefusalCodes.CompoundRuleDuplicate, FailureReason.Refused),
        Spec(RefusalCodes.CompoundRuleNoMorphologyData, FailureReason.Refused),
        Spec(RefusalCodes.CompoundRuleInvalidExceptionFeature, FailureReason.Refused),
        Spec(RefusalCodes.CompoundRuleInvalidInflectionClass, FailureReason.Refused),
    ];
}
