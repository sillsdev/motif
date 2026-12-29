using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Host.PanGloss;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed class PanGlossSlotHolderTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("motif-slot-holder-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string RecordPath => Path.Combine(_directory, "slots.holder");

    private static PanGlossSlotHolder Holder(int pid = 4242) => new(pid,
        new DateTime(2026, 12, 1, 9, 46, 0, DateTimeKind.Utc), "abc123", "grammar-health", "/work/sme/sme.fwdata",
        new DateTime(2026, 12, 1, 9, 46, 5, DateTimeKind.Utc));

    [Fact]
    public void ARenewedLimitGivesTheNextStageTheWholeTimeoutAgain()
    {
        using var scope = PanGlossSlotWait.Begin("trial before-assess", "/work/tam/tam.fwdata", TimeSpan.FromHours(1));
        var first = PanGlossSlotWait.Current!.Allowance!;
        first.Spend(TimeSpan.FromMinutes(20));

        using (PanGlossSlotWait.BeginRenewingDeadline("trial after-assess", "/work/tam/tam.fwdata"))
            Assert.Equal(TimeSpan.FromHours(1), PanGlossSlotWait.Current!.Allowance!.Left);

        Assert.Same(first, PanGlossSlotWait.Current!.Allowance);
    }

    [Fact]
    public void AProjectsHolderIsNamedOnlyForThatProject()
    {
        string[] slots = ["holder-test-" + Guid.NewGuid().ToString("N")];
        var project = Path.Combine(_directory, "tam.fwdata");
        var record = PanGlossSlotHolder.PathFor(slots);
        PanGlossSlotHolder.Record(record, "trial before-assess", project);
        try
        {
            Assert.Contains("trial before-assess", PanGlossSlotWait.DescribeProjectHolder(project, slots));
            Assert.Null(PanGlossSlotWait.DescribeProjectHolder(Path.Combine(_directory, "swh.fwdata"), slots));
        }
        finally { PanGlossSlotHolder.Delete(record, Environment.ProcessId); }
    }

    [Fact]
    public void ARecordRoundTripsAndNamesItsHolder()
    {
        var holder = Holder();
        holder.Write(RecordPath);

        var read = PanGlossSlotHolder.Read(RecordPath, processStart: _ => holder.ProcessStartUtc);

        Assert.Equal(holder, read);
        var text = read!.Describe(holder.TakenUtc.AddSeconds(30));
        Assert.Contains("pid 4242", text);
        Assert.Contains("grammar-health", text);
        Assert.Contains("/work/sme/sme.fwdata", text);
        Assert.Contains("abc123", text);
        Assert.Contains("held 30 s", text);
    }

    [Fact]
    public void AHolderWithNoProjectNamesNone()
    {
        var holder = Holder() with { ProjectPath = "" };

        Assert.Equal("pid 4242, grammar-health, motif abc123, held 30 s", holder.Describe(holder.TakenUtc.AddSeconds(30)));
    }

    [Fact]
    public void WaitNoticePrintsWaiterElapsedAlongsideHolderAge()
    {
        var holder = Holder();
        var line = SlotWaitReporter.NoticeText(holder, holder.TakenUtc.AddSeconds(376),
            PanGlossJobClass.Small, TimeSpan.FromSeconds(332));

        Assert.Contains("waited 332 s (holder running 376 s)", line);
        Assert.Contains("pid 4242", line);
        Assert.DoesNotContain("held 376 s", line);

        var unknown = SlotWaitReporter.NoticeText(null, holder.TakenUtc,
            PanGlossJobClass.Diagnostic, TimeSpan.FromSeconds(12));
        Assert.Contains("diagnostic PanGloss parser lane", unknown);
        Assert.Contains("waited 12 s", unknown);
    }

    [Fact]
    public void ARecordForADeadProcessIsStale()
    {
        Holder().Write(RecordPath);

        Assert.Null(PanGlossSlotHolder.Read(RecordPath, processStart: _ => null));
        Assert.NotNull(PanGlossSlotHolder.Read(RecordPath, includeStale: true, processStart: _ => null));
    }

    [Fact]
    public void ARecordWhosePidWasReusedByAnotherProcessIsStale()
    {
        var holder = Holder();
        holder.Write(RecordPath);

        Assert.Null(PanGlossSlotHolder.Read(RecordPath, processStart: _ => holder.ProcessStartUtc.AddMinutes(5)));
        Assert.NotNull(PanGlossSlotHolder.Read(RecordPath, processStart: _ => holder.ProcessStartUtc.AddMilliseconds(500)));
    }

    [Fact]
    public void AnOversizeOrGarbledRecordIsIgnoredAndWritesAreCapped()
    {
        File.WriteAllText(RecordPath, new string('x', PanGlossSlotHolder.MaxRecordBytes + 1));
        Assert.Null(PanGlossSlotHolder.Read(RecordPath, includeStale: true));
        File.WriteAllText(RecordPath, "{not json");
        Assert.Null(PanGlossSlotHolder.Read(RecordPath, includeStale: true));

        (Holder() with { ProjectPath = new string('p', 5000) }).Write(RecordPath);
        Assert.True(new FileInfo(RecordPath).Length <= PanGlossSlotHolder.MaxRecordBytes);
    }

    [Fact]
    public void OnlyTheWritingProcessDeletesItsRecord()
    {
        Holder(pid: 4242).Write(RecordPath);

        PanGlossSlotHolder.Delete(RecordPath, pid: 1);
        Assert.True(File.Exists(RecordPath));
        PanGlossSlotHolder.Delete(RecordPath, pid: 4242);
        Assert.False(File.Exists(RecordPath));
    }

    [RequiresWindowsFact]
    public void AReaderHoldingTheRecordOpenDoesNotBlockItsDeletion()
    {
        Holder(pid: 4242).Write(RecordPath);
        using var reader = new FileStream(RecordPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        PanGlossSlotHolder.Delete(RecordPath, pid: 4242, report: line => Assert.Fail(line));

        Assert.False(File.Exists(RecordPath));
    }

    [RequiresWindowsFact]
    public void AReaderHoldingTheRecordOpenOnlyDelaysItsReplacement()
    {
        Holder(pid: 4242).Write(RecordPath);
        var reader = new FileStream(RecordPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            // The reader lets go on the first refused replacement, so the retry is what lands the record.
            Holder(pid: 4243).Write(RecordPath, beforeRetry: reader.Dispose);

            Assert.Equal(4243, PanGlossSlotHolder.Read(RecordPath, includeStale: true)!.Pid);
        }
        finally
        {
            reader.Dispose();
        }
    }

    [RequiresUnixFact]
    public void AReplacementThatNeverLandsLeavesNoTemporaryFile()
    {
        // A directory in the record's place makes every replace attempt fail on any user.
        Directory.CreateDirectory(RecordPath);

        Holder(pid: 4242).Write(RecordPath);

        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(RecordPath)!, "*.tmp"));
    }

    [RequiresUnixFact]
    public void AFailedDeleteIsReportedAndNoRecordNamesAHolder()
    {
        // A directory in the record's place cannot be deleted by any user, so the failure is the same as root and not.
        Directory.CreateDirectory(RecordPath);
        var reports = new List<string>();

        PanGlossSlotHolder.Delete(RecordPath, pid: 4242, reports.Add);

        Assert.Single(reports);
        Assert.Contains("not deleted", reports[0]);
        Assert.Null(PanGlossSlotHolder.Read(RecordPath, includeStale: true));
    }

    [RequiresWindowsFact]
    public void ADeleteBlockedByAnotherHandleIsReportedAndEmptiesTheRecord()
    {
        Holder(pid: 4242).Write(RecordPath);
        using var blocker = new FileStream(RecordPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var reports = new List<string>();

        PanGlossSlotHolder.Delete(RecordPath, pid: 4242, reports.Add);

        Assert.Single(reports);
        Assert.Contains("emptied instead", reports[0]);
        Assert.Null(PanGlossSlotHolder.Read(RecordPath, includeStale: true));
    }

    [Fact]
    public async Task ASettledJobHasAlreadyDeletedItsRecordAndFreedItsSlotsForTheNextQueue()
    {
        // A caller that sees its job settle must find the record gone and the slots free.
        for (var round = 0; round < 50; round++)
        {
            var (names, recordPath) = NewNames();
            using var first = new MachinePanGlossQueue(names);
            using var second = new MachinePanGlossQueue(names);
            var waited = false;
            second.SlotWaitStarted = _ => waited = true;

            await Wait.Bound(first.RunAsync("first", (_, _) => Task.FromResult(1), CancellationToken.None), "the first run finished");
            Assert.False(File.Exists(recordPath));
            await Wait.Bound(second.RunAsync("second", (_, _) => Task.FromResult(2), CancellationToken.None), "the second run finished");

            Assert.False(waited);
            Assert.False(File.Exists(recordPath));
        }
    }

    [Fact]
    public void TheNoticeNamesTheHolderOnceAndRepeatsOnlyForANewHolderAfterTheInterval()
    {
        var reporter = new SlotWaitReporter(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60));
        var now = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        var first = Holder(pid: 11);
        var second = Holder(pid: 22);

        Assert.Null(reporter.Observe(TimeSpan.FromSeconds(1), first, now));
        var notice = reporter.Observe(TimeSpan.FromSeconds(2), first, now);
        Assert.Contains("pid 11", notice);
        Assert.Contains("grammar-health", notice);
        Assert.Null(reporter.Observe(TimeSpan.FromSeconds(30), first, now));
        Assert.Null(reporter.Observe(TimeSpan.FromSeconds(30), second, now));
        Assert.Null(reporter.Observe(TimeSpan.FromSeconds(120), first, now));
        Assert.Contains("pid 22", reporter.Observe(TimeSpan.FromSeconds(125), second, now));
    }

    [Fact]
    public void ANoticeWithoutARecordSaysUnknownHolder()
    {
        var reporter = new SlotWaitReporter(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(60));

        Assert.Contains("unknown holder", reporter.Observe(TimeSpan.FromSeconds(3), null, DateTime.UtcNow));
    }

    [Fact]
    public async Task AWaiterNamesTheHolderAndARefusalWhenItsBoundedWaitRunsOut()
    {
        var names = new[]
        {
            "Global\\MotifPanGlossHolderTest-" + Guid.NewGuid().ToString("N") + "-0",
            "Global\\MotifPanGlossHolderTest-" + Guid.NewGuid().ToString("N") + "-1",
        };
        var recordPath = PanGlossSlotHolder.PathFor(names);
        var release = new TaskCompletionSource();
        var admitted = new TaskCompletionSource();
        using var holder = new MachinePanGlossQueue(names);
        using var waiter = new MachinePanGlossQueue(names);
        var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
        waiter.WaitNotice = notices.Enqueue;
        waiter.NoticeDelay = TimeSpan.Zero;
        try
        {
            Task<int> held;
            using (PanGlossSlotWait.Begin("grammar-health", "/work/sme/sme.fwdata"))
            {
                held = holder.RunAsync("held", async (_, _) =>
                {
                    admitted.SetResult();
                    await release.Task;
                    return 1;
                }, CancellationToken.None);
            }
            await Wait.Bound(admitted.Task, "the first job was admitted to its slot");
            Assert.True(File.Exists(recordPath));

            Task<int> blocked;
            using (PanGlossSlotWait.Begin("trial before-assess", "/work/tam/tam.fwdata", TimeSpan.FromMilliseconds(700)))
                blocked = waiter.RunAsync("blocked", (_, _) => Task.FromResult(2), CancellationToken.None);
            var busy = await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(blocked, "the blocked run settled"));

            Assert.Contains("grammar-health", busy.Message);
            Assert.Contains($"pid {Environment.ProcessId}", busy.Message);
            Assert.Contains("raise --wait-timeout-ms", busy.Message);
            Assert.Contains(notices, line => line.Contains("grammar-health") && line.Contains("/work/sme/sme.fwdata"));

            release.SetResult();
            Assert.Equal(1, await Wait.Bound(held, "the held run settled"));
            Assert.False(File.Exists(recordPath));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AWaitWhoseDeadlineHasPassedBeforeItsFirstLookStillNamesTheHolder()
    {
        var (names, recordPath) = NewNames();
        var release = new TaskCompletionSource();
        var admitted = new TaskCompletionSource();
        using var holder = new MachinePanGlossQueue(names);
        using var waiter = new MachinePanGlossQueue(names);
        var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
        waiter.WaitNotice = notices.Enqueue;
        waiter.NoticeDelay = TimeSpan.Zero;
        try
        {
            var held = holder.RunAsync("held", async (_, _) =>
            {
                admitted.SetResult();
                await release.Task;
                return 1;
            }, CancellationToken.None);
            await Wait.Bound(admitted.Task, "the first job was admitted to its slot");

            Task<int> blocked;
            using (PanGlossSlotWait.Begin("trial", "/work/tam/tam.fwdata", TimeSpan.Zero))
                blocked = waiter.RunAsync("blocked", (_, _) => Task.FromResult(2), CancellationToken.None);
            await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(blocked, "the blocked run settled"));

            Assert.Contains(notices, line => line.Contains("holder:"));
            release.SetResult();
            await Wait.Bound(held, "the held run settled");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AWaitNoticeReachesTheInvocationThatQueuedTheJobEvenWhenTheQueueOutlivesIt()
    {
        var (names, recordPath) = NewNames();
        var release = new TaskCompletionSource();
        var admitted = new TaskCompletionSource();
        using var holder = new MachinePanGlossQueue(names);
        // The queue exists before any invocation opens its output scope, as a long-lived server's does.
        using var waiter = new MachinePanGlossQueue(names);
        waiter.NoticeDelay = TimeSpan.Zero;
        try
        {
            var held = holder.RunAsync("held", async (_, _) =>
            {
                admitted.SetResult();
                await release.Task;
                return 1;
            }, CancellationToken.None);
            await Wait.Bound(admitted.Task, "the first job was admitted to its slot");

            using var output = SIL.Motif.Host.Output.InvocationOutput.Begin(null, SIL.Motif.Host.Output.NoticeMode.Collect);
            Task<int> blocked;
            using (PanGlossSlotWait.Begin("trial", "/work/tam/tam.fwdata", TimeSpan.Zero))
                blocked = waiter.RunAsync("blocked", (_, _) => Task.FromResult(2), CancellationToken.None);
            await Assert.ThrowsAsync<PanGlossSlotsBusyException>(() => Wait.Bound(blocked, "the blocked run settled"));

            Assert.Contains(output.Notices, notice => notice.Kind == SIL.Motif.Host.Output.NoticeKinds.Wait &&
                notice.Text.Contains("waiting for the machine's PanGloss parser slots"));
            release.SetResult();
            await Wait.Bound(held, "the held run settled");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AWaitingJobHoldsUntilItsNoticeIsOutAndThenTheNoticeIsInTheCallersNotices()
    {
        var (names, recordPath) = NewNames();
        var release = new TaskCompletionSource();
        var admitted = new TaskCompletionSource();
        var noticeOut = new TaskCompletionSource();
        using var holder = new MachinePanGlossQueue(names);
        using var waiter = new MachinePanGlossQueue(names);
        waiter.NoticeDelay = TimeSpan.FromMilliseconds(50);
        waiter.WaitNotice = line =>
        {
            SIL.Motif.Host.Output.InvocationOutput.Notice(SIL.Motif.Host.Output.NoticeKinds.Wait, line);
            noticeOut.TrySetResult();
        };
        try
        {
            var held = holder.RunAsync("held", async (_, _) =>
            {
                admitted.SetResult();
                await release.Task;
                return 1;
            }, CancellationToken.None);
            await Wait.Bound(admitted.Task, "the first job was admitted to its slot");

            using var output = SIL.Motif.Host.Output.InvocationOutput.Begin(null, SIL.Motif.Host.Output.NoticeMode.Collect);
            var blocked = waiter.RunAsync("blocked", (_, _) => Task.FromResult(2), CancellationToken.None);
            // The holder lets go only once the waiter's notice is out, so no clock decides whether a wait happened.
            await Wait.Bound(noticeOut.Task, "the slot wait notice was printed");
            release.SetResult();
            Assert.Equal(2, await Wait.Bound(blocked, "the blocked run settled"));
            await Wait.Bound(held, "the held run settled");

            Assert.Contains(output.Notices, notice => notice.Kind == SIL.Motif.Host.Output.NoticeKinds.Wait &&
                notice.Text.Contains("waiting for the machine's PanGloss parser slots"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static (string[] Names, string RecordPath) NewNames()
    {
        var names = new[]
        {
            "Global\\MotifPanGlossHolderTest-" + Guid.NewGuid().ToString("N") + "-0",
            "Global\\MotifPanGlossHolderTest-" + Guid.NewGuid().ToString("N") + "-1",
        };
        return (names, PanGlossSlotHolder.PathFor(names));
    }
}
