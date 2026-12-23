using System.Text.Json;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class BuiltRuntimeConfigTests
{
    [Theory]
    [InlineData("motif.runtimeconfig.json")]
    [InlineData("SIL.Motif.Worker.runtimeconfig.json")]
    public void AShippedExecutableRunsWithTieredPgoOff(string fileName)
    {
        using var config = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(BuildOutput.ProductDirectory, fileName)));

        var properties = config.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties");
        Assert.False(properties.GetProperty("System.Runtime.TieredPGO").GetBoolean());
    }
}
