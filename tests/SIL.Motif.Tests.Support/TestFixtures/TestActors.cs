using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>The actors tests apply as, so a test says who acts and never mints an actor of its own.</summary>
public static class TestActors
{
    /// <summary>A person at the command line.</summary>
    public static Actor Person => Actor.Person("cli:test");

    /// <summary>An agent at the command line with --autonomous.</summary>
    public static Actor Agent => Actor.Agent("cli:test-agent");

    /// <summary>An agent calling over MCP.</summary>
    public static Actor Mcp => Actor.Agent(CallerIdentity.McpPrefix + "test");

    /// <summary>An agent calling over MCP under <paramref name="name"/>.</summary>
    public static Actor McpAs(string name) => Actor.Agent(CallerIdentity.McpPrefix + name);

    /// <summary>A person at the command line under <paramref name="name"/>.</summary>
    public static Actor PersonAs(string name) => Actor.Person(CallerIdentity.CliPrefix + name);

    /// <summary>The actor a test entered as the caller: an agent if one is entered, else a person.</summary>
    public static Actor Ambient => CallerIdentity.IsAgent ? Mcp : Person;

    /// <summary>Makes the actor named by <paramref name="identity"/> the caller: an agent for an MCP identity, else a person.</summary>
    public static IDisposable Enter(string identity) =>
        CallerIdentity.Enter(CallerIdentity.IsMcp(identity) ? Actor.Agent(identity) : Actor.Person(identity));

    /// <summary>Makes an agent at the command line the caller.</summary>
    public static IDisposable EnterAutonomousCli() => CallerIdentity.Enter(Agent);
}
