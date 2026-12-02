using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

public sealed class CorpusConfigurationTests
{
    [Fact]
    public void ADeclaredCorpusSourceRoundTripsAndAnAbsentOneIsNull()
    {
        var configuration = ProjectConfigurationFile.Parse("[corpus]\nsource = \"corpus/types.tsv\"\n", "project.motif.toml");

        Assert.Equal("corpus/types.tsv", configuration.CorpusSource);
        var rendered = ProjectConfigurationFile.Render(configuration);
        Assert.Contains("[corpus]\nsource = \"corpus/types.tsv\"", rendered.Replace("\r\n", "\n"));
        Assert.Equal("corpus/types.tsv", ProjectConfigurationFile.Parse(rendered, "project.motif.toml").CorpusSource);
        Assert.Null(ProjectConfigurationFile.Parse("", "project.motif.toml").CorpusSource);
        Assert.DoesNotContain("[corpus]", ProjectConfigurationFile.Render(ProjectConfiguration.Defaults()));
    }

    [Theory]
    [InlineData("[corpus]\npath = \"x\"\n")]
    [InlineData("[corpus]\nsource = \"a\"\nsource = \"b\"\n")]
    [InlineData("[corpus]\nsource = \"\"\n")]
    [InlineData("[corpus]\nsource = 3\n")]
    public void ACorpusTableWithAnUnknownDuplicateOrBlankSourceIsRefused(string text) =>
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(text, "project.motif.toml"));
}
