using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    /// <summary>A group request names no ending, start or pattern, or an invalid one.</summary>
    public const string GroupRequestInvalid = "group.request-invalid";
    /// <summary>The Baseline or Proposal Trial a group read was asked to use is not available.</summary>
    public const string GroupAsOfUnavailable = "group.as-of-unavailable";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsGroup() =>
    [
        Spec(RefusalCodes.GroupRequestInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.GroupAsOfUnavailable, FailureReason.Refused),
    ];
}
