using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>
/// Every PanGloss run leaves one structured record (argv, working directory, input digests, wall time, exit status, stop
/// reason) in the scope that made it, and the read of that scope stays inside its byte budget.
/// </summary>
public sealed class PanGlossInvocationRecordTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "motif-invocation-records-" + Guid.NewGuid().ToString("N"));

    public PanGlossInvocationRecordTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        using var relocated = Use();
        try { Directory.Delete(_root, true); }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { }
    }

    // The relocation is async-local, so each test opens it itself rather than in the constructor.
    private IDisposable Use() => PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));

    private PanGlossInvoker Invoker() => new(FakeParser.ExecutablePath, new MachinePanGlossQueue(new[]
    {
        "Local\\MotifInvocationRecordTests-" + Guid.NewGuid().ToString("N") + "-0",
        "Local\\MotifInvocationRecordTests-" + Guid.NewGuid().ToString("N") + "-1",
    }));

    private string File_(string name, string text)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task ARunInAJobScopeRecordsItsArgvWorkingDirectoryInputDigestsAndExit()
    {
        using var relocated = Use();
        var project = File_("p.fwdata", "the fake parser never reads this.");
        FakeParser.Behave(_root, new { });
        using var invoker = Invoker();
        PanGlossOutcome outcome;
        using (PanGlossInvocationStore.BeginScope("job-1"))
            outcome = await invoker.RunAsync(new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")), "import-label", CancellationToken.None);


        var page = PanGlossInvocationStore.Read("job-1", 0, null)!;
        var run = Assert.Single(page.Items);
        Assert.Equal(1, page.Total);
        Assert.Equal("import-label", run.Label);
        Assert.Equal("import", run.Subcommand);
        Assert.Equal(FakeParser.ExecutablePath, run.Argv[0]);
        Assert.Equal(["import", project], run.Argv.Skip(1).Take(2));
        Assert.Equal(Directory.GetCurrentDirectory(), run.WorkingDirectory);
        var input = Assert.Single(run.Inputs);
        Assert.Equal(project, input.Path);
        Assert.Equal(new FileInfo(project).Length, input.Bytes);
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(project))), input.Sha256);
        Assert.Equal("completed", run.Status);
        Assert.IsType<PanGlossOutcome.Completed>(outcome);
        Assert.True(run.WallSeconds >= 0);
        Assert.Equal(0, run.ExitCode);
        Assert.False(PanGlossInvocationStore.Exists(PanGlossInvocationStore.Unscoped));
    }

    [Fact]
    public async Task ARunOutsideAJobIsFiledAsUnscoped_AndAFailureIsRecordedAsOne()
    {
        using var relocated = Use();
        var project = File_("q.fwdata", "x");
        FakeParser.Behave(_root, new { mode = "fail", exitCode = 1, standardError = "boom" });
        using var invoker = Invoker();
        await invoker.RunAsync(new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")), "failing", CancellationToken.None);

        var run = Assert.Single(PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Items);
        Assert.Equal("refused", run.Status);
        Assert.Equal("failure", run.StopReason);
        Assert.Equal(1, run.ExitCode);
        Assert.Contains("boom", run.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWallClockStopIsRecordedAsTheDeadline()
    {
        using var relocated = Use();
        var project = File_("h.fwdata", "x");
        FakeParser.Behave(_root, new { heartbeatPath = Path.Combine(_root, "heartbeat.txt") });
        using var invoker = Invoker();
        var outcome = await invoker.RunAsync(new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")), "hang",
            CancellationToken.None, TimeSpan.FromSeconds(2));

        Assert.IsType<PanGlossOutcome.TimedOut>(outcome);
        var run = Assert.Single(PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Items);
        Assert.Equal("timed-out", run.Status);
        Assert.Equal("deadline", run.StopReason);
        Assert.True(run.WallSeconds >= 1.5, run.WallSeconds.ToString());
    }

    [Fact]
    public async Task AnAbsentParserStillLeavesAnUnavailableRecord()
    {
        using var relocated = Use();
        var project = File_("a.fwdata", "x");
        using var invoker = new PanGlossInvoker(Path.Combine(_root, "no-such-dir", FakeParser.ExecutableFileName),
            new MachinePanGlossQueue(new[] { "Local\\MotifInvocationRecordTests-" + Guid.NewGuid().ToString("N") }));
        await invoker.RunAsync(new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")), "absent", CancellationToken.None);

        var run = Assert.Single(PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Items);
        Assert.Equal("unavailable", run.Status);
        Assert.Equal("failure", run.StopReason);
    }

    [Fact]
    public void ARecordsFileKeepsOnlyTheNewestRecords_AndPagesStayInsideTheByteBudget()
    {
        using var relocated = Use();
        using var scope = PanGlossInvocationStore.BeginScope("job-many");
        for (var index = 0; index < PanGlossInvocationStore.MaximumRecords + 5; index++)
            PanGlossInvocationStore.Append(Sample("label-" + index, new string('a', 900)));

        var first = PanGlossInvocationStore.Read("job-many", 0, null)!;
        Assert.Equal(PanGlossInvocationStore.MaximumRecords, first.Total);
        Assert.Equal("label-5", first.Items[0].Label);
        Assert.NotNull(first.NextCursor);
        Assert.True(Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(first)) < 8 * 1024);

        var seen = first.Items.Count;
        var page = first;
        while (page.NextCursor is { } next)
        {
            Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(next, out var offset));
            page = PanGlossInvocationStore.Read("job-many", offset, null)!;
            Assert.Equal(offset, page.Items[0].Sequence);
            seen += page.Items.Count;
        }
        Assert.Equal(PanGlossInvocationStore.MaximumRecords, seen);
        Assert.Single(PanGlossInvocationStore.Read("job-many", 0, 1)!.Items);
    }

    [Fact]
    public void RemovingAJobsScopeDeletesItsRecords()
    {
        using var relocated = Use();
        using (PanGlossInvocationStore.BeginScope("job-gone")) PanGlossInvocationStore.Append(Sample("x", "y"));
        Assert.True(PanGlossInvocationStore.Exists("job-gone"));
        PanGlossInvocationStore.Remove("job-gone");
        Assert.False(PanGlossInvocationStore.Exists("job-gone"));
        Assert.Null(PanGlossInvocationStore.Read("job-gone", 0, null));
    }

    private static PanGlossInvocation Sample(string label, string argument) => new(0, label, "screen", ["pangloss", argument],
        "/w", [], "1.0", "2026-12-10T00:00:00.0000000Z", 0.5, 0, "completed", null, null, null);
}
