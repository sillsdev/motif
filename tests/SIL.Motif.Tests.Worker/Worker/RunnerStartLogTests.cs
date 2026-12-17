using SIL.Motif.Contract.Settings;
using System.Text;
using SIL.Motif.Worker;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Worker;

/// <summary>Covers the trace a runner leaves under the worker root, so a runner that died at start-up is findable.</summary>
public sealed class RunnerStartLogTests
{
    [Fact]
    public void ALogIsCappedInBytesAndOnlyTheNewestFewStartsAreKept()
    {
        using var root = TestTempDirectory.Create("runner-log-");
        var baseTime = DateTime.UtcNow.AddMinutes(-1);
        for (var start = 0; start < 12; start++)
        {
            var path = RunnerStartLog.Allocate(root.FullName)!;
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, baseTime.AddSeconds(start));
        }
        Assert.True(Directory.GetFiles(Path.Combine(root.FullName, "runner-logs")).Length <= 8);

        var log = RunnerStartLog.Open(root.FullName)!;
        for (var line = 0; line < 2000; line++) log.Append("é line " + line);

        Assert.True(new FileInfo(log.Path).Length <= 8 * 1024);
    }

    [Fact]
    public void AHugeExceptionStillKeepsItsTypeAndMessageAfterTheLogFilledUp()
    {
        using var root = TestTempDirectory.Create("runner-log-");
        var log = RunnerStartLog.Open(root.FullName)!;
        for (var line = 0; line < 2000; line++) log.Append("filler " + line);

        log.AppendError(new InvalidOperationException("the real reason " + new string('m', 20_000)));

        var described = RunnerStartLog.Describe(log.Path);
        Assert.Contains("error: System.InvalidOperationException: the real reason", described);
        Assert.True(new FileInfo(log.Path).Length <= 8 * 1024);
        Assert.Matches(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z", described);
    }

    [UnixWorkerLockFact]
    public async Task ARunnerThatThrowsAtStartUpLeavesItsErrorWhereAUserCanFindIt()
    {
        using var temp = TestTempDirectory.Create("runner-log-");
        var real = Directory.CreateDirectory(Path.Combine(temp.FullName, "real")).FullName;
        var link = Path.Combine(temp.FullName, "link");
        Directory.CreateSymbolicLink(link, real);
        var root = Path.Combine(link, "root");
        var path = RunnerStartLog.Allocate(root)!;
        using var named = AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.RunnerStartLog.Name] = path });

        var exit = await WorkerRuntime.RunAsync(["--root", root, "--no-parser"]);

        Assert.NotEqual(0, exit);
        var described = RunnerStartLog.Describe(path);
        Assert.Contains("error: System.ArgumentException", described);
        Assert.Contains("reparse-point", described);
    }
}
