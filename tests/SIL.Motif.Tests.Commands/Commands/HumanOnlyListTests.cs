using SIL.Motif.Commands.Catalog;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Trait("MotifTestLevel", "Unit")]
public sealed class HumanOnlyListTests
{
    // The owner's list: approvals, Apply, store restore and deleting a Proposal; adding a verb here is a decision.
    private static readonly string[] OwnersList =
    [
        "accept-new-set",
        "apply",
        "apply --all-pending",
        "apply --proposal",
        "delete --proposal",
        "parsimony negative confirm",
        "parsimony negative retract",
        "put-pending-change",
        "reconfirm-pending-change",
        "remove-analysis",
        "remove-pending-change",
        "source approve",
        "store restore",
    ];

    [Fact]
    public void HumanOnlyIsExactlyTheOwnersList()
    {
        var humanOnly = CommandCatalog.All.Where(command => command.Agent == AgentClass.HumanOnly)
            .Select(command => command.Name).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(OwnersList, humanOnly);
    }
}
