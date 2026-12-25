using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Mcp;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Mcp;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class ExplainParserLocationTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly WalkthroughProject _project = new(pristine);

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task ExplainLocatesTheParserFromTheEnvironmentWhenTheServerHasNoConfiguredPath()
    {
        var capture = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_project.FwDataPath, NoBackground: true), RunnerOptions.ResolveRoot());
        Assert.True(capture.Succeeded, capture.Refusal?.Message);
        var context = new ServerContext(_project.FwDataPath, MotifProductVersion.CurrentText,
            new NoRunnerLauncher(new JobRunnerLaunchOptions(RunnerOptions.ResolveRoot(), null)),
            new ActivityLog(), ToolProfile.Load("full"), TextWriter.Null, parserPath: null);
        var tools = MotifMcpServer.Expose(ToolProfile.Load("full"));

        using var _ = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });
        var result = await MotifMcpServer.CallAsync(context, tools, "motif_explain",
            new Dictionary<string, JsonElement>
            {
                ["project"] = JsonSerializer.SerializeToElement(_project.FwDataPath),
                ["word"] = JsonSerializer.SerializeToElement(SeededProject.FirstForm),
                ["show"] = JsonSerializer.SerializeToElement("steps"),
            }, CancellationToken.None);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal("baseline", result.StructuredContent!.Value.GetProperty("result").GetProperty("tracedAgainst").GetString());
    }
}
