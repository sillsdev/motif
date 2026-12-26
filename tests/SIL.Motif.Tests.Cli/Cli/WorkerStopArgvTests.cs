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
        var defaultRoot = Path.Combine(_root, "default-root");
        var customRoot = Path.Combine(_root, "custom-root");
        Directory.CreateDirectory(defaultRoot);
        Directory.CreateDirectory(customRoot);

        var text = await CliInProcess.RunAsync(defaultRoot, null, false,
            "worker", "stop", "--root", customRoot);
        var json = await CliInProcess.RunAsync(defaultRoot, null, false,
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
    public async Task RootFlagReadsTheNamedRootsRunnerIdentityInsteadOfTheDefaultRoot()
    {
        Directory.CreateDirectory(_root);
        var defaultRoot = Path.Combine(_root, "default-root");
        var customRoot = Path.Combine(_root, "custom-root");
        Directory.CreateDirectory(defaultRoot);
        Directory.CreateDirectory(customRoot);
        var started = "2026-11-20T10:00:00.0000000+00:00";
        File.WriteAllText(Path.Combine(defaultRoot, "runner-identity"),
            Environment.ProcessId + "\ndefault-build\n" + started);
        File.WriteAllText(Path.Combine(customRoot, "runner-identity"),
            Environment.ProcessId + "\ncustom-build\n" + started);

        var text = await CliInProcess.RunAsync(defaultRoot, null, false,
            "worker", "stop", "--root", customRoot);
        var json = await CliInProcess.RunAsync(defaultRoot, null, false,
            "worker", "stop", "--root", customRoot, "--json");

        Assert.True(text.ExitCode == 0, text.Error);
        Assert.Contains("custom-build", text.Output, StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(customRoot), text.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("default-build", text.Output, StringComparison.Ordinal);
        Assert.True(json.ExitCode == 0, json.Error);
        using var document = JsonDocument.Parse(json.Output);
        Assert.Equal(Path.GetFullPath(customRoot), document.RootElement.GetProperty("root").GetString());
        var worker = Assert.Single(document.RootElement.GetProperty("workers").EnumerateArray());
        Assert.Equal("custom-build", worker.GetProperty("build").GetString());
        Assert.Equal("skipped", worker.GetProperty("outcome").GetString());
        Assert.True(File.Exists(Path.Combine(defaultRoot, "runner-identity")));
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
