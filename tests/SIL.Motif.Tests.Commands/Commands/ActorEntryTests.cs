using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ActorEntryTests
{
    [Fact]
    public void AnEnteredAgentIsTheAmbientAgentAndRecordsUnderItsOwnIdentity()
    {
        var actor = Actor.Agent("cli:lane");
        using var entered = CallerIdentity.Enter(actor);

        Assert.Equal(actor, CallerIdentity.Current);
        Assert.True(CallerIdentity.Current.IsAgent);
        Assert.Equal("cli:lane", CallerIdentity.Current.Identity);
        Assert.Null(CallerIdentity.McpCaller);
    }

    [Fact]
    public void AnEnteredPersonIsNeverAnAgent()
    {
        using var entered = CallerIdentity.Enter(Actor.Person("cli:jo"));

        Assert.False(CallerIdentity.Current.IsAgent);
        Assert.Equal("cli:jo", CallerIdentity.Current.Identity);
    }

    [Fact]
    public void AnMcpAgentIsTheMcpCaller()
    {
        using var entered = CallerIdentity.Enter(TestActors.Mcp);

        Assert.True(CallerIdentity.Current.IsAgent);
        Assert.Equal(TestActors.Mcp.Identity, CallerIdentity.McpCaller);
    }

    [Fact]
    public void AnActorNeedsAnIdentity()
    {
        Assert.Throws<ArgumentException>(() => Actor.Agent(" "));
    }
}
