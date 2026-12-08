using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

public sealed class TrialCanaryConfigurationTests
{
    [Theory]
    [InlineData("", 200)]
    [InlineData("[trial]\ncanary = 0\n", 0)]
    [InlineData("[trial]\ncanary = 25\n", 25)]
    public void TheCanaryDefaultsToTwoHundredAllowsZeroAndRoundTrips(string text, int expected)
    {
        var configuration = ProjectConfigurationFile.Parse(text, "project.motif.toml");

        Assert.Equal(expected, configuration.TrialCanary);
        Assert.Equal(expected, ProjectConfigurationFile.Parse(ProjectConfigurationFile.Render(configuration), "project.motif.toml").TrialCanary);
    }

    [Theory]
    [InlineData("[trial]\ncanary = -1\n")]
    [InlineData("[trial]\ncanary = 1.5\n")]
    [InlineData("[trial]\ncanary = \"many\"\n")]
    [InlineData("[trial]\nsize = 3\n")]
    public void ANegativeOrNonIntegerCanaryOrAnUnknownKeyIsRefused(string text) =>
        Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(text, "project.motif.toml"));
}
