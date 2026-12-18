using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string ReviewAssessmentNotFound = "review.assessment-not-found";
    public const string ReviewNumbersUnavailable = "review.numbers-unavailable";
    public const string ReviewWrongAssessmentKind = "review.wrong-assessment-kind";
    /// <summary>The report summary remains available but its requested detail is not retained.</summary>
    public const string ReviewDetailUnavailable = "review.detail-unavailable";
    /// <summary>A review mark lacks an entry, a content digest or an evidence digest.</summary>
    public const string ReviewInvalidMark = "review.invalid-mark";
    /// <summary>A Proposal's changes could not be read as a list.</summary>
    public const string ReviewUnreadable = "review.unreadable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsReview() =>
    [
        Spec(RefusalCodes.ReviewAssessmentNotFound, FailureReason.NotFound),
        Spec(RefusalCodes.ReviewNumbersUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.ReviewWrongAssessmentKind, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ReviewDetailUnavailable, FailureReason.Refused),
        Spec(RefusalCodes.ReviewInvalidMark, FailureReason.InvalidArgument),
        Spec(RefusalCodes.ReviewUnreadable, FailureReason.StoreInconsistent),
    ];
}
