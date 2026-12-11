using System;
using System.Globalization;
using System.IO;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Worker;

/// <summary>What one job runner process was told about where to work and how long to hold a job.</summary>
/// <remarks>
/// Launch arguments configure the runner that a launch starts, and win over the environment, which stays
/// the default for a runner started by hand. One owner serves a user and root: a launch that finds that
/// owner's runner starts nothing, and the running one keeps the settings it started with.
/// <see cref="Read"/> and <see cref="ResolveRoot"/> consult the environment, pinned by
/// `ResolveRootAndReadTakeTheRootVariable`, and an argument wins over it, pinned by
/// `ExplicitArgumentsSelectTheRootParserNamespaceIdleAndLease`. Options built in code carry exactly what they
/// are given, pinned by `OptionsBuiltInCodeReadNothingFromTheEnvironment`.
/// </remarks>
public sealed record RunnerOptions
{
    /// <summary>Explicitly selects the root directory for a launched process.</summary>
    public const string RootArgument = "--root";

    /// <summary>Explicitly selects the parser for a launched process.</summary>
    public const string ParserArgument = "--parser";

    /// <summary>Explicitly disables parser selection for a launched process.</summary>
    public const string NoParserArgument = "--no-parser";

    /// <summary>Isolates a launched process's owner mutex, as <see cref="NamespaceVariable"/> does.</summary>
    public const string NamespaceArgument = "--namespace";

    /// <summary>The project whose durable enqueue caused this runner launch.</summary>
    public const string WakeProjectArgument = "--wake-project";

    /// <summary>A launched process's idle timeout, in milliseconds.</summary>
    public const string IdleArgument = "--idle-ms";

    /// <summary>A launched process's job lease, in milliseconds.</summary>
    public const string LeaseArgument = "--lease-ms";

    /// <summary>Relocates everything the runner owns. An operator needs this to run two installations.</summary>
    public const string RootVariable = SIL.Motif.Host.PanGloss.PanGlossInvocationStore.RootVariable;

    /// <summary>How long a claimed job is held before another runner may take it back.</summary>
    public const string LeaseVariable = "MOTIF_RUNNER_LEASE_SECONDS";

    /// <summary>
    /// Isolates this runner's owner mutex. <b>Test-only.</b>
    /// </summary>
    /// <remarks>
    /// It lets tests avoid both the developer's normal owner lock and other test runs. Product ownership
    /// always includes <see cref="RootVariable"/>, so two roots can drain independently for one user.
    /// </remarks>
    public const string NamespaceVariable = "MOTIF_RUNNER_NAMESPACE";

    /// <summary>
    /// How long the runner stays alive with nothing to do, in seconds. A kicked runner inherits its caller's
    /// environment, so an operator shortening the wait on a machine that idles badly sets it there.
    /// <see cref="IdleArgument"/>, which a launcher passes when its options name an idle timeout, still wins.
    /// </summary>
    public const string IdleVariable = "MOTIF_RUNNER_IDLE_SECONDS";

    /// <summary>The root directory whose Known projects and machine database this runner uses.</summary>
    public required string Root { get; init; }

    /// <summary>The parser a Trial runs, or <see langword="null"/> when this runner runs no Trials.</summary>
    public string? ParserPath { get; init; }

    public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(5);

    public string? OwnerNamespace { get; init; }

    public string? WakeProjectPath { get; init; }

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The most projects a runner works on at once; a project runs one job at a time.</summary>
    public const int DefaultMaxConcurrentJobs = 2;

    /// <summary>
    /// How many projects' jobs run side by side. A job in one project never waits on a job in another unless
    /// every slot is taken, and then the oldest queued job across projects takes the next free one.
    /// </summary>
    /// <remarks><see cref="MaxJobsVariable"/> sets it for a runner started by hand or kicked from a shell.</remarks>
    public int MaxConcurrentJobs { get; init; } = DefaultMaxConcurrentJobs;

    /// <summary>
    /// How many projects' jobs one runner runs at once, a whole number of at least 1. Parses are already
    /// serialized machine-wide, so more slots mostly add open stores and CPU-heavy store work: raise it only
    /// on a machine with room, lower it to 1 to run one job at a time.
    /// </summary>
    public const string MaxJobsVariable = "MOTIF_RUNNER_MAX_JOBS";

    /// <summary>The slot count <see cref="MaxJobsVariable"/> names, or <see cref="DefaultMaxConcurrentJobs"/>.</summary>
    public static int ResolveMaxConcurrentJobs() =>
        int.TryParse(Value(MaxJobsVariable), NumberStyles.Integer, CultureInfo.InvariantCulture, out var jobs) &&
        jobs > 0
            ? jobs
            : DefaultMaxConcurrentJobs;

    /// <summary>Reads explicit launch arguments first, then the runner's environment defaults.</summary>
    /// <remarks>
    /// A parser named by argument must exist, and a blank one selects none, as <see cref="NoParserArgument"/>
    /// does: a runner registers its Trial handler only for a parser it can start.
    /// </remarks>
    public static RunnerOptions Read(string[] args) => new()
    {
        Root = ArgumentValue(args, RootArgument) ?? ResolveRoot(),
        ParserPath = ParserFrom(args),
        Lease = Milliseconds(ArgumentValue(args, LeaseArgument)) ?? Seconds(Value(LeaseVariable)) ??
            TimeSpan.FromMinutes(5),
        OwnerNamespace = ArgumentValue(args, NamespaceArgument) ?? Value(NamespaceVariable),
        WakeProjectPath = ArgumentValue(args, WakeProjectArgument),
        IdleTimeout = Milliseconds(ArgumentValue(args, IdleArgument)) ?? Seconds(Value(IdleVariable)) ??
            TimeSpan.FromMinutes(5),
        MaxConcurrentJobs = ResolveMaxConcurrentJobs(),
    };

    /// <summary>The root any process (runner or CLI) uses: <see cref="RootVariable"/>, or the per-user default.</summary>
    public static string ResolveRoot() => Value(RootVariable) ?? DefaultRoot;

    /// <summary>The per-user root used when no command-line configuration supplies another location.</summary>
    /// <remarks>
    /// Off Windows the data folder is an absolute <c>XDG_DATA_HOME</c>, read from the environment a caller pushed
    /// with <see cref="AmbientEnvironment"/> or else the process's own, and otherwise <c>~/.local/share</c>. A
    /// process whose <c>XDG_DATA_HOME</c> names an existing folder gets the root the platform lookup gave it.
    /// </remarks>
    public static string DefaultRoot => Path.Combine(UserDataHome.Path, "SIL", "Motif");

    private static string? Value(string name)
    {
        var value = AmbientEnvironment.Get(name);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ParserFrom(string[] args)
    {
        if (HasArgument(args, NoParserArgument)) return null;
        if (!HasArgument(args, ParserArgument)) return PanGlossExecutable.TryLocate();
        return ArgumentValue(args, ParserArgument) is { } parser && File.Exists(parser) ? parser : null;
    }

    private static string? ArgumentValue(string[] args, string name)
    {
        for (var index = 0; index + 1 < args.Length; index++)
            if (string.Equals(args[index], name, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(args[index + 1]))
                return args[index + 1];
        return null;
    }

    private static bool HasArgument(string[] args, string name) =>
        Array.Exists(args, argument => string.Equals(argument, name, StringComparison.Ordinal));

    private static TimeSpan? Seconds(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) &&
        seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    private static TimeSpan? Milliseconds(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var milliseconds) &&
        milliseconds > 0
            ? TimeSpan.FromMilliseconds(milliseconds)
            : null;
}
