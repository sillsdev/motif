using System.Text;
using System.Text.RegularExpressions;

#if !TEST_HYGIENE_UNDER_TEST
return TestHygiene.Run(args);
#endif

/// <summary>
/// Fails the build when a test waits on a raw timeout or sleeps/delays, double-scales <c>Wait.Bound</c>,
/// asserts absence with a needle a generated id can contain, returns silently on the wrong platform,
/// or is quarantined without an issue number.
/// Run it as <c>dotnet run --file tools/TestHygiene/test-hygiene.cs -- [-List]</c>.
/// </summary>
/// <remarks>
/// <para>
/// ZERO TOLERANCE, like the comment gate: there is no baseline, and the only exceptions are the named entries in
/// <see cref="Allowlist"/>, each with a reason. An entry that no longer matches a violation is itself a
/// violation, so the list cannot outlive what it excuses.
/// </para>
/// <para>
/// The rules, each a way a test fails on a loaded machine or passes without running:
/// <c>test-raw-wait</c> (a raw timeout <c>.Wait</c>/<c>.WaitAsync</c> outside <c>Wait.Bound</c>),
/// <c>test-sleep</c> (<c>Thread.Sleep</c>/<c>Task.Delay</c> outside <c>Timeout.Infinite</c> fake blocks and test support),
/// <c>test-double-scaled-wait</c> (<c>Wait.Bound</c> given an already <c>Wait.Scaled</c> timeout),
/// <c>test-hex-needle</c> and <c>test-short-needle</c> (a <c>DoesNotContain</c> needle short enough to occur inside
/// a random id), <c>test-silent-os-guard</c> (an early return in place of a skip attribute) and
/// <c>quarantine-needs-issue</c> (a quarantine trait that names no issue), <c>test-wall-clock-bound</c> (an assertion on
/// elapsed time: a test proves work with a count, and a test that measures speed belongs in a perf harness),
/// <c>path-case-policy</c> (an OS test that picks a path's case rule: use <c>HostPaths</c>), <c>file-identity-import</c> (a native stat or
/// file-id import outside <c>FileIdentity</c>) and <c>banned-symbol</c>, which scans src as well as tests, skips comments and string literals, and takes one row of
/// <see cref="BannedSymbols"/> per banned token.
/// </para>
/// </remarks>
internal static class TestHygiene
{
    /// <summary>The longest all-hex needle that can occur inside a random hexadecimal id.</summary>
    internal const int HexNeedleLimit = 8;

    /// <summary>The longest letters-and-digits needle that can occur inside a random id.</summary>
    internal const int ShortNeedleLimit = 4;

    private const string TimerReason =
        "a deadline or wait on the shared thread pool can lag under load; use Timing After (Deadline), Watch or Block";

    private const string MutableStaticReason =
        "a settable static a test replaces is shared by every parallel test and leaks from one into the next (#800); declare it as a readonly TestHook<T> and set it for one scope";

    private const string OsCheckReason =
        "the OS is asked through HostPlatform (IsWindows, IsLinux, IsMacOS, IsUnix) and a path's case rule through HostPaths, so one module owns each platform decision";

    private const string NativeImportReason =
        "a native import is declared in one of the interop seam files named in this rule's scope and called through its wrapper, so each OS call has one declaration";

    // The platform bans also cover build tools, which no other rule reads.
    private const string PlatformRoots = "src/|tests/|tools/";

    // Each file that may declare a native import.
    private static readonly string[] NativeSeamFiles =
    [
        "src/SIL.Motif.Host/Platform/FileIdentity.cs",
        "src/SIL.Motif.Host/Platform/NativeFiles.cs",
        "src/SIL.Motif.Host/Platform/NativeSqlite.cs",
        "src/SIL.Motif.Host/Platform/NativeWindows.cs",
        "src/SIL.Motif.Host/Processes/DetachedChild.cs",
        "src/SIL.Motif.Host/Processes/SessionLeaderSpawn.cs",
        "src/SIL.Motif.Host/PanGloss/UnixNative.cs",
        "src/SIL.Motif.Host/PanGloss/WindowsCpuJob.cs",
        "tests/SIL.Motif.Tests.Support/TestFixtures/NativeCalls.cs",
        "tests/SIL.Motif.Tests.Support/TestFixtures/TestScriptStandardInput.cs",
        "tests/Shared/ProcessMemoryDiagnostics.cs",
    ];

    // These stand alone from Host (a generator, a stand-in executable, build tools), so they cannot call the seam.
    private static readonly string[] StandAloneFiles =
    [
        "tests/FakePanGloss/Program.cs",
        "tools/GrammarDataHygiene/grammar-data-hygiene.cs",
    ];

    private static readonly string NativeImportScope = ScopeExcept(PlatformRoots,
        NativeSeamFiles);

    private static readonly string OsCheckScope = ScopeExcept(PlatformRoots,
        ["src/SIL.Motif.Generator/", "src/SIL.Motif.Host/Platform/HostPlatform.cs",
            "tests/Shared/ProcessMemoryDiagnostics.cs", .. StandAloneFiles]);

    private static string ScopeExcept(string included, IEnumerable<string> excluded) =>
        included + string.Concat(excluded.Select(path => "|!" + path));

    private const string CliStartReason =
        "a test starts the CLI through CliProcess so it gets a worker root, and with it PanGloss slots, of its own; naming the executable lets a bare start share them with every parallel test";

    private const string ProcessScope = "src/|tests/|tools/";

    private const string CliStartScope = "tests/|!tests/SIL.Motif.Tests.Support/TestFixtures/CliProcess.cs";

    private const string TimedFolders =
        "src/SIL.Motif.Host/Processes/|src/SIL.Motif.Host/PanGloss/|src/SIL.Motif.Host/Parsimony/|src/SIL.Motif.Worker.Runtime/Jobs/";

    // LibLCM object factory interfaces; excludes writing-system and logging factories.
    private const string LcmFactoryType = @"I(?!Lg|Logger|WritingSystem)\w+Factory\b";

    private const string FactoryGuidArg =
        @"(?:(?:[^(),;]|\([^()]*\))*,\s*)*(?:[\w.\[\]]*\.ToGuid\(\)|[\w.]*(?:Guid|guid|[a-z]Id|\.Id)\b|id\b|[\w.]*(?:Derived|Minted|Staged\w+)\((?:[^()]|\([^()]*\))*\))\s*[,)]";

    private const string FactoryAcquisitionReason =
        "a factory held in a variable, field, parameter or nullable, passed as an argument or method group, or acquired outside GetInstance<IxFactory>().Create(guid, ...) hides Create calls from this ban (#1808, #1810, #1817)";

    private static readonly Regex FactoryGetInstanceAtEol = new(
        @"GetInstance<" + LcmFactoryType + @">\(\)\s*$");

    private static readonly Regex FactoryCreateChainStart = new(
        @"^\s*[!?]?\.Create(?:Unowned)?\(");

    private const string SleepFolders =
        "src/SIL.Motif.Host/Processes/|src/SIL.Motif.Host/PanGloss/|src/SIL.Motif.Host/Store/|src/SIL.Motif.Host/LcmUtils/|src/SIL.Motif.Worker.Runtime/Jobs/|src/SIL.Motif.Worker.Runtime/Scheduling/";

    private const string SetEverywhereToken = ".SetEverywhere(";

    private static bool MayInstallDefaults(string path) =>
        path.StartsWith("tests/", StringComparison.Ordinal) && path.EndsWith("TestInitializer.cs", StringComparison.Ordinal);

