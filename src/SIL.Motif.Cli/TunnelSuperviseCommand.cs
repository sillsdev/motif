using System.Diagnostics;
using System.Runtime.InteropServices;
using SIL.Motif.Host;
using SIL.Motif.Host.Assistants;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Host.Processes;

namespace SIL.Motif.Cli;

internal static class TunnelSuperviseCommand
{
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(10);

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 9 || args[0] != "--owner-pid" || !int.TryParse(args[1], out var ownerPid) ||
            args[2] != "--owner-start" || !long.TryParse(args[3], out var ownerStart) ||
            args[4] != "--executable" || args[6] != "--state-dir" || args[8] != "--") return 1;
        if (!TunnelProcessRegistry.IsOwnerAlive(ownerPid, ownerStart)) return Fail("the owner is not running");
        var registry = new TunnelProcessRegistry(args[7]);
        var bundledDirectory = string.Empty;
        long childStart = 0;
        var terminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var terminate = HostPlatform.IsWindows ? null : PosixSignalRegistration.Create(PosixSignal.SIGTERM,
            context => { context.Cancel = true; terminated.TrySetResult(); });
        using var job = PanGlossContainment.CreateJob(memoryLimitBytes: null);
        ResidentChild? child = null;
        try
        {
            if (!HostPlatform.IsWindows)
            {
                bundledDirectory = TunnelUnixGroup.CanonicalDirectory(Path.GetDirectoryName(MachineScope.FullPath(args[5]))!);
                TunnelUnixGroup.StartSession();
                using var leader = Process.GetCurrentProcess();
                registry.RecordLeader(ownerPid, ownerStart, leader.Id, TunnelProcessIdentity.Start(leader), bundledDirectory);
            }
            if (!TunnelProcessRegistry.IsOwnerAlive(ownerPid, ownerStart)) return Fail("the owner stopped before the tunnel started");
            if (terminated.Task.IsCompleted) return 1;
            var spec = new ProcessSpec(args[5], args[9..])
            {
                Environment = ProcessEnvironment.Inherit,
                EnvironmentRemove = ["ICU_DATA"],
                WorkingDirectory = MachineScope.CurrentDirectory,
                InheritOutput = true,
            };
            child = new ChildProcesses(job).Start(spec);
            child.Input.Dispose();
            childStart = TryRecord(registry, ownerPid, ownerStart, child, bundledDirectory);
            using var stop = new CancellationTokenSource();
            var exit = child.Exited;
            var completed = await Task.WhenAny(exit, WaitForInputClosedAsync(),
                WaitForOwnerAsync(ownerPid, ownerStart, stop.Token), terminated.Task).ConfigureAwait(false);
            stop.Cancel();
            if (completed != exit) await child.StopAsync(StopGrace).ConfigureAwait(false);
            return child.HasExited ? child.ExitCode : 1;
        }
        catch (Exception error) when (error is ProcessStartFailedException or IOException or UnauthorizedAccessException or
            InvalidOperationException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            return Fail(error.ToString());
        }
        finally
        {
            if (child is not null)
            {
                if (!child.Exited.IsCompleted || !child.GroupConfirmedGone)
                    await child.StopAsync(StopGrace).ConfigureAwait(false);
                if (childStart != 0)
                {
                    try { registry.Forget(ownerPid, ownerStart, child.Id, childStart); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
                }
                child.Dispose();
            }
        }
    }

    private static long TryRecord(TunnelProcessRegistry registry, int ownerPid, long ownerStart,
        ResidentChild child, string bundledDirectory)
    {
        if (child.HasExited) return 0;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(child.Id);
            if (process.HasExited) return 0;
            var childStart = TunnelProcessIdentity.Start(process);
            registry.Record(ownerPid, ownerStart, process,
                HostPlatform.IsWindows ? 0 : child.Id,
                HostPlatform.IsWindows ? 0 : childStart, bundledDirectory);
            return childStart;
        }
        catch (ArgumentException) { return 0; }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
            && (child.HasExited || process is null || HasExited(process)))
        {
            return 0;
        }
        finally { process?.Dispose(); }
    }

    private static bool HasExited(Process process)
    {
        try { return process.HasExited; }
        catch (InvalidOperationException) { return true; }
    }

    private static int Fail(string reason)
    {
        Console.Error.WriteLine("tunnel-supervise: " + reason);
        return 1;
    }

    private static async Task WaitForInputClosedAsync()
    {
        var input = Console.OpenStandardInput();
        var buffer = new byte[1];
        while (await input.ReadAsync(buffer).ConfigureAwait(false) != 0) { }
    }

    private static async Task WaitForOwnerAsync(int pid, long start, CancellationToken cancellation)
    {
        while (TunnelProcessRegistry.IsOwnerAlive(pid, start))
            await Task.Delay(200, cancellation).ConfigureAwait(false);
    }
}
