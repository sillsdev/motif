using SIL.Motif.Host;
using System.Diagnostics;
using System.Globalization;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host.Assistants;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Covers <c>motif tunnel-supervise</c> startup validation, forwarding, working directory and group shutdown.</summary>
public sealed class TunnelSuperviseTests : IDisposable
{
    private static readonly TimeSpan BoundedWait = TimeSpan.FromSeconds(30);
    private readonly string _directory = MachineScope.UniqueScratch("motif-tunnel-test-");
    private readonly string _stateDir;

    public TunnelSuperviseTests()
    {
        Directory.CreateDirectory(_directory);
        _stateDir = Path.Combine(_directory, "state");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static (int Pid, long Start) CurrentOwner()
    {
        using var current = Process.GetCurrentProcess();
        return (current.Id, TunnelProcessIdentity.Start(current));
    }

    private static ProcessStartInfo SupervisorStart(string[] superviseArgs, string? workingDirectory = null,
        string? pidFile = null, string? icuData = null)
    {
        var cli = CliProcess.NewStart();
        ProcessStartInfo start;
        if (HostPlatform.IsWindows)
        {
            start = cli;
            start.ArgumentList.Add("tunnel-supervise");
            foreach (var argument in superviseArgs) start.ArgumentList.Add(argument);
        }
        else
        {
            // Run as a non-leader child so setsid() succeeds under TestChildren's process group.
            start = new ProcessStartInfo("/bin/sh");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(pidFile is null
                ? "\"$0\" \"$@\"; rc=$?; :; exit $rc"
                : "/bin/sh -c 'printf \"%s\" \"$$\" > \"$1\"; shift; exec \"$@\"' _ \"$0\" \"$@\"; rc=$?; :; exit $rc");
            if (pidFile is not null) start.ArgumentList.Add(pidFile);
            start.ArgumentList.Add(cli.FileName);
            start.ArgumentList.Add("tunnel-supervise");
            foreach (var argument in superviseArgs) start.ArgumentList.Add(argument);
            start.Environment[MotifSettings.WorkerRoot] = cli.Environment[MotifSettings.WorkerRoot];
        }
        if (workingDirectory is not null) start.WorkingDirectory = workingDirectory;
        if (icuData is not null)
        {
            start.Environment["ICU_DATA"] = icuData;
            // CoreCLR aborts on macOS if ICU_DATA is invalid; tunnel-supervise itself needs no ICU.
            start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";
        }
        return start;
    }

    private static bool IsGone(int processId)
    {
        if (HostPlatform.IsWindows)
        {
            try { using var process = Process.GetProcessById(processId); return process.HasExited; }
            catch (ArgumentException) { return true; }
        }
        if (!UnixProcessIdentity.ProcessExists(processId)) return true;
        var own = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        var target = processId.ToString(CultureInfo.InvariantCulture);
        var table = ToolProcess.Run(new ProcessStartInfo("ps", ["-o", "pid=,stat=", "-p", own + "," + target])
        {
            RedirectStandardOutput = true,
        });
        var states = table.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2)
            .ToDictionary(parts => parts[0], parts => parts[1]);
        return !states.TryGetValue(target, out var state) || state.StartsWith('Z');
    }

    private static async Task<int> ReadPidAsync(string path)
    {
        await Wait.UntilAsync(() => File.Exists(path) && new FileInfo(path).Length > 0, timeout: BoundedWait);
        return int.Parse((await File.ReadAllTextAsync(path)).Trim(), CultureInfo.InvariantCulture);
    }

    [Fact]
    public async Task RejectsMissingArguments()
    {
        var result = await TestChildren.RunAsync(SupervisorStart(["--owner-pid", "1"]), Wait.Scaled(BoundedWait));

        Assert.Equal(1, result.ExitCode);
    }

    [Fact]
    public async Task RejectsMismatchedOwnerStart()
    {
        var (pid, start) = CurrentOwner();
        var args = new[]
        {
            "--owner-pid", pid.ToString(CultureInfo.InvariantCulture),
            "--owner-start", (start + 1).ToString(CultureInfo.InvariantCulture),
            "--executable", FakeParser.ExecutablePath,
            "--state-dir", _stateDir,
            "--",
        };

        var result = await TestChildren.RunAsync(SupervisorStart(args), Wait.Scaled(BoundedWait));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("tunnel-supervise: the owner is not running", result.Error);
    }

    [Fact]
    public async Task ReportsMissingExecutableOnStandardError()
    {
        var (pid, start) = CurrentOwner();
        var missing = Path.Combine(_directory, "no-such-tunnel-binary");
        var args = new[]
        {
            "--owner-pid", pid.ToString(CultureInfo.InvariantCulture),
            "--owner-start", start.ToString(CultureInfo.InvariantCulture),
            "--executable", missing,
            "--state-dir", _stateDir,
            "--",
        };

        var result = await TestChildren.RunAsync(SupervisorStart(args), Wait.Scaled(BoundedWait));

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("tunnel-supervise:", result.Error);
    }

