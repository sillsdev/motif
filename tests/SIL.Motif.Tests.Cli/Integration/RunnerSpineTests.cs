using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Cli;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Integration;

/// <summary>
/// One real <c>motif</c> process queues work, one real runner process does it, and a third process reads
/// the result — coordinating through nothing but the paired database.
/// </summary>
/// <remarks>
/// Every other suite covers a seam. This covers whether the product runs: two executables that have never
/// met, a job that has never been claimed, and a Baseline barrier that has never been constructed outside
/// a test. It is slow by the standards of this suite and cheap by the standards of what it replaces —
/// finding out after shipping.
/// </remarks>
[Trait("MotifTestLevel", "Integration")]
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class RunnerSpineTests : IDisposable
{
    private readonly PristineProjectFixture _projects;
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-spine-" + Guid.NewGuid().ToString("N"));
    private readonly string _ownerNamespace = "motif-spine-" + Guid.NewGuid().ToString("N");
    private readonly List<Process> _started = new();
    private readonly System.Collections.Concurrent.ConcurrentBag<string> _log = new();

    public RunnerSpineTests(PristineProjectFixture projects)
    {
        _projects = projects;
        Directory.CreateDirectory(_root);
    }

    [Trait("Quarantine", "#632")]
    [Fact]
    public void AQueuedJobIsClaimedAndCompletedByARealRunnerProcess()
    {
        var project = _projects.CopyProjectFile();

        var jobId = QueueJob(project);
        Assert.False(string.IsNullOrWhiteSpace(jobId));
        Assert.Equal("queued", StatusOf(project, jobId));

        RunRunnerToCompletion((project, jobId));

        // The row moved because a different process moved it; nothing in this one touched the queue.
        Assert.NotEqual("queued", StatusOf(project, jobId));
        Assert.NotEqual("running", StatusOf(project, jobId));
        // A completed refresh that published nothing is the failure a job status cannot show.
        Assert.True(PublishedBaselineCount(project) == 1,
            $"Expected one published Baseline, found {PublishedBaselineCount(project)}. " +
            $"Job: {StatusOf(project, jobId)} — {ResultOf(project, jobId)}");
    }

    /// <summary>
    /// The reason Task 8 exists: one runner started with no project of its own must sweep every project
    /// the CLI has pointed it at, not just the first one asked about. Two Known projects, one job queued
    /// in each, one runner — both must reach terminal.
    /// </summary>
    [Fact]
    public void TwoQueuedJobsInTwoDifferentProjectsBothReachTerminalThroughOneRunnerSweep()
    {
        var first = _projects.CopyProjectFile();
        var second = _projects.CopyProjectFile();
        KnownProjectTestSetup.AssignUniqueTag(_root, first, Path.GetFileNameWithoutExtension(first));
        KnownProjectTestSetup.AssignUniqueTag(_root, second, Path.GetFileNameWithoutExtension(second));

        // Registered in this order, but nothing here says the sweep must visit them in this order.
        var secondJobId = QueueJob(second);
        var firstJobId = QueueJob(first);
        Assert.False(string.IsNullOrWhiteSpace(firstJobId));
        Assert.False(string.IsNullOrWhiteSpace(secondJobId));

        RunRunnerToCompletion((first, firstJobId), (second, secondJobId));

        Assert.True(StatusOf(first, firstJobId) != "queued" && StatusOf(second, secondJobId) != "queued",
            "A job was never claimed. Runner said: " + string.Join(" | ", _log));
        Assert.NotEqual("running", StatusOf(first, firstJobId));
        Assert.NotEqual("running", StatusOf(second, secondJobId));
        Assert.True(PublishedBaselineCount(first) == 1,
            $"Project 1 expected one published Baseline, found {PublishedBaselineCount(first)}. " +
            $"Job: {StatusOf(first, firstJobId)} — {ResultOf(first, firstJobId)}");
        Assert.True(PublishedBaselineCount(second) == 1,
            $"Project 2 expected one published Baseline, found {PublishedBaselineCount(second)}. " +
            $"Job: {StatusOf(second, secondJobId)} — {ResultOf(second, secondJobId)}");
    }

    /// The job's own record of why it failed; no verb surfaces ResultJson yet.
    private static string ResultOf(string project, string jobId) =>
        Scalar(project, "SELECT ResultJson FROM Jobs WHERE JobId = '" + jobId + "';")?.ToString() ?? "(none)";

    /// Reads the Baselines table directly: no verb reports it yet, and the job status cannot.
    private static int PublishedBaselineCount(string project)
    {
        var database = Path.Combine(Path.GetDirectoryName(project)!,
            Path.GetFileNameWithoutExtension(project) + ".motif.db");
        if (!File.Exists(database)) return 0;
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Baselines;";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static object? Scalar(string project, string sql)
    {
        var database = Path.Combine(Path.GetDirectoryName(project)!,
            Path.GetFileNameWithoutExtension(project) + ".motif.db");
        if (!File.Exists(database)) return null;
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    [Fact]
    public void AKilledRunnerLeavesItsJobReclaimableRatherThanStranded()
    {
        var project = _projects.CopyProjectFile();
        var jobId = KillARunnerMidJob(project);
        // The dead runner cannot renew, so its one-second lease has lapsed by the time this returns.
        Thread.Sleep(1500);

        RunRunnerToCompletion((project, jobId));

        var final = Show(project, jobId);
        Assert.NotEqual("queued", final.Status);
        Assert.NotEqual("running", final.Status);
        // Only ClaimNext taking an expired lease increments this, so it is what proves a reclaim.
        Assert.True(final.Attempt > 1, $"Expected a reclaimed attempt, saw attempt {final.Attempt}.");
    }

    /// <summary>
    /// ADR 0018 decision 6's "must not simply fail" for a Dry Run job against a project with no
    /// published Baseline, driven by the real runner rather than a direct handler call — and Task 8's
    /// two inherited findings closed together: parking asks for the Baseline it needs (a
    /// <c>baseline-refresh</c> the sweep enqueues on its own), and once that publishes, the parked row
    /// is claimable again and runs to completion. The runner is awaited to exit rather than killed,
    /// because a project with a permanently parked row would be the one thing that never lets it.
    /// </summary>
    [Fact]
    public void ADryRunJobAgainstAProjectWithNoPublishedBaselineParksThenRunsOnceTheSweepRefreshesTheBaseline()
    {
        var project = _projects.CopyProjectFile();
        var target = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_projects.Seed.FirstSenseId).Value;
        Assert.Equal(0, Cli($"new --project \"{project}\" --draft d").ExitCode);
        Assert.Equal(0, Cli(
            $"add-set-gloss --project \"{project}\" --draft d --target {target} --ws en --text hello").ExitCode);
        Assert.Equal(0, Cli($"label --project \"{project}\" --draft d \"a label\"").ExitCode);
        Assert.True(DraftRationale.Write(project, SIL.Motif.Host.MotifProductVersion.CurrentText, "d", "a rationale")
            .Succeeded);
        var finalized = Cli($"finalize --project \"{project}\" --draft d");
        Assert.Equal(0, finalized.ExitCode);
        var proposalId = ExtractProposalId(finalized.Output);

        var jobId = Cli($"dry-run --project \"{project}\" {proposalId}").Output.Trim();
        Assert.False(string.IsNullOrWhiteSpace(jobId));
        Assert.Equal("queued", StatusOf(project, jobId));

        var runner = StartRunner(leaseSeconds: 30);
        var sawWaitingForBaseline = false;
        var final = JobProgress.WaitUntil(project, jobId,
            job => job.Status is JobStatus.CompletedDryRunOnly or JobStatus.Failed or JobStatus.Cancelled,
            "The parked Dry Run", job => sawWaitingForBaseline |= job.Status == JobStatus.WaitingForBaseline);

        Assert.True(sawWaitingForBaseline, "The job never parked at waiting-for-baseline.");
        Assert.Equal(JobStatus.CompletedDryRunOnly, final.Status);

        // No permanently parked row remains, so the runner idles out and exits on its own — never killed.
        Assert.True(runner.WaitForExit((int)Wait.Scaled(TimeSpan.FromMinutes(30)).TotalMilliseconds),
            "The runner did not exit on its own. Runner said: " + string.Join(" | ", _log));
    }

    private static string ExtractProposalId(string finalizeOutput)
    {
        const string marker = "-> Proposal ";
        var start = finalizeOutput.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Could not find '" + marker + "' in finalize output: " + finalizeOutput);
        start += marker.Length;
        var end = finalizeOutput.IndexOf(' ', start);
        return finalizeOutput.Substring(start, end - start);
    }

    /// Kills a runner while it holds a refresh; a round the sub-second refresh outran is requeued.
    private string KillARunnerMidJob(string project)
    {
        const int rounds = 5;
        for (var round = 1; round <= rounds; round++)
        {
            var jobId = QueueJob(project);
            // Killing before it claims would prove nothing, so wait until the row is genuinely held.
            var runner = StartRunner(leaseSeconds: 1);
            JobProgress.WaitUntil(project, jobId,
                job => job.Status == JobStatus.Running || JobStateMachine.IsTerminal(job.Status),
                "The runner claiming the refresh; runner said: " + string.Join(" | ", _log));
            Kill(runner);
            if (StatusOf(project, jobId) == "running") return jobId;
        }
        throw new Xunit.Sdk.XunitException(
            $"The runner finished the refresh before the kill landed, {rounds} rounds in a row.");
    }

    // Each job is awaited by its progress; only then is the runner, idle by then, bounded to exit.
    private void RunRunnerToCompletion(params (string Project, string JobId)[] jobs)
    {
        var runner = StartRunner(leaseSeconds: 30);
        foreach (var (project, jobId) in jobs)
            JobProgress.WaitUntilFinished(project, jobId, "The runner's job in " + Path.GetFileName(project));
        if (!runner.WaitForExit((int)Wait.Scaled(TimeSpan.FromMinutes(30)).TotalMilliseconds))
        {
            try { runner.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            Assert.Fail("The runner did not exit. Runner said: " + string.Join(" | ", _log));
        }
    }

    /// Starts the runner with no project of its own; it sweeps whatever the CLI has already made Known.
    private Process StartRunner(int leaseSeconds)
    {
        var executable = BuildOutput.Worker;
        Assert.True(File.Exists(executable), "The runner was not built: " + executable);
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--idle-ms");
        start.ArgumentList.Add("500");
        start.Environment[RunnerOptions.RootVariable] = _root;
        start.Environment[RunnerOptions.NamespaceVariable] = _ownerNamespace;
        start.Environment[RunnerOptions.LeaseVariable] = leaseSeconds.ToString();
        var process = Process.Start(start)!;
        _started.Add(process);
        // Drained on background threads: an unread pipe that fills would block the runner mid-job.
        _ = Task.Run(() => _log.Add("out: " + process.StandardOutput.ReadToEnd()));
        _ = Task.Run(() => _log.Add("err: " + process.StandardError.ReadToEnd()));
        return process;
    }

    private string StatusOf(string project, string jobId) => Show(project, jobId).Status;

    private JobView Show(string project, string jobId)
    {
        var shown = Cli($"jobs show {jobId} --project \"{project}\" --json");
        Assert.True(shown.ExitCode == 0,
            $"jobs show exited {shown.ExitCode}. Output: {shown.Output} Error: {shown.Error} Runner said: " + string.Join(" | ", _log));
        using var document = JsonDocument.Parse(shown.Output);
        return new JobView(document.RootElement.GetProperty("status").GetString()!,
            document.RootElement.GetProperty("attempt").GetInt32());
    }

    private sealed record JobView(string Status, int Attempt);

    private static bool Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); process.WaitForExit((int)Wait.Scaled(TimeSpan.FromMinutes(2)).TotalMilliseconds); }
        catch (InvalidOperationException) { }
        return true;
    }

    /// Runs the real CLI against this test's own isolated runner root, the one <see cref="StartRunner"/> uses too.
    // A Baseline capture queues the Source index job the runner then claims.
    private string QueueJob(string project)
    {
        var capture = Cli($"baseline capture --project \"{project}\"");
        Assert.True(capture.ExitCode == 0, capture.Error);
        return JobProgress.LatestJobId(project, "source-index") ?? throw new InvalidOperationException("No job was queued.");
    }

    private CliRun Cli(string arguments)
    {
        var executable = BuildOutput.Cli;
        var start = new ProcessStartInfo(executable)
        {
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment[RunnerOptions.RootVariable] = _root;
        // This suite starts and manages its own runners explicitly; RunnerKickRaceTests covers the kick itself.
        start.Environment[ProcessRunnerLauncher.SuppressVariable] = "1";
        using var process = Process.Start(start)!;
        // Both pipes drain concurrently: a sequential read deadlocks past the pipe buffer.
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();
        Assert.True(process.WaitForExit((int)Wait.Scaled(TimeSpan.FromMinutes(30)).TotalMilliseconds),
            "The CLI process did not exit within 30 minutes (scaled by MOTIF_TEST_DEADLINE_SCALE).");
        return new CliRun(process.ExitCode, output, error);
    }

    private sealed record CliRun(int ExitCode, string Output, string Error);

    public void Dispose()
    {
        foreach (var process in _started)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }
}
