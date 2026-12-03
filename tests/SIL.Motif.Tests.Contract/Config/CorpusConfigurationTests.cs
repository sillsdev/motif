using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

public sealed class CorpusConfigurationTests
{
    [Theory]
    [InlineData("[corpus]\nsource = \"corpus/types.tsv\"\n")]
    [InlineData("[corpus]\npath = \"x\"\n")]
    [InlineData("[corpus]\n")]
    public void ACorpusTableIsRefusedAndTheRefusalNamesSourceAdd(string text)
    {
        var thrown = Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(text, "project.motif.toml"));

        Assert.Contains("motif source add", thrown.Message);
    }

    [Fact]
    public void TheDefaultConfigurationRendersNoCorpusTable() =>
        Assert.DoesNotContain("[corpus]", ProjectConfigurationFile.Render(ProjectConfiguration.Defaults()));
}
