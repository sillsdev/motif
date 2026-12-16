using SIL.Motif.Host.Platform;
using SIL.Motif.Host;
using System.Diagnostics;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Integration;

/// <summary>Covers the CLI's durable enqueue-and-kick process boundary with a competing runner owner.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class RunnerKickRaceTests : IDisposable
{
    private readonly PristineProjectFixture _projects;
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-kick-" + Guid.NewGuid().ToString("N"));
    private readonly string _ownerNamespace = "motif-kick-" + Guid.NewGuid().ToString("N");

    public RunnerKickRaceTests(PristineProjectFixture projects)
    {
        _projects = projects;
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public async Task ARealCliKickRunsTheJobAfterTheOtherOwnerOutlastsTheInitialRetry()
    {
        var project = _projects.CopyProjectFile();
        using var occupying = JobRunnerHost.ForRoot(_root, _ownerNamespace);
        Assert.True(occupying.TryAcquireOwnership());
        using var competing = JobRunnerHost.ForRoot(_root, _ownerNamespace);
        Assert.False(competing.TryAcquireOwnership());

        var run = await Cli(project);
        Assert.True(run.ExitCode == 0, run.Error);
        var jobId = JobProgress.LatestJobId(project, "source-index") ?? string.Empty;
        Assert.False(string.IsNullOrWhiteSpace(jobId));
        await WaitForWakeWaiter(occupying.OwnerName, project, jobId, run.Error);
        Assert.Equal(JobStatus.Queued, JobProgress.Read(project, jobId).Status);

        occupying.Dispose();

        var completed = JobProgress.WaitUntilFinished(project, jobId, "The kicked runner's Baseline refresh");
        Assert.Equal(JobStatus.Completed, completed.Status);
    }

    [Fact]
    public async Task TwoRunnersStartedTogetherOnOneRootLeaveExactlyOneOwner()
    {
        var options = new JobRunnerLaunchOptions(_root, null)
        {
            // The owner must still be running when a slow second launch asks, and the test kills both itself.
            OwnerNamespace = _ownerNamespace, IdleTimeout = Wait.Scaled(TimeSpan.FromMinutes(5)),
            WorkerExecutable = BuildOutput.Worker,
        };
        var wake = Path.Combine(_root, "absent.fwdata");
        var runners = Enumerable.Range(0, 2).Select(_ => StartRunner(options, wake)).ToArray();
        try
        {
            var first = await Task.WhenAll(runners.Select(runner => Wait.Bound(
                runner.StandardOutput.ReadLineAsync(), "a runner printed its first line", TimeSpan.FromSeconds(60))));

            Assert.Equal(1, first.Count(line => line is not null && line.StartsWith("existing runner:", StringComparison.Ordinal)));
            Assert.Equal(1, first.Count(line => !string.IsNullOrWhiteSpace(line) &&
                !line.StartsWith("existing runner:", StringComparison.Ordinal)));
        }
        finally
        {
            foreach (var runner in runners)
            {
                try { if (!runner.HasExited) runner.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                runner.Dispose();
            }
        }
    }

    // Starts a runner with the arguments the launcher gives one, so two launches race as two commands would.
    private static Process StartRunner(JobRunnerLaunchOptions options, string wakeProject)
    {
        var start = new ProcessStartInfo(options.WorkerExecutable!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, CreateNoWindow = true,
        };
        foreach (var argument in ProcessRunnerLauncher.LaunchArguments(options)) start.ArgumentList.Add(argument);
        start.ArgumentList.Add(RunnerOptions.WakeProjectArgument);
        start.ArgumentList.Add(wakeProject);
        return Process.Start(start)!;
    }

    [Fact]
    public async Task ACapturingCallerGetsEndOfFileWithoutWaitingForTheRunnerItKicked()
    {
        var project = _projects.CopyProjectFile();
        using var occupying = JobRunnerHost.ForRoot(_root, _ownerNamespace);
        Assert.True(occupying.TryAcquireOwnership());

        var run = await Cli(project);

        Assert.True(run.ExitCode == 0, run.Error);
        var jobId = JobProgress.LatestJobId(project, "source-index")!;
        Assert.Equal(JobStatus.Queued, JobProgress.Read(project, jobId).Status);
        occupying.Dispose();
        var completed = JobProgress.WaitUntilFinished(project, jobId, "The capturing caller's Baseline refresh");
        Assert.Equal(JobStatus.Completed, completed.Status);
    }

    // The harness ends the CLI's process group when it exits, so the runner must never have been in it.
    [Fact]
    public async Task AKickedRunnerSurvivesTheCliExitingBeforeItHasDetached()
    {
        if (HostPlatform.IsWindows) return;
        var project = _projects.CopyProjectFile();
        var tools = Path.Combine(_root, "tools");
        Directory.CreateDirectory(tools);
        var marker = Path.Combine(_root, "runner-started");
        var worker = Path.Combine(tools, "fake-worker");
        File.WriteAllText(worker, "#!/bin/sh\necho started > '" + marker + "'\n");
        File.SetUnixFileMode(worker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var options = new JobRunnerLaunchOptions(_root, null) { OwnerNamespace = _ownerNamespace, WorkerExecutable = worker };
        var start = CliProcess.Start(options, "baseline", "capture", "--project", project);
        start.Environment.Remove(MotifSettings.SuppressKick);
        var run = await TestChildren.RunAsync(start, CliBound);
        Assert.True(run.ExitCode == 0, run.Error);

        await Wait.UntilAsync(() => File.Exists(marker), "The runner the CLI kicked starts after the CLI has exited",
            detail: () => "runner log " + LatestRunnerLog());
    }

    private Task WaitForWakeWaiter(string ownerName, string project, string jobId, string stderr)
    {
        var name = ownerName + ".WakeWaiter";
        return Wait.UntilAsync(() =>
        {
            // A fresh namespace lets us observe the waiter without competing for its one acquisition attempt.
            if (!HostPlatform.IsWindows) return File.Exists(MachineScope.GetLockPath(name, machineWide: false));
            if (!Mutex.TryOpenExisting(name, out var waiter)) return false;
            waiter.Dispose();
            return true;
        }, "The kicked runner waits beyond its initial ownership retry window", detail: () => KickState(ownerName, project, jobId, stderr));
    }

    private string LatestRunnerLog()
    {
        var folder = Path.Combine(_root, "runner-logs");
        var newest = Directory.Exists(folder)
            ? new DirectoryInfo(folder).GetFiles("runner-*.log").OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault()
            : null;
        return newest is null ? "none" : RunnerStartLog.Describe(newest.FullName);
    }

    // Only what the product reports: the job, the runner's own start log and the lock folder.
    private string KickState(string ownerName, string project, string jobId, string stderr)
    {
        var lockFolder = Path.GetDirectoryName(MachineScope.GetLockPath(ownerName, machineWide: false))!;
        var locks = Directory.Exists(lockFolder) ? string.Join(", ", Directory.GetFileSystemEntries(lockFolder)) : "absent";
        return stderr + "\njob " + JobProgress.Read(project, jobId).Status + "\nrunner log " +
            LatestRunnerLog() + "\nlocks in " + lockFolder + ": " + locks;
    }

    private async Task<CliProcessResult> Cli(string project)
    {
        var options = new JobRunnerLaunchOptions(_root, null) { OwnerNamespace = _ownerNamespace };
        var start = CliProcess.Start(options, "baseline", "capture", "--project", project);
        start.Environment[RunnerOptions.IdleVariable] = "2";
        start.Environment.Remove(MotifSettings.SuppressKick);
        return await TestChildren.RunAsync(start, CliBound);
    }

    private static readonly TimeSpan CliBound = Wait.Scaled(TimeSpan.FromMinutes(2));


    public void Dispose()
    {
        // A killed runner may still hold a file for a moment, so deleting waits for it to let go.
        Wait.For(() =>
        {
            try { Directory.Delete(_root, true); return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }, TimeSpan.FromSeconds(5));
    }
}
