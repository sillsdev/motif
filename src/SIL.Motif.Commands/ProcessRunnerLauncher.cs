using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Processes;
using SIL.Motif.Contract.Settings;
using WorkerRunnerOptions = SIL.Motif.Worker.RunnerOptions;
using WorkerRunnerIdentity = SIL.Motif.Worker.RunnerIdentity;

namespace SIL.Motif.Commands;

/// <summary>
/// Starts the job runner process after a verb enqueues durable work, so a pseudo-daemon that idled out is
/// woken again rather than left stopped until someone happens to start it by hand.
/// </summary>
/// <remarks>
/// No protocol exists between this and the runner it starts (ADR 0018 decision 5): the two rendezvous
/// through nothing but the named ownership mutex the runner already guards itself with, so spawning is
/// unconditional — an already-alive runner makes this a no-op, and keeps its own settings — and
/// best-effort: a runner that cannot start leaves the row queued for the next enqueue to wake instead of
/// failing the one that just queued it, and says why through the warning callback. Every runner setting in <see cref="Options"/> travels as a launch
/// argument, pinned by `EveryRunnerSettingTravelsAsALaunchArgumentAndTheExecutableDoesNot`. The runner prefers
/// an argument over its environment, pinned by `ExplicitArgumentsSelectTheRootParserNamespaceIdleAndLease`.
/// <see cref="JobRunnerLaunchOptions.WorkerExecutable"/> is not a runner setting: it chooses the executable
/// to start, and a configured one that does not exist starts nothing and warns, pinned by
/// `AConfiguredRunnerThatDoesNotExistIsNotStartedAndSaysSo`.
/// </remarks>
public sealed class ProcessRunnerLauncher : IJobRunnerLauncher
{
    public ProcessRunnerLauncher(JobRunnerLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Root);
        Options = options;
    }

    public JobRunnerLaunchOptions Options { get; }

    /// <summary>The start log of the runner this process launched last, so a stalled wait names that runner's trace and never an older one.</summary>
    internal static string? LastStartLog { get; private set; }

    /// <summary>
    /// The launcher a process's environment selects: <see cref="JobRunnerLaunchOptions.FromEnvironment"/>,
    /// or one that starts nothing when <see cref="MotifSettings.SuppressKick"/> is set.
    /// </summary>
    public static IJobRunnerLauncher FromEnvironment()
    {
        var options = JobRunnerLaunchOptions.FromEnvironment();
        return string.IsNullOrEmpty(MotifSettings.Text(MotifSettings.SuppressKick))
            ? new ProcessRunnerLauncher(options)
            : new NoRunnerLauncher(options);
    }

    /// <summary>The runner executable <see cref="MotifSettings.WorkerExecutable"/> names, or <see langword="null"/>.</summary>
    public static string? ConfiguredExecutable()
    {
        var configured = MotifSettings.Text(MotifSettings.WorkerExecutable);
        return string.IsNullOrWhiteSpace(configured) ? null : configured;
    }

    /// <summary>Spawns the runner with this launcher's settings.</summary>
    /// <remarks>
    /// The caller's output pipes are not kept open until the runner idles out, pinned by
    /// `ACapturingCallerGetsEndOfFileWithoutWaitingForTheRunnerItKicked`, and a caller's lock dies with the caller, pinned by
    /// `ALaunchedRunnerDoesNotInheritALockTheCallerHolds`; the child-process module owns both.
    /// </remarks>
    public void Start(string projectPath, Action<string>? reportWarning = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        if (WorkerRunnerIdentity.StaleWarning(Options.Root) is { } stale)
            reportWarning?.Invoke(stale);
        var executable = Locate(Options.WorkerExecutable);
        if (executable is null)
        {
            reportWarning?.Invoke("warning: no background runner was started: " + (Options.WorkerExecutable is { } named
                ? $"the configured runner '{named}' does not exist"
                : $"SIL.Motif.Worker was not found beside '{AppContext.BaseDirectory}'") +
                ". Queued work stays queued until a runner starts; run `SIL.Motif.Worker` by hand or reinstall Motif.");
            return;
        }

        var arguments = LaunchArguments(Options).Append(WorkerRunnerOptions.WakeProjectArgument).Append(projectPath).ToList();
        var log = RunnerStartLog.Allocate(Options.Root);
        var spec = new ProcessSpec(executable, arguments)
        {
            Environment = ProcessEnvironment.Inherit, EnvironmentRemove = ["ICU_DATA"],
            EnvironmentSet = log is null ? null : new Dictionary<string, string> { [SIL.Motif.Contract.Settings.MotifSettings.RunnerStartLog.Name] = log },
        };
        if (log is not null) LastStartLog = log;
        // Reported, not thrown: the enqueue already succeeded, and the next enqueue will kick again.
        if (DetachedChild.Start(spec, log) is { } failure)
            reportWarning?.Invoke("warning: could not start the background runner (" + failure +
                "). Queued work will run once one is started.");
    }

    /// <summary>The arguments a launched runner is started with.</summary>
    /// <remarks>
    /// <see cref="WorkerRunnerOptions.Read"/> reads every runner setting in <paramref name="options"/> back from
    /// them, and <see cref="JobRunnerLaunchOptions.WorkerExecutable"/> is not among them, pinned by
    /// `EveryRunnerSettingTravelsAsALaunchArgumentAndTheExecutableDoesNot`.
    /// </remarks>
    public static IEnumerable<string> LaunchArguments(JobRunnerLaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return LaunchArgumentsOf(options);
    }

    private static IEnumerable<string> LaunchArgumentsOf(JobRunnerLaunchOptions options)
    {
        yield return WorkerRunnerOptions.RootArgument;
        yield return options.Root;
        if (options.ParserPath is { } parserPath)
        {
            yield return WorkerRunnerOptions.ParserArgument;
            yield return parserPath;
        }
        else
        {
            yield return WorkerRunnerOptions.NoParserArgument;
        }
        if (options.OwnerNamespace is { } ownerNamespace)
        {
            yield return WorkerRunnerOptions.NamespaceArgument;
            yield return ownerNamespace;
        }
        if (options.IdleTimeout is { } idle)
        {
            yield return WorkerRunnerOptions.IdleArgument;
            yield return Milliseconds(idle);
        }
        if (options.Lease is { } lease)
        {
            yield return WorkerRunnerOptions.LeaseArgument;
            yield return Milliseconds(lease);
        }
    }

    private static string Milliseconds(TimeSpan value) =>
        ((long)Math.Ceiling(value.TotalMilliseconds)).ToString(CultureInfo.InvariantCulture);

    private static string? Locate(string? configured)
    {
        if (configured is not null)
            return File.Exists(configured) ? configured : null;

        var fileName = InstallLayout.ExecutableName("SIL.Motif.Worker");

        // Beside the host, built or published alike: one artifact, one version (ADR 0018 decision 4).
        var sibling = Path.Combine(AppContext.BaseDirectory, fileName);
        return File.Exists(sibling) ? sibling : null;
    }
}
