using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The hypothesis record is larger than a reply may be; it goes to a file with <c>--out</c>.</summary>
    public const string HypothesisReportOverBudget = "hypothesis.report-over-budget";
    public const string HypothesisInvalid = "hypothesis.invalid";
    public const string HypothesisNotFound = "hypothesis.not-found";
    public const string HypothesisRule = "hypothesis.rule";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsHypothesis() =>
    [
        Spec(RefusalCodes.HypothesisInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.HypothesisReportOverBudget, FailureReason.Refused),
        Spec(RefusalCodes.HypothesisNotFound, FailureReason.NotFound,
            Command("list hypotheses", Caller("project"))),
        Spec(RefusalCodes.HypothesisRule, FailureReason.Refused),
    ];
}
