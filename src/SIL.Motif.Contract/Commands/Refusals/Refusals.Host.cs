using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Contract.Commands;

/// <summary>
/// Refusal codes minted by the MCP server and the CLI front end rather than by a command: argument and tool
/// failures, and the CLI's own cancellation and unexpected-error codes. The values are
/// wire strings, so a rename is a breaking change.
/// </summary>
public static class HostRefusalCodes
{
    /// <summary>Motif's saved copy of the project is missing from disk.</summary>
    public const string BaselineUnavailable = "baseline.unavailable";

    /// <summary>The CLI was cancelled before its command finished.</summary>
    public const string CliCancelled = "cli.cancelled";
    /// <summary>The CLI process ran out of memory outside any command that anticipated it.</summary>
    public const string CliOutOfMemory = "cli.out-of-memory";
    /// <summary>The folder Motif keeps a lock file in cannot be written, so nothing that needs the lock can run.</summary>
    public const string CliLockFolderUnwritable = "cli.lock-folder-unwritable";
    /// <summary>A Motif store stayed locked by another process past the busy timeout; repeat the call.</summary>
    public const string CliStoreBusy = "cli.store-busy";
    /// <summary>The CLI hit an error no command anticipated.</summary>
    public const string CliUnexpected = "cli.unexpected";
    /// <summary>A <c>--pick</c> path names a field the command's JSON does not have, or <c>--pick</c> was given without <c>--json</c>.</summary>
    public const string CliPickPath = "cli.pick-path";
    /// <summary>A CLI verb was given a flag its usage line does not declare, so it was not run.</summary>
    public const string CliUnknownFlag = "cli.unknown-flag";
    /// <summary><c>motif mcp install</c> named a client it does not set up, or none.</summary>
    public const string CliMcpClientUnknown = "cli.mcp-client-unknown";
    /// <summary><c>motif mcp install</c> found the client's configuration file unreadable as plain JSON, so it wrote nothing.</summary>
    public const string CliMcpConfigUnreadable = "cli.mcp-config-unreadable";
    /// <summary><c>motif mcp install</c> needs the client's command-line tool and it is not on PATH.</summary>
    public const string CliMcpClientUnavailable = "cli.mcp-client-unavailable";
    /// <summary>A client's own command failed while <c>motif mcp install</c> registered Motif with it.</summary>
    public const string CliMcpInstallFailed = "cli.mcp-install-failed";

    /// <summary>An MCP tool was asked for a guide topic that does not exist.</summary>
    public const string GuideUnknownTopic = "guide.unknown-topic";

    /// <summary>The command named a project Motif does not know.</summary>
    public const string ProjectUnknown = "project.unknown";

    /// <summary>An MCP tool call was cancelled.</summary>
    public const string ToolCancelled = "tool.cancelled";
    /// <summary>An MCP tool went over the memory budget; a smaller request is the cure.</summary>
    public const string ToolOutOfMemory = "tool.out-of-memory";
    /// <summary>An MCP tool failed unexpectedly.</summary>
    public const string ToolFailed = "tool.failed";
    /// <summary>An MCP tool argument has the wrong type or value.</summary>
    public const string ToolInvalidArgument = "tool.invalid-argument";
    /// <summary>A required MCP tool argument is absent.</summary>
    public const string ToolMissingArgument = "tool.missing-argument";
    /// <summary>An MCP tool named a Difference that does not exist.</summary>
    public const string ToolNotFound = "tool.not-found";
    /// <summary>An MCP call named a tool that does not exist.</summary>
    public const string ToolUnknown = "tool.unknown";
    /// <summary>An MCP tool was given an argument it does not have.</summary>
    public const string ToolUnknownArgument = "tool.unknown-argument";
}

public static partial class RefusalCatalog
{
    private static IEnumerable<RefusalSpec> SpecsHost() =>
    [
        Spec(HostRefusalCodes.BaselineUnavailable, FailureReason.StoreInconsistent,
            Command("baseline capture", Caller("project"))),
        Spec(HostRefusalCodes.CliCancelled, FailureReason.Cancelled),
        Spec(HostRefusalCodes.CliOutOfMemory, FailureReason.Refused),
        Spec(HostRefusalCodes.CliLockFolderUnwritable, FailureReason.Refused),
        Spec(HostRefusalCodes.CliStoreBusy, FailureReason.Busy,
            NextStep.Repeat()),
        Spec(HostRefusalCodes.CliUnexpected, FailureReason.InternalError),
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
