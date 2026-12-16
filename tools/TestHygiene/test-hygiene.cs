using System.Text;
using System.Globalization;
using System.Text.RegularExpressions;

#if !TEST_HYGIENE_UNDER_TEST
return TestHygiene.Run(args);
#endif

/// <summary>
/// Fails the build when a test waits on a short raw timeout, asserts absence with a needle a generated id can
/// contain, returns silently on the wrong platform, or is quarantined without an issue number.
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
/// <c>test-raw-wait</c> (a literal wait of 5 s or less outside <c>Wait.Bound</c>),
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
    /// <summary>The longest literal wait, in seconds, that must go through <c>Wait.Bound</c>.</summary>
    internal const double RawWaitLimitSeconds = 5;

    /// <summary>The longest all-hex needle that can occur inside a random hexadecimal id.</summary>
    internal const int HexNeedleLimit = 8;

    /// <summary>The longest letters-and-digits needle that can occur inside a random id.</summary>
    internal const int ShortNeedleLimit = 4;

    /// <summary>
    /// Folders the scan skips, each with the one reason it is skipped. The App's GUI is paused, so its tests are
    /// not edited until the GUI returns.
    /// </summary>
    internal static readonly (string Path, string Reason)[] ExcludedRoots =
    [
        ("tests/SIL.Motif.Tests.App/", "the GUI is paused, so its tests are left alone until it returns"),
    ];

    private const string TimerReason =
        "a deadline or wait on the shared thread pool can lag under load; use Timing After (Deadline), Watch or Block";

    private const string OsCheckReason =
        "the OS is asked through HostPlatform (IsWindows, IsLinux, IsMacOS, IsUnix) and a path's case rule through HostPaths, so one module owns each platform decision";

    private const string NativeImportReason =
        "a native import is declared in one of the interop seam files named in this rule's scope and called through its wrapper, so each OS call has one declaration";

    // The platform bans also cover build tools, which no other rule reads.
    private const string PlatformRoots = "src/|tests/|tools/";

    // Each file that may declare a native import; the paused App is out of scope until it is deleted.
    private static readonly string[] NativeSeamFiles =
    [
        "src/SIL.Motif.Host/Platform/FileIdentity.cs",
        "src/SIL.Motif.Host/Platform/NativeFiles.cs",
        "src/SIL.Motif.Host/Platform/NativeSqlite.cs",
        "src/SIL.Motif.Host/Platform/NativeWindows.cs",
        "src/SIL.Motif.Host/Processes/DetachedChild.cs",
        "src/SIL.Motif.Host/Processes/TunnelWindowsJob.cs",
        "src/SIL.Motif.Host/PanGloss/UnixNative.cs",
        "src/SIL.Motif.Host/PanGloss/WindowsCpuJob.cs",
        "tests/SIL.Motif.Tests.Support/TestFixtures/NativeCalls.cs",
        "tests/SIL.Motif.Tests.Support/TestFixtures/InterruptibleCli.cs",
        "tests/SIL.Motif.Tests.Support/TestFixtures/TestScriptStandardInput.cs",
        "tests/Shared/ProcessMemoryDiagnostics.cs",
    ];

    // These stand alone from Host (a generator, a stand-in executable, build tools), so they cannot call the seam.
    private static readonly string[] StandAloneFiles =
    [
        "tests/FakePanGloss/Program.cs",
        "tools/CaptureScreens/CaptureDiff.Core.cs",
        "tools/GrammarDataHygiene/grammar-data-hygiene.cs",
    ];

    private static readonly string NativeImportScope = ScopeExcept(PlatformRoots,
        ["src/SIL.Motif.App/", "tests/SIL.Motif.Tests.App", .. NativeSeamFiles]);

    private static readonly string OsCheckScope = ScopeExcept(PlatformRoots,
        ["src/SIL.Motif.App/", "src/SIL.Motif.Generator/", "src/SIL.Motif.Host/Platform/HostPlatform.cs", "tests/SIL.Motif.Tests.App",
            "tests/Shared/ProcessMemoryDiagnostics.cs", .. StandAloneFiles]);

    private static string ScopeExcept(string included, IEnumerable<string> excluded) =>
        included + string.Concat(excluded.Select(path => "|!" + path));

    private const string TimedFolders =
        "src/SIL.Motif.Host/Processes/|src/SIL.Motif.Host/PanGloss/|src/SIL.Motif.Host/Parsimony/|src/SIL.Motif.Worker.Runtime/Jobs/";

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
        ("Console.Write", "output is written to the TextWriter the caller passes in; ITestOutputHelper is for test diagnostics", ""),
        ("Console.Read", "standard input is opened through InvocationInput.OpenStdin, which a scope can supply to a test", ""),
        ("Console.OpenStandard", "standard input is opened through InvocationInput.OpenStdin, which a scope can supply to a test", ""),
        ("Console.SetOut", "swapping the process console races every parallel test; collect with InvocationOutput.Begin(null, NoticeMode.Collect)", ""),
        ("Console.SetError", "swapping the process console races every parallel test; collect with InvocationOutput.Begin(null, NoticeMode.Collect)", ""),
        ("Console.SetIn", "swapping the process console races every parallel test; supply input with InvocationOutput.Begin(..., standardInput)", ""),
        (".Kill(entireProcessTree",
            "a kill that nobody confirms leaves a group member running; use the Host.Processes module, which reports a stop only once the group is gone", "src/"),
        (".Kill()",
            "a kill that nobody confirms leaves a group member running; use the Host.Processes module, which reports a stop only once the group is gone", "src/"),
        (".WaitForExit(",
            "a wait on the root alone ignores its group and has no bound the module can report; use ChildProcesses.RunAsync or ToolRun", "src/"),
        ("Process.Start(",
            "a child started here is not contained, remembered or confirmed gone; use ChildProcesses, ToolRun or DetachedChild", "src/"),
        ("Environment.GetEnvironmentVariable",
            "a MOTIF_* variable is read through MotifSettings.Text(MotifSettings.<Setting>), so one registry names it and an in-process caller's AmbientEnvironment layers apply", "src/"),
        ("Path.GetTempPath",
            "a temp path is built by MachineScope (TempRoot, Scratch, UniqueScratch), so one module owns where Motif writes temporary files", "src/"),
        ("new Mutex(",
            "a machine-wide lock is a MachineScope name held by a WorkerMutexOwner; a raw named Mutex follows the native TMPDIR and can miss its peer", "src/"),
        ("new Semaphore(",
            "a machine-wide lock is a MachineScope name held by a WorkerMutexOwner; a raw named Semaphore can miss its peer", "src/"),
        ("new EventWaitHandle(",
            "a machine-wide lock is a MachineScope name held by a WorkerMutexOwner; a raw named wait handle can miss its peer", "src/"),
        ("using static System.Environment",
            "importing Environment's members would hide an environment read from the rule above; call Environment members by name", "src/"),
        ("~\\b(?:DllImport|LibraryImport)(?:Attribute)?\\s*\\(", NativeImportReason, NativeImportScope),
        ("OperatingSystem.Is", OsCheckReason, OsCheckScope),
        ("RuntimeInformation.IsOSPlatform", OsCheckReason, OsCheckScope),
        ("~\\busing\\s+(?:static\\s+)?(?:\\w+\\s*=\\s*)?(?:System\\.)?OperatingSystem\\s*;", OsCheckReason, OsCheckScope),
        ("~\\busing\\s+(?:static\\s+)?(?:\\w+\\s*=\\s*)?(?:System\\.Runtime\\.InteropServices\\.)?RuntimeInformation\\s*;", OsCheckReason, OsCheckScope),
        (".CancelAfter(", TimerReason, TimedFolders),
        (".ContinueWith(", TimerReason, TimedFolders),
        ("~new CancellationTokenSource\\([^)\\s]", TimerReason, TimedFolders),
        ("~CancellationTokenSource\\s+\\w+\\s*=\\s*new\\([^)\\s]", TimerReason, TimedFolders),
        (".WaitAsync(TimeSpan", TimerReason, TimedFolders),
        ("~\\.WaitAsync\\(\\s*[\\w.]+\\s*,", TimerReason, TimedFolders),
        ("new Timer(", TimerReason, TimedFolders),
        ("Task.Delay(", TimerReason, "src/SIL.Motif.Host/Processes/"),
        ("Thread.Sleep(", TimerReason, "src/SIL.Motif.Host/Processes/"),
        ("Task.Run(", TimerReason, "src/SIL.Motif.Host/Processes/"),
    ];

    /// <summary>
    /// The named exceptions: a file, a fragment of the offending source line, and why the line is sound.
    /// Each entry must still match a violation, or the run fails.
    /// </summary>
    internal static readonly TestAllowance[] Allowlist =
    [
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
        new("src/SIL.Motif.App/Walkthroughs/ReleasePathwayReplay.cs", "Console.",
            "a replay executable whose output is its interface; the GUI is paused, so it is left as it is"),
        new("src/SIL.Motif.Host/AmbientEnvironment.cs", "Environment.GetEnvironmentVariable(name)",
            "the one process-level read every MotifSettings read falls through to when no layer is pushed"),
        new("src/SIL.Motif.App/App.axaml.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Controls/WordPresentation/WordStripToken.axaml.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Preview/SenseDefinitionPreviewWindow.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Preview/TextEditorPreviewWindow.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Program.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Services/ApplicationFacts.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Services/MotifTrace.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Services/ProblemReport.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Walkthroughs/ReleasePathwayReplay.cs", "Environment.GetEnvironmentVariable",
            "the GUI is paused, so its sources are left alone until it returns"),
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
        new("src/SIL.Motif.Host/Installation/LinuxDesktopEntry.cs", "Environment.GetEnvironmentVariable(\"XDG_DATA_HOME\")",
            "an operating-system variable, not a Motif setting: the XDG data folder"),
        new("src/SIL.Motif.Host/Processes/DetachedChild.cs", "Environment.GetEnvironmentVariable(\"PATH\")",
            "an operating-system variable, not a Motif setting: the search path"),
        new("src/SIL.Motif.Host/Installation/MotifAssistantClientLifecycle.cs", "Environment.GetEnvironmentVariable(\"PATH\")",
            "an operating-system variable, not a Motif setting: the search path"),
        new("src/SIL.Motif.Host/Platform/InstallLayout.cs", "Environment.GetEnvironmentVariable(AppImageVariable)",
            "an operating-system variable, not a Motif setting: the AppImage path"),
        new("src/SIL.Motif.Host/Platform/InstallLayout.cs", "Environment.GetEnvironmentVariable(name)",
            "it reads the OS config-folder variables (APPDATA, XDG_CONFIG_HOME), not Motif settings"),
        new("src/SIL.Motif.Host/LcmUtils/FwDataProjectLoader.cs", "Environment.GetEnvironmentVariable(\"ICU_DATA\")",
            "the loader saves and restores ICU's own variable around a process-wide swap"),
        new("src/SIL.Motif.Host/PanGloss/PanGlossProcessEnvironment.cs", "Environment.GetEnvironmentVariable(name)",
            "it forwards a fixed allowlist of the parser's inherited variables, whichever they are"),
        new("src/SIL.Motif.Projection/ProjectWritingSystemsUnavailableException.cs", "Environment.GetEnvironmentVariable(RepositorySetting)",
            "Projection sits below Host, so it cannot reach MotifSettings"),
        new("src/SIL.Motif.RecordStore/ParallelWork.cs", "Environment.GetEnvironmentVariable(WorkersVariable)",
            "RecordStore sits below Host, so it cannot reach MotifSettings"),
        new("src/SIL.Motif.Host/MachineScope.cs", "Path.GetTempPath()",
            "the module's own temp root, which every other temp path is built from"),
        new("src/SIL.Motif.Generator/Program.cs", "Path.GetTempPath()",
            "the generator is a build-time tool below Host, so it cannot reach MachineScope"),
        new("src/SIL.Motif.Host/PanGloss/WorkerMutexOwner.cs", "new Mutex(false, name)",
            "the Windows owner of a MachineScope lock name, where a named mutex is the machine-wide lock"),
        new("src/SIL.Motif.Host/LcmUtils/ProjectStartupGate.cs", "new Mutex(false,",
            "the startup gate's named mutexes take MachineScope names; moving it onto a file lock changes lock behaviour and is a separate change"),
        new("src/SIL.Motif.App/Services/MotifTrace.cs", "Path.GetTempPath",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Services/UserPreferencesStore.cs", "new Mutex(",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("src/SIL.Motif.App/Walkthroughs/ReleasePathwayReplay.cs", "Path.GetTempPath",
            "the GUI is paused, so its sources are left alone until it returns"),
        new("tests/SIL.Motif.Tests.Contract/Process/HeadlessGuardTests.cs", "OperatingSystem.IsWindows() ? \"SIL.Motif.App.exe\"",
            "the guard pins the paused App launcher's exact text, which still asks OperatingSystem"),
        new("tests/FakePanGloss/Program.cs", "Console.",
            "a stand-in for the pangloss executable, a child process whose standard streams are its interface"),
        new("tests/Shared/ProcessMemoryDiagnostics.cs", "Console.WriteLine",
            "a test-host startup checkpoint, written before any test or output helper exists"),
        new("tests/SIL.Motif.Tests.Support/TestFixtures/TestScriptStandardInput.cs", "Console.OpenStandardInput()",
            "reads the private input the test script gave this test process, below the invocation scope"),
        new("src/SIL.Motif.Host/PanGloss/UnixPanGlossJob.cs", "_cgroup.Kill()",
            "this ends a cgroup through the kernel's cgroup.kill file, not a Process"),
        new("src/SIL.Motif.Host/PanGloss/WindowsCpuJob.cs", "process.Kill(entireProcessTree",
            "the Windows adapter of the module's own platform machinery"),
        new("src/SIL.Motif.Host/PanGloss/WindowsCpuJob.cs", "Process.Start(startInfo)",
            "the Windows adapter starts the child it then assigns to its job"),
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
        new("src/SIL.Motif.Cli/TunnelSuperviseCommand.cs", ".Kill(entireProcessTree",
            "the tunnel supervisor owns its child's session and moves onto the module last"),
        new("src/SIL.Motif.Cli/TunnelSuperviseCommand.cs", ".WaitForExit(",
            "the tunnel supervisor owns its child's session and moves onto the module last"),
        new("src/SIL.Motif.Cli/TunnelSuperviseCommand.cs", "Process.Start(",
            "the tunnel supervisor owns its child's session and moves onto the module last"),
        new("src/SIL.Motif.App/Program.cs", "Process.Start(",
            "the App's passthrough relaunch; the GUI is paused, so its code is left alone"),
        new("src/SIL.Motif.App/Program.cs", ".WaitForExit(",
            "the App's passthrough relaunch; the GUI is paused, so its code is left alone"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/SourceArtifact.cs", "Process.Start(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/SourceArtifact.cs", ".WaitForExit(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/CompiledHelpExtractor.cs", "Process.Start(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("src/SIL.Motif.Generator/Descriptions/Harvest/CompiledHelpExtractor.cs", ".WaitForExit(",
            "a build-time dev tool outside the product, exempt from the module"),
        new("src/SIL.Motif.App/Services/ApplicationFacts.cs", "OperatingSystem.IsWindows()",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("src/SIL.Motif.App/Services/MotifTrace.cs", "OperatingSystem.IsWindows()",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("src/SIL.Motif.App/Services/UserPreferenceViewState.cs", "OperatingSystem.IsLinux()",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("src/SIL.Motif.App/ViewModels/ProjectFreshness.cs", "OperatingSystem.IsLinux()",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("src/SIL.Motif.App/ViewModels/WorkspaceShellViewModel.ProjectIdentity.cs", "OperatingSystem.IsLinux()",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("src/SIL.Motif.App/ViewModels/WorkspaceShellViewModel.cs", "OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("src/SIL.Motif.App/ViewModels/WorkspaceShellViewModel.cs", "OperatingSystem.IsLinux() ? StringComparison.Ordinal",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("src/SIL.Motif.App/Walkthroughs/ReleasePathwayReplay.cs", "OperatingSystem.IsWindows()",
            "the GUI is paused, so its path comparisons are left alone until it returns"),
        new("tests/FakePanGloss/Program.cs", "OperatingSystem.IsWindows()",
            "a stand-in executable that references no Motif assembly, so it cannot call HostPaths"),
        new("tests/SIL.Motif.Tests.Cli/Cli/AssessmentCostPresentationTests.cs", "DoesNotContain(\"9876\"",
            "the cost render is built from literal fixtures; 9876 is a fixture work count that must stay hidden"),
        new("tests/SIL.Motif.Tests.Cli/Cli/AssessmentCostPresentationTests.cs", "DoesNotContain(\"750\"",
            "literal fixture count that must not leak into the rendered share"),
        new("tests/SIL.Motif.Tests.Cli/Cli/CatalogTextRenderingTests.cs", "DoesNotContain(\"20000\"",
            "literal fixture work limit that the capped line must not print"),
        new("tests/SIL.Motif.Tests.Cli/Cli/CatalogTextRenderingTests.cs", "DoesNotContain(\"300\"",
            "literal fixture timing that the unavailable comparison must not print"),
        new("tests/SIL.Motif.Tests.Cli/Cli/TimingCostPresentationTests.cs", "DoesNotContain(\"765\"",
            "literal fixture timing in a response built in the test; no generated id in the output"),
        new("tests/SIL.Motif.Tests.Mcp/TimingCostPresentationTests.cs", "DoesNotContain(\"765\"",
            "literal fixture timing in a response built in the test; no generated id in the output"),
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
        new("tests/SIL.Motif.Tests.Commands/PanGloss/WarmPanGlossPoolTests.cs", "clock.Elapsed < TimeSpan.FromSeconds(20)",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Worker/Worker/StoreFileIdentityTests.cs", "started.Elapsed < Wait.Scaled(TimeSpan.FromSeconds(10))",
            "bounds a hang, not speed: the limit is far above the real time, so only a stuck wait fails it"),
        new("tests/SIL.Motif.Tests.Worker/Worker/ClaimedJobTests.cs", "timer.Elapsed + TimeSpan.FromSeconds(1)",
            "compares the claim timer to the same timer a moment later; there is no wall-clock budget in it"),
    ];

    private static readonly Regex RawWait = new(
        @"\.(?:WaitAsync|Wait|WaitForExit)\(\s*(?:TimeSpan\.From(?<unit>Seconds|Milliseconds|Minutes)\(\s*(?<n>\d[\d_]*(?:\.\d+)?)\s*\)|(?<ms>\d[\d_]*)\s*[,)])");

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
        var excluded = string.Join("; ", ExcludedRoots.Select(root => $"{root.Path} ({root.Reason})"));
        output.WriteLine($"test-hygiene: scanned {files.Count} file(s); excluded {excluded}.");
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
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            var number = index + 1;
            if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
            var isTool = path.StartsWith("tools/", StringComparison.Ordinal);

            foreach (var (token, reason, scope) in BannedSymbols)
            {
                if (!InScope(path, scope) || (isTool && !scope.StartsWith(PlatformRoots, StringComparison.Ordinal))) continue;
                var comment = CommentStart(line);
                var hits = token.StartsWith('~')
                    ? Regex.Matches(line, token[1..]).Select(match => match.Index)
                    : Occurrences(line, token);
                foreach (var at in hits)
                {
                    if (at >= comment || InsideString(line, at)) continue;
                    yield return new(path, number, "banned-symbol", $"{token.TrimStart('~')} is banned: {reason}");
                }
            }

            if (isTool) continue;

            if (path != FileIdentityModule && (IdentityImport.IsMatch(line) ||
                    (IdentityDeclaration.Match(line) is { Success: true } declared && !InsideString(line, declared.Index))))
                yield return new(path, number, "file-identity-import",
                    "a file's device, inode or file id is read through FileIdentity.Read, the one reader of it");

            var osTerm = CaseOsTerm.Match(line);
            var namedFlag = CaseNamedOsFlag.Match(line);
            if ((osTerm.Success && osTerm.Index < CommentStart(line) && !InsideString(line, osTerm.Index) &&
                    CaseFold.IsMatch(Statement(lines, index))) ||
                (namedFlag.Success && namedFlag.Index < CommentStart(line) && !InsideString(line, namedFlag.Index)))
                yield return new(path, number, "path-case-policy",
                    "a path's case rule is chosen per OS here; use HostPaths.Comparison, HostPaths.Comparer or HostPaths.Key, which fold case on Windows and macOS");

            if (!path.StartsWith("tests/", StringComparison.Ordinal)) continue;

            foreach (Match wait in RawWait.Matches(line))
            {
                if (InsideString(line, wait.Index)) continue;
                var seconds = WaitSeconds(wait);
                if (seconds <= RawWaitLimitSeconds)
                    yield return new(path, number, "test-raw-wait", $"a raw wait of {seconds:0.###} s; use Wait.Bound(task, why, timeout)");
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

            var jsonKey = JsonKeyNeedle.Match(Statement(lines, index));
            if (jsonKey.Success && JsonKeyCall.IsMatch(line) && !InsideString(line, jsonKey.Index))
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

    private static double WaitSeconds(Match wait)
    {
        if (wait.Groups["ms"].Success)
            return double.Parse(wait.Groups["ms"].Value.Replace("_", ""), CultureInfo.InvariantCulture) / 1000;
        var amount = double.Parse(wait.Groups["n"].Value.Replace("_", ""), CultureInfo.InvariantCulture);
        return wait.Groups["unit"].Value switch
        {
            "Milliseconds" => amount / 1000,
            "Minutes" => amount * 60,
            _ => amount,
        };
    }

    private static List<TestSourceFile> CollectTestFiles(string repoRoot)
    {
        var files = new List<TestSourceFile>();
        foreach (var full in new[] { "tests", "src", "tools" }.Select(folder => Path.Combine(repoRoot, folder)).Where(Directory.Exists)
                     .SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)))
        {
            var relative = Path.GetRelativePath(repoRoot, full).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)) continue;
            if (ExcludedRoots.Any(root => relative.StartsWith(root.Path, StringComparison.Ordinal))) continue;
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
