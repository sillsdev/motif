using SIL.Motif.Commands.Catalog;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ProjectTagCommandCatalogTests
{
    [Fact]
    public void ReadingStaysOffMcpUntilTheReadModelAndSettingIsAnAgentWrite()
    {
        var read = Assert.Single(CommandCatalog.All, command => command.Name == "project tag");
        var set = Assert.Single(CommandCatalog.All, command => command.Name == "project tag --set");

        Assert.Equal(AgentClass.Read, read.Agent);
        Assert.False(read.IsAgentTool);
        Assert.Equal(AgentClass.Draft, set.Agent);
        Assert.True(set.IsAgentTool);
    }
}
