using SIL.Motif.Host;
using System.Diagnostics;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class CancellationArgvTests : IDisposable
{
    private readonly string _root = MachineScope.UniqueScratch("motif-cli-cancellation-");
    private readonly string _workerRoot;
    private readonly PristineProjectFixture _pristine;

    public CancellationArgvTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        _workerRoot = Path.Combine(_root, "worker");
        Directory.CreateDirectory(_workerRoot);
    }

    [RequiresNonWindowsFact]
    public async Task InterruptingAssessStartedWithInterruptIgnoredStillStopsTheParser()
    {
        // A background job in a POSIX shell script inherits SIGINT ignored; the CLI's Ctrl+C contract must hold anyway.
        var project = _pristine.CopyProjectFile();
        await CaptureBaseline(project);
        var wordsPath = Path.Combine(_root, "words.txt");
        File.WriteAllText(wordsPath, "motifa" + Environment.NewLine);
        var heartbeat = Path.Combine(_root, "ignored-interrupt-heartbeat.txt");
        var processIdPath = Path.Combine(_root, "ignored-interrupt-process-id.txt");
        var parser = CopyFakeParser(new { heartbeatPath = heartbeat, processIdPath });
        var start = CliProcess.CreateStartInfo(_workerRoot, parser, false, "assess", project, "--words", wordsPath, "--json");
        using var launched = InterruptibleCli.StartWithInterruptIgnored(start);

        var parserId = await WaitForParser(launched, heartbeat, processIdPath);
        Assert.True(launched.Interrupt(), "Could not send SIGINT to the CLI process.");
        await Wait.Bound(launched.WaitForExitAsync(), "the SIGINT-interrupted CLI to exit", TimeSpan.FromMinutes(30));
        var error = launched.ReadStderr();
        Assert.True(launched.ExitCode == 2, $"Expected cancelled exit code 2.{Environment.NewLine}{error}");
        Assert.Equal("assessment.cancelled", ProjectionJson.Deserialize<FailureEnvelope>(error)!.Code);
        await AssertProcessStopped(parserId);
    }

    [RequiresNonWindowsFact]
    public async Task TerminatingAssessWithSigtermCancelsItAndStopsTheParserLikeCtrlC()
    {
        var project = _pristine.CopyProjectFile();
        await CaptureBaseline(project);
        var wordsPath = Path.Combine(_root, "words.txt");
        File.WriteAllText(wordsPath, "motifa" + Environment.NewLine);
        var heartbeat = Path.Combine(_root, "sigterm-heartbeat.txt");
        var processIdPath = Path.Combine(_root, "sigterm-process-id.txt");
        var parser = CopyFakeParser(new { heartbeatPath = heartbeat, processIdPath });
        var start = CliProcess.CreateStartInfo(_workerRoot, parser, false, "assess", project, "--words", wordsPath, "--json");
        using var launched = InterruptibleCli.Start(start);

        var parserId = await WaitForParser(launched, heartbeat, processIdPath);
        Assert.True(launched.Terminate(), "Could not send SIGTERM to the CLI process.");
        await Wait.Bound(launched.WaitForExitAsync(), "the SIGTERM-terminated CLI to exit", TimeSpan.FromMinutes(30));
        var error = launched.ReadStderr();
        Assert.True(launched.ExitCode == 2, $"Expected cancelled exit code 2.{Environment.NewLine}{error}");
        Assert.Equal("assessment.cancelled", ProjectionJson.Deserialize<FailureEnvelope>(error)!.Code);
        await AssertProcessStopped(parserId);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task CaptureBaseline(string project)
    {
        var result = await CliProcess.RunWithoutRunnerAsync(_workerRoot, null, false,
            "baseline", "capture", "--project", project, "--json");
        Assert.True(result.ExitCode == 0, result.FailureDetails);
    }

    private async Task<int> WaitForParser(InterruptibleCli launched, string heartbeat, string processIdPath)
    {
        await Wait.ForAsync(() => (File.Exists(heartbeat) && File.Exists(processIdPath)) || launched.HasExited,
            TimeSpan.FromSeconds(30));

        if (!File.Exists(heartbeat) || !File.Exists(processIdPath))
        {
            if (!launched.HasExited) launched.Stop();
            await Wait.Bound(launched.WaitForExitAsync(), "the stopped CLI to exit after parser startup failed", TimeSpan.FromMinutes(1));
            Assert.Fail($"The fake parser did not start.{Environment.NewLine}" +
                launched.ReadStderr() + launched.ReadStdout());
        }
        Assert.False(launched.HasExited, "The CLI exited before cancellation was sent.");
        return int.Parse(File.ReadAllText(processIdPath));
    }

    private string CopyFakeParser(object behavior)
    {
        var directory = Path.Combine(_root, "fake-pangloss-" + Guid.NewGuid().ToString("N"));
        var parser = FakeParser.Copy(directory);
        FakeParser.BehaveBesideExecutable(parser, behavior);
        return parser;
    }

    private static void AddWordform(string project, string word)
    {
        using var cache = new FwDataProjectLoader().LoadScratchCopy(project);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)));
        new FwDataProjectLoader().SavePrivate(cache);
    }

    private static async Task AssertProcessStopped(int processId)
    {
        try
        {
            using var parser = Process.GetProcessById(processId);
            await Wait.Bound(parser.WaitForExitAsync(), "the fake parser process to exit", TimeSpan.FromMinutes(30));
            Assert.True(parser.HasExited);
        }
        catch (ArgumentException) { }
    }
}
