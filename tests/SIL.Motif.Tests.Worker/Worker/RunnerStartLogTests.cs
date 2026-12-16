using SIL.Motif.Worker;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>Covers the trace a runner leaves under the worker root, so a runner that died at start-up is findable.</summary>
public sealed class RunnerStartLogTests
{
    [Fact]
    public void ALogIsCappedAndOnlyTheNewestFewStartsAreKept()
    {
        using var root = TestTempDirectory.Create("runner-log-");
        for (var start = 0; start < 12; start++)
        {
            var log = RunnerStartLog.Open(root.FullName)!;
            for (var line = 0; line < 2000; line++) log.Append("line " + line);
            Thread.Sleep(5);
        }

        var files = Directory.GetFiles(Path.Combine(root.FullName, "runner-logs"));
        Assert.True(files.Length <= 8, files.Length.ToString());
        Assert.All(files, file => Assert.True(new FileInfo(file).Length <= 8 * 1024));
    }

    [UnixWorkerLockFact]
    public async Task ARunnerThatThrowsAtStartUpLeavesItsErrorWhereAUserCanFindIt()
    {
        using var temp = TestTempDirectory.Create("runner-log-");
        var real = Directory.CreateDirectory(Path.Combine(temp.FullName, "real")).FullName;
        var link = Path.Combine(temp.FullName, "link");
        Directory.CreateSymbolicLink(link, real);
        var root = Path.Combine(link, "root");

        var exit = await WorkerRuntime.RunAsync(["--root", root, "--no-parser"]);

        Assert.NotEqual(0, exit);
        var described = RunnerStartLog.Describe(root);
        Assert.NotNull(described);
        Assert.Contains("error:", described);
        Assert.Contains("reparse-point", described);
    }
}
