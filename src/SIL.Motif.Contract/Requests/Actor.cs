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

    /// <summary>The identity recorded for this actor, such as <c>cli:jo</c> or <c>mcp:assistant</c>.</summary>
    public string Identity { get; }

    /// <summary>Whether an agent is acting; a person is never held to the agent-only rules.</summary>
    public bool IsAgent { get; }

    /// <summary>A person, such as a user at the command line.</summary>
    public static Actor Person(string identity) => new(Required(identity), false);

    /// <summary>An agent, over MCP or at the command line with --autonomous.</summary>
    public static Actor Agent(string identity) => new(Required(identity), true);

    private static string Required(string identity) =>
        string.IsNullOrWhiteSpace(identity) ? throw new ArgumentException("An actor needs an identity.", nameof(identity)) : identity;
}
