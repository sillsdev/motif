using SIL.Motif.Host;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Settings;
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
        MachineScope.UniqueScratch("motif-invocation-records-");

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
        Assert.Equal("label-" + (PanGlossInvocationStore.MaximumRecords + 4), first.Items[0].Label);
        Assert.NotNull(first.NextCursor);
        Assert.True(Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(first)) < 8 * 1024);

        var seen = first.Items.Count;
        var page = first;
        while (page.NextCursor is { } next)
        {
            Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(next, out var offset));
            page = PanGlossInvocationStore.Read("job-many", offset, null)!;
            Assert.Equal(PanGlossInvocationStore.MaximumRecords - 1 - offset, page.Items[0].Sequence);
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
        PanGlossInvocationStore.Remove("job-gone", "workspace");
        Assert.False(PanGlossInvocationStore.Exists("job-gone"));
        Assert.Null(PanGlossInvocationStore.Read("job-gone", 0, null));
    }

    [Fact]
    public async Task WritersThatShareTheFolderNeverLoseEachOthersRecords()
    {
        using var relocated = Use();
        var directory = PanGlossInvocationStore.Directory();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(writer => Task.Run(() =>
        {
            // Each task is its own async flow with its own scope, as separate processes are.
            using var folder = PanGlossInvocationStore.RelocateForTest(directory);
            for (var index = 0; index < 20; index++) PanGlossInvocationStore.Append(Sample($"w{writer}-{index}", "x"));
        })));
        var page = PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!;
        Assert.Equal(160, page.Total);
        var all = new List<string>();
        for (var offset = 0; ; )
        {
            page = PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, offset, null)!;
            all.AddRange(page.Items.Select(item => item.Label));
            if (page.NextCursor is null) break;
            Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(page.NextCursor, out offset));
        }
        Assert.Equal(160, all.Distinct().Count());
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public async Task WritersInSeparateProcessesNeverLoseEachOthersRecords()
    {
        using var relocated = Use();
        var directory = PanGlossInvocationStore.Directory();
        var writer = BuildOutput.TestHelper;
        Assert.True(File.Exists(writer), "The test helper was not built beside the tests: " + writer);
        var children = Enumerable.Range(0, 3).Select(index =>
        {
            var start = new System.Diagnostics.ProcessStartInfo(writer) { RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add("append-invocations");
            start.ArgumentList.Add(directory);
            start.ArgumentList.Add("p" + index);
            start.ArgumentList.Add("20");
            return TestChildren.Start(start);
        }).ToList();
        try
        {
            foreach (var child in children)
            {
                await Wait.Bound(child.Exited, "an invocation writer to exit", TimeSpan.FromMinutes(2));
                Assert.True(child.ExitCode == 0, await child.Error);
            }
        }
        finally { foreach (var child in children) child.Dispose(); }
        var labels = new List<string>();
        for (var offset = 0; ; )
        {
            var page = PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, offset, null)!;
            if (offset == 0) Assert.Equal(60, page.Total);
            labels.AddRange(page.Items.Select(item => item.Label));
            if (page.NextCursor is null) break;
            Assert.True(SIL.Motif.Contract.Responses.ResultPaging.TryOffset(page.NextCursor, out offset));
        }
        Assert.Equal(60, labels.Distinct().Count());
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void AStaleTemporaryFileLeftByACrashIsSweptOnTheNextAppend()
    {
        using var relocated = Use();
        var directory = PanGlossInvocationStore.Directory();
        Directory.CreateDirectory(directory);
        var stale = Path.Combine(directory, "unscoped.jsonl.dead.tmp");
        var fresh = Path.Combine(directory, "unscoped.jsonl.live.tmp");
        File.WriteAllText(stale, "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-1));
        PanGlossInvocationStore.Append(Sample("x", "y"));
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void AnUnfinishedSpawnRecordNamesItsArgvAndIsWrittenAsFailed()
    {
        using var relocated = Use();
        var project = File_("g.fwdata", "grammar");
        var start = new System.Diagnostics.ProcessStartInfo(FakeParser.ExecutablePath);
        start.ArgumentList.Add("import");
        start.ArgumentList.Add(project);
        using (PanGlossSpawnRecord.Begin("serve", "serve", start)) { }
        var item = Assert.Single(PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Items);
        Assert.Equal("incomplete", item.Status);
        Assert.Equal(project, Assert.Single(item.Inputs).Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALaunchThatThrowsStillLeavesAnIncompleteRecord(bool admitted)
    {
        using var relocated = Use();
        FakeParser.Behave(_root, new { });
        var request = new PanGlossRequest.Batch(File_("g.fwdata", "grammar"), ["a"], null)
        {
            OnDispatched = (_, _) => throw new InvalidOperationException("dispatch broke"),
        };
        using var invoker = Invoker();

        await Assert.ThrowsAsync<InvalidOperationException>(() => admitted
            ? invoker.RunAsync(request, "throwing", CancellationToken.None)
            : PanGlossInvoker.RunUnadmittedAsync(FakeParser.ExecutablePath, request, "throwing", CancellationToken.None,
                TimeSpan.FromMinutes(1)));

        var run = Assert.Single(PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Items,
            item => item.Label == "throwing");
        Assert.Equal("incomplete", run.Status);
        Assert.Equal("dispatch broke", run.Detail);
    }

    [Fact]
    public void AnUnchangedInputIsDigestedOnce_AndAChangedOneAgain()
    {
        var path = File_("cache.fwdata", "one");
        var start = new System.Diagnostics.ProcessStartInfo(FakeParser.ExecutablePath);
        start.ArgumentList.Add(path);
        var first = new PanGlossInvocationNote(); first.Started(start);
        var second = new PanGlossInvocationNote(); second.Started(start);
        Assert.Equal(first.Inputs[0].Sha256, second.Inputs[0].Sha256);
        // A different length changes the cache key whatever the clock does.
        File.WriteAllText(path, "three");
        var third = new PanGlossInvocationNote(); third.Started(start);
        Assert.NotEqual(first.Inputs[0].Sha256, third.Inputs[0].Sha256);
    }

    [Fact]
    public async Task SuppressedFlowCreatesNoWorkerRootOrInvocationRecordAndDoesNotSilenceEarlierFrame()
    {
        var workerRoot = Path.Combine(_root, "absent-worker-root");
        var project = File_("suppressed.fwdata", "x");
        FakeParser.Behave(_root, new { });
        PanGlossInvocationStore.Frame unsuppressedFrame;
        using (MotifSettings.Push((MotifSettings.WorkerRoot, workerRoot)))
        {
            using (PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "unsuppressed-records")))
                unsuppressedFrame = PanGlossInvocationStore.Capture();

            using (PanGlossInvocationStore.BeginSuppressed())
            {
                using var invoker = Invoker();
                var outcome = await invoker.RunAsync(
                    new PanGlossRequest.Import(project, Path.Combine(_root, "g.json")),
                    "suppressed-import", CancellationToken.None);
                Assert.IsType<PanGlossOutcome.Completed>(outcome);

                var suppressedFrame = PanGlossInvocationStore.Capture();
                Assert.True(suppressedFrame.IsSuppressed);
                PanGlossServeRequestWriter.Enqueue(suppressedFrame, Sample("suppressed-serve", "a"));
                PanGlossServeRequestWriter.Flush();
                Assert.False(Directory.Exists(workerRoot));

                unsuppressedFrame.Append(Sample("kept-unsuppressed", "b"));
            }
        }

        using (PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "unsuppressed-records")))
        {
            var kept = Assert.Single(PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Items);
            Assert.Equal("kept-unsuppressed", kept.Label);
        }
        Assert.False(Directory.Exists(workerRoot));
    }

    private static PanGlossInvocation Sample(string label, string argument) => new(0, label, "screen", ["pangloss", argument],
        "/w", [], "1.0", "2026-12-10T00:00:00.0000000Z", 0.5, 0, "completed", null, null, null);
}
