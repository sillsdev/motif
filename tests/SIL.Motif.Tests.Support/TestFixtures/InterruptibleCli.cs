using System.Diagnostics;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;

namespace SIL.Motif.Tests.TestFixtures;

public sealed class InterruptibleCli : IDisposable
{
    private const int UnixTerminateSignal = 15;
    private readonly TestChild _child;

    private InterruptibleCli(TestChild child) => _child = child;

    public int Id => _child.Id;

    public bool HasExited => _child.HasExited;

    public int ExitCode => _child.ExitCode;

    /// <summary>
    /// Starts the CLI as a POSIX shell starts a background job: with SIGINT ignored, a disposition that survives exec.
    /// </summary>
    public static InterruptibleCli StartWithInterruptIgnored(ProcessStartInfo start) => StartIgnoring("INT", start);

    /// <summary>Starts the CLI as <c>nohup</c> does: with SIGHUP ignored.</summary>
    public static InterruptibleCli StartWithHangUpIgnored(ProcessStartInfo start) => StartIgnoring("HUP", start);

    private static InterruptibleCli StartIgnoring(string signal, ProcessStartInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (HostPlatform.IsWindows)
            throw new PlatformNotSupportedException("An ignored signal is a Unix process state.");
        var arguments = start.ArgumentList.ToArray();
        start.ArgumentList.Clear();
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("trap '' " + signal + "; exec \"$0\" \"$@\"");
        start.ArgumentList.Add(start.FileName);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.FileName = "/bin/sh";
        return Start(start);
    }

    public static InterruptibleCli Start(ProcessStartInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        start.Environment.Remove("ICU_DATA");
        return new InterruptibleCli(TestChildren.Start(start, keepInput: false, interruptible: true));
    }

    // SIGINT reaches the CLI's CancelKeyPress handler on Unix, as Ctrl+Break does on Windows.
    public bool Interrupt() => _child.Interrupt();

    /// <summary>Sends SIGTERM, as a harness or a unit stop does; Unix only.</summary>
    public bool Terminate() => !HostPlatform.IsWindows && !_child.HasExited && UnixNative.Kill(_child.Id, UnixTerminateSignal) == 0;

    /// <summary>Sends SIGHUP, as a closed terminal does; Unix only.</summary>
    public bool HangUp() => !HostPlatform.IsWindows && !_child.HasExited && UnixNative.Kill(_child.Id, 1) == 0;

    /// <summary>Sends SIGKILL to the CLI alone, leaving whatever it started to fend for itself; Unix only.</summary>
    public bool HardKill() => !HostPlatform.IsWindows && !_child.HasExited && UnixNative.Kill(_child.Id, 9) == 0;

    public async Task WaitForExitAsync()
    {
        await _child.Exited.ConfigureAwait(false);
        await Task.WhenAll(_child.Output, _child.Error).ConfigureAwait(false);
    }

    public void Stop() => _child.Stop();

    public string ReadStdout() => _child.Output.IsCompleted ? _child.Output.GetAwaiter().GetResult() : string.Empty;

    public string ReadStderr() => _child.Error.IsCompleted ? _child.Error.GetAwaiter().GetResult() : string.Empty;

    public void Dispose() => _child.Dispose();
}
