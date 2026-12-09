namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>The hypothesis record is larger than a reply may be; it goes to a file with <c>--out</c>.</summary>
    public const string HypothesisReportOverBudget = "hypothesis.report-over-budget";
    public const string HypothesisInvalid = "hypothesis.invalid";
    public const string HypothesisNotFound = "hypothesis.not-found";
    public const string HypothesisRule = "hypothesis.rule";
}
