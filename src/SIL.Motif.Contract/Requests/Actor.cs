namespace SIL.Motif.Contract.Requests;

/// <summary>
/// Who is acting: a person or an agent, with the identity it is recorded under. An entry point makes one and every Apply
/// request carries it, so no caller can leave it out and be taken for a person.
/// </summary>
public sealed record Actor
{
    private Actor(string identity, bool isAgent)
    {
        Identity = identity;
        IsAgent = isAgent;
    }

    /// <summary>The prefix of an MCP caller's identity.</summary>
    public const string McpPrefix = "mcp:";

    /// <summary>The prefix of a CLI user's identity.</summary>
    public const string CliPrefix = "cli:";

    /// <summary>The identity recorded for this actor, such as <c>cli:jo</c> or <c>mcp:assistant</c>.</summary>
    public string Identity { get; }

    /// <summary>Whether an agent is acting; a person is never held to the agent-only rules.</summary>
    public bool IsAgent { get; }

    /// <summary>The identity of the MCP caller this actor represents, or <see langword="null"/> for any other actor.</summary>
    public string? McpCaller => IsAgent && IsMcp(Identity) ? Identity : null;

    /// <summary>Whether <paramref name="identity"/> names an MCP caller.</summary>
    public static bool IsMcp(string? identity) => identity?.StartsWith(McpPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// Whether this actor may change work whose recorded creator is <paramref name="creator"/>. Only an MCP
    /// caller is held to its own work; the CLI is a person's and may touch any, and a creator never recorded counts as someone else's.
    /// </summary>
    public bool MayChange(string? creator) => McpCaller is not { } caller || string.Equals(caller, creator, StringComparison.Ordinal);

    /// <summary>A person, such as a user at the command line.</summary>
    public static Actor Person(string identity) => new(Required(identity), false);

    /// <summary>An agent, over MCP or at the command line with --autonomous.</summary>
    public static Actor Agent(string identity) => new(Required(identity), true);

    private static string Required(string identity) =>
        string.IsNullOrWhiteSpace(identity) ? throw new ArgumentException("An actor needs an identity.", nameof(identity)) : identity;
}