    [RequiresUnixFact]
    public async Task ForwardsOutputExitCodeWorkingDirectoryAndStripsIcuData()
    {
        var (pid, start) = CurrentOwner();
        var workDir = Path.Combine(_directory, "cwd");
        Directory.CreateDirectory(workDir);
        var args = new[]
        {
            "--owner-pid", pid.ToString(CultureInfo.InvariantCulture),
            "--owner-start", start.ToString(CultureInfo.InvariantCulture),
            "--executable", "/bin/sh",
            "--state-dir", _stateDir,
            "--", "-c", "printf 'out:%s:%s' \"$(pwd -P)\" \"${ICU_DATA:-unset}\"; printf 'err:tunnel-check' >&2; exit 42",
        };

        using var supervisor = TestChildren.Start(SupervisorStart(args, workingDirectory: workDir, icuData: "/should-be-dropped"), keepInput: true);
        await Wait.Bound(supervisor.Exited, "the tunnel supervisor to exit");
        var stdout = await Wait.Bound(supervisor.Output, "the tunnel supervisor stdout to drain");
        var stderr = await Wait.Bound(supervisor.Error, "the tunnel supervisor stderr to drain");

        Assert.Equal(42, supervisor.ExitCode);
        var expectedDir = TunnelUnixGroup.CanonicalDirectory(workDir);
        Assert.Equal($"out:{expectedDir}:unset", stdout);
        Assert.Equal("err:tunnel-check", stderr);
    }

    [RequiresUnixFact]
    public async Task ClosingStandardInputStopsChildAndStubbornGrandchildAndForgetsRecord()
    {
        var (pid, start) = CurrentOwner();
        var childPidFile = Path.Combine(_directory, "child.pid");
        var grandchildPidFile = Path.Combine(_directory, "grandchild.pid");
        var args = new[]
        {
            "--owner-pid", pid.ToString(CultureInfo.InvariantCulture),
            "--owner-start", start.ToString(CultureInfo.InvariantCulture),
            "--executable", "/bin/sh",
            "--state-dir", _stateDir,
            "--", "-c",
            "trap '' TERM; printf '%s' \"$$\" > \"$1\"; (trap '' TERM; sleep 120) & printf '%s' \"$!\" > \"$2\"; wait",
            "tunnel-child", childPidFile, grandchildPidFile,
        };

        using var supervisor = TestChildren.Start(SupervisorStart(args), keepInput: true);
        try
        {
            var childPid = await ReadPidAsync(childPidFile);
            var grandchildPid = await ReadPidAsync(grandchildPidFile);
            await Wait.UntilAsync(() => Directory.Exists(_stateDir) && Directory.GetFiles(_stateDir, "tunnel-*.json").Length == 1, timeout: BoundedWait);

            supervisor.Input.Dispose();
            await Wait.Bound(supervisor.Exited, "the tunnel supervisor to exit after stdin closed");

            Assert.True(IsGone(childPid), "the tunnel child was still running after supervisor stdin closed");
            Assert.True(IsGone(grandchildPid), "the tunnel grandchild was still running after supervisor stdin closed");
            Assert.Empty(Directory.GetFiles(_stateDir, "tunnel-*.json"));
        }
        finally { supervisor.Input.Dispose(); }
    }

    [RequiresUnixFact]
    public async Task SigTermStopsChildAndStubbornGrandchild()
    {
        var (pid, start) = CurrentOwner();
        var supervisorPidFile = Path.Combine(_directory, "supervisor.pid");
        var grandchildPidFile = Path.Combine(_directory, "grandchild-term.pid");
        var args = new[]
        {
            "--owner-pid", pid.ToString(CultureInfo.InvariantCulture),
            "--owner-start", start.ToString(CultureInfo.InvariantCulture),
            "--executable", "/bin/sh",
            "--state-dir", _stateDir,
            "--", "-c",
            "trap '' TERM; (trap '' TERM; sleep 120) & printf '%s' \"$!\" > \"$1\"; wait",
            "tunnel-child", grandchildPidFile,
        };

        using var supervisor = TestChildren.Start(SupervisorStart(args, pidFile: supervisorPidFile), keepInput: true);
        try
        {
            var supervisorPid = await ReadPidAsync(supervisorPidFile);
            var grandchildPid = await ReadPidAsync(grandchildPidFile);

            Assert.Equal(0, UnixNative.Kill(supervisorPid, 15));
            await Wait.Bound(supervisor.Exited, "the tunnel supervisor to exit after SIGTERM");

            Assert.True(IsGone(grandchildPid), "the tunnel grandchild was still running after SIGTERM");
        }
        finally { supervisor.Input.Dispose(); }
    }
}
