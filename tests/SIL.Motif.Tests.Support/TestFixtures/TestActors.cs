using SIL.Motif.Contract.Requests;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The actors tests apply as, so a test says who acts and never mints an actor of its own.</summary>
public static class TestActors
{
    /// <summary>A person at the command line.</summary>
    public static Actor Person => Actor.Person("cli:test");

    /// <summary>An agent at the command line with --autonomous.</summary>
    public static Actor Agent => Actor.Agent("cli:test-agent");

    /// <summary>An agent calling over MCP.</summary>
    public static Actor Mcp => Actor.Agent(Actor.McpPrefix + "test");

    /// <summary>An agent calling over MCP under <paramref name="name"/>.</summary>
    public static Actor McpAs(string name) => Actor.Agent(Actor.McpPrefix + name);

    /// <summary>A person at the command line under <paramref name="name"/>.</summary>
    public static Actor PersonAs(string name) => Actor.Person(Actor.CliPrefix + name);
}
