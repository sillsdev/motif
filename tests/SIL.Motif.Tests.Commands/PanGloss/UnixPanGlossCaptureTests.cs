using SIL.Motif.Host;
using SIL.Motif.Host.Platform;
using System.Diagnostics;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using System.Runtime.Versioning;

namespace SIL.Motif.Tests.PanGloss;

public sealed class UnixPanGlossCaptureTests
{
    [UnsupportedOSPlatform("windows")]
    [RequiresUnixFact]
    public async Task LiveCaptureFilesArePrivateAndRemovedWhenTheChildExits()
    {
        var captureDirectory = MachineScope.UniqueScratch("motif-pangloss-capture-");
        Directory.CreateDirectory(captureDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var ready = Path.Combine(captureDirectory, "ready");
        var outputToken = "motif-out-" + Guid.NewGuid().ToString("N");
        var errorToken = "motif-err-" + Guid.NewGuid().ToString("N");
        string[] captures = [];
        string? standardOutput = null;
        string? standardError = null;
        try
        {
            var startInfo = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add($"printf '%s' {ShellQuote(outputToken)}; " +
                $"printf '%s' {ShellQuote(errorToken)} >&2; : > {ShellQuote(ready)}; sleep 60");
            using var containment = new UnixPanGlossJob(4UL * 1024 * 1024 * 1024,
                HostPlatform.IsLinux, captureDirectory);
            var process = containment.Start(startInfo);
            try
            {
                await Wait.UntilAsync(() => File.Exists(ready), timeout: TimeSpan.FromSeconds(15));
                captures = Directory.GetFiles(captureDirectory, "motif-pangloss-*.out");

                Assert.Equal(2, captures.Length);
                foreach (var path in captures)
                    Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            }
            finally
            {
                try
                {
                    containment.Terminate(process);
                    await Wait.Bound(process.WaitForExitAsync(CancellationToken.None), "the terminated unix PanGloss job to exit", TimeSpan.FromSeconds(15));
                    standardOutput = await process.ReadStandardOutputAsync();
                    standardError = await process.ReadStandardErrorAsync();
                }
                finally
                {
                    process.Dispose();
                }
            }

            Assert.Equal(outputToken, standardOutput);
            Assert.Equal(errorToken, standardError);
            Assert.All(captures, path => Assert.False(File.Exists(path)));
        }
        finally
        {
            try
            {
                Directory.Delete(captureDirectory, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
