using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>None of a Proposal's saved Differences can be read, so each is named and can be made again.</summary>
    public const string DifferenceUnreadable = "difference.unreadable";
    /// <summary>The word for a Difference word read is empty.</summary>
    public const string DifferenceInvalidWord = "difference.invalid-word";
    /// <summary>The Trial has no before-side Assessment to compare with.</summary>
    public const string DifferenceNoBefore = "difference.no-before";
    /// <summary>The Proposal has no completed Trial, or none with the requested job id.</summary>
    public const string DifferenceNoTrial = "difference.no-trial";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsDifference() =>
    [
        Spec(RefusalCodes.DifferenceInvalidWord, FailureReason.InvalidArgument),
        Spec(RefusalCodes.DifferenceNoBefore, FailureReason.Refused),
        Spec(RefusalCodes.DifferenceNoTrial, FailureReason.NotFound),
        Spec(RefusalCodes.DifferenceUnreadable, FailureReason.StoreInconsistent),
    ];
}
