using System.Globalization;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Help;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Trait("MotifTestLevel", "Unit")]
public sealed class AnalysisWritingSystemCliTests
{
    [Fact]
    public void ComposeAddAnalysisWritingSystemIsInCatalogAndHelp()
    {
        var descriptor = CommandCatalog.Find("compose-add-analysis-writing-system");
        Assert.NotNull(descriptor);
        Assert.Equal(CommandSurface.Released, descriptor!.Surface);
        Assert.Equal(AgentClass.Draft, descriptor.Agent);
        Assert.True(descriptor.IsAgentTool);

        var help = HelpCatalog.Load(CultureInfo.GetCultureInfo("en"))
            .Find(HelpEntryKind.Command, "compose-add-analysis-writing-system");
        Assert.NotNull(help);
        Assert.Contains("compose-add-analysis-writing-system", help!.HelpPage!, StringComparison.Ordinal);
        Assert.Contains("compose-edit-gloss", help.HelpPage!, StringComparison.Ordinal);
    }
}