    /// <summary>
    /// One row per banned token (a leading <c>~</c> makes it a regex): what it is, why not (naming what to use instead), and the folder prefix it is banned under
    /// (empty for everywhere; several are separated by <c>|</c>, and a prefix marked <c>!</c> is carved out of the others). Add a row to ban another.
    /// </summary>
    internal static readonly (string Token, string Reason, string Scope)[] BannedSymbols =
    [
        ("SqliteConnection.ClearAllPools",
            "it empties every store's pool in the process, so one rebuild breaks another store's pooled connection; use StoreFiles.Quiesce(path)", ""),
        ("Console.Error", "library and test code reports through InvocationOutput.Notice; a test collects with Begin(null, NoticeMode.Collect)", ""),
        ("Console.Out", "output is written to the TextWriter the caller passes in, and a test reads that writer; ITestOutputHelper is for test diagnostics", ""),
        ("Console.In", "standard input is opened through InvocationInput.OpenStdin, which a scope can supply to a test", ""),
        ("object?[]",
            "a row written to the store is a typed IStoredRow whose Write names each column beside its value, so a value cannot land in the wrong column", "src/SIL.Motif.Worker.Runtime/Store/|src/SIL.Motif.Host/Sources/|src/SIL.Motif.Worker.Runtime/Sources/Corpus/"),
        ("object[]",
            "a row written to the store is a typed IStoredRow whose Write names each column beside its value, so a value cannot land in the wrong column", "src/SIL.Motif.Worker.Runtime/Store/|src/SIL.Motif.Host/Sources/|src/SIL.Motif.Worker.Runtime/Sources/Corpus/"),
        ("Console.Write", "output is written to the TextWriter the caller passes in; ITestOutputHelper is for test diagnostics", ""),
        ("Console.Read", "standard input is opened through InvocationInput.OpenStdin, which a scope can supply to a test", ""),
        ("Console.OpenStandard", "standard input is opened through InvocationInput.OpenStdin, which a scope can supply to a test", ""),
        ("Console.SetOut", "swapping the process console races every parallel test; collect with InvocationOutput.Begin(null, NoticeMode.Collect)", ""),
        ("Console.SetError", "swapping the process console races every parallel test; collect with InvocationOutput.Begin(null, NoticeMode.Collect)", ""),
        ("Console.SetIn", "swapping the process console races every parallel test; supply input with InvocationOutput.Begin(..., standardInput)", ""),
        (".Kill(entireProcessTree",
            "a kill that nobody confirms leaves a group member running; use the Host.Processes module, which reports a stop only once the group is gone", ProcessScope),
        (".Kill()",
            "a kill that nobody confirms leaves a group member running; use the Host.Processes module, which reports a stop only once the group is gone", ProcessScope),
        (".WaitForExit(",
            "a wait on the root alone ignores its group and has no bound the module can report; use ChildProcesses.RunAsync or ToolRun", ProcessScope),
        ("~\\bnew\\s+(?:(?:global::)?System\\.Diagnostics\\.)?Process\\s*(?:[({]|$)|\\bProcess\\??\\s+\\w+\\s*=\\s*new\\s*\\(",
            "an instance started with .Start() is not contained, remembered or confirmed gone; use ChildProcesses, ToolRun or DetachedChild (a test uses TestChildren, CliProcess or ToolProcess)", ProcessScope),
        ("~(?<![A-Za-z])Process\\.Start\\(",
            "a child started here is not contained, remembered or confirmed gone; use ChildProcesses, ToolRun or DetachedChild (a test uses TestChildren, CliProcess or ToolProcess)", ProcessScope),
        ("Environment.GetEnvironmentVariable",
            "a MOTIF_* variable is read through MotifSettings.Text(MotifSettings.<Setting>), so one registry names it and an in-process caller's AmbientEnvironment layers apply", "src/"),
        ("Environment.SetEnvironmentVariable",
            "a process-wide write leaks into every parallel test; set a Motif setting for the test's own flow with MotifSettings.Push, and a child-process variable on the ProcessStartInfo or with TestProcessEnvironment.Set", "tests/"),
        ("Guid.NewGuid",
            "an operation runs at Trial and again at Apply, so an object it makes takes its guid from the staged payload (CreateIdentity.StagedListGuid, StagedLineGuid) or one derived from the operation id, or the two runs differ and parity fails (#1793, #1802)", "src/SIL.Motif.Runner/"),
        ("~[!?]?\\.CreateUnowned\\((?![^,]*Guid\\b)",
            "a list made without a guid gets a random one at Trial and another at Apply, so parity fails; pass the guid staged in the payload (CreateIdentity.StagedListGuid) (#1793)", "src/"),
        ("~(?:GetInstance<" + LcmFactoryType + ">\\(\\)\\s*|^\\s*)[!?]?\\.Create\\((?!" + FactoryGuidArg + ")",
            "a factory Create that is not given a guid makes the object with a random one at Trial and another at Apply, so parity fails; pass a guid staged in the payload, the entity id, or CreateIdentity.Derived (#1802, #1808, #1810)", "src/"),
        ("~\\.GetService\\s*(?:<[^>]*>|\\([^)]*\\))|\\.GetRequiredService\\s*\\(|(?<!Normalizer2)\\.GetInstance\\s*\\([^)]*\\)|ServiceLocator\\s*[!?]?\\.\\w*Factory\\b|(?<!GetInstance<)\\b" + LcmFactoryType + "|GetInstance<" + LcmFactoryType + ">\\(\\)(?:\\s*[!?]?\\.Create(?:Unowned)?\\b(?!\\s*\\()|(?!\\s*(?:[!?]?\\.Create(?:Unowned)?\\(|//|$)))|(?:(?:\\b[a-z_]\\w*|\\))\\s*|^\\s*)[!?]?\\.Create(?:Unowned)?\\b(?!\\s*\\()",
            FactoryAcquisitionReason, "src/"),
        (".MakeNewObject(",
            "a raw MakeNewObject call mints a random guid and bypasses GetInstance<IxFactory>().Create(guid, ...), breaking Trial-to-Apply parity (#1817)", "src/"),
        ("MotifSettings.Push(",
            "Push is the tests' scoped setter (internal to Contract, visible to the test projects); product code reads settings and an in-process caller layers an environment with AmbientEnvironment.Push", "src/"),
        ("Path.GetTempPath",
            "a temp path is built by MachineScope (TempRoot, Scratch, UniqueScratch), so one module owns where Motif writes temporary files", "src/|tests/"),
        ("Path.GetTempFileName",
            "a temp file is placed under MachineScope (UniqueScratch) in src or TestTempDirectory in tests, so it stays inside the scoped temp root and never leaks into the OS temp folder", "src/|tests/"),
        ("UseTempRoot(",
            "UseTempRoot is the tests' scoped temp root (internal to Host, visible to the test projects); product code reads MachineScope.TempRoot", "src/|!src/SIL.Motif.Host/MachineScope.cs"),
        ("~\\bPath\\.GetFullPath\\((?:[^(),]+|\\((?>[^()]+|\\((?<d>)|\\)(?<-d>))*(?(d)(?!))\\))*\\)",
            "a user-given path is made absolute with MachineScope.FullPath, which resolves a relative one against the flow's working directory", "src/|!src/SIL.Motif.Host/MachineScope.cs"),
        ("Directory.GetCurrentDirectory",
            "the working directory is read through MachineScope.CurrentDirectory, so one module owns it and a test scopes its own", "src/"),
        ("Environment.CurrentDirectory",
            "the working directory is read through MachineScope.CurrentDirectory, so one module owns it and a test scopes its own", "src/"),
        ("Directory.SetCurrentDirectory",
            "moving the process's working directory changes every parallel test and flow; src never moves it, and a test scopes its own with MachineScope.UseCurrentDirectory", "src/|tests/"),
        ("UseCurrentDirectory(",
            "UseCurrentDirectory is the tests' scoped working directory (internal to Host, visible to the test projects); product code reads MachineScope.CurrentDirectory", "src/|!src/SIL.Motif.Host/MachineScope.cs"),
        ("AdoptPrivateProject(",
            "it marks any cache saveable without a lease, so it is for tests and the sample tools only; product code opens through LoadCacheForWrite with a lease taken first", "src/|!src/SIL.Motif.Host/LcmUtils/FwDataProjectLoader.cs"),
        ("MarkPrivateCopy(",
            "it marks a cache saveable without a lease, so only ScratchCacheFactory may call it, on a copy it just made; use LoadCacheForWrite with a lease for a live project", "src/|!src/SIL.Motif.Host/LcmUtils/FwDataProjectLoader.cs|!src/SIL.Motif.Host/LcmUtils/ScratchCacheFactory.cs"),
        ("new PrivateProjectCopy(",
            "constructing PrivateProjectCopy from a raw path bypasses LoadScratchCache's compile-time copy guard; return it only from the copy producers that actually copied the project files", "src/|!src/SIL.Motif.Host/LcmUtils/PrivateProjectCopy.cs|!src/SIL.Motif.Host/LcmUtils/ScratchCacheFactory.cs|!src/SIL.Motif.Host/Baselines/BaselineScratchFactory.cs|!src/SIL.Motif.Host/Assess/AssessmentSourceScratch.cs|!src/SIL.Motif.Host/Assess/AssessmentSourceFolders.cs|!src/SIL.Motif.LiveHost/Baselines/SavedProjectFileCopier.cs|!src/SIL.Motif.Worker.Runtime/Jobs/TrialScratchPath.cs|!src/SIL.Motif.Worker.Runtime/Parsimony/ParsimonyJobHandler.cs"),
        ("ActionHandlerAccessor.Commit(",
            "a raw commit writes the project outside FwDataProjectLoader.Save and its lease check; save through the loader (the loader, FieldWorksBackup and LcmGraphWriter are the only exemptions)", "src/|!src/SIL.Motif.Host/LcmUtils/FwDataProjectLoader.cs|!src/SIL.Motif.Host/LcmUtils/FieldWorksBackup.cs|!src/SIL.Motif.RecordStore.Lcm/LcmGraphWriter.cs"),
        ("IUndoStackManager",
            "LibLCM's undo stack manager saves the project on its own (Save, its timer), outside the lease check; only the loader (with ExclusiveXmlCache), FieldWorksBackup and LcmGraphWriter may touch it", "src/|!src/SIL.Motif.Host/LcmUtils/FwDataProjectLoader.cs|!src/SIL.Motif.Host/LcmUtils/FieldWorksBackup.cs|!src/SIL.Motif.RecordStore.Lcm/LcmGraphWriter.cs|!src/SIL.Motif.Host/LcmUtils/ExclusiveXmlCache.cs"),
        ("new ProjectBackupService(",
            "LibLCM's backup writer saves the project it is given, so it needs the lease; only FieldWorksBackup (which opens under the lease), the loader and LcmGraphWriter may build one", "src/|!src/SIL.Motif.Host/LcmUtils/FwDataProjectLoader.cs|!src/SIL.Motif.Host/LcmUtils/FieldWorksBackup.cs|!src/SIL.Motif.RecordStore.Lcm/LcmGraphWriter.cs"),
        ("Actor.Person(",
            "an actor is made once at the entry point (the CLI or the MCP server) and passed down, so no code can make itself a person", "src/|!src/SIL.Motif.Cli/Program.cs|!src/SIL.Motif.Contract/Requests/Actor.cs"),
        ("Actor.Agent(",
            "an actor is made once at the entry point (the CLI or the MCP server) and passed down, so no code can make itself an agent", "src/|!src/SIL.Motif.Cli/Program.cs|!src/SIL.Motif.Mcp/MotifMcpServer.cs|!src/SIL.Motif.Contract/Requests/Actor.cs"),
        ("new Mutex(",
            "a machine-wide lock is a MachineScope name held by a WorkerMutexOwner; a raw named Mutex follows the native TMPDIR and can miss its peer", "src/"),
        ("new Semaphore(",
            "a machine-wide lock is a MachineScope name held by a WorkerMutexOwner; a raw named Semaphore can miss its peer", "src/"),
        ("new EventWaitHandle(",
            "a machine-wide lock is a MachineScope name held by a WorkerMutexOwner; a raw named wait handle can miss its peer", "src/"),
        // Known gap: a call split across lines is missed, since the scan is per line.
        ("~\\busing\\s+static\\s+(?:global::)?(?:System\\.)?Environment\\s*;",
            "importing Environment's members would hide an environment read or write from the rules above; call Environment members by name", "src/|tests/"),
        ("~\\busing\\s+\\w+\\s*=\\s*(?:global::)?(?:System\\.)?Environment\\s*;",
            "an alias of System.Environment would hide an environment read or write from the rules above; call Environment members by name", "src/|tests/"),
        // Per line only: misses a property with accessors on later lines and mutable statics of other types.
        ("~\\bstatic\\s+(?!readonly\\b|class\\b|extern\\b)[^=;(){}]*\\{[^}]*\\b(?:set|init)\\s*;", MutableStaticReason, "src/"),
        ("~\\bstatic\\s+(?!readonly\\b)(?:Action|Func)(?:<[^;=]*>)?\\??\\s+\\w+\\s*(?:=[^;]*)?;", MutableStaticReason, "src/"),
        (SetEverywhereToken, "a hook set for every flow is the leak TestHook exists to prevent (#800); only a test assembly's *TestInitializer.cs may install a whole-run default", ""),
        ("~\\b(?:DllImport|LibraryImport)(?:Attribute)?\\s*\\(", NativeImportReason, NativeImportScope),
        ("OperatingSystem.Is", OsCheckReason, OsCheckScope),
        ("RuntimeInformation.IsOSPlatform", OsCheckReason, OsCheckScope),
        ("~\\busing\\s+(?:static\\s+)?(?:\\w+\\s*=\\s*)?(?:System\\.)?OperatingSystem\\s*;", OsCheckReason, OsCheckScope),
        ("~\\busing\\s+(?:static\\s+)?(?:\\w+\\s*=\\s*)?(?:System\\.Runtime\\.InteropServices\\.)?RuntimeInformation\\s*;", OsCheckReason, OsCheckScope),
        ("BuildOutput.Cli", CliStartReason, CliStartScope),
        (".CancelAfter(", TimerReason, TimedFolders),
        (".ContinueWith(", TimerReason, TimedFolders),
        ("~new CancellationTokenSource\\([^)\\s]", TimerReason, TimedFolders),
        ("~CancellationTokenSource\\s+\\w+\\s*=\\s*new\\([^)\\s]", TimerReason, TimedFolders),
        (".WaitAsync(TimeSpan", TimerReason, TimedFolders),
        ("~\\.WaitAsync\\(\\s*[\\w.]+\\s*,", TimerReason, TimedFolders),
        ("new Timer(", TimerReason, TimedFolders),
        ("Task.Delay(", TimerReason, SleepFolders),
        ("Thread.Sleep(", TimerReason, SleepFolders),
        ("Task.Run(", TimerReason, SleepFolders),
        ("ProjectParseLease.TryAcquire",
            "parse-lease acquisition goes through Contention so every wait, timeout and progress budget is in one place",
            "src/|!src/SIL.Motif.Host/Store/ProjectParseLease.cs|!src/SIL.Motif.Host/Contention.cs"),
        ("IsBusyInChain",
            "SQLite busy retry and refusal classification goes through Contention (except top-level CLI, backup, and queue-summary handlers)",
            "src/|!src/SIL.Motif.Host/Store/SqliteConnections.cs|!src/SIL.Motif.Host/Contention.cs|!src/SIL.Motif.Cli/Program.cs|!src/SIL.Motif.Commands/JobCommands.cs|!src/SIL.Motif.Commands/StoreBackupCommand.cs"),
        ("busy_timeout",
            "SQLite busy_timeout is configured through SqliteConnections (ConfigureConnection, ConfigureSession, SetBusyTimeout, TemporaryBusyTimeout)",
            "src/|!src/SIL.Motif.Host/Store/SqliteConnections.cs"),
        ("~\\bnew\\s+(?:Microsoft\\.Data\\.Sqlite\\.)?SqliteConnection\\s*(?:\\(|\\{|$)|\\bSqliteConnection\\??\\s+\\w+\\s*=\\s*new\\s*\\(",
            "a plain SqliteConnection spills sorts and temporary tables to files on disk; open a MotifSqliteConnection", "src/"),
    ];

