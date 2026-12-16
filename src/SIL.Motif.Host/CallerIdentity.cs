using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host;

/// <summary>
/// Who is making the current call, so a Draft or Proposal records its creator and an MCP caller can be told apart from a
/// person at the CLI. The MCP server names the caller for each tool call; a call with none is a person or script at the CLI.
/// </summary>
public static class CallerIdentity
{
    /// <summary>The prefix of an MCP caller's identity.</summary>
    public const string McpPrefix = "mcp:";

    /// <summary>The prefix of a CLI user's identity.</summary>
    public const string CliPrefix = "cli:";

    /// <summary>The prefix of an autonomous CLI agent's identity, kept apart from the person's <see cref="CliPrefix"/> one.</summary>
    public const string CliAgentPrefix = "cli-agent:";

    private static readonly AsyncLocal<string?> Named = new();

    /// <summary>Makes <paramref name="identity"/> the caller of this flow until the result is disposed.</summary>
    public static IDisposable Enter(string identity)
    {
        var previous = Named.Value;
        Named.Value = identity;
        return new Restore(previous);
    }

    /// <summary>The identity of the MCP caller whose tool call is running, or <see langword="null"/> at the CLI.</summary>
    public static string? McpCaller => Named.Value is { } named && IsMcp(named) ? named : null;

    private static readonly AsyncLocal<bool> AutonomousCli = new();

    /// <summary>Marks this flow as an agent's CLI call (--autonomous or MOTIF_AUTONOMOUS) until the result is disposed.</summary>
    public static IDisposable EnterAutonomousCli()
    {
        var previous = AutonomousCli.Value;
        AutonomousCli.Value = true;
        return new RestoreAutonomous(previous);
    }

    /// <summary>Whether an agent is calling: over MCP, or at the CLI with --autonomous.</summary>
    public static bool IsAgent => McpCaller is not null || AutonomousCli.Value;

    /// <summary>The identity to record as the creator of a new Draft or Proposal.</summary>
    public static string Creator
    {
        get
        {
            if (Named.Value is { } named) return named;
            return CliPrefix + CliName();
        }
    }

    /// <summary>
    /// The identity to record as the author of an issue write: <see cref="Creator"/>, except that an autonomous CLI agent gets its
    /// own prefix, so it can never pass for the person whose <c>cli:</c> identity it would otherwise share.
    /// </summary>
    public static string Author => Named.Value is null && AutonomousCli.Value ? CliAgentPrefix + CliName() : Creator;

    private static string CliName()
    {
        var name = AmbientEnvironment.Get(CallLog.AgentVariable) is { Length: > 0 } agent ? agent
            : AmbientEnvironment.Get(CallLog.LaneVariable) is { Length: > 0 } lane ? lane
            : Environment.UserName;
        return name.Trim();
    }

    /// <summary>Whether <paramref name="identity"/> names an MCP caller.</summary>
    public static bool IsMcp(string? identity) => identity?.StartsWith(McpPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether the current call may change work whose recorded creator is <paramref name="creator"/>. Only an MCP
    /// caller is held to its own work; the CLI is a person's and may touch any, and a creator never recorded counts as someone else's.
    /// </summary>
    public static bool MayChange(string? creator) => McpCaller is not { } caller || string.Equals(caller, creator, StringComparison.Ordinal);

    private sealed class RestoreAutonomous(bool previous) : IDisposable
    {
        public void Dispose() => AutonomousCli.Value = previous;
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Named.Value = previous;
    }
}
