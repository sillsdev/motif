using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

public sealed class AlertsConfigurationTests
{
    [Theory]
    [InlineData("", 0.01)]
    [InlineData("[alerts]\ndoubled-slop = 0\n", 0.0)]
    [InlineData("[alerts]\ndoubled-slop = 0.05\n", 0.05)]
    public void TheDoubledSlopDefaultsToOnePercentAndRoundTrips(string text, double expected)
    {
        var configuration = ProjectConfigurationFile.Parse(text, "project.motif.toml");

        Assert.Equal(expected, configuration.DoubledSlop);
        Assert.Equal(expected, ProjectConfigurationFile.Parse(ProjectConfigurationFile.Render(configuration), "project.motif.toml").DoubledSlop);
    }

    [Theory]
    [InlineData("[alerts]\nslop = 0.1\n")]
    [InlineData("[alerts]\ndoubled-slop = -0.1\n")]
    [InlineData("[alerts]\ndoubled-slop = 2\n")]
    [InlineData("[alerts]\ndoubled-slop = \"x\"\n")]
    public void AnUnknownKeyOrAShareOutsideZeroToOneIsRefused(string text) =>
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(text, "project.motif.toml"));
}
