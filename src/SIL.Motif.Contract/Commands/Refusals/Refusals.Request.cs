using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCodes
{
    public const string RequestInvalid = "request.invalid";
    public const string RequestNoRequest = "request.no-request";
    public const string RequestNotFound = "request.not-found";
    public const string RequestNotOpen = "request.not-open";
    public const string RequestProposalOpen = "request.proposal-open";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsRequest() =>
    [
        Spec(RefusalCodes.RequestInvalid, FailureReason.InvalidArgument),
        Spec(RefusalCodes.RequestNoRequest, FailureReason.Refused),
        Spec(RefusalCodes.RequestNotFound, FailureReason.NotFound,
            Command("list requests", Caller("project"))),
        Spec(RefusalCodes.RequestNotOpen, FailureReason.Refused,
            Command("list requests", Caller("project"))),
        Spec(RefusalCodes.RequestProposalOpen, FailureReason.Refused),
    ];
}
