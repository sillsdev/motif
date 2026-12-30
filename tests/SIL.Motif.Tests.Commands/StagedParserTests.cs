using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class StagedParserTests
{
    [Theory]
    [InlineData(null, "staged", "staged")]
    [InlineData("mine", "mine", null)]
    public void ACallersParserWinsOverTheStagedOne(string? callers, string expectedExe, string? expectedServe)
    {
        var root = Directory.CreateTempSubdirectory("motif-staged-parser-").FullName;
        try
        {
            var staged = Path.Combine(root, PanGlossExecutable.ExecutableFileName);
            File.WriteAllText(staged, "");
            var environment = new Dictionary<string, string?> { [MotifSettings.PanGlossExe.Name] = callers };

            StagedParser.Adopt(Path.Combine(root, "tests-project"), located: false,
                name => environment.GetValueOrDefault(name), (name, value) => environment[name] = value);

            Assert.Equal(expectedExe == "staged" ? staged : expectedExe, environment[MotifSettings.PanGlossExe.Name]);
            Assert.Equal(expectedServe == "staged" ? staged : expectedServe,
                environment.GetValueOrDefault(StagedParser.ServeVariable));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
