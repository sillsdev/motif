using System.Diagnostics;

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
}
