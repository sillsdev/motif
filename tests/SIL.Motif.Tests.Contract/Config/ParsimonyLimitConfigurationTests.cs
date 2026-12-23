using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Host.Config;
using Xunit;

namespace SIL.Motif.Tests.Config;

public sealed class ParsimonyLimitConfigurationTests
{
    [Fact]
    public void AProjectLimitIsReadAndWrittenBackAsItWasDeclared()
    {
        var configuration = ProjectConfigurationFile.Parse(
            "[parsimony]\nlimits = [\"P-statement-unused=2 or 30%\", \"P-env-duplicate = 7\"]\n", "project.motif.toml");

        Assert.Equal(new ParsimonyWarningLimit(2, 30), configuration.ParsimonyLimits["P-statement-unused"]);
        Assert.Equal(new ParsimonyWarningLimit(7), configuration.ParsimonyLimits["P-env-duplicate"]);
        var written = ProjectConfigurationFile.Render(configuration);
        Assert.Contains("limits = [\"P-env-duplicate=7\", \"P-statement-unused=2 or 30%\"]", written);
        Assert.Equal(configuration.ParsimonyLimits,
            ProjectConfigurationFile.Parse(written, "project.motif.toml").ParsimonyLimits);
    }

    [Theory]
    [InlineData("P-unknown=1")]
    [InlineData("P-env-duplicate")]
    [InlineData("P-env-duplicate=-1")]
    [InlineData("P-env-duplicate=1 or 101%")]
    [InlineData("P-env-duplicate=1\", \"P-env-duplicate=2")]
    public void AnUnreadableOrRepeatedLimitNamesItsLine(string entry)
    {
        var thrown = Assert.Throws<ProjectConfigurationException>(() => ProjectConfigurationFile.Parse(
            $"[parsimony]\nlimits = [\"{entry}\"]\n", "project.motif.toml"));

        Assert.Contains("2", thrown.Message);
        Assert.Contains("warning limit", thrown.Message);
    }
}
