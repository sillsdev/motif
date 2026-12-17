using SIL.Motif.Contract.Requests;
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

    private static readonly AsyncLocal<Actor?> Entered = new();

    /// <summary>Makes <paramref name="actor"/> the caller of this flow until the result is disposed.</summary>
    public static IDisposable Enter(Actor actor)
    {
        var previous = Entered.Value;
        Entered.Value = actor;
        return new Restore(previous);
    }

    /// <summary>The identity of the MCP caller whose tool call is running, or <see langword="null"/> at the CLI.</summary>
    public static string? McpCaller => Entered.Value is { IsAgent: true } actor && IsMcp(actor.Identity) ? actor.Identity : null;

    /// <summary>The actor the entry point entered for this call; a call made outside any entry point has none, which is a defect.</summary>
    public static Actor Current => Entered.Value ?? throw new InvalidOperationException("No actor was entered for this call.");

    /// <summary>Whether an agent is calling: over MCP, or at the CLI with --autonomous.</summary>
    public static bool IsAgent => Entered.Value?.IsAgent == true;

    /// <summary>The identity a person or script at the command line is recorded under.</summary>
    public static string CliIdentity
    {
        get
        {
            var name = MotifSettings.Text(MotifSettings.Agent) is { Length: > 0 } agent ? agent
                : MotifSettings.Text(MotifSettings.Lane) is { Length: > 0 } lane ? lane
                : Environment.UserName;
            return CliPrefix + name.Trim();
        }
    }

    /// <summary>The identity to record as the creator of a new Draft or Proposal.</summary>
    public static string Creator => Entered.Value?.Identity ?? CliIdentity;

    /// <summary>Whether <paramref name="identity"/> names an MCP caller.</summary>
    public static bool IsMcp(string? identity) => identity?.StartsWith(McpPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether the current call may change work whose recorded creator is <paramref name="creator"/>. Only an MCP
    /// caller is held to its own work; the CLI is a person's and may touch any, and a creator never recorded counts as someone else's.
    /// </summary>
    public static bool MayChange(string? creator) => McpCaller is not { } caller || string.Equals(caller, creator, StringComparison.Ordinal);

    private sealed class Restore(Actor? previous) : IDisposable
    {
        public void Dispose() => Entered.Value = previous;
    }
}
