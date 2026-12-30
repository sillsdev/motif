using System.Text;

namespace SIL.Motif.Contract.Settings;

/// <summary>One <c>MOTIF_*</c> environment variable: its name, who sets it and what it does.</summary>
/// <param name="Name">The variable's name, which always starts with <c>MOTIF_</c>.</param>
/// <param name="Kind">Who a setting is for.</param>
/// <param name="Summary">One sentence for the generated settings table.</param>
public sealed record Setting(string Name, SettingKind Kind, string Summary)
{
    /// <summary>Lets a caller hand a setting to an API that takes a variable name without spelling the name.</summary>
    public static implicit operator string(Setting setting) => setting.Name;

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>Who a <see cref="Setting"/> is for.</summary>
public enum SettingKind
{
    /// <summary>An operator or agent sets it in the environment.</summary>
    Operator,
}

/// <summary>
/// Names, documents and reads Motif's own environment variables in one place, so a reader asks for a
/// <see cref="Setting"/> instead of spelling a <c>MOTIF_*</c> name, and every read honours the caller's
/// <see cref="AmbientEnvironment"/> layers the same way.
/// </summary>
/// <remarks>
/// A test project sets a setting for its own async flow with <c>Push</c> (internal, visible to the test projects), which an <c>AsyncLocal</c> scope restores on dispose,
/// so parallel tests never see each other's values. A child process does not see a pushed value: pass it in the child's environment.
/// </remarks>
public static class MotifSettings
{
    private static readonly List<Setting> Registered = [];

    private static Setting Operator(string name, string summary) => Add(new(name, SettingKind.Operator, summary));

    private static Setting Add(Setting setting)
    {
        Registered.Add(setting);
        return setting;
    }

    public static readonly Setting WorkerRoot = Operator("MOTIF_WORKER_ROOT",
        "Moves everything the runner owns (jobs, invocation records, scratch); an operator running two installations sets it.");

    public static readonly Setting AllowedReadRoots = Operator("MOTIF_ALLOWED_READ_ROOTS",
        "Extra folders an agent may read files from (separated by the platform path separator, ';' on Windows and ':' on Unix), in addition to the project folder, the working directory and the allowed --out folders.");

    public static readonly Setting UserDataHome = Operator("MOTIF_USER_DATA_HOME",
        "Moves Motif's per-user data folder (preferences, local Scripture state, caches and the default worker root); the installed assistant package stays fixed.");

    public static readonly Setting RunnerStartLog = Operator("MOTIF_RUNNER_START_LOG",
        "The file a runner appends its start trace to; a launcher sets it, and an operator starting a runner by hand may too.");

    public static readonly Setting TempRoot = Operator("MOTIF_TEMP_ROOT",
        "The folder Motif puts its temporary files in, overriding the operating system's temporary folder.");

    public static readonly Setting TrialScratchRoot = Operator("MOTIF_TRIAL_SCRATCH_ROOT",
        "Relocates the private Trial copies, so two processes or installations never share a folder.");

    public static readonly Setting WarmParser = Operator("MOTIF_WARM_PARSER",
        "Set to 0 to keep Try a Word on the cold parser path in a long-lived host.");

    public static readonly Setting KeepAffectedScreen = Operator("MOTIF_KEEP_AFFECTED_SCREEN",
        "Set to 1 or true to keep each affected screen's scratch folder instead of deleting it.");

    public static readonly Setting DeveloperCommands = Operator("MOTIF_DEVELOPER_COMMANDS",
        "Set to 1 to enable developer-only commands.");

    public static readonly Setting ParserMemoryLimit = Operator("MOTIF_PARSER_MEMORY_LIMIT",
        "The memory ceiling for one parser process: a size such as 4GiB, a byte count, or none.");

    public static readonly Setting ParserBatches = Operator("MOTIF_PARSER_BATCHES",
        "How many whole-corpus parser runs the machine allows at once: 1 (the default) or 2. With 2 each gets half the batch memory ceiling, or the whole MOTIF_PARSER_MEMORY_LIMIT when that is set. Set it for every Motif process on the machine and restart running workers (motif worker stop); a process at 1, or an older build, needs both slots and may wait a long time while others run at 2.");

    public static readonly Setting MemoryBudget = Operator("MOTIF_MEMORY_BUDGET",
        "Replaces the 1 GB budget for the managed memory of a Motif process, for diagnosis: a size such as 2G or a byte count. It applies when a process starts; an already-running worker keeps its starting budget until stopped with `motif worker stop`, and launching with a different `MOTIF_MEMORY_BUDGET` prints a warning. On macOS arm64 the .NET 10 runtime ignores the limit after it is set, so there the budget is not enforced and every invocation that sets this variable prints a warning saying so.");

