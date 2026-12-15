using SIL.Motif.Commands.Catalog;
using SIL.Motif.Mcp;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

public sealed class NeverRecapturesBaselineTests
{
    [Fact]
    public void EveryToolReadsOnlyExactlyWhenEveryCatalogCommandItCarriesDoes()
    {
        var tools = MotifMcpServer.Expose(new ToolProfile("all", null, null, "concise", [], AllTools: true));
        foreach (var exposed in tools.Where(tool => tool.Tool.Routes.Count > 0))
            Assert.Equal(
                exposed.Tool.Class == AgentClass.Read || exposed.Tool.Routes.All(route =>
                    CommandCatalog.All.Any(command => command.Name == route.Command && command.NeverRecapturesBaseline)),
                exposed.Tool.NeverRecapturesBaseline);
    }

    [Theory]
    [InlineData("motif_dry_run")]
    [InlineData("motif_check_grammar")]
    [InlineData("motif_parsimony_view")]
    public void TheReadingEvaluateToolsNeverRecapture(string name) =>
        Assert.True(MotifMcpServer.Expose(new ToolProfile("all", null, null, "concise", [], AllTools: true))
            .Single(tool => tool.Name == name).Tool.NeverRecapturesBaseline);
}
