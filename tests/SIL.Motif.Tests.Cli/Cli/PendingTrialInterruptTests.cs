using SIL.Motif.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Signal, kill, and hang-up handling for an in-command Trial.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class PendingTrialInterruptTests(
    PristineProjectFixture pristine,
    PendingTrialArgvTests.SharedPendingTrialFixture shared)
    : IClassFixture<PendingTrialArgvTests.SharedPendingTrialFixture>
{
    [RequiresUnixFact]
    public async Task AKilledCommandTakesItsParserWithIt()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var parserId = Path.Combine(root, "parser.pid");
        var wordsLog = Path.Combine(root, "orphan-words.log");
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", new { batchWordsLogPath = wordsLog }, new
        {
            batchWordsLogPath = wordsLog, processIdPath = parserId, streamProgress = true,
            holdEachWordUntil = Path.Combine(root, "never-released"),
        });
        using var child = InterruptibleCli.Start(CliProcess.CreateStartInfo(root, parser, true,
            "trial", "--project", path, draftId, "--json"));
        await Wait.UntilAsync(() => child.HasExited || File.Exists(parserId) && File.ReadAllText(parserId).Length > 0,
            "the After side's parser to start", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStderr());
        // The parser replaced the shell that leads its process group, so its id names the group too.
        var group = int.Parse(File.ReadAllText(parserId), System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(group, UnixNative.GetProcessGroupId(group));

        Assert.True(child.HardKill());

        await Wait.UntilAsync(() => UnixNative.Kill(-group, 0) != 0, "the parser's process group to end",
            TimeSpan.FromSeconds(10));
    }

    [RequiresUnixFact]
    public async Task ATrialWaitingForAParserSlotHasAPlaceInTheLineAndCtrlCGivesItUp()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        // More words than the small lane takes, so the Trial needs a whole-corpus slot.
        PendingTrialArgvTests.AddWordformsAndCaptureAgain(path, root, [.. Enumerable.Range(0, PanGlossInvoker.SmallBatchWordLimit + 1)
            .Select(i => "zz" + new string((char)('a' + i / 26), 1) + (char)('a' + i % 26))]);
        var parser = shared.PrepareParser();
        IReadOnlyList<string> slots;
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.WorkerRoot] = root }))
            slots = MachinePanGlossQueue.GetDefaultSlotNames(MachineScope.SlotScope);
        var scratch = MachineScope.UniqueScratch("MotifTrialLine-");
        Directory.CreateDirectory(scratch);
        var release = Path.Combine(scratch, "release");
        var holders = slots.Select((slot, i) =>
            LockHolderProcess.Start(slot, Path.Combine(scratch, "ready-" + i), release)).ToArray();
        try
        {
            foreach (var holder in holders) await holder.WaitUntilHeldAsync();
            var line = new PanGlossSlotLine(slots);
            using var child = InterruptibleCli.Start(CliProcess.CreateStartInfo(root, parser, true,
                "trial", "--project", path, draftId, "--scope", "all", "--json"));
            await Wait.UntilAsync(() => child.HasExited || line.Ahead(null, out _) == 1,
                "the Trial to take its place in the line", TimeSpan.FromMinutes(5));
            Assert.False(child.HasExited, child.ReadStdout() + child.ReadStderr());
            var place = PendingTrialArgvTests.NewestPlace(root, slots);
            Assert.True(File.Exists(place));

            Assert.True(child.Interrupt());
            await child.WaitForExitAsync();

            PendingTrialArgvTests.AssertGivenUp(place);
            Assert.Equal(0, line.Ahead(null, out _));
        }
        finally
        {
            File.WriteAllText(release, string.Empty);
            foreach (var holder in holders) holder.Dispose();
        }
    }

    [RequiresUnixFact]
    public async Task CtrlCWhileATrialStandsAsideKeepsItsFinishedWordsAndGivesUpItsPlace()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        // More words than the small lane takes, so the Trial parses in a whole-corpus slot it can give up.
        PendingTrialArgvTests.AddWordformsAndCaptureAgain(path, root, [.. Enumerable.Range(0, PanGlossInvoker.SmallBatchWordLimit + 1)
            .Select(i => "zz" + new string((char)('a' + i / 26), 1) + (char)('a' + i % 26))]);
        var parser = shared.PrepareParser();
        var release = Path.Combine(root, "release-aside");
        var wordsLog = Path.Combine(root, "aside-words.log");
        var plain = new { batchWordsLogPath = wordsLog, analysesWithRowsAsInPanGloss1823 = true };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", plain, new
        {
            batchWordsLogPath = wordsLog, streamProgress = true, holdEachWordUntil = release,
            analysesWithRowsAsInPanGloss1823 = true,
        }, plain);
        IReadOnlyList<string> slots;
        using (AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.WorkerRoot] = root }))
            slots = MachinePanGlossQueue.GetDefaultSlotNames(MachineScope.SlotScope);
        var line = new PanGlossSlotLine(slots);
        var keptWords = InCommandJobs.CountWordsKeptFrom(path);
        var start = CliProcess.CreateStartInfo(root, parser, true,
            "trial", "--project", path, draftId, "--scope", "all", "--json");
        CliProcess.UnderFaultHost(start, "--least-turn-ms", "500");
        using var child = InterruptibleCli.Start(start);
        await Wait.UntilAsync(() => child.HasExited || PendingTrialArgvTests.BatchLines(wordsLog).Length > 1,
            "the Trial to start its After side", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStdout() + child.ReadStderr());
        File.WriteAllText(release + ".0", string.Empty);
        using var queue = new MachinePanGlossQueue(slots);
        // This test waits in the line outside any command, so a long wait has nowhere to put its notice.
        queue.WaitNotice = _ => { };
        var taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = queue.RunAsync("corpus", (_, _) =>
        {
            taken.TrySetResult();
            return done.Task;
        }, CancellationToken.None);
        try
        {
            await Wait.Bound(taken.Task, "the Trial to give the other run its slots", TimeSpan.FromMinutes(5));
            await Wait.UntilAsync(() => child.HasExited || line.Ahead(null, out _) == 1,
                "the Trial to wait in the line again", TimeSpan.FromMinutes(1));
            Assert.False(child.HasExited, child.ReadStdout() + child.ReadStderr());
            var place = PendingTrialArgvTests.NewestPlace(root, slots);
            Assert.True(File.Exists(place));

            Assert.True(child.Interrupt());
            await child.WaitForExitAsync();

            PendingTrialArgvTests.AssertGivenUp(place);
            Assert.Equal(0, line.Ahead(null, out _));
            Assert.Equal(1, keptWords());
            Assert.Equal(JobStatus.Cancelled, PendingTrialArgvTests.StoredJob(path, JobCommands.TrialKind, write: false).Status);
        }
        finally
        {
            done.TrySetResult(0);
            // A run still in the line ends when the queue is disposed, so only one that got the slots is awaited.
            if (taken.Task.IsCompleted) await other;
        }
    }

    [RequiresUnixFact]
    public async Task ATrialStartedWithHangUpIgnoredGoesOnWhenTheTerminalCloses()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var release = Path.Combine(root, "release-hung-up");
        var wordsLog = Path.Combine(root, "hung-up-words.log");
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", new { batchWordsLogPath = wordsLog }, new
        {
            batchWordsLogPath = wordsLog, streamProgress = true, holdEachWordUntil = release,
        });
        using var child = InterruptibleCli.StartWithHangUpIgnored(CliProcess.CreateStartInfo(root, parser, true,
            "trial", "--project", path, draftId, "--json"));
        await Wait.UntilAsync(() => child.HasExited || PendingTrialArgvTests.BatchLines(wordsLog).Length > 1,
            "the Trial to start parsing", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStderr());

        Assert.True(child.HangUp());
        File.WriteAllText(release + ".0", string.Empty);
        await child.WaitForExitAsync();

        Assert.True(child.ExitCode == 0, child.ReadStderr() + child.ReadStdout());
        Assert.Equal(JobStatus.Completed, PendingTrialArgvTests.StoredJob(path, JobCommands.TrialKind, write: false).Status);
    }

    [Fact]
    public async Task AHardKilledTrialKeepsItsFinishedWordsAndLeavesNoLock()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var release = Path.Combine(root, "release");
        var wordsLog = Path.Combine(root, "killed-words.log");
        PendingTrialArgvTests.AddWordformsAndCaptureAgain(path, root, "zzzone", "zzztwo");
        var plain = new { batchWordsLogPath = wordsLog, analysesWithRowsAsInPanGloss1823 = true };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", plain, new
        {
            batchWordsLogPath = wordsLog, streamProgress = true, holdEachWordUntil = release,
            analysesWithRowsAsInPanGloss1823 = true,
        }, plain);
        var keptWords = InCommandJobs.CountWordsKeptFrom(path);
        using var scope = PendingTrialArgvTests.OwnUpdateGate(out var gate);
        var start = CliProcess.CreateStartInfo(root, parser, true,
            "trial", "--project", path, draftId, "--scope", "all", "--json");
        start.Environment[MotifSettings.MachineScope] = gate;
        using var child = InterruptibleCli.Start(start);
        await Wait.UntilAsync(() => child.HasExited || PendingTrialArgvTests.BatchLines(wordsLog).Length > 1,
            "the Trial to start its After side", TimeSpan.FromMinutes(5));
        File.WriteAllText(release + ".0", string.Empty);
        // A running parse is checkpointed every half minute.
        await Wait.UntilAsync(() => child.HasExited || keptWords() == 1,
            "the finished word to be kept", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStdout() + child.ReadStderr());
        var held = PendingTrialArgvTests.BatchLines(wordsLog)[^1].Trim().Split(',');

        child.Stop();
        await child.WaitForExitAsync();
        var again = CliInProcess.Run(root, parser, true, "trial", "--project", path, draftId, "--scope", "all",
            "--json");

        Assert.True(PendingTrialArgvTests.StoredJob(path, JobCommands.TrialKind).Status == JobStatus.Completed, again.Error + again.Output);
        var resent = PendingTrialArgvTests.BatchLines(wordsLog)[^1].Trim().Split(',');
        Assert.Equal(held.Length - 1, resent.Length);
        using var update = MotifUpdateGate.TryAcquireForUpdate();
        Assert.NotNull(update);
    }

    [RequiresUnixTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATerminatedOrHungUpTrialRecordsThatItWasCancelled(bool hangUp)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        using var child = PendingTrialArgvTests.StartHeldTrial(path, root, parser, draftId, out var wordsLog);
        await Wait.UntilAsync(() => child.HasExited || PendingTrialArgvTests.BatchLines(wordsLog).Length > 1,
            "the Trial to start parsing", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStderr());

        Assert.True(hangUp ? child.HangUp() : child.Terminate());
        await child.WaitForExitAsync();

        Assert.Matches("It kept [0-9]+ finished words? for a rerun", child.ReadStderr());
        Assert.Equal(JobStatus.Cancelled, PendingTrialArgvTests.StoredJob(path, JobCommands.TrialKind, write: false).Status);
    }
}
