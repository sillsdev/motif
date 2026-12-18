using SIL.Motif.Contract.Requests;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ActorEntryTests
{
    [Fact]
    public void AnAutonomousCliAgentRecordsUnderItsOwnIdentityAndIsNotAnMcpCaller()
    {
        var actor = Actor.Agent("cli:lane");

        Assert.True(actor.IsAgent);
        Assert.Equal("cli:lane", actor.Identity);
        Assert.Null(actor.McpCaller);
        Assert.True(actor.MayChange("mcp:other"));
        Assert.True(actor.MayChange(null));
    }

    [Fact]
    public void APersonIsNeverAnAgentAndMayChangeAnyCreatorsWork()
    {
        var actor = Actor.Person("cli:jo");

        Assert.False(actor.IsAgent);
        Assert.Equal("cli:jo", actor.Identity);
        Assert.Null(actor.McpCaller);
        Assert.True(actor.MayChange("mcp:other"));
        Assert.True(actor.MayChange(null));
    }

    [Fact]
    public void AnMcpAgentIsTheMcpCallerAndMayChangeOnlyItsOwnWork()
    {
        var actor = TestActors.Mcp;

        Assert.True(actor.IsAgent);
        Assert.Equal(actor.Identity, actor.McpCaller);
        Assert.True(Actor.IsMcp(actor.Identity));
        Assert.False(Actor.IsMcp("cli:jo"));
        Assert.False(Actor.IsMcp(null));
        Assert.True(actor.MayChange(actor.Identity));
        Assert.False(actor.MayChange("mcp:other"));
        Assert.False(actor.MayChange(null));
    }

    [Fact]
    public void APersonWithAnMcpLikeIdentityStillIsNotAnMcpCaller()
    {
        var actor = Actor.Person(Actor.McpPrefix + "spoofed");

        Assert.False(actor.IsAgent);
        Assert.Null(actor.McpCaller);
        Assert.True(actor.MayChange("mcp:other"));
    }

    [Fact]
    public void AnActorNeedsAnIdentity()
    {
        Assert.Throws<ArgumentException>(() => Actor.Agent(" "));
        Assert.Throws<ArgumentException>(() => Actor.Person(" "));
    }
}
