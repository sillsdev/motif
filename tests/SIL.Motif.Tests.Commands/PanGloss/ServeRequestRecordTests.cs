using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Host;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Timing;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.PanGloss;

/// <summary>Each request a resident serve process answers leaves one record in the job's scope, tied to the serve start record.</summary>
public sealed class ServeRequestRecordTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = MachineScope.UniqueScratch("motif-serve-records-");

    public ServeRequestRecordTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private WarmPanGlossPool Pool() => new(FakeParser.ExecutablePath);

    private string Grammar(object? extra = null)
    {
        var grammar = Path.Combine(_root, "p.fwdata");
        File.WriteAllText(grammar, "the fake parser never reads this.");
        var values = new Dictionary<string, object?> { ["ServeStartLog"] = Path.Combine(_root, "starts.log"), ["ServeRequestLog"] = Path.Combine(_root, "requests.log") };
        if (extra is not null)
            foreach (var property in extra.GetType().GetProperties()) values[property.Name] = property.GetValue(extra);
        FakeParser.Behave(_root, values);
        return grammar;
    }

    [Fact]
    public async Task ARequestIsRecordedWithOpDigestNotPayloadTimingOutcomeProcessAndJobScope()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        var grammar = Grammar();
        using var pool = Pool();
        using (PanGlossInvocationStore.BeginScope("job-7"))
        {
            Assert.IsType<WarmParseResult.Completed>(await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None));
            Assert.IsType<WarmParseResult.Completed>(await pool.TryWordAsync(grammar, "t1", grammar, "motifb", true, CancellationToken.None));
        }
        PanGlossServeRequestWriter.Flush();

        var page = PanGlossInvocationStore.Read("job-7", 0, null)!;
        var starts = page.Items.Where(r => r.Subcommand == "serve").ToList();
        var requests = page.Items.Where(r => r.Subcommand == "serve-request").OrderBy(r => r.Sequence).ToList();
        Assert.Single(starts);
        var start = starts[0];
        Assert.Equal(2, requests.Count);
        Assert.NotNull(start.ServeProcessId);
        Assert.All(requests, r =>
        {
            Assert.Equal("warm-parse", r.Label);
            Assert.Equal(start.ServeProcessId, r.ServeProcessId);
            Assert.Equal("completed", r.Status);
            Assert.Null(r.StopReason);
            Assert.True(r.WallSeconds >= 0);
            Assert.Equal("serve", r.Argv[1]);
            var input = Assert.Single(r.Inputs);
            Assert.Equal("request:parse", input.Path);
            Assert.StartsWith("sha256:", input.Sha256);
            Assert.DoesNotContain("motifa", string.Concat(r.Argv) + r.Label + r.Detail, StringComparison.Ordinal);
        });
        Assert.NotEqual(requests[0].Inputs[0].Sha256, requests[1].Inputs[0].Sha256);
        Assert.False(PanGlossInvocationStore.Exists(PanGlossInvocationStore.Unscoped));
    }

    [Fact]
    public async Task ATimedOutRequestIsRecordedAsTimedOutWithDeadline()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        using var lane = new SteppedLane(DateTimeOffset.UnixEpoch);
        using var installed = TimingLanes.Use(lane);
        var grammar = Grammar();
        using var pool = Pool();
        using (PanGlossInvocationStore.BeginScope("job-8"))
        {
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
            var hung = pool.TryWordAsync(grammar, "t1", grammar, "hang", true, CancellationToken.None);
            await Wait.UntilAsync(() => SharedLog.ReadLines(Path.Combine(_root, "requests.log")).Contains("hang"),
                "Timed out waiting for the hanging word to reach the parser");
            lane.Advance(WarmPanGlossPool.HangStop);
            await Wait.Bound(hung, "the hung serve request to time out", TimeSpan.FromSeconds(60));
        }
        PanGlossServeRequestWriter.Flush();
        var stuck = PanGlossInvocationStore.Read("job-8", 0, null)!.Items.First(r => r.Subcommand == "serve-request");
        Assert.Equal("timed-out", stuck.Status);
        Assert.Equal("deadline", stuck.StopReason);
    }

    [Fact]
    public void ThePerRequestCostIsOnlyAHashAndAQueuePush()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        var line = new byte[200];
        const int count = 20000;
        PanGlossInvocationStore.Frame warmup, measured;
        using (PanGlossInvocationStore.BeginScope("cost-warmup")) warmup = PanGlossInvocationStore.Capture();
        using (PanGlossInvocationStore.BeginScope("cost-check")) measured = PanGlossInvocationStore.Capture();
        for (var i = 0; i < 2000; i++) Begin(warmup, line);
        PanGlossServeRequestWriter.Flush();

        var gate = typeof(PanGlossServeRequestWriter)
            .GetField("Gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        long allocated;
        // Holding the gate blocks the background writer, so any file written here would be synchronous.
        lock (gate)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++) Begin(measured, line);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.False(PanGlossInvocationStore.Exists("cost-check"));
        }

        PanGlossServeRequestWriter.Flush();
        Assert.Equal(PanGlossInvocationStore.MaximumRecords, PanGlossInvocationStore.Read("cost-check", 0, null)!.Total);
        var bytesPerRequest = allocated / (double)count;
        Assert.True(bytesPerRequest < 8192, $"recording allocated {bytesPerRequest:0} bytes per request");
        _output.WriteLine($"SERVE-RECORD-OVERHEAD {bytesPerRequest:0.0} bytes per request");
    }

    [Fact]
    public async Task DisposingThePoolWritesTheQueuedRecordsWithoutAnExplicitFlush()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        var grammar = Grammar();
        var pool = Pool();
        using (PanGlossInvocationStore.BeginScope("job-9"))
            await pool.TryWordAsync(grammar, "t1", grammar, "motifa", true, CancellationToken.None);
        pool.Dispose();
        var page = PanGlossInvocationStore.Read("job-9", 0, null)!;
        Assert.Contains(page.Items, r => r.Subcommand == "serve-request");
    }

    [Fact]
    public void RecordsPastTheCapAreCountedAsDropped()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        var frame = PanGlossInvocationStore.Capture();
        for (var i = 0; i < PanGlossInvocationStore.MaximumRecords + 5; i++) Begin(frame, new byte[8]);
        PanGlossServeRequestWriter.Flush();
        var page = PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!;
        Assert.Equal(PanGlossInvocationStore.MaximumRecords, page.Total);
        Assert.Equal(5, page.Dropped);
    }

    [Fact]
    public void ABatchThatCannotBeWrittenIsCountedAsDroppedAndWarned()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        var frame = PanGlossInvocationStore.Capture();
        var directory = PanGlossInvocationStore.Directory();
        Directory.CreateDirectory(directory);
        using var held = new FileStream(Path.Combine(directory, "unscoped.jsonl.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var listener = new WarningCapture();
        System.Diagnostics.Trace.Listeners.Add(listener);
        try
        {
            Begin(frame, new byte[8]);
            PanGlossServeRequestWriter.Flush();
        }
        finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
        held.Dispose();
        Assert.Contains("pangloss-invocations.batch-lost", listener.Text);
        var dropped = File.ReadAllText(Path.Combine(directory, "unscoped.jsonl.dropped"));
        Assert.Equal("1", dropped.Trim());
    }

    [Fact]
    public void AFlushThatCannotTakeTheGateGivesUpWithAWarningAndKeepsTheRecords()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        var frame = PanGlossInvocationStore.Capture();
        var gate = (object)typeof(PanGlossServeRequestWriter)
            .GetField("Gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var listener = new WarningCapture();
        System.Diagnostics.Trace.Listeners.Add(listener);
        var held = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var holder = new Thread(() => { lock (gate) { held.Set(); release.Wait(); } });
        holder.Start();
        try
        {
            held.Wait();
            Begin(frame, new byte[8]);
            var watch = Stopwatch.StartNew();
            PanGlossServeRequestWriter.Flush(TimeSpan.FromMilliseconds(50));
            Assert.True(watch.Elapsed < Wait.Scaled(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
            holder.Join();
            System.Diagnostics.Trace.Listeners.Remove(listener);
        }
        Assert.Contains("pangloss-invocations.flush-timeout", listener.Text);
        PanGlossServeRequestWriter.Flush();
        Assert.Equal(1, PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Total);
    }

    [Fact]
    public void AThrownExceptionIsRecordedAsFailedWithItsTypeAndMessage()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        var frame = PanGlossInvocationStore.Capture();
        var record = PanGlossServeRequestRecord.Begin(frame, "warm-parse", ["pangloss", "serve"], "1", 1);
        var outcome = PanGlossServeRequestRecord.OutcomeOf(new InvalidOperationException("boom"));
        record.End(outcome.Status, outcome.Stop, outcome.Detail);
        PanGlossServeRequestWriter.Flush();
        var item = Assert.Single(PanGlossInvocationStore.Read(PanGlossInvocationStore.Unscoped, 0, null)!.Items);
        Assert.Equal("failed", item.Status);
        Assert.Equal("failure", item.StopReason);
        Assert.Equal("InvalidOperationException: boom", item.Detail);
    }

    [Fact]
    public void ACancellationIsRecordedAsCancelledNotFailed()
    {
        foreach (var exception in new OperationCanceledException[] { new(), new TaskCanceledException() })
        {
            var outcome = PanGlossServeRequestRecord.OutcomeOf(exception);
            Assert.Equal(("cancelled", "cancelled", (string?)null), outcome);
        }
    }

    [Fact]
    public void AGatedFlushStopsAtItsBoundAndHandsTheRestBack()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        PanGlossInvocationStore.Frame first, second;
        using (PanGlossInvocationStore.BeginScope("gated-0")) first = PanGlossInvocationStore.Capture();
        using (PanGlossInvocationStore.BeginScope("gated-1")) second = PanGlossInvocationStore.Capture();
        var gate = typeof(PanGlossServeRequestWriter)
            .GetField("Gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var listener = new WarningCapture();
        System.Diagnostics.Trace.Listeners.Add(listener);
        // Holding the gate keeps the enqueued background flush out of the way; the monitor is reentrant.
        try
        {
            lock (gate)
            {
                Begin(first, new byte[8]);
                Begin(second, new byte[8]);
                PanGlossServeRequestWriter.Flush(TimeSpan.Zero);
                Assert.Equal(1, PanGlossInvocationStore.Read("gated-0", 0, null)!.Total);
                Assert.Null(PanGlossInvocationStore.Read("gated-1", 0, null));
            }
        }
        finally { System.Diagnostics.Trace.Listeners.Remove(listener); }
        Assert.Contains("pangloss-invocations.flush-timeout", listener.Text);
        Assert.Contains("1 record(s) still queued", listener.Text);
        PanGlossServeRequestWriter.Flush();
        Assert.Equal(1, PanGlossInvocationStore.Read("gated-1", 0, null)!.Total);
    }

    [Fact]
    public void AnExitFlushThatCannotFinishCountsTheUnwrittenRecordsAsDropped()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        PanGlossInvocationStore.Frame first, second;
        using (PanGlossInvocationStore.BeginScope("exit-0")) first = PanGlossInvocationStore.Capture();
        using (PanGlossInvocationStore.BeginScope("exit-1")) second = PanGlossInvocationStore.Capture();
        var gate = typeof(PanGlossServeRequestWriter)
            .GetField("Gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        lock (gate)
        {
            Begin(first, new byte[8]);
            Begin(second, new byte[8]);
            PanGlossServeRequestWriter.Flush(TimeSpan.Zero, exiting: true);
            Assert.Equal(1, PanGlossInvocationStore.Read("exit-0", 0, null)!.Total);
            Assert.Null(PanGlossInvocationStore.Read("exit-1", 0, null)?.Items.FirstOrDefault());
        }
        PanGlossServeRequestWriter.Flush();
        Assert.Null(PanGlossInvocationStore.Read("exit-1", 0, null)?.Items.FirstOrDefault());
        var dropped = File.ReadAllText(Path.Combine(PanGlossInvocationStore.Directory(), "exit-1.jsonl.dropped"));
        Assert.Equal("1", dropped.Trim());
    }

    [Fact]
    public void AHandedBackFlushIsRetriedByTheLiveProcessWithoutANewRequest()
    {
        using var relocated = PanGlossInvocationStore.RelocateForTest(Path.Combine(_root, "records"));
        PanGlossInvocationStore.Frame first, second;
        using (PanGlossInvocationStore.BeginScope("retry-0")) first = PanGlossInvocationStore.Capture();
        using (PanGlossInvocationStore.BeginScope("retry-1")) second = PanGlossInvocationStore.Capture();
        var gate = typeof(PanGlossServeRequestWriter)
            .GetField("Gate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var before = PanGlossServeRequestWriter.Rearms;
        using var retryDelay = PanGlossServeRequestWriter.RetryDelay.Set(TimeSpan.FromMilliseconds(20));
        {
            lock (gate)
            {
                Begin(first, new byte[8]);
                Begin(second, new byte[8]);
                PanGlossServeRequestWriter.Flush(TimeSpan.Zero);
            }
            Wait.Until(() => PanGlossInvocationStore.Read("retry-1", 0, null) is not null,
                "the handed-back flush was retried");
        }
        Assert.True(PanGlossServeRequestWriter.Rearms > before);
        Assert.Equal(1, PanGlossInvocationStore.Read("retry-1", 0, null)!.Total);
    }

    private sealed class WarningCapture : System.Diagnostics.TraceListener
    {
        private readonly System.Text.StringBuilder _text = new();
        public string Text { get { lock (_text) return _text.ToString(); } }
        public override void Write(string? message) { lock (_text) _text.Append(message); }
        public override void WriteLine(string? message) { lock (_text) _text.AppendLine(message); }
    }

    private static void Begin(PanGlossInvocationStore.Frame frame, byte[] line)
    {
        var record = PanGlossServeRequestRecord.Begin(frame, "warm-parse", ["pangloss", "serve", "--project", "p"], "1", 1);
        record.Sent(line);
        record.End("completed", null, null);
    }
}
