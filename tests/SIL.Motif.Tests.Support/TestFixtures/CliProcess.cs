using SIL.Motif.Host;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Starts Motif CLI processes with the same isolated runner configuration across test projects.</summary>
public static class CliProcess
{
    // A hang guard, not a speed check: a loaded machine runs a real CLI slowly, so it is long and scaled.
    private static readonly TimeSpan Timeout = Wait.Scaled(TimeSpan.FromMinutes(5));

    public static ProcessStartInfo CreateStartInfo(
        string workerRoot, string? parserPath, bool developerCommands, params string[] arguments)
    {
        var start = new ProcessStartInfo(BuildOutput.Cli)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.Environment.Remove("ICU_DATA");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment[MotifSettings.WorkerRoot] = workerRoot;
        start.Environment[PanGlossExecutable.PathVariable] = parserPath ?? FakeParser.ExecutablePath;
        start.Environment.Remove(MotifSettings.DeveloperCommands);
        start.Environment.Remove(CommandSurfacePolicy.AutonomousEnvironmentVariable);
        if (developerCommands)
            start.Environment[MotifSettings.DeveloperCommands] = "1";
        start.Environment.Remove("FAKE_PANGLOSS_BEHAVIOUR_PATH");
        IsolateSlots(start);
        return start;
    }

    /// <summary>
    /// Gives the CLI runs on one worker root their own machine scope, so no other test's parse makes them print a wait
    /// notice while a CLI and the Worker it starts, or a later CLI run on the same root, still share every lock; a start
    /// that already names a different scope keeps it.
    /// </summary>
    public static void IsolateSlots(ProcessStartInfo start)
    {
        var inherited = Environment.GetEnvironmentVariable(MotifSettings.MachineScope);
        if (start.Environment.TryGetValue(MotifSettings.MachineScope, out var named) && named != inherited)
            return;
        // Runs on one root the test chose belong to that test, so the root stands for it; any other run is alone.
        var identity = start.Environment.TryGetValue(MotifSettings.WorkerRoot, out var root) && !string.IsNullOrWhiteSpace(root)
            && root != Environment.GetEnvironmentVariable(MotifSettings.WorkerRoot)
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root))))[..12]
            : Guid.NewGuid().ToString("N")[..12];
        start.Environment[MotifSettings.MachineScope] = inherited + "-" + identity;
    }

    public static Task<CliProcessResult> RunAsync(
        string workerRoot, string? parserPath, bool developerCommands, params string[] arguments) =>
        RunStartedAsync(CreateStartInfo(workerRoot, parserPath, developerCommands, arguments));

    /// <summary>Runs the CLI without the detached background runner a successful verb would kick.</summary>
    public static Task<CliProcessResult> RunWithoutRunnerAsync(
        string workerRoot, string? parserPath, bool developerCommands, params string[] arguments)
    {
        var start = CreateStartInfo(workerRoot, parserPath, developerCommands, arguments);
        start.Environment[MotifSettings.SuppressKick] = "1";
        return RunStartedAsync(start);
    }

    private static Task<CliProcessResult> RunStartedAsync(ProcessStartInfo start)
    {
        IsolateSlots(start);
        return TestChildren.RunAsync(start, Timeout);
    }

    /// <summary>Builds a CLI process using the supplied runner and arguments.</summary>
    /// <param name="runner">The worker and parser settings for the test project.</param>
    /// <param name="arguments">The verb and its arguments.</param>
    /// <returns>A redirected process start with developer commands disabled.</returns>
    public static ProcessStartInfo Start(JobRunnerLaunchOptions runner, params string[] arguments)
    {
        var start = new ProcessStartInfo(BuildOutput.Cli)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment[MotifSettings.WorkerRoot] = runner.Root;
        start.Environment[MotifSettings.WorkerExecutable] = runner.WorkerExecutable;
        start.Environment[PanGlossExecutable.PathVariable] = runner.ParserPath;
        start.Environment[RunnerOptions.NamespaceVariable] = runner.OwnerNamespace;
        start.Environment[RunnerOptions.IdleVariable] = "1";
        start.Environment.Remove(MotifSettings.DeveloperCommands);
        start.Environment.Remove(CommandSurfacePolicy.AutonomousEnvironmentVariable);
        IsolateSlots(start);
        return start;
    }

    /// <summary>Runs a redirected CLI process and returns its exit code and both output streams.</summary>
    /// <param name="start">The CLI process to run.</param>
    /// <returns>The process exit code, standard output, and standard error.</returns>
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(ProcessStartInfo start)
    {
        IsolateSlots(start);
        var run = await TestChildren.RunAsync(start, Timeout);
        return (run.ExitCode, run.Output, run.Error);
    }

    /// <summary>Starts a worker after the CLI has queued a pending-change Dry Run.</summary>
    /// <param name="projectPath">The project whose queue the CLI populated.</param>
    /// <param name="options">The isolated worker settings.</param>
    /// <param name="cli">The running CLI process to monitor.</param>
    /// <returns>The worker process that drains the queued job.</returns>
    public static async Task<Process> StartQueuedWorkerAsync(
        string projectPath, JobRunnerLaunchOptions options, Process cli) =>
        await TryStartQueuedWorkerAsync(projectPath, options, cli) ?? throw new InvalidOperationException(
            $"The CLI exited with {cli.ExitCode} before queueing a Dry Run for pending changes.");

    /// <summary>
    /// Starts the isolated worker once the CLI queues a Dry Run, or returns null when the CLI exits without
    /// queueing one, leaving its exit code for the caller to judge.
    /// </summary>
    /// <param name="projectPath">The FieldWorks project whose job store is polled.</param>
    /// <param name="options">The isolated worker settings.</param>
    /// <param name="cli">The running CLI process to monitor.</param>
    /// <returns>The worker process that drains the queued job, or null when none was queued.</returns>
    public static async Task<Process?> TryStartQueuedWorkerAsync(
        string projectPath, JobRunnerLaunchOptions options, Process cli)
    {
        while (!cli.HasExited)
        {
            using var database = ProjectMotifDatabase.Open(projectPath);
            if (new JobRepository(database).ListActive().Any(job => job.Kind == JobCommands.DryRunKind))
            {
                var start = new ProcessStartInfo(options.WorkerExecutable!) { UseShellExecute = false };
                foreach (var argument in ProcessRunnerLauncher.LaunchArguments(options))
                    start.ArgumentList.Add(argument);
                return Process.Start(start)!;
            }
            await Task.Delay(20);
        }
        return null;
    }

}

public sealed record CliProcessResult(int ExitCode, string Output, string Error)
{
    public string FailureDetails =>
        $"CLI exited {ExitCode}.{Environment.NewLine}Standard error:{Environment.NewLine}{Error}" +
        $"{Environment.NewLine}Standard output:{Environment.NewLine}{Output}";
}
