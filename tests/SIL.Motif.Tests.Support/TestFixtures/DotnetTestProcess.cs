using System.Diagnostics;
using Xunit;

namespace SIL.Motif.Tests.TestFixtures;

internal static class DotnetTestProcess
{
    internal static ProcessStartInfo CreateTestStartInfo(string projectPath, string filter)
    {
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
            ?? throw new InvalidOperationException("The test configuration directory is missing.");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("test");
        start.ArgumentList.Add(projectPath);
        start.ArgumentList.Add("--configuration");
        start.ArgumentList.Add(configuration);
        start.ArgumentList.Add("--no-build");
        start.ArgumentList.Add("--no-restore");
        start.ArgumentList.Add("--filter");
        start.ArgumentList.Add(filter);
        foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64" })
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (value is not null) start.Environment[name] = value;
        }
        start.Environment.Remove("ICU_DATA");
        // The child redirects its own temporary directory, so it starts from the real one rather than this run's root.
        foreach (var name in new[] { "TMPDIR", "TMP", "TEMP" })
            start.Environment[name] = TestTempDirectory.OriginalTempPath;
        // The child names one test; a shard of the parent run would filter that class out.
        start.Environment.Remove(ShardedTestFramework.ShardVariable);
        start.Environment.Remove(TestClassSelection.Variable);
        start.Environment.Remove(ShardedTestFramework.CoverageMapVariable);
        return start;
    }

    /// <summary>
    /// Waits until a child test process has written <paramref name="readyFile"/>, or fails with the child's own
    /// output the moment it exits without writing it.
    /// </summary>
    /// <remarks>
    /// A child <c>dotnet test</c> starts MSBuild and a test host, which a loaded machine slows without bound, so
    /// the wait ends on the child's state rather than a guess at its boot time; the ceiling only catches a hang.
    /// </remarks>
    internal static async Task WaitForReadyAsync(Process child, string readyFile, Task<string> output, Task<string> error)
    {
        var hangCeiling = TimeSpan.FromMinutes(5);
        var held = await Wait.ForAsync(() => File.Exists(readyFile) || child.HasExited, hangCeiling);
        if (File.Exists(readyFile)) return;
        var detail = held
            ? "the child test process exited with code " + child.ExitCode + " before it was ready"
            : "the child test process was still starting after " + hangCeiling.TotalMinutes + " minutes";
        if (child.HasExited)
        {
            await Task.WhenAll(output, error).WaitAsync(TimeSpan.FromSeconds(10));
            detail += Environment.NewLine + await output + Environment.NewLine + await error;
        }
        Assert.Fail(detail);
    }
}
