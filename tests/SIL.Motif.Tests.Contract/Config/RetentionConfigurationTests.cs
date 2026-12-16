using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

public sealed class RetentionConfigurationTests
{
    [Theory]
    [InlineData("", 2)]
    [InlineData("[retention]\nbackups = 1\n", 1)]
    [InlineData("[retention]\nbackups = 5\n", 5)]
    public void BackupsDefaultToTwoAndRoundTrip(string text, int expected)
    {
        var configuration = ProjectConfigurationFile.Parse(text, "project.motif.toml");

        Assert.Equal(expected, configuration.RetentionBackups);
        Assert.Equal(expected, ProjectConfigurationFile.Parse(ProjectConfigurationFile.Render(configuration), "project.motif.toml").RetentionBackups);
    }

    [Theory]
    [InlineData("[retention]\nbackups = 0\n")]
    [InlineData("[retention]\nbackups = -1\n")]
    [InlineData("[retention]\nbackups = \"two\"\n")]
    [InlineData("[retention]\nkeep = 3\n")]
    public void AZeroNegativeOrNonIntegerCountOrAnUnknownKeyIsRefused(string text) =>
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(text, "project.motif.toml"));
}
