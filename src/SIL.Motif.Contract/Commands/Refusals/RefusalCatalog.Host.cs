using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsHost() =>
    [
        Spec(HostRefusalCodes.BaselineUnavailable, FailureReason.StoreInconsistent,
            Command("baseline capture", Caller("project"))),
        Spec(HostRefusalCodes.CliCancelled, FailureReason.Cancelled),
        Spec(HostRefusalCodes.CliOutOfMemory, FailureReason.Refused),
        Spec(HostRefusalCodes.CliStoreBusy, FailureReason.Busy,
            NextStep.Repeat()),
        Spec(HostRefusalCodes.CliUnexpected, FailureReason.StoreInconsistent),
        Spec(HostRefusalCodes.CliPickPath, FailureReason.InvalidArgument),
        Spec(HostRefusalCodes.CliUnknownFlag, FailureReason.InvalidArgument),
        Spec(HostRefusalCodes.CliMcpClientUnknown, FailureReason.InvalidArgument),
        Spec(HostRefusalCodes.CliMcpConfigUnreadable, FailureReason.Refused),
        Spec(HostRefusalCodes.CliMcpClientUnavailable, FailureReason.Refused),
        Spec(HostRefusalCodes.CliMcpInstallFailed, FailureReason.Refused),
        Spec(HostRefusalCodes.GuideUnknownTopic, FailureReason.InvalidArgument),
        Spec(HostRefusalCodes.ProjectUnknown, FailureReason.InvalidArgument),
        Spec(HostRefusalCodes.ToolCancelled, FailureReason.Cancelled),
        Spec(HostRefusalCodes.ToolOutOfMemory, FailureReason.Refused),
        Spec(HostRefusalCodes.ToolFailed, FailureReason.Busy,
            NextStep.Repeat()),
        Spec(HostRefusalCodes.ToolInvalidArgument, FailureReason.InvalidArgument),
        Spec(HostRefusalCodes.ToolMissingArgument, FailureReason.InvalidArgument,
            NextStep.Repeat()),
        Spec(HostRefusalCodes.ToolNotFound, FailureReason.NotFound),
        Spec(HostRefusalCodes.ToolUnknown, FailureReason.InvalidArgument),
        Spec(HostRefusalCodes.ToolUnknownArgument, FailureReason.InvalidArgument,
            NextStep.Repeat()),
    ];
}
