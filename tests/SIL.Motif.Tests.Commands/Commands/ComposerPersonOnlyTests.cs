using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ComposerPersonOnlyTests
{
    private const string Verb = "compose-author-lexeme-form";

    [Fact]
    public void ADefinitionThatIsPersonOnlyRefusesAnAgentWhateverTheCatalogSays()
    {
        var descriptor = CommandCatalog.Find(Verb)!;
        Assert.NotEqual(AgentClass.HumanOnly, descriptor.Agent);

        var refusal = ProposalCommands.AgentHumanOnlyRefusal(descriptor, TestActors.Mcp, _ => AgentClass.HumanOnly);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusal?.Code);
        Assert.Null(ProposalCommands.AgentHumanOnlyRefusal(descriptor, TestActors.Person, _ => AgentClass.HumanOnly));
        Assert.Null(ProposalCommands.AgentHumanOnlyRefusal(descriptor, TestActors.Mcp));
    }

    [Fact]
    public void TheDeclaredClassComesFromTheComposersDefinition()
    {
        Assert.Equal(ComposerDefinitions.Find(Verb)!.Exposure!.Agent, ProposalCommands.DeclaredComposerAgent(Verb));
        Assert.Null(ProposalCommands.DeclaredComposerAgent("jobs list"));
    }
}
