using SIL.Motif.Host.Platform;
using System.Diagnostics;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>A contained PanGloss child on Unix ends when its parent goes, however the parent stops (issue 663).</summary>
public sealed class UnixParentWatchTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("parent-watch").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private static bool Alive(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static ProcessStartInfo Shell(string script)
    {
        var start = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script);
        return start;
    }

    private static UnixPanGlossJob NewJob() => new(null, HostPlatform.IsLinux);

    [Fact]
    public void TheWatchDescriptorIsNeverTheDescriptorTheCopyStartsFrom()
    {
        Assert.Equal(9, UnixPanGlossJob.WatchDescriptorFor(7));
        Assert.Equal(10, UnixPanGlossJob.WatchDescriptorFor(9));
        Assert.Equal(9, UnixPanGlossJob.WatchDescriptorFor(10));
    }

    [RequiresUnixFact]
    public async Task TheChildEndsWhenTheParentsEndOfTheWatchPipeCloses()
    {
        var pidFile = Path.Combine(_folder, "child.pid");
        using var job = NewJob();
        var process = job.Start(Shell($"echo $$ > '{pidFile}'; exec sleep 300"));
        var wrapper = process.Id;
        await Wait.UntilAsync(() => File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0, timeout: TimeSpan.FromSeconds(15));
        var child = int.Parse(File.ReadAllText(pidFile).Trim());
        Assert.True(Alive(child));

        // A dead parent's descriptors close; disposing the handle closes the parent's end the same way.
        process.Dispose();

        await Wait.UntilAsync(() => !Alive(child), timeout: TimeSpan.FromSeconds(15));
        await Wait.UntilAsync(() => !Alive(wrapper), timeout: TimeSpan.FromSeconds(15));
    }

    [RequiresUnixFact]
    public async Task AChildThatFinishesReturnsItsExitCodeAndOutputAndLeavesNothingBehind()
    {
        using var job = NewJob();
        using var process = job.Start(Shell("echo out; echo err >&2; exit 7"));
        await Wait.Bound(process.WaitForExitAsync(CancellationToken.None), "the child shell process to exit", TimeSpan.FromSeconds(15));
        Assert.Equal(7, process.ExitCode);
        Assert.Null(process.TerminationSignal);
        Assert.Equal("out", (await process.ReadStandardOutputAsync()).Trim());
        Assert.Equal("err", (await process.ReadStandardErrorAsync()).Trim());
        await job.WaitForTerminatedDescendantsAsync(process.Id, new CancellationTokenSource(TimeSpan.FromSeconds(15)).Token);
    }

    [RequiresUnixFact]
    public async Task AChildEndedBySignalStillReportsThatSignal()
    {
        using var job = NewJob();
        using var process = job.Start(Shell("kill -TERM $$"));
        await Wait.Bound(process.WaitForExitAsync(CancellationToken.None), "the SIGTERM-killed child shell process to exit", TimeSpan.FromSeconds(15));
        Assert.Equal(15, process.TerminationSignal);
    }

    [RequiresUnixFact]
    public async Task AResidentChildStillReadsRequestsFromItsStandardInput()
    {
        using var job = NewJob();
        var start = new ProcessStartInfo("/bin/cat") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true };
        using var process = job.Start(start);
        await process.InteractiveInput!.WriteAsync("hello\n"u8.ToArray());
        await process.InteractiveInput.FlushAsync();
        var buffer = new byte[6];
        var read = await Wait.Bound(process.InteractiveOutput!.ReadAsync(buffer).AsTask(), "the resident child stdout read", TimeSpan.FromSeconds(15));
        Assert.Equal("hello\n", System.Text.Encoding.UTF8.GetString(buffer, 0, read));
        job.Terminate(process);
    }
}