    // Held per row: there are more rows than the static Regex cache holds, so it parsed them again on each line.
    private static readonly Dictionary<string, Regex> BannedPatterns = BannedSymbols
        .Where(row => row.Token.StartsWith('~')).Select(row => row.Token).Distinct()
        .ToDictionary(token => token, token => new Regex(token[1..]));

    private static readonly TestAllowance[] BaseAllowlist =
    [
        new("src/SIL.Motif.Host/Output/InvocationOutput.cs", "internal static bool RequireScope { get; set; }",
            "the test assembly turns the off-scope guard on once from its initializer"),
        new("src/SIL.Motif.Host/LcmUtils/ProjectStartupGate.cs", "Thread.Sleep(remaining",
            "a bounded poll of a lock that has no wake-up signal; the lock is thread-affine and the caller already blocks"),
        new("src/SIL.Motif.Host/LcmUtils/ScratchCacheFactory.cs", "Thread.Sleep(50)",
            "a bounded poll for another process to finish a cache that has no wake-up signal"),
        new("src/SIL.Motif.Host/LcmUtils/SerializedGlobalWritingSystemRepository.cs", "Thread.Sleep(10)",
            "a try-acquire poll on a machine lock that has no wake-up signal"),
        new("src/SIL.Motif.Host/PanGloss/MachinePanGlossQueue.cs", "Task.Delay(SlotPollInterval",
            "the poll between attempts at machine slots held by other processes, which signal nothing"),
        new("src/SIL.Motif.Host/PanGloss/PanGlossInvocationStore.cs", "Thread.Sleep(10)",
            "a short retry while another writer holds the invocation file"),
        new("src/SIL.Motif.Host/PanGloss/PanGlossSlotHolder.cs", "Thread.Sleep(ReplaceRetryDelay)",
            "a short retry while another process holds the holder file during replace"),
        new("src/SIL.Motif.Host/PanGloss/UnixPanGlossJob.cs", "Task.Delay(TimeSpan.FromMilliseconds(50)",
            "a poll for a process group to be gone, which the kernel does not signal"),
        new("src/SIL.Motif.Host/PanGloss/WarmPanGlossPool.cs", "return Task.Run(async",
            "closing an evicted parser is bookkeeping with no deadline, off the caller"),
        new("src/SIL.Motif.Host/PanGloss/WarmPanGlossPool.cs", "_ = Task.Run(() => LoadAsync",
            "the load runs under its own Deadline; only its start is moved off the caller"),
        new("src/SIL.Motif.Host/PanGloss/WindowsCpuJob.cs", "Task.Delay(TimeSpan.FromMilliseconds(50)",
            "a poll for a job object to empty, which Windows does not signal"),
        new("src/SIL.Motif.Host/Store/MotifSqliteStore.cs", "Thread.Sleep(25)",
            "a bounded retry of a store file another process holds"),
        new("src/SIL.Motif.Worker.Runtime/Jobs/JobRepository.cs", "Thread.Sleep(25)",
            "a bounded retry of a store transaction another process holds"),
        new("src/SIL.Motif.Worker.Runtime/Jobs/JobRunnerLoop.cs", "Task.Delay(Jittered(_poll), _timeProvider",
            "the runner's poll, on the injected TimeProvider"),
        new("src/SIL.Motif.Worker.Runtime/Jobs/JobRunnerLoop.cs", "Task.Delay(TimeSpan.FromMilliseconds(200)",
            "a short backoff before the runner's next claim attempt"),
        new("src/SIL.Motif.Worker.Runtime/Jobs/ReviewInputArtifacts.cs", "Thread.Sleep(50)",
            "a try-acquire poll on a machine lock that has no wake-up signal"),
        new("src/SIL.Motif.Worker.Runtime/Jobs/TrialJobHandler.cs", "Task.Delay(50",
            "a poll for a parse lease held by another process"),
        new("src/SIL.Motif.Worker.Runtime/Scheduling/ProjectLane.cs", "Task.Delay(ApplyHoldBackInterval",
            "the hold-back between Apply attempts while a project lease is held elsewhere"),
        new("src/SIL.Motif.Host/Output/InvocationOutput.cs", "lock (Console.Error)",
            "the module's own fallback, so a notice raised outside any scope still reaches the person"),
        new("src/SIL.Motif.Host/Output/InvocationOutput.cs", "Console.OpenStandardInput()",
            "the module's own standard input when no scope supplied one"),
        new("src/SIL.Motif.Cli/Program.cs", "Console.Out, Console.Error",
            "Main hands the process streams to the command, the one place the CLI meets the console"),
        new("src/SIL.Motif.Cli/Program.cs", "McpCommand.Run(args[1..], Console.Error)",
            "Main hands the process error stream to the MCP entry point"),
        new("src/SIL.Motif.Cli/Program.cs", "Console.WriteLine(MotifProductVersion",
            "--version answers before any scope or command exists"),
        new("src/SIL.Motif.Cli/Program.cs", "Console.OutputEncoding",
            "Main sets the process encoding before any output is written"),
        new("src/SIL.Motif.Cli/McpCommand.cs", "Console.OpenStandardInput()",
            "the MCP server process speaks its protocol on the process's own standard streams"),
        new("src/SIL.Motif.Cli/McpCommand.cs", "Console.OpenStandardOutput()",
            "the MCP server process speaks its protocol on the process's own standard streams"),
        new("src/SIL.Motif.Cli/TunnelSuperviseCommand.cs", "Console.Error.WriteLine",
            "tunnel-supervise is a process entry point that reports on its own standard error"),
        new("src/SIL.Motif.Cli/TunnelSuperviseCommand.cs", "Console.OpenStandardInput()",
            "tunnel-supervise ends when its parent closes the process's standard input"),
        new("src/SIL.Motif.Worker.Runtime/Program.cs", "Begin(Console.Error",
            "the runner daemon's entry point opens the scope that sends its notices to its own standard error"),
        new("src/SIL.Motif.Worker.Runtime/Program.cs", "Console.WriteLine(\"existing runner",
            "the runner's startup handshake is its standard output, which the launching process reads"),
        new("src/SIL.Motif.Worker.Runtime/Program.cs", "Console.WriteLine(host.OwnerName)",
            "the runner's startup handshake is its standard output, which the launching process reads"),
        new("src/SIL.Motif.Generator/Program.cs", "Console.",
            "the generator is a build-time console tool whose output is its interface"),
        new("src/SIL.Motif.Contract/Settings/AmbientEnvironment.cs", "Environment.GetEnvironmentVariable(name)",
            "the one process-level read every MotifSettings read falls through to when no layer is pushed"),
        new("src/SIL.Motif.Cli/McpInstallCommand.cs", "Environment.GetEnvironmentVariable(\"PATH\")",
            "an operating-system variable, not a Motif setting: the search path"),
        new("src/SIL.Motif.Cli/Program.cs", "Environment.GetEnvironmentVariables()",
            "Main copies the whole process environment, to hand a command the environment it was started with"),
        new("src/SIL.Motif.Commands/Queries/RealizesParseIndex.cs", "Environment.GetEnvironmentVariable(name)",
            "it fingerprints the parse-affecting variables a run inherited, whichever they are"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/FieldWorksPathResolver.cs", "Environment.GetEnvironmentVariable(EnvironmentVariable)",
            "the generator is a build-time tool below Host, so it cannot reach MotifSettings"),
        new("src/SIL.Motif.Generator/ModelSource/ModelPathResolver.cs", "Environment.GetEnvironmentVariable(\"NUGET_PACKAGES\")",
            "the generator is a build-time tool below Host, and NUGET_PACKAGES is a tooling variable"),
        new("src/SIL.Motif.Generator/ModelSource/ModelPathResolver.cs", "Environment.GetEnvironmentVariable(\"MOTIF_LIBLCM_CHECKOUT\")",
            "the generator is a build-time tool below Host, so it cannot reach MotifSettings"),
        new("src/SIL.Motif.Host/Installation/MotifAssistantClientLifecycle.cs", "Environment.GetEnvironmentVariable(\"PATH\")",
            "an operating-system variable, not a Motif setting: the search path"),
        new("src/SIL.Motif.Host/Platform/InstallLayout.cs", "Environment.GetEnvironmentVariable(name)",
            "it reads the OS config-folder variables (APPDATA, XDG_CONFIG_HOME), not Motif settings"),
        new("src/SIL.Motif.Host/LcmUtils/FwDataProjectLoader.cs", "Environment.GetEnvironmentVariable(\"ICU_DATA\")",
            "the loader saves and restores ICU's own variable around a process-wide swap"),
        new("src/SIL.Motif.Host/PanGloss/PanGlossProcessEnvironment.cs", "Environment.GetEnvironmentVariable(name)",
            "it forwards a fixed allowlist of the parser's inherited variables, whichever they are"),
        new("tests/Shared/ProcessRunnerEnvironmentInitializer.cs", "Environment.SetEnvironmentVariable(RunnerOptions.NamespaceVariable",
            "a module initializer installs this once at test-host start, before any test runs, so the child processes it starts inherit it and no test writes it"),
        new("tests/Shared/ProcessRunnerEnvironmentInitializer.cs", "Environment.SetEnvironmentVariable(MotifSettings.WorkerRoot",
            "a module initializer installs this once at test-host start, before any test runs, so the child processes it starts inherit it and no test writes it"),
        new("tests/Shared/ProcessRunnerEnvironmentInitializer.cs", "Environment.SetEnvironmentVariable(MotifSettings.TrialScratchRoot",
            "a module initializer installs this once at test-host start, before any test runs, so the child processes it starts inherit it and no test writes it"),
        new("tests/Shared/ProcessWritingSystemRepositoryInitializer.cs", "Environment.SetEnvironmentVariable(MotifSettings.SldrOnline",
            "a module initializer installs this once at test-host start, before any test runs, so the child processes it starts inherit it and no test writes it"),
        new("tests/Shared/ProcessWritingSystemRepositoryInitializer.cs", "Environment.SetEnvironmentVariable(MotifSettings.MachineScope",
            "a module initializer installs this once at test-host start, before any test runs, so the child processes it starts inherit it and no test writes it"),
        new("tests/SIL.Motif.Tests.Cli/CliTestWorkerRoot.cs", "Environment.SetEnvironmentVariable(MotifSettings.WorkerRoot",
            "a module initializer installs this once at test-host start, before any test runs, so the child processes it starts inherit it and no test writes it"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/ProcessWritingSystemRepository.cs", "Environment.SetEnvironmentVariable(RepositoryPathVariable",
            "Install is called once from the ProcessWritingSystemRepositoryInitializer module initializer at test-host start, so child processes inherit it and no test writes it"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/ProcessWritingSystemRepository.cs", "Environment.SetEnvironmentVariable(MotifSettings.UserDataHome",
            "Install is called once from the ProcessWritingSystemRepositoryInitializer module initializer at test-host start, so child processes inherit it and no test writes it"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/TestTempDirectory.cs", "Environment.SetEnvironmentVariable(variable, RunRoot)",
            "installs MOTIF_TEMP_ROOT once at module load so child processes inherit RunRoot (and OS temp vars only during a coverage-map build)"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/TestProcessEnvironment.cs", "Environment.SetEnvironmentVariable(name, value)",
            "the one scoped writer of a non-Motif variable, for a test of what a child process or the process environment carries; it throws for a Motif setting"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/TestProcessEnvironment.cs", "Environment.SetEnvironmentVariable(name, previous)",
            "the one scoped writer of a non-Motif variable, for a test of what a child process or the process environment carries; it throws for a Motif setting"),
        new("src/SIL.Motif.Runner/Operations/LexEntryMergeIdRecorder.cs", "GetInstance<IWfiAnalysisFactory>().Create();",
            "a temporary marker analysis the merge reads back and deletes within one run, so no run keeps it"),
        new("src/SIL.Motif.Runner/Operations/LexEntryMergeIdRecorder.cs", "GetInstance<IWfiMorphBundleFactory>().Create();",
            "a temporary marker bundle the merge reads back and deletes within one run, so no run keeps it"),
        new("src/SIL.Motif.Runner/Operations/WfiAnalysisOperations.cs", "GetInstance<IWfiMorphBundleFactory>().Create();",
            "a created analysis's bundles take random guids, but analyses and bundles are outside the parity projection (no snapshotter) and equal digests were measured (#1804)"),
        new("src/SIL.Motif.Host/MachineScope.cs", "Directory.GetCurrentDirectory()",
            "the module's own read of the process working directory, which every other read goes through"),
        new("tests/SIL.Motif.Tests.LibLcm/Corpus/CorpusBundleTests.cs", "Directory.SetCurrentDirectory(",
            "tests the bundle reader's relative-path resolution, which uses the process cwd; moving it back is in a finally (to move onto a scoped cwd when relative paths resolve through MachineScope)"),
        new("tests/SIL.Motif.Tests.Cli/Cli/StoreDerivedFromProjectTests.cs", "Directory.SetCurrentDirectory(",
            "tests the CLI's relative project path resolution, which uses the process cwd; moving it back is in a finally (to move onto a scoped cwd when relative paths resolve through MachineScope)"),
        new("src/SIL.Motif.Runner/Operations/LexEntryMergeIdRecorder.cs", ".Create(TsStringUtils.MakeString(MarkerForm",
            "a temporary marker wordform the merge reads back and deletes within one run, so no run keeps it"),
        new("src/SIL.Motif.Runner/AppliedLog/ProjectAppliedLog.cs", "GetInstance<ICmResourceFactory>().Create();",
            "the applied-change log is written only at Apply, never at Trial, and CmResource is outside the parity projection"),
        new("src/SIL.Motif.Runner/Apply/ApplyNote.cs", "GetInstance<ICmPossibilityListFactory>().Create();",
            "the Apply notebook note runs only at Apply, never at Trial"),
        new("src/SIL.Motif.Runner/Apply/ApplyNote.cs", "GetInstance<ICmPossibilityFactory>().Create();",
            "the Apply notebook note runs only at Apply, never at Trial"),
        new("src/SIL.Motif.Runner/Composers/AuthorTextComposer.cs", "GetInstance<ITextFactory>().Create();",
            "temporary parse-probe text in a disposable scratch cache during staging, discarded before Trial or Apply"),
        new("src/SIL.Motif.Runner/Composers/AuthorTextComposer.cs", "GetInstance<IStTextFactory>().Create();",
            "temporary parse-probe text in a disposable scratch cache during staging, discarded before Trial or Apply"),
        new("src/SIL.Motif.Runner/Composers/AuthorTextComposer.cs", "GetInstance<IStTxtParaFactory>().Create();",
            "temporary parse-probe paragraph in a disposable scratch cache during staging, discarded before Trial or Apply"),
        new("src/SIL.Motif.Commands/ProjectCreateCommand.cs", "GetInstance<IPhPhonemeSetFactory>().Create();",
            "one-time blank project creation, not a Trial/Apply operation"),
        new("src/SIL.Motif.Commands/ProjectCreateCommand.cs", "GetInstance<IPhCodeFactory>().Create();",
            "one-time blank project creation, not a Trial/Apply operation"),
        new("src/SIL.Motif.LiveHost/Issues/MotifIssueSchema.cs", "GetInstance<IRnResearchNbkFactory>().Create();",
            "one-time issue-tracking schema setup, excluded from BaselineSemanticDigest"),
        new("src/SIL.Motif.LiveHost/Issues/MotifIssueSchema.cs", "GetInstance<ICmPossibilityListFactory>().Create();",
            "one-time issue-tracking schema setup, excluded from BaselineSemanticDigest"),
        new("src/SIL.Motif.RecordStore.Lcm/LcmGraphWriter.cs", "((IServiceProvider)cache.ServiceLocator).GetService(loadingType)!;",
            "resolves LibLCM's internal LoadingServices for bulk record import, not an object factory"),
        new("src/SIL.Motif.Host/MachineScope.cs", "Path.GetTempPath()",
            "the module's own temp root, which every other temp path is built from"),
        new("src/SIL.Motif.Generator/Program.cs", "Path.GetTempPath()",
            "the generator is a build-time tool below Host, so it cannot reach MachineScope"),
        new("src/SIL.Motif.Contract/Query/Corpus/CorpusRunLine.cs", "Canonical(Path.GetFullPath(baseDirectory))",
            "Contract sits below Host (with no LibLCM dependency), so it cannot reach MachineScope; TryResolve callers pass an absolute project folder"),
        new("src/SIL.Motif.Generator/Program.cs", "Path.GetFullPath(Path.Combine(Path.GetDirectoryName(modelFilePath)!",
            "the generator is a build-time tool below Host, so it cannot reach MachineScope"),
        new("src/SIL.Motif.Projection/ProjectWritingSystemsUnavailableException.cs", "Path.GetDirectoryName(Path.GetFullPath(fwDataPath))",
            "Projection is referenced by Host, so it sits below Host and cannot reach MachineScope"),
        new("tests/SIL.Motif.Tests.Contract/TestInfrastructure/TestTempDirectoryTests.cs", "Path.GetFullPath(Path.GetTempPath())",
            "verifies TestTempDirectory leaves the process's Path.GetTempPath() at OriginalTempPath unless a coverage-map build is active"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/TestTempDirectory.cs", "OriginalTempPath = Path.GetFullPath(Path.GetTempPath());",
            "captures the real OS temp path at startup so RunRoot, dead-root sweep and outside-leak checks inspect the system temp folder"),
        new("tests/SIL.Motif.Tests.Worker/Worker/MachineScopeTempRootTests.cs", "Assert.Equal(Path.GetTempPath(), MachineScope.TempRoot);",
            "verifies MachineScope.TempRoot falls back to the OS temp path when MOTIF_TEMP_ROOT is unset or blank"),
        new("src/SIL.Motif.Host/PanGloss/WorkerMutexOwner.cs", "new Mutex(false, name)",
            "the Windows owner of a MachineScope lock name, where a named mutex is the machine-wide lock"),
        new("tests/SIL.Motif.Tests.Mcp/McpRoundTripTests.cs", "Command = BuildOutput.Cli,",
            "the MCP stdio transport launches the CLI itself and the test gives it a worker root of its own"),
        new("tests/FakePanGloss/Program.cs", "Console.",
            "a stand-in for the pangloss executable, a child process whose standard streams are its interface"),
        new("tests/Shared/ProcessMemoryDiagnostics.cs", "Console.WriteLine",
            "a test-host startup checkpoint, written before any test or output helper exists"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/TestScriptStandardInput.cs", "Console.OpenStandardInput()",
            "reads the private input the test script gave this test process, below the invocation scope"),
        new("src/SIL.Motif.Host/PanGloss/UnixPanGlossJob.cs", "_cgroup.Kill()",
            "this ends a cgroup through the kernel's cgroup.kill file, not a Process"),
        new("src/SIL.Motif.Host/Processes/DetachedChild.cs", "Process.Start(start)",
            "the module's detached start is the one place a child that outlives this process is launched"),
        new("src/SIL.Motif.Commands/WorkerStopCommand.cs", "process.Kill()",
            "stops a runner found by its recorded identity, which no module run started"),
        new("src/SIL.Motif.Commands/WorkerStopCommand.cs", "process.WaitForExit(patience)",
            "waits for the runner just stopped by identity"),
        new("src/SIL.Motif.Host/Assistants/TunnelProcessRegistry.cs", "tunnel.Kill(entireProcessTree",
            "stops a recorded tunnel by identity, which no module run started"),
        new("src/SIL.Motif.Host/Assistants/TunnelProcessRegistry.cs", "tunnel.WaitForExit()",
            "waits for the tunnel just stopped by identity"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/SourceArtifact.cs", "Process.Start(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/SourceArtifact.cs", ".WaitForExit(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/CompiledHelpExtractor.cs", "Process.Start(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/CompiledHelpExtractor.cs", ".WaitForExit(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("tests/FakePanGloss/Program.cs", "OperatingSystem.IsWindows()",
            "a stand-in executable that references no Motif assembly, so it cannot call HostPaths"),
        new("tests/SIL.Motif.Tests.Cli/Cli/AssessmentCostPresentationTests.cs", "DoesNotContain(\"9876\"",
            "the cost render is built from literal fixtures; 9876 is a fixture work count that must stay hidden"),
        new("tests/SIL.Motif.Tests.Cli/Cli/AssessmentCostPresentationTests.cs", "DoesNotContain(\"750\"",
            "literal fixture count that must not leak into the rendered share"),
        new("tests/SIL.Motif.Tests.Cli/Cli/CatalogTextRenderingTests.cs", "DoesNotContain(\"20000\"",
            "literal fixture work limit that the capped line must not print"),
        new("tests/SIL.Motif.Tests.Cli/Cli/TraceArgvTests.cs", "DoesNotContain(\"123456\"",
            "literal fixture work count in a rendered trace; ids there are fixed fixtures"),
        new("tests/SIL.Motif.Tests.Commands/Commands/TraceFailureSentenceTests.cs", "DoesNotContain(\"17\"",
            "the sentence is produced from a literal input string, so no id is in it"),
        new("tests/SIL.Motif.Tests.Cli/Cli/SourceArgvTests.cs", "DoesNotContain(\"OLD\"",
            "the source list prints fixed source names and statuses"),
        new("tests/SIL.Motif.Tests.Cli/Cli/TrialReviewArgvTests.cs", "DoesNotContain(\"w20\"",
            "the held-for-review sentence is built from literal word names w00 to w24"),
        new("tests/SIL.Motif.Tests.Cli/Cli/WritingSystemMissingArgvTests.cs", "DoesNotContain(\"roll\"",
            "the error text is a fixed setup-refusal sentence; the word roll is not hex, not hex"),
        new("tests/SIL.Motif.Tests.Commands/Commands/CompoundMemberStopTests.cs", "DoesNotContain(\"m8\"",
            "the sentence lists literal member names m0 to m10"),
        new("tests/SIL.Motif.Tests.Commands/Commands/GdrEditCommandsTests.cs", "DoesNotContain(\"p128\"",
            "the markdown carries fixed GDR ids and literal paragraph text"),
        new("tests/SIL.Motif.Tests.Contract/Parsimony/HypothesisQueryTests.cs", "DoesNotContain(\"xqz\"",
            "the serialized result holds literal fixture hypotheses; xqz is not hex"),
        new("tests/SIL.Motif.Tests.LibLcm/Composers/MergeDisjunctiveWarningTests.cs", "DoesNotContain(\"mot\"",
            "the warning is composed from literal fixture names"),
        new("tests/SIL.Motif.Tests.LibLcm/Parser/GrammarCoverageFigureTests.cs", "DoesNotContain(\"was\"",
            "the figure sentence is composed from literal fixture hashes and prose"),
        new("tests/SIL.Motif.Tests.LibLcm/Runner/WfiAnalysisOperationsTests.cs", "DoesNotContain(\"uses\"",
            "the removed value is a literal fixture string, not an id"),
        new("tests/SIL.Motif.Tests.Scripture/ScriptureLocalStoreTests.cs", "DoesNotContain(\"P1\"",
            "the store file holds literal fixture passage ids; P is not hex"),
        new("tests/SIL.Motif.Tests.Worker/Worker/PanGlossMemoryKillTests.cs", "DoesNotContain(\"peak\"",
            "the sentence is composed from literal numbers and prose"),
        new("tests/SIL.Motif.Tests.Commands/Commands/AssessParseWaitTests.cs", "clock.Elapsed < TimeSpan.FromSeconds(20)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Jobs/TrialBaselineLimitsTests.cs", "clock.Elapsed < TimeSpan.FromSeconds(20)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Jobs/TrialBaselineLimitsTests.cs", "watch.Elapsed < TimeSpan.FromSeconds(30)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Review/TrialAffectedFreezeTests.cs", "clock.Elapsed < TimeSpan.FromMinutes(2)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Commands/ExplainQueryTests.cs", "clock.Elapsed < TimeSpan.FromSeconds(20)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Mcp/ParsimonyRunCancellationTests.cs", "started.Elapsed < TimeSpan.FromSeconds(30)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Affected/AffectedBudgetTests.cs", "clock.Elapsed < TimeSpan.FromSeconds(30)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Commands/PendingChangesWorkflowTests.cs", "waited.Elapsed < TimeSpan.FromSeconds(30)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Commands/PendingChangesWorkflowTests.cs", "waited.Elapsed >= TimeSpan.FromMilliseconds(350)",
            "a lower bound on a deliberate 400 ms lock wait; a slow machine can only lengthen the wait, so it cannot fail the check"),
        new("tests/SIL.Motif.Tests.Commands/Jobs/TrialDraftRevisionTests.cs", "started.Elapsed < Wait.Scaled(TimeSpan.FromSeconds(10))",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Worker/Worker/ParsimonyBaselineReportTests.cs", "started.Elapsed < TimeSpan.FromSeconds(30)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/Commands/ParsimonyCommandsTests.cs", "started.Elapsed < TimeSpan.FromSeconds(30)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Commands/PanGloss/ServeRequestRecordTests.cs", "watch.Elapsed < Wait.Scaled(TimeSpan.FromSeconds(5))",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Worker/Worker/StoreFileIdentityTests.cs", "started.Elapsed < Wait.Scaled(TimeSpan.FromSeconds(10))",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Worker/Worker/ClaimedJobTests.cs", "timer.Elapsed + TimeSpan.FromSeconds(1)",
            "compares the claim timer to the same timer a moment later; there is no wall-clock budget in it"),
    ];

    /// <summary>A file that still calls a child process itself; moving it to the module deletes its row.</summary>
    private static readonly (string File, string[] Tokens, string Reason)[] ProcessExemptions =
    [
        ("tests/FakePanGloss/Program.cs", [".Kill()"],
            "a stand-in program that ends its own process"),
        ("tests/SIL.Motif.Tests.Cli/Integration/PortableWorkerPackageTests.cs", [".Kill()"],
            "stops the Worker the CLI detached, found by its path, which no module run started"),
        ("tests/SIL.Motif.Tests.Commands/Commands/ProcessRunnerLauncherTests.cs", [".Kill()", "Process.Start("],
            "a runner the launcher detached, killed by its recorded id, and a control child that must inherit the caller descriptor"),
        ("tests/SIL.Motif.Tests.Worker/Worker/ToolAndDetachedProcessTests.cs", [".Kill()"],
            "stops a detached child by its recorded id, which no module run started"),
        ("tests/SIL.Motif.Tests.Worker/Worker/WindowsCpuJobTests.cs", ["Process.Start(", ".WaitForExit(", ".Kill(entireProcessTree"],
            "tests WindowsCpuJob.AssignProcess, Terminate and Dispose directly on uncontained Process instances"),
        ("tools/GrammarDataHygiene/grammar-data-hygiene.cs", ["Process.Start(", ".WaitForExit("],
            "a standalone tool outside the Motif assemblies, so it cannot reach the module"),
    ];

    /// <summary>Special raw timeout waits that cannot use <c>Wait.Bound</c> directly.</summary>
    private static readonly (string File, string[] Tokens, string Reason)[] RawWaitExemptions =
    [
        ("tests/SIL.Motif.Tests.Cli/Cli/PendingApplyArgvTests.cs",
            ["Task.WhenAny(reopened, waiting.Task).WaitAsync(Wait.Scaled(timeout))"],
            "Task.WhenAny races reopened against the startup gate signal before Wait.Bound reads the reopened result"),
        ("tests/SIL.Motif.Tests.Cli/Integration/RunnerSpineTests.cs",
            ["await runner.Exited.WaitAsync(Wait.Scaled(TimeSpan.FromMinutes(30)))"],
            "try/catch TimeoutException adds runner diagnostics before failing"),
        ("tests/SIL.Motif.Tests.Commands/Commands/AssessmentDraftConcurrencyTests.cs",
            ["_resumeParser.Wait(TimeSpan.FromMinutes(2), _cancellation.Token)"],
            "background parser hold cancels cleanly via the test cancellation token if never released"),
        ("tests/SIL.Motif.Tests.Commands/Commands/PendingChangesWorkflowTests.cs",
            ["await running.WaitAsync(StepBound + TimeSpan.FromSeconds(30))"],
            "WithinStepBoundAsync catches TimeoutException to attach LastJob diagnostics"),
        ("tests/SIL.Motif.Tests.Commands/Commands/PendingChangesWorkflowTests.cs",
            ["await error.WaitAsync(bound)"],
            "ReadWithinAsync catches TimeoutException to report an unclosed pipe without failing the test"),
        ("tests/SIL.Motif.Tests.Commands/Jobs/WaitStoreBusyTests.cs",
            ["release.Wait(Wait.Scaled(TimeSpan.FromSeconds(10)))"],
            "holder thread exits before the outer 30 s Wait.Bound so cleanup never masks an outer timeout failure"),
        ("tests/SIL.Motif.Tests.LibLcm/Installation/MotifUpdateGateTests.cs",
            ["await captures.WaitAsync(Wait.Scaled(TimeSpan.FromSeconds(5)))"],
            "try/catch best-effort stream capture drain after the gate child finishes"),
        ("tests/SIL.Motif.Tests.LibLcm/Installation/MotifUpdateGateTests.cs",
            ["await child.WaitForExitAsync().WaitAsync(Wait.Scaled(timeout))"],
            "try/catch boolean probe returning whether the gate child exited within timeout"),
        ("tests/SIL.Motif.Tests.LibLcm/Tooling/GrammarDataHygieneTests.cs",
            ["await Task.WhenAll(inputTask, child.Exited).WaitAsync(timeout)"],
            "try/catch timeout probe in RunProcessAsync that stops a deliberately non-exiting child and returns TimedOut"),
        ("tests/SIL.Motif.Tests.LibLcm/Tooling/GrammarDataHygieneTests.cs",
            ["await inputTask.WaitAsync(IoDrainTimeout)"],
            "try/catch best-effort stdin drain after stopping a timed-out child"),
        ("tests/SIL.Motif.Tests.Mcp/EditPhonemeAcceptanceTests.cs",
            ["await cleanup.WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch teardown drain after a failed MCP session startup"),
        ("tests/SIL.Motif.Tests.Mcp/EditPhonemeAcceptanceTests.cs",
            ["await _server.WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch teardown drain waiting for the cancelled MCP server to stop"),
        ("tests/SIL.Motif.Tests.Mcp/EncodingGuidesTests.cs",
            ["await server.WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch teardown drain waiting for the cancelled MCP server to stop"),
        ("tests/SIL.Motif.Tests.Mcp/McpJobExecutionTests.cs",
            ["await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15))"],
            "try/catch teardown drain after closing MCP stdin before falling back to Stop"),
        ("tests/SIL.Motif.Tests.Mcp/McpOpenProjectTests.cs",
            ["await server.WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch teardown drain waiting for the cancelled MCP server to stop"),
        ("tests/SIL.Motif.Tests.Mcp/McpRoundTripTests.cs",
            ["await _server.WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch teardown drain waiting for the cancelled MCP server to stop"),
        ("tests/SIL.Motif.Tests.RecordStore/HandAnalysis/HandAnalysisHostTests.cs",
            ["await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5))"],
            "try/catch TimeoutException captures child stdout and stderr diagnostics before failing"),
        ("tests/SIL.Motif.Tests.RecordStore/ParallelReadTests.cs",
            ["_ = cancelled.Wait(Wait.Scaled(TimeSpan.FromSeconds(3)))", "_ = failed.Wait(Wait.Scaled(TimeSpan.FromSeconds(3)))"],
            "best-effort failure-path barrier between parallel reader tasks"),
        ("tests/SIL.Motif.Tests.Worker/Worker/BaselineBundleReceiverTests.cs",
            ["if (!releaseFirst.Wait(TimeSpan.FromSeconds(10)))", "if (!releaseFirst.Wait(TimeSpan.FromSeconds(90))", "if (!releaseSecond.Wait(TimeSpan.FromSeconds(90)))"],
            "background callback throws TimeoutException when the test never releases the held baseline publication"),
        ("tests/SIL.Motif.Tests.Worker/Worker/BaselineBundleReceiverTests.cs",
            ["await task.WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch TimeoutException returns a descriptive timeout string for the outer assertion"),
        ("tests/SIL.Motif.Tests.Worker/Worker/ParserWaitProgressTests.cs",
            ["await pending.WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch teardown drain cancelling and awaiting a pending background wait task"),
        ("tests/SIL.Motif.Tests.Worker/Worker/ParsimonyBaselineReportTests.cs",
            ["await pending.WaitAsync(TimeSpan.FromSeconds(60))"],
            "try/catch teardown drain cancelling and awaiting a pending background report task"),
        ("tests/SIL.Motif.Tests.Worker/Worker/SourceIndexRefreshTests.cs",
            ["release.Task.WaitAsync(Wait.Scaled(TimeSpan.FromMinutes(2))).GetAwaiter().GetResult()"],
            "synchronous holder thread bounds how long it holds ProjectStartupGate before releasing"),
        ("tests/SIL.Motif.Tests.Worker/Worker/SourceIndexRefreshTests.cs",
            ["release.Task.Wait(Wait.Scaled(Wait.Default))"],
            "synchronous holder thread asserts the test released ProjectStartupGate within Wait.Default"),
        ("tests/SIL.Motif.Tests.Worker/Worker/SourceIndexRefreshTests.cs",
            ["await Task.WhenAny(opener, waiting.Task).WaitAsync(Wait.Scaled(Wait.Default))"],
            "Task.WhenAny races the alias opener against the gate-waiting signal before Wait.Bound finishes"),
        ("tests/SIL.Motif.Tests.Worker/Worker/UnixWorkerMutexTests.cs",
            ["await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10))", "await child.Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10))"],
            "try/catch teardown drain kills a stuck child process if it fails to exit within 10 s"),
    ];

    /// <summary>Remaining test-side sleeps and delays (samplers, flock contention, lock holds, retries).</summary>
    private static readonly (string File, string[] Tokens, string Reason)[] TestSleepExemptions =
    [
        ("tests/SIL.Motif.Tests.Commands/Commands/ProposalDifferenceCommandsTests.Scale.cs",
            ["Thread.Sleep(20);"],
            "background memory sampler polling working set and GC heap during scale benchmark"),
        ("tests/SIL.Motif.Tests.Commands/Review/ReviewScaleBudgetTests.cs",
            ["Thread.Sleep(2);"],
            "background memory sampler polling peak GC heap during scale benchmark"),
        ("tests/SIL.Motif.Tests.Worker/Store/MachineStoreTests.cs",
            ["Thread.Sleep(700);"],
            "deliberate SQLite write-lock hold exceeding 500 ms to verify busy retry waits out a transient lock"),
        ("tests/SIL.Motif.Tests.Worker/Worker/FieldWorksTextsIndexScaleTests.cs",
            ["Thread.Sleep(10);"],
            "background memory sampler polling peak GC heap during scale benchmark"),
        ("tests/SIL.Motif.Tests.Worker/Worker/UnixWorkerMutexTests.cs",
            ["Task.Delay(1);"],
            "polling and brief critical-section hold for cross-process Unix flock mutex contention testing"),
        ("tests/SIL.Motif.Tests.Support/TestFixtures/CoverageMapRecorder.cs",
            ["Thread.Sleep(20);"],
            "short backoff retry when another parallel test process holds the shared coverage map file"),
        ("tests/SIL.Motif.Tests.Support/TestFixtures/FixtureDiskCache.cs",
            ["Thread.Sleep(200);"],
            "bounded backoff retry while another test process builds or locks the fixture disk cache"),
        ("tests/SIL.Motif.Tests.Support/TestFixtures/JobProgress.cs",
            ["Thread.Sleep(Poll);"],
            "polling loop waiting for a durable job row to transition in SQLite"),
        ("tests/SIL.Motif.Tests.Support/TestFixtures/ProcessWritingSystemRepository.cs",
            ["Thread.Sleep(10);"],
            "short poll waiting for process-wide writing-system repository initialization to settle"),
        ("tests/SIL.Motif.Tests.Support/TestFixtures/TestTempDirectory.cs",
            ["Thread.Sleep(50 * (attempt + 1));"],
            "bounded teardown retry deleting a temporary directory while a handle closes"),
    ];

    /// <summary>
    /// The named exceptions: a file, a fragment of the offending source line, and why the line is sound.
    /// Each entry must still match a violation, or the run fails.
    /// </summary>
    internal static readonly TestAllowance[] Allowlist =
    [
        .. BaseAllowlist,
        .. ProcessExemptions.SelectMany(row => row.Tokens.Select(token => new TestAllowance(row.File, token, row.Reason))),
        .. RawWaitExemptions.SelectMany(row => row.Tokens.Select(token => new TestAllowance(row.File, token, row.Reason))),
        .. TestSleepExemptions.SelectMany(row => row.Tokens.Select(token => new TestAllowance(row.File, token, row.Reason))),
    ];

    private const string WaitFixtureFile = "tests/SIL.Motif.Tests.Support/TestFixtures/Wait.cs";

    private static readonly Regex RawWait = new(
        @"(?<!\bJobWait|\bParsimonyCommands)\.(?:WaitAsync|Wait)\((?<args>(?:[^()]|\((?<d>)|\)(?<-d>))*(?(d)(?!)))\)");

    private static readonly Regex TokenOnlyWaitArg = new(
        @"^(?:cancellationToken\s*:\s*)?(?:CancellationToken\.None|default(?:\s*\(\s*CancellationToken\s*\))?|[\w.!?]+\.Token|_?(?:ct|stopping|(?:[A-Za-z]+)?[Tt]oken))$");

    private static readonly Regex TestSleep = new(
        @"\b(?:Thread\.Sleep|Task\.Delay)\((?<args>(?:[^()]|\((?<d>)|\)(?<-d>))*(?(d)(?!)))\)");

    private static readonly Regex InfiniteSleepArg = new(
        @"^\s*(?:millisecondsDelay\s*:\s*|delay\s*:\s*|timeout\s*:\s*)?Timeout\.Infinite(?:TimeSpan)?\s*(?:,|$)");

    private static readonly Regex WaitBoundCall = new(
        @"\bWait\.Bound\((?<args>(?:[^()]|\((?<d>)|\)(?<-d>))*(?(d)(?!)))\)");

    private static readonly Regex AbsenceNeedle = new(@"Assert\.DoesNotContain\(\s*""(?<needle>[^""\\]*)""\s*,(?<haystack>.*)$");

    private static readonly Regex JsonKeyCall = new(@"(?:Assert\.(?:Contains|DoesNotContain|StartsWith|EndsWith)|\.(?:Contains|StartsWith|EndsWith))\(");

    // A quoted key and colon in a regular, verbatim or raw literal matches JSON output by substring.
    private static readonly Regex JsonKeyNeedle = new(
        @"(?:Assert\.(?:Contains|DoesNotContain|StartsWith|EndsWith)|\.(?:Contains|StartsWith|EndsWith))\(\s*(?:\$*""(?:[^""\\]|\\.)*?\\""[A-Za-z_][\w-]*\\""|[$]*@[$]*""(?:[^""]|"""")*?""""[A-Za-z_][\w-]*""""|\$*""{3,}(?:(?!""{3}).)*?""[A-Za-z_][\w-]*"")\s*:");

    // A collection is matched by element, so a short needle is an exact name there, not a substring.
    private static readonly Regex CollectionHaystack = new(@"\.(?:Select|Keys|Values|Split|ToArray|ToList|Elements|EnumerateObject|AsArray)\b");

    private static readonly Regex HexOnly = new(@"^[0-9A-Fa-f]+$");

    private static readonly Regex LettersAndDigits = new(@"^[A-Za-z0-9]+$");

    private const string FileIdentityModule = "src/SIL.Motif.Host/Platform/FileIdentity.cs";

    private const string DataPathsScope =
        "src/|!src/SIL.Motif.Host/MotifDataPaths.cs|!src/SIL.Motif.Host/Platform/InstallLayout.cs";

    private static readonly Regex DataPathLiteral = new(
        """(?:"(?:assessment-runs|assessment-sources|baselines|captures|after-grammars|affected-screen|affected-screen-cache|pangloss-invocations|pending-release|missing-projects|entry-owners|motif\.db|tunnel-processes|default-proposal-checks\.json|scripture-local\.json|installation-id|realizes-parse-index|SIL\.Motif\.Trial|\.trial-exports|\.review-readings|\.review-inputs|\.review-before|\.review-evidence|\.job-inputs|\.motif-backups|\.motif-restore)"|"SIL"\s*,\s*"Motif")""");

    private static readonly Regex IdentityImport = new(
        @"EntryPoint\s*=\s*""(?:statx|l?f?stat(?:\$INODE64)?|SystemNative_[LF]?Stat|GetFileInformationByHandle(?:Ex)?|f?stat(?:at)?(?:64)?)""");

    // A libc stat bound by its own name has no EntryPoint to match.
    private static readonly Regex IdentityDeclaration = new(
        @"\b(?:extern|partial)\s+[\w<>?\[\]]+\s+(?:statx|l?f?stat(?:at)?(?:64)?|GetFileInformationByHandle(?:Ex)?)\s*\(");

    // An OS probe stored in a case-named variable, whose fold happens on a later line.
    private static readonly Regex CaseNamedOsFlag = new(
        @"\b\w*(?:ignoreCase|foldCase|caseInsensitive|caseFold)\w*\s*=[^;]*(?:OperatingSystem\.Is(?:Windows|MacOS)\(\)|RuntimeInformation\.IsOSPlatform\()",
        RegexOptions.IgnoreCase);

    private static readonly Regex CaseOsTerm = new(@"OperatingSystem\.Is(?:Windows|MacOS|Linux)\(\)|RuntimeInformation\.IsOSPlatform\(");

    // Folds case: an ignore-case comparison, an upper-cased key, or a ternary's exact branch.
    private static readonly Regex CaseFold = new(@"OrdinalIgnoreCase|ToUpperInvariant|ToLowerInvariant|:\s*String(?:Comparison|Comparer)\.Ordinal\b");

    private static readonly Regex OsTerm = new(@"!?\s*OperatingSystem\.Is\w+\([^)]*\)");

    private static readonly Regex SilentOsGuard = new(
        @"^\s*if\s*\(\s*" + OsTerm + @"(?:\s*(?:&&|\|\|)\s*" + OsTerm + @")*\s*\)\s*return\s*;");

    private static readonly Regex ElapsedAssert = new(
        @"\bAssert\.\w+\(.*(?:\.Elapsed(?:Milliseconds|Ticks)?\b|\bGetElapsedTime\()");

    private static readonly Regex QuarantineTrait = new(@"Trait\(\s*""Quarantine(?:OffLinux)?""\s*,\s*""(?<issue>[^""]*)""");

    private static readonly Regex IssueNumber = new(@"^#\d+$");

    /// <summary>Scans the repository this command runs in and returns the process exit code.</summary>
    public static int Run(string[] args)
    {
        var root = FindRepoRoot();
        if (root is null)
        {
            Console.Error.WriteLine("test-hygiene: no Motif.sln above the current directory.");
            return 2;
        }
        return Run(args, root, Allowlist, Console.Out);
    }

    /// <summary>Scans <paramref name="repoRoot"/> against <paramref name="allowlist"/> and returns the exit code.</summary>
    internal static int Run(string[] args, string repoRoot, IReadOnlyList<TestAllowance> allowlist, TextWriter output)
    {
        foreach (var arg in args)
        {
            if (!arg.Equals("-List", StringComparison.OrdinalIgnoreCase))
            {
                output.WriteLine($"Unknown argument '{arg}'. Usage: [-List]");
                return 2;
            }
        }

        var files = CollectTestFiles(repoRoot);
        if (!files.Any(file => file.Path.StartsWith("tests/SIL.Motif.Tests.Support/", StringComparison.Ordinal)))
        {
            output.WriteLine($"test-hygiene: no test support files found under '{repoRoot}'. Refusing to report a clean tree from an empty scan.");
            return 2;
        }

        var violations = Check(files, allowlist);
        output.WriteLine($"test-hygiene: scanned {files.Count} file(s).");
        if (violations.Count == 0)
        {
            output.WriteLine("test-hygiene: clean.");
            return 0;
        }

        foreach (var group in violations.GroupBy(v => v.Rule).OrderBy(g => g.Key, StringComparer.Ordinal))
            output.WriteLine($"  {group.Key,-24} {group.Count()}");
        output.WriteLine();
        foreach (var v in violations)
            output.WriteLine($"  {v.File}:{v.Line} [{v.Rule}] {v.Detail}");
        output.WriteLine();
        output.WriteLine($"test-hygiene: {violations.Count} violation(s). Wait through Wait.Bound, name a longer needle, use a platform fact attribute, or give a quarantine its issue.");
        return 1;
    }

    /// <summary>
    /// Scans <paramref name="files"/>, each named by its repository-relative path, drops violations the allowlist
    /// excuses, and adds one for every allowlist entry that excused nothing or names no reason.
    /// </summary>
    internal static List<TestViolation> Check(IEnumerable<TestSourceFile> files, IReadOnlyList<TestAllowance> allowlist)
    {
        var used = new bool[allowlist.Count];
        var kept = new List<TestViolation>();
        foreach (var file in files)
        {
            var lines = file.Text.Split('\n');
            foreach (var violation in ScanFile(file.Path, lines))
            {
                var source = lines[violation.Line - 1];
                var excused = false;
                for (var i = 0; i < allowlist.Count; i++)
                {
                    if (allowlist[i].File != file.Path || !source.Contains(allowlist[i].Snippet, StringComparison.Ordinal)) continue;
                    used[i] = true;
                    excused = true;
                }
                if (!excused) kept.Add(violation);
            }
        }
        for (var i = 0; i < allowlist.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(allowlist[i].Reason))
                kept.Add(new(allowlist[i].File, 0, "allowlist-needs-reason", $"'{allowlist[i].Snippet}' is excused without a reason"));
            if (!used[i])
                kept.Add(new(allowlist[i].File, 0, "stale-allowlist", $"nothing matches '{allowlist[i].Snippet}'; remove the entry"));
        }
        return kept;
    }

    private static IEnumerable<int> Occurrences(string line, string token)
    {
        for (var at = line.IndexOf(token, StringComparison.Ordinal); at >= 0; at = line.IndexOf(token, at + token.Length, StringComparison.Ordinal))
            yield return at;
    }

    /// <summary>The source from a line to its statement end, at most four lines.</summary>
    private static string Statement(IReadOnlyList<string> lines, int index)
    {
        var text = new StringBuilder();
        for (var at = index; at < lines.Count && at < index + 4; at++)
        {
            text.Append(lines[at]).Append(' ');
            if (lines[at].Contains(';', StringComparison.Ordinal)) break;
        }
        return text.ToString();
    }

    /// <summary>Whether a path is in a scope folder and in none marked <c>!</c>.</summary>
    private static bool InScope(string path, string scope)
    {
        var prefixes = scope.Split('|');
        return prefixes.Any(prefix => !prefix.StartsWith('!') && path.StartsWith(prefix, StringComparison.Ordinal)) &&
            !prefixes.Any(prefix => prefix.StartsWith('!') && path.StartsWith(prefix[1..], StringComparison.Ordinal));
    }

    /// <summary>Every violation in one file, in line order.</summary>
    internal static IEnumerable<TestViolation> ScanFile(string path, IReadOnlyList<string> lines)
    {
        var isTool = path.StartsWith("tools/", StringComparison.Ordinal);
        // Which rows and folder rules apply depends on the path alone, so it is decided once per file.
        var banned = BannedSymbols.Where(row =>
            !(row.Token == SetEverywhereToken && MayInstallDefaults(path)) && InScope(path, row.Scope) &&
            (!isTool || row.Scope.StartsWith(PlatformRoots, StringComparison.Ordinal))).ToArray();
        var inSource = InScope(path, "src/");
        var holdsDataPaths = InScope(path, DataPathsScope);

        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var number = index + 1;
            if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
            var comment = CommentStart(line);

            foreach (var (token, reason, _) in banned)
            {
                var hits = token.StartsWith('~')
                    ? BannedPatterns[token].Matches(line).Select(match => match.Index)
                    : Occurrences(line, token);
                foreach (var at in hits)
                {
                    if (at >= comment || (token != "busy_timeout" && InsideString(line, at))) continue;
                    yield return new(path, number, "banned-symbol", $"{token.TrimStart('~')} is banned: {reason}");
                }
            }

            if (inSource)
            {
                if (FactoryGetInstanceAtEol.Match(line[..comment]) is { Success: true } eolFactory && !InsideString(line, eolFactory.Index))
                {
                    var next = index + 1;
                    while (next < lines.Count && (lines[next].Trim().Length == 0 || lines[next].TrimStart().StartsWith("//", StringComparison.Ordinal)))
                        next++;
                    if (next >= lines.Count || !FactoryCreateChainStart.IsMatch(lines[next]))
                        yield return new(path, number, "banned-symbol",
                            $"GetInstance<IxFactory>() is banned: {FactoryAcquisitionReason}");
                }
            }

            if (isTool) continue;

            if (path != FileIdentityModule && (IdentityImport.IsMatch(line) ||
                    (IdentityDeclaration.Match(line) is { Success: true } declared && !InsideString(line, declared.Index))))
                yield return new(path, number, "file-identity-import",
                    "a file's device, inode or file id is read through FileIdentity.Read, the one reader of it");

            var osTerm = CaseOsTerm.Match(line);
            // The literal test is what the pattern cannot match without; it spares the backtracking on every other line.
            var namedFlag = line.Contains("OperatingSystem.", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("IsOSPlatform(", StringComparison.OrdinalIgnoreCase) ? CaseNamedOsFlag.Match(line) : Match.Empty;
            if ((osTerm.Success && osTerm.Index < comment && !InsideString(line, osTerm.Index) &&
                    CaseFold.IsMatch(Statement(lines, index))) ||
                (namedFlag.Success && namedFlag.Index < comment && !InsideString(line, namedFlag.Index)))
                yield return new(path, number, "path-case-policy",
                    "a path's case rule is chosen per OS here; use HostPaths.Comparison, HostPaths.Comparer or HostPaths.Key, which fold case on Windows and macOS");

            if (holdsDataPaths)
            {
                foreach (Match match in DataPathLiteral.Matches(line))
                    if (match.Index < comment)
                        yield return new(path, number, "data-path-literal",
                            $"{match.Value} is a raw Motif data path literal; use MotifDataPaths so one module owns every folder and sidecar name");
            }

            if (!path.StartsWith("tests/", StringComparison.Ordinal)) continue;

            if (path != WaitFixtureFile)
            {
                foreach (Match wait in RawWait.Matches(line))
                {
                    if (wait.Index >= comment || InsideString(line, wait.Index)) continue;
                    var arg = wait.Groups["args"].Value.Trim();
                    if (arg.Length == 0 || TokenOnlyWaitArg.IsMatch(arg)) continue;
                    yield return new(path, number, "test-raw-wait", $"a raw timeout wait ({wait.Value}); use Wait.Bound(task, why, timeout)");
                }

                var boundAt = line.IndexOf("Wait.Bound(", StringComparison.Ordinal);
                if (boundAt >= 0 && boundAt < comment && !InsideString(line, boundAt))
                {
                    var boundMatch = WaitBoundCall.Match(Statement(lines, index));
                    if (boundMatch.Success)
                    {
                        var args = boundMatch.Groups["args"].Value;
                        var scaledAt = args.IndexOf("Wait.Scaled(", StringComparison.Ordinal);
                        if (scaledAt >= 0 && !InsideString(args, scaledAt))
                            yield return new(path, number, "test-double-scaled-wait", "Wait.Bound already scales its timeout through Wait.Scaled; pass an unscaled TimeSpan");
                    }
                }
            }

            if (path != WaitFixtureFile &&
                !path.StartsWith("tests/FakePanGloss/", StringComparison.Ordinal) &&
                !path.StartsWith("tests/LockHolder/", StringComparison.Ordinal))
            {
                foreach (Match sleep in TestSleep.Matches(line))
                {
                    if (sleep.Index >= comment || InsideString(line, sleep.Index)) continue;
                    if (InfiniteSleepArg.IsMatch(sleep.Groups["args"].Value)) continue;
                    yield return new(path, number, "test-sleep", $"'{sleep.Value}' uses a wall-clock sleep or delay; wait on a signal, SteppedClock, or Wait.Until/Wait.Bound");
                }
            }

            var needle = AbsenceNeedle.Match(line);
            if (needle.Success && !InsideString(line, needle.Index) && !CollectionHaystack.IsMatch(needle.Groups["haystack"].Value))
            {
                var text = needle.Groups["needle"].Value;
                if (text.Length is >= 1 and <= HexNeedleLimit && HexOnly.IsMatch(text))
                    yield return new(path, number, "test-hex-needle", $"DoesNotContain(\"{text}\") can match inside a random hex id; assert on a parsed field or a longer anchored needle");
                else if (text.Length is >= 1 and <= ShortNeedleLimit && LettersAndDigits.IsMatch(text))
                    yield return new(path, number, "test-short-needle", $"DoesNotContain(\"{text}\") can match inside a random id; assert on a parsed field or a longer anchored needle");
            }

            if (JsonKeyCall.IsMatch(line) && JsonKeyNeedle.Match(Statement(lines, index)) is { Success: true } jsonKey &&
                    !InsideString(line, jsonKey.Index))
                yield return new(path, number, "test-json-key-needle", "a substring match on a JSON key hides a wrong value or nesting; parse the text and assert with JsonAssert");

            if (SilentOsGuard.IsMatch(line))
                yield return new(path, number, "test-silent-os-guard", "an early return on the wrong platform reports a pass; use a Requires...Fact or Requires...Theory attribute");

            var elapsed = ElapsedAssert.Match(line);
            if (elapsed.Success && !InsideString(line, elapsed.Index))
                yield return new(path, number, "test-wall-clock-bound", "an assertion on elapsed time fails on a loaded machine; assert a work count (WorkBudget, a row or statement count) or use Wait.Bound for a hang guard");

            var quarantine = QuarantineTrait.Match(line);
            if (quarantine.Success && !InsideString(line, quarantine.Index) && !IssueNumber.IsMatch(quarantine.Groups["issue"].Value))
                yield return new(path, number, "quarantine-needs-issue", $"quarantine trait '{quarantine.Groups["issue"].Value}' is not an issue number like #123");
        }
    }

    // Where a trailing // comment starts outside any string, or the line length when there is none.
    private static int CommentStart(string line)
    {
        for (var at = line.IndexOf("//", StringComparison.Ordinal); at >= 0; at = line.IndexOf("//", at + 2, StringComparison.Ordinal))
            if (!InsideString(line, at)) return at;
        return line.Length;
    }

    // A sample line quoted in a string, as this gate's own tests do, is data and not a call.
    private static bool InsideString(string line, int index)
    {
        var quotes = 0;
        for (var i = 0; i < index; i++)
        {
            if (line[i] == '\\') i++;
            else if (line[i] == '"') quotes++;
        }
        return quotes % 2 == 1;
    }

    // Anything read here or elsewhere must match this gate's inputs in tools/MotifGateStamp.psm1.
    private static List<TestSourceFile> CollectTestFiles(string repoRoot)
    {
        var files = new List<TestSourceFile>();
        foreach (var full in new[] { "tests", "src", "tools" }.Select(folder => Path.Combine(repoRoot, folder)).Where(Directory.Exists)
                     .SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)))
        {
            var relative = Path.GetRelativePath(repoRoot, full).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)) continue;
            files.Add(new(relative, File.ReadAllText(full)));
        }
        files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        return files;
    }

    private static string? FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Motif.sln"))) return dir.FullName;
        }
        return null;
    }
}

/// <summary>One file to scan: its repository-relative path with forward slashes, and its text.</summary>
internal sealed record TestSourceFile(string Path, string Text);

/// <summary>One finding: the file and 1-based line (0 for an allowlist entry), the rule that fired, and what to do.</summary>
internal sealed record TestViolation(string File, int Line, string Rule, string Detail);

/// <summary>An excused line: the file, a fragment of the line, and why it is sound.</summary>
internal sealed record TestAllowance(string File, string Snippet, string Reason);
