using SIL.Motif.Host;
using System.Diagnostics;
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

    /// <summary>A bare CLI start with a worker root of its own under the test run's swept folder, so no parallel test's CLI shares its PanGloss slot or runner.</summary>
    public static ProcessStartInfo NewStart()
    {
        var start = new ProcessStartInfo(BuildOutput.Cli);
        start.Environment[MotifSettings.WorkerRoot] = Path.Combine(
            Path.GetFullPath(Environment.GetEnvironmentVariable(MotifSettings.WorkerRoot)
                ?? throw new InvalidOperationException("The test run has no worker root for a CLI start to live under.")),
            "start-" + Guid.NewGuid().ToString("N"));
        return start;
    }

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
        return start;
    }

    public static Task<CliProcessResult> RunAsync(
        string workerRoot, string? parserPath, bool developerCommands, params string[] arguments) =>
        RunStartedAsync(CreateStartInfo(workerRoot, parserPath, developerCommands, arguments));

    /// <summary>Runs the CLI with extra environment variables set.</summary>
    public static Task<CliProcessResult> RunWithEnvironmentAsync(
        string workerRoot, IReadOnlyDictionary<string, string> environment, params string[] arguments)
    {
        var start = CreateStartInfo(workerRoot, null, false, arguments);
        foreach (var (name, value) in environment) start.Environment[name] = value;
        return RunStartedAsync(start);
    }

    /// <summary>
    /// Makes the start run the CLI under the fault host with the named faults set (for example <c>--no-runner</c> or
    /// <c>--worker-exe</c> and a path); the product never reads a test switch from its environment.
    /// </summary>
    /// <remarks>May be called more than once, before or after the arguments are added.</remarks>
    public static ProcessStartInfo UnderFaultHost(ProcessStartInfo start, params string[] faults)
    {
        if (start.FileName != BuildOutput.FaultHost)
        {
            start.FileName = BuildOutput.FaultHost;
            if (string.IsNullOrEmpty(start.Arguments)) start.ArgumentList.Insert(0, "--");
            else start.Arguments = "-- " + start.Arguments;
        }

        if (string.IsNullOrEmpty(start.Arguments))
        {
            var at = start.ArgumentList.IndexOf("--");
            foreach (var fault in faults) start.ArgumentList.Insert(at++, fault);
        }
        else
            start.Arguments = string.Join(' ', faults.Select(fault => '"' + fault + '"')) + ' ' + start.Arguments;
        return start;
    }

    /// <summary>
    /// Makes the runner this CLI start also run under the fault host with the named faults; the CLI runs under it too, as
    /// the faults reach the runner through the fault host's own variable and not through the product's environment.
    /// </summary>
    public static ProcessStartInfo RunnerUnderFaultHost(ProcessStartInfo start, params string[] faults)
    {
        start.Environment[FaultHostWorkerFaultsVariable] = string.Join('\n', faults);
        return UnderFaultHost(start, "--worker-exe", BuildOutput.FaultHost);
    }

    private const string FaultHostWorkerFaultsVariable = "FAULT_HOST_WORKER_FAULTS";

    /// <summary>Runs the CLI without the detached background runner a successful verb would kick.</summary>
    public static Task<CliProcessResult> RunWithoutRunnerAsync(
        string workerRoot, string? parserPath, bool developerCommands, params string[] arguments)
    {
        var start = CreateStartInfo(workerRoot, parserPath, developerCommands, arguments);
        UnderFaultHost(start, "--no-runner");
        return RunStartedAsync(start);
    }

    /// <summary>Runs the CLI with extra environment variables set and without the detached background runner.</summary>
    public static Task<CliProcessResult> RunWithoutRunnerAsync(
        string workerRoot, IReadOnlyDictionary<string, string> environment, params string[] arguments)
    {
        var start = CreateStartInfo(workerRoot, null, false, arguments);
        foreach (var (name, value) in environment) start.Environment[name] = value;
        UnderFaultHost(start, "--no-runner");
        return RunStartedAsync(start);
    }

    private static Task<CliProcessResult> RunStartedAsync(ProcessStartInfo start)
    {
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
        start.Environment[PanGlossExecutable.PathVariable] = runner.ParserPath;
        start.Environment[RunnerOptions.NamespaceVariable] = runner.OwnerNamespace;
        if (runner.WorkerExecutable is { } worker && worker != BuildOutput.Worker) UnderFaultHost(start, "--worker-exe", worker);
        start.Environment[RunnerOptions.IdleVariable] = "1";
        start.Environment.Remove(MotifSettings.DeveloperCommands);
        start.Environment.Remove(CommandSurfacePolicy.AutonomousEnvironmentVariable);
        return start;
    }

    /// <summary>Runs a redirected CLI process and returns its exit code and both output streams.</summary>
    /// <param name="start">The CLI process to run.</param>
    /// <param name="deadline">How long it may run before it is killed with its group and the call throws; null for the scaled hang guard.</param>
    /// <returns>The process exit code, standard output, and standard error.</returns>
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        ProcessStartInfo start, TimeSpan? deadline = null)
    {
        var run = await TestChildren.RunAsync(start, deadline ?? Timeout);
        return (run.ExitCode, run.Output, run.Error);
    }

    /// <summary>As <see cref="RunAsync(ProcessStartInfo, TimeSpan?)"/>, for a test that cannot await.</summary>
    public static CliProcessResult Run(ProcessStartInfo start, TimeSpan? deadline = null) =>
        TestChildren.Run(start, deadline ?? Timeout);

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
