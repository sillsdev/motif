using SIL.Motif.Host.Platform;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>Pins that no process this suite starts can be held open by a Windows crash dialog.</summary>
public sealed class CrashDialogsTests
{
    private const uint SemNoGpFaultErrorBox = 0x0002;

    [Fact]
    public void SuppressIsSafeOnEveryPlatform() => CrashDialogs.Suppress();

    [WindowsFact]
    public void SuppressTurnsOffTheWindowsCrashDialogForThisProcess()
    {
        CrashDialogs.Suppress();

        Assert.NotEqual(0u, NativeCalls.GetWindowsErrorMode() & SemNoGpFaultErrorBox);
    }

    // A dialog would keep the child alive on Windows; prompt exit is required on every OS.
    [Fact]
    public async Task AChildThatCrashesExitsWithTheCrashCodeRatherThanWaitingOnADialog()
    {
        var start = new ProcessStartInfo(FakeParser.ExecutablePath, "--crash-unhandled")
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment.Remove("ICU_DATA");
        // A child still open at the deadline is killed and reported as a TimeoutException: a dialog was holding it.
        var run = await TestChildren.RunAsync(start, Wait.Scaled(TimeSpan.FromSeconds(30)));

        var expectedCrashCode = HostPlatform.IsWindows ? unchecked((int)0xE0434352) : 134;
        Assert.True(run.ExitCode == expectedCrashCode,
            $"Expected exit code {expectedCrashCode}; got {run.ExitCode}.{Environment.NewLine}{run.Error}");
    }
}

internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!HostPlatform.IsWindows) Skip = "Windows error-mode APIs are only available on Windows.";
    }
}
