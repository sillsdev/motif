using System.Text;

namespace SIL.Motif.Contract.Settings;

/// <summary>One <c>MOTIF_*</c> environment variable: its name, who sets it and what it does.</summary>
/// <param name="Name">The variable's name, which always starts with <c>MOTIF_</c>.</param>
/// <param name="Kind">Whether an operator sets it or only a test does.</param>
/// <param name="Summary">One sentence for the generated settings table.</param>
public sealed record Setting(string Name, SettingKind Kind, string Summary)
{
    /// <summary>Lets a test hand a setting to <c>SetEnvironmentVariable</c> without spelling its name.</summary>
    public static implicit operator string(Setting setting) => setting.Name;

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>Who a <see cref="Setting"/> is for.</summary>
public enum SettingKind
{
    /// <summary>An operator or agent sets it in the environment.</summary>
    Operator,

    /// <summary>Only a test sets it, to make a failure or a pause happen on cue.</summary>
    Test,
}

/// <summary>
/// Names, documents and reads Motif's own environment variables in one place, so a reader asks for a
/// <see cref="Setting"/> instead of spelling a <c>MOTIF_*</c> name, and every read honours the caller's
/// <see cref="AmbientEnvironment"/> layers the same way.
/// </summary>
/// <remarks>
/// A test sets a variable for one flow with <see cref="AmbientEnvironment.Push"/>, or for the process with
/// <c>SetEnvironmentVariable</c> when a child process must see it.
/// </remarks>
public static class MotifSettings
{
    private static readonly List<Setting> Registered = [];

    private static Setting Operator(string name, string summary) => Add(new(name, SettingKind.Operator, summary));

    private static Setting Test(string name, string summary) => Add(new(name, SettingKind.Test, summary));

    private static Setting Add(Setting setting)
    {
        Registered.Add(setting);
        return setting;
    }

    public static readonly Setting WorkerRoot = Operator("MOTIF_WORKER_ROOT",
        "Moves everything the runner owns (jobs, invocation records, scratch); an operator running two installations sets it.");

    public static readonly Setting RunnerStartLog = Operator("MOTIF_RUNNER_START_LOG",
        "The file a runner appends its start trace to; a launcher sets it, and an operator starting a runner by hand may too.");

    public static readonly Setting TrialScratchRoot = Operator("MOTIF_TRIAL_SCRATCH_ROOT",
        "Relocates the private Trial copies, so two processes or installations never share a folder.");

    public static readonly Setting WarmParser = Operator("MOTIF_WARM_PARSER",
        "Set to 0 to keep Try a Word on the cold parser path in a long-lived host.");

    public static readonly Setting KeepAffectedScreen = Operator("MOTIF_KEEP_AFFECTED_SCREEN",
        "Set to 1 or true to keep each affected screen's scratch folder instead of deleting it.");

    public static readonly Setting DeveloperCommands = Operator("MOTIF_DEVELOPER_COMMANDS",
        "Set to 1 to enable developer-only commands.");

    public static readonly Setting ParserMemoryLimit = Operator("MOTIF_PARSER_MEMORY_LIMIT",
        "The memory ceiling for one parser process: a size such as 4GiB, a percentage, or none.");

    public static readonly Setting MemoryBudget = Operator("MOTIF_MEMORY_BUDGET",
        "Replaces the 1 GB budget for the managed memory of a Motif process, for diagnosis: a size such as 2G or a byte count. On macOS arm64 the .NET 10 runtime ignores the limit after it is set, so there the budget is not enforced and every invocation that sets this variable prints a warning saying so.");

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

    public static readonly Setting TestSldrCachePath = Test("MOTIF_TEST_SLDR_CACHE_PATH",
        "Points a process's SLDR cache at a private folder instead of the machine-wide one.");

    public static readonly Setting TestHoldApplyLeaseFor = Test("MOTIF_TEST_HOLD_APPLY_LEASE_FOR",
        "A project path whose Apply holds the lease forever, so a test can kill it.");

    public static readonly Setting TestBusyParserRefusalClearFor = Test("MOTIF_TEST_BUSY_PARSER_REFUSAL_CLEAR_FOR",
        "A project path whose parser-refusal clear fails as a locked database does.");

    public static readonly Setting TestFailBindFor = Test("MOTIF_TEST_FAIL_BIND_FOR",
        "A project path whose Apply bind fails.");

    public static readonly Setting TestFailLiveApplyWritingSystemFor = Test("MOTIF_TEST_FAIL_LIVE_APPLY_WRITING_SYSTEM_FOR",
        "A project path whose live Apply fails to load a writing system.");

    public static readonly Setting TestDisposedInApplyFor = Test("MOTIF_TEST_DISPOSED_IN_APPLY_FOR",
        "A project path whose cache is disposed in the middle of Apply.");

    public static readonly Setting TestBusyReceiptWriteFor = Test("MOTIF_TEST_BUSY_RECEIPT_WRITE_FOR",
        "A project path whose receipt write fails as a locked database does.");

    public static readonly Setting TestFailReceiptWriteFor = Test("MOTIF_TEST_FAIL_RECEIPT_WRITE_FOR",
        "A project path whose receipt write fails.");

    public static readonly Setting TestFailCacheDisposeFor = Test("MOTIF_TEST_FAIL_CACHE_DISPOSE_FOR",
        "A project path whose cache disposal fails after Apply.");

    public static readonly Setting TestFailAfterReceiptFor = Test("MOTIF_TEST_FAIL_AFTER_RECEIPT_FOR",
        "A project path whose Apply fails after its receipt is written.");

    public static readonly Setting TestHoldProjectFileFor = Test("MOTIF_TEST_HOLD_PROJECT_FILE_FOR",
        "A project file path whose every open fails as a file another process holds does.");

    public static readonly Setting TestFailWritingSystemFor = Test("MOTIF_TEST_FAIL_WRITING_SYSTEM_FOR",
        "A .fwdata file name whose every open fails as a missing writing system does.");

    public static readonly Setting TestStorageUnavailableFor = Test("MOTIF_TEST_STORAGE_UNAVAILABLE_FOR",
        "A store path whose metadata read fails as a storage outage does.");

    public static readonly Setting TestSourceIndexReadMarker = Test("MOTIF_TEST_SOURCE_INDEX_READ_MARKER",
        "A marker file path that holds the source-index read open until the test releases it.");

    public static readonly Setting SuppressKick = Test("MOTIF_TEST_SUPPRESS_KICK",
        "Starts no background runner after a command; a test that starts and manages its own runner sets it.");

    public static readonly Setting WorkerExecutable = Test("MOTIF_TEST_WORKER_EXE",
        "The runner executable to start in place of the one beside the CLI.");

    /// <summary>Every registered setting, in declaration order.</summary>
    public static IReadOnlyList<Setting> All => Registered;

    /// <summary>The setting's value in this flow's pushed environment, else the process's; null when unset.</summary>
    public static string? Text(Setting setting) => AmbientEnvironment.Get(setting.Name);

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
            text.Append($"| `{setting.Name}` | {(setting.Kind == SettingKind.Test ? "tests" : "operators")} | {setting.Summary} |\n");
        return text.ToString();
    }
}
