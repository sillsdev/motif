using SIL.Motif.Host;
using System.Text.Json;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

public sealed class WorkerStopArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-worker-stop-argv-");

    [Fact]
    public async Task WithNoRunnerInTheRootItSaysSoAndSucceedsInTextAndJson()
    {
        Directory.CreateDirectory(_root);

        var text = await CliInProcess.RunAsync(_root, null, false, "worker", "stop");
        var json = await CliInProcess.RunAsync(_root, null, false, "worker", "stop", "--json");

        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains("No background runner is running for the worker root", text.Output, StringComparison.Ordinal);
        Assert.True(json.ExitCode == 0, json.Error);
        using var document = JsonDocument.Parse(json.Output);
        Assert.Equal(0, document.RootElement.GetProperty("workers").GetArrayLength());
    }

    [Fact]
    public async Task RootFlagTargetsTheNamedWorkerRootInTextAndJson()
    {
        Directory.CreateDirectory(_root);
        var customRoot = Path.Combine(_root, "custom-root");
        Directory.CreateDirectory(customRoot);

        var text = await CliInProcess.RunAsync(Path.Combine(_root, "default-root"), null, false,
            "worker", "stop", "--root", customRoot);
        var json = await CliInProcess.RunAsync(Path.Combine(_root, "default-root"), null, false,
            "worker", "stop", "--root", customRoot, "--json");

        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains(Path.GetFullPath(customRoot), text.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("default-root", text.Output, StringComparison.Ordinal);
        Assert.True(json.ExitCode == 0, json.Error);
        using var document = JsonDocument.Parse(json.Output);
        Assert.Equal(Path.GetFullPath(customRoot), document.RootElement.GetProperty("root").GetString());
        Assert.Equal(0, document.RootElement.GetProperty("workers").GetArrayLength());
    }

    [Fact]
    public async Task AnUnknownArgumentIsUsage()
    {
        Directory.CreateDirectory(_root);

        var extra = await CliInProcess.RunAsync(_root, null, false, "worker", "stop", "now");
        var flag = await CliInProcess.RunAsync(_root, null, false, "worker", "stop", "--force");
        var blankRoot = await CliInProcess.RunAsync(_root, null, false, "worker", "stop", "--root", "   ");
        var bare = await CliInProcess.RunAsync(_root, null, false, "worker");

        foreach (var result in new[] { extra, flag, blankRoot, bare })
            Assert.True(result.ExitCode == FailureEnvelope.ExitCodeFor(FailureReason.InvalidArgument), result.Error);
        Assert.Contains("worker stop [--project <fwdata>] [--root <dir>]", extra.Error + extra.Output,
            StringComparison.Ordinal);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