    public static readonly Setting WritingSystemRepositoryPath = Operator("MOTIF_WRITING_SYSTEM_REPOSITORY_PATH",
        "Selects the shared writing-system repository folder in place of the one FieldWorks keeps.");

    public static readonly Setting RecordStoreWorkers = Operator("MOTIF_RECORD_STORE_WORKERS",
        "Overrides how many threads the verified read and the history scan use: a positive integer, 1 meaning sequential.");

    public static readonly Setting SldrOnline = Operator("MOTIF_SLDR_ONLINE",
        "Set to allow SLDR lookups over the network; by default a project open never goes online.");

    public static readonly Setting MachineScope = Operator("MOTIF_MACHINE_SCOPE",
        "Gives a process and its children their own lock files, PanGloss slots and update gate, so unrelated runs share none. It simulates a separate machine and is not for normal use.");

    public static readonly Setting Session = Operator("MOTIF_SESSION",
        "Names the session a CLI call is logged under.");

    public static readonly Setting PanGlossExe = Operator("MOTIF_PANGLOSS_EXE",
        "The pangloss executable to use in place of the one found beside Motif; set it when the parser lives somewhere unusual, or in CI.");

    public static readonly Setting CallLog = Operator("MOTIF_CALL_LOG",
        "Where the call log goes: off, a folder, full (adds argument values) or full:<folder>; by default under the runner root.");

    public static readonly Setting Lane = Operator("MOTIF_LANE",
        "Names the lane a call is logged under and a Draft or Proposal is created by.");

    public static readonly Setting Agent = Operator("MOTIF_AGENT",
        "Names the agent a call is logged under and a Draft or Proposal is created by; it wins over the lane.");

    public static readonly Setting RunnerNamespace = Operator("MOTIF_RUNNER_NAMESPACE",
        "Isolates a runner's owner lock from the developer's normal one and from other runs; evals and tests set it.");

    public static readonly Setting RunnerIdleSeconds = Operator("MOTIF_RUNNER_IDLE_SECONDS",
        "How long a runner stays alive with nothing to do, in seconds; a kicked runner inherits it from its caller.");

    public static readonly Setting RunnerMaxJobs = Operator("MOTIF_RUNNER_MAX_JOBS",
        "How many jobs one runner works at once; raise it only on a machine with room, lower it to 1 to run one at a time.");

    public static readonly Setting HookCapture = Operator("MOTIF_HOOK_CAPTURE",
        "Set to 1 or true to opt in to local redacted post-tool hook capture inside .motif/hook-trace.jsonl.");

    /// <summary>Every registered setting, in declaration order.</summary>
    public static IReadOnlyList<Setting> All => Registered;

    /// <summary>The setting's value in this flow's pushed environment, else the process's; null when unset.</summary>
    public static string? Text(Setting setting) => AmbientEnvironment.Get(setting.Name);

    /// <summary>
    /// Sets settings for the calling async flow until the result is disposed (<c>null</c> hides one); the flow-scoped
    /// <see cref="AmbientEnvironment"/> layer underneath restores the previous layer, so nothing leaks to another flow or the process.
    /// </summary>
    internal static IDisposable Push(params (Setting Setting, string? Value)[] values) =>
        AmbientEnvironment.Push(values.ToDictionary(pair => pair.Setting.Name, pair => pair.Value));

    /// <summary>The system <c>XDG_DATA_HOME</c> in this flow's pushed environment, else the process's; the one variable not named MOTIF_*.</summary>
    public static string? XdgDataHome() => AmbientEnvironment.Get("XDG_DATA_HOME");

    /// <summary>The setting's value, or null when it is unset or only whitespace.</summary>
    public static string? NonBlank(Setting setting) => Text(setting) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    /// <summary>Whether the setting is set to something other than whitespace.</summary>
    public static bool IsSet(Setting setting) => NonBlank(setting) is not null;

    /// <summary>Whether the setting is <c>1</c> or <c>true</c>, ignoring case and surrounding space.</summary>
    public static bool IsTrue(Setting setting) =>
        Text(setting)?.Trim() is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>The markdown table of every setting.</summary>
    public static string Table()
    {
        var text = new StringBuilder();
        text.Append("| Variable | For | What it does |\n| --- | --- | --- |\n");
        foreach (var setting in Registered.OrderBy(s => s.Kind).ThenBy(s => s.Name, StringComparer.Ordinal))
            text.Append($"| `{setting.Name}` | operators | {setting.Summary} |\n");
        return text.ToString();
    }
}
