using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A pattern's form, narrowing object or section is not usable: fewer than two forms, an object of the wrong class, a repeated form, a morph every form shares, or a pattern already retired.</summary>
    public const string GuidePatternInvalid = "guide-pattern.invalid";
    /// <summary>No ambiguity pattern has the id given.</summary>
    public const string GuidePatternNotFound = "guide-pattern.not-found";
    /// <summary>An agent may retire only patterns it staged itself, and never a person's.</summary>
    public const string GuidePatternNotYours = "guide-pattern.not-yours";
    /// <summary>A person approved the pattern, so only a person retires it: an agent is refused when it stages the retirement and when it applies one.</summary>
    public const string GuidePatternApprovedPersonOnly = "guide-pattern.approved-person-only";
    /// <summary>A reaffirmation needs a one-line reason of at most 200 characters.</summary>
    public const string GuidePatternReasonRequired = "guide-pattern.reason-required";
    /// <summary>No ambiguity pattern is stale in the scope given, so there is nothing to reaffirm.</summary>
    public const string GuidePatternNothingStale = "guide-pattern.nothing-stale";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGuidePattern() =>
    [
        Spec(RefusalCodes.GuidePatternInvalid, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GuidePatternNotFound, FailureReason.NotFound, Command("query guide", Caller("project"))),
        Spec(RefusalCodes.GuidePatternNotYours, FailureReason.Refused, Command("query guide", Caller("project"))),
        Spec(RefusalCodes.GuidePatternApprovedPersonOnly, FailureReason.Refused, Command("query guide", Caller("project"))),
        Spec(RefusalCodes.GuidePatternReasonRequired, FailureReason.InvalidArgument, NextStep.Repeat()),
        Spec(RefusalCodes.GuidePatternNothingStale, FailureReason.Refused, Command("query guide", Caller("project"))),
    ];
}
