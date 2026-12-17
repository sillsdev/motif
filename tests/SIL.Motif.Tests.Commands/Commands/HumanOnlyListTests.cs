using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Host;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class HumanOnlyListTests
{
    // The owner's list: approvals, Apply, store restore and deleting a Proposal; adding a verb here is a decision.
    private static readonly string[] OwnersList =
    [
        "accept-new-set",
        "apply --all-pending",
        "apply --proposal",
        "delete --proposal",
        "guide pattern approve",
        "parsimony negative confirm",
        "parsimony negative retract",
        "put-pending-change",
        "reconfirm-pending-change",
        "remove-analysis",
        "source approve",
        "store restore",
        "store restore-point",
    ];

    [Fact]
    public void HumanOnlyIsExactlyTheOwnersList()
    {
        var humanOnly = CommandCatalog.All.Where(command => command.Agent == AgentClass.HumanOnly)
            .Select(command => command.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(OwnersList, humanOnly);
    }

    // Apply is the named exception until the owner decides whether an agent may apply.
    private static readonly string[] ApplyVerbs = ["apply --all-pending", "apply --proposal"];

    [Fact]
    public void EveryHumanOnlyVerbIsRefusedToAnAgentAndAllowedForAPerson()
    {
        var humanOnly = CommandCatalog.All.Where(command => command.Agent == AgentClass.HumanOnly).ToList();
        Assert.NotEmpty(humanOnly);
        foreach (var command in humanOnly)
        {
            Assert.Null(ProposalCommands.AgentHumanOnlyRefusal(command));
            using (TestActors.EnterAutonomousCli())
                Assert.Equal(ApplyVerbs.Contains(command.Name) ? null : RefusalCodes.AgentHumanOnly,
                    ProposalCommands.AgentHumanOnlyRefusal(command)?.Code);
            using (TestActors.Enter(CallerIdentity.McpPrefix + "lane/agent/session"))
                Assert.Equal(ApplyVerbs.Contains(command.Name) ? null : RefusalCodes.AgentHumanOnly,
                    ProposalCommands.AgentHumanOnlyRefusal(command)?.Code);
        }
        Assert.Contains(humanOnly, command => command.Name == "store restore");
    }

    [Fact]
    public void AVerbThatIsNotHumanOnlyIsNeverRefusedByIt()
    {
        var agentVerb = CommandCatalog.All.First(command => command.Agent != AgentClass.HumanOnly);
        using (TestActors.EnterAutonomousCli())
            Assert.Null(ProposalCommands.AgentHumanOnlyRefusal(agentVerb));
    }

    [Fact]
    public void ThePersonOnlyRefusalCarriesANextStepForThePerson()
    {
        Assert.Equal(NextStep.AskPerson, RefusalCatalog.Specs[RefusalCodes.AgentHumanOnly].Next?.Command);
    }
}
