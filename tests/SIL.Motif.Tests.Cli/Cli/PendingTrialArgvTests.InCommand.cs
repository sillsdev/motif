using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.Installation;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>A Trial and a Dry Run run inside the command that was typed.</summary>
public sealed partial class PendingTrialArgvTests
{
    [Theory]
    [InlineData("trial", "trial")]
    [InlineData("dry-run", "dry-run")]
    public void TheCommandFinishesItsOwnJobWithoutARunner(string verb, string kind)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();

        var result = CliInProcess.Run(root, parser, true, verb, "--project", path, draftId, "--json");

        Assert.True(result.ExitCode == 0, result.Error + result.Output);
        var job = StoredJob(path, kind);
        Assert.Equal(verb == "trial" ? JobStatus.Completed : JobStatus.CompletedDryRunOnly, job.Status);
        Assert.StartsWith("command/", job.OwnerId, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("trial", "--wait")]
    [InlineData("trial", "--wait-terminal")]
    [InlineData("trial", "--no-background")]
    [InlineData("dry-run", "--wait")]
    [InlineData("dry-run", "--wait-terminal")]
    [InlineData("dry-run", "--no-background")]
    [InlineData("dry-run", "--wait-timeout-ms")]
    public void AnOptionForWaitingIsAUsageErrorThatSaysTheCommandWaits(string verb, string option)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        string[] extra = option == "--wait-timeout-ms" ? [option, "5"] : [option];

        var result = CliInProcess.Run(root, FakeParser.ExecutablePath, true,
            [verb, "--project", path, draftId, .. extra]);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("always waits", result.Error + result.Output, StringComparison.Ordinal);
        Assert.Contains(option, result.Error + result.Output, StringComparison.Ordinal);
        Assert.Null(JobProgress.LatestJobId(path, verb));
    }

    [Fact]
    public async Task ACancelledTrialRunAgainSendsOnlyUnfinishedWordsWhenAnalysesArriveWithRowsAsInPanGloss1823()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var release = Path.Combine(root, "release");
        var wordsLog = Path.Combine(root, "words.log");
        var plain = new { batchWordsLogPath = wordsLog, analysesWithRowsAsInPanGloss1823 = true };
        var held = new
        {
            batchWordsLogPath = wordsLog, streamProgress = true, holdEachWordUntil = release,
            analysesWithRowsAsInPanGloss1823 = true,
        };
        // Each side parses the counterexamples, then the other words; the after side's first batch is held.
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", plain, plain, held, plain);
        var request = new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, draftId, Scope: "all",
            NegativeWords: ["zzz-one", "zzz-two"]);
        var run = new InCommandRun(root, parser);
        using var cancel = new CancellationTokenSource();
        var keptWords = InCommandJobs.CountWordsKeptFrom(path);

        var first = Task.Run(() => InCommandJobs.Trial(request, run, BaselineMode.BestEffort, cancel.Token));
        File.WriteAllText(release + ".0", string.Empty);
        Wait.Until(() => first.IsCompleted || BatchLines(wordsLog).Length == 3 &&
            JobProgress.LatestJobId(path, JobCommands.TrialKind) is { } id &&
            JobProgress.Read(path, id).ProgressJson is { } progress &&
            JsonSerializer.Deserialize<TrialWordProgress>(progress)?.Completed == 1,
            "one After-side word to finish", TimeSpan.FromMinutes(5));
        Assert.False(first.IsCompleted, string.Join(" | ", BatchLines(wordsLog)) +
            (first.IsCompleted ? (await first).Refusal?.Message : null));
        cancel.Cancel();
        var stopped = await first;
        Assert.True(stopped.Succeeded, stopped.Refusal?.Message);
        var cancelledId = StoredJob(path, JobCommands.TrialKind).JobId;
        Assert.Equal(JobStatus.Cancelled, StoredJob(path, JobCommands.TrialKind).Status);
        Assert.True(InCommandJobs.StoppedBeforeFinishing(path, request.ProductVersion, cancelledId, cancel.Token));
        // This fake writes each analysis as it goes, so the one word it finished is kept.
        Assert.Equal(1, keptWords());

        var again = InCommandJobs.Trial(request, run, BaselineMode.BestEffort, CancellationToken.None);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, StoredJob(path, JobCommands.TrialKind).Status);
        // A signal that arrives after the job has finished does not make its result a cancellation.
        Assert.False(InCommandJobs.StoppedBeforeFinishing(path, request.ProductVersion, again.Value!.Job.JobId,
            cancel.Token));
        var sent = BatchLines(wordsLog);
        Assert.Equal("zzz-one,zzz-two", sent[2]);
        Assert.Equal(["zzz-two", "trial-word"], sent[3..]);
    }

    [Fact]
    public async Task AHardKilledTrialReadsAsInterruptedAndTheNextWritingCommandRecordsIt()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        using var child = StartHeldTrial(path, root, parser, draftId, out var wordsLog);
        await Wait.UntilAsync(() => child.HasExited || BatchLines(wordsLog).Length > 1,
            "the Trial to start parsing", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStderr());
        var live = StoredJob(path, JobCommands.TrialKind);
        Assert.Equal(JobStatus.Running, live.Status);
        Assert.NotEqual(live.JobId, ClaimAsAnOlderRunner(path)?.JobId);

        child.Stop();
        await child.WaitForExitAsync();
        var read = CliInProcess.Run(root, parser, true, "proposal", "trial", draftId, "--latest",
            "--project", path, "--json");

        Assert.Contains("interrupted", read.Output + read.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(JobStatus.Running, StoredJob(path, JobCommands.TrialKind, write: false).Status);
        Assert.Equal(JobStatus.Interrupted, StoredJob(path, JobCommands.TrialKind).Status);
    }

    [Fact]
    public async Task ATrialKilledWhileItWaitedForItsBaselineLeavesADraftThatCanBeTriedAndDiscarded()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        using var child = StartHeldTrial(path, root, parser, draftId, out var wordsLog);
        await Wait.UntilAsync(() => child.HasExited || BatchLines(wordsLog).Length > 1,
            "the Trial to start parsing", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStderr());
        child.Stop();
        await child.WaitForExitAsync();
        var killed = StoredJob(path, JobCommands.TrialKind, write: false);
        using (var database = OpenStore(path))
            new JobRepository(database).Transition(killed.JobId, JobStatus.WaitingForBaseline, killed.Version);

        var recorded = StoredJob(path, JobCommands.TrialKind);
        Assert.Equal(killed.JobId, recorded.JobId);
        Assert.Equal(JobStatus.Interrupted, recorded.Status);
        var again = InCommandJobs.Trial(new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, draftId),
            new InCommandRun(root, shared.PrepareParser()), BaselineMode.BestEffort, CancellationToken.None);
        Assert.True(again.Succeeded, again.Refusal?.Message);
        // Every Trial of the Draft has to have ended for this to succeed.
        var discarded = ProposalCommands.DiscardDraft(new DiscardDraftRequest(path, MotifProductVersion.CurrentText,
            PendingChanges.DraftName), TestActors.Person);
        Assert.True(discarded.Succeeded, discarded.Refusal?.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AProjectSavedWhileItsTrialRunsIsNoticedByTheAnswer(bool savedDuringTheRun)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        // Whether each project load was of a fresh copy of the saved files, not of the Baseline.
        var loadedTheSavedProject = new List<bool>();
        TimeSpan? patience = null;
        using var sharedLoad = InCommandJobs.ShareBaselineLoad();

        var outcome = InCommandJobs.Trial(
            new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, draftId),
            new InCommandRun(root, shared.PrepareParser()), BaselineMode.BestEffort, CancellationToken.None,
            onQueued: _ =>
            {
                patience = PanGlossSlotWait.Patience;
                // The Trial is frozen and has not parsed: a save here changes the file and nothing it measures.
                if (savedDuringTheRun) File.AppendAllText(path, "\n");
            });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(PanGlossSlotWait.JobPatience, patience);

        BaselineReadCache.LoadedForTests.Value = () => loadedTheSavedProject.Add(
            Environment.StackTrace.Contains("SavedProjectRead.Open", StringComparison.Ordinal));
        try
        {
            var read = TrialReviewReads.ReadJobAfterWait(path, MotifProductVersion.CurrentText, draftId,
                outcome.Value!.Job.JobId, TimeSpan.FromMinutes(1), withAlerts: true);

            Assert.IsType<AvailableTrialResult>(read.Value);
            Assert.Equal([savedDuringTheRun], loadedTheSavedProject);
        }
        finally { BaselineReadCache.LoadedForTests.Value = null; }
    }

    [Fact]
    public void ATrialCalledOverMcpWaitsForTheParserAsAJobDoesAndADryRunDoesNot()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var run = new InCommandRun(root, shared.PrepareParser());
        TimeSpan? trial = null;
        TimeSpan? dryRun = null;
        using var call = PanGlossSlotWait.WaitAsMcpCall();

        var dried = InCommandJobs.DryRun(new EnqueueDryRunRequest(path, MotifProductVersion.CurrentText, draftId),
            run, CancellationToken.None, onQueued: _ => dryRun = PanGlossSlotWait.Patience);
        var tried = InCommandJobs.Trial(new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, draftId),
            run, BaselineMode.BestEffort, CancellationToken.None,
            onQueued: _ => trial = PanGlossSlotWait.Patience);

        Assert.True(dried.Succeeded, dried.Refusal?.Message);
        Assert.True(tried.Succeeded, tried.Refusal?.Message);
        Assert.Equal(PanGlossSlotWait.McpPatience, dryRun);
        Assert.Equal(PanGlossSlotWait.JobPatience, trial);
    }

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
        AddWordformsAndCaptureAgain(path, root, [.. Enumerable.Range(0, PanGlossInvoker.SmallBatchWordLimit + 1)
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
            var place = NewestPlace(root, slots);
            Assert.True(File.Exists(place));

            Assert.True(child.Interrupt());
            await child.WaitForExitAsync();

            AssertGivenUp(place);
            Assert.Equal(0, line.Ahead(null, out _));
        }
        finally
        {
            File.WriteAllText(release, string.Empty);
            foreach (var holder in holders) holder.Dispose();
        }
    }

    // Sibling tests hold the shared update gate while they run, so a test that takes it has one of its own.
    private static IDisposable OwnUpdateGate(out string scope)
    {
        scope = Guid.NewGuid().ToString("N");
        return AmbientEnvironment.Push(new Dictionary<string, string?> { [MotifSettings.MachineScope] = scope });
    }

    [RequiresUnixFact]
    public async Task CtrlCWhileATrialStandsAsideKeepsItsFinishedWordsAndGivesUpItsPlace()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        // More words than the small lane takes, so the Trial parses in a whole-corpus slot it can give up.
        AddWordformsAndCaptureAgain(path, root, [.. Enumerable.Range(0, PanGlossInvoker.SmallBatchWordLimit + 1)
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
        await Wait.UntilAsync(() => child.HasExited || BatchLines(wordsLog).Length > 1,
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
            var place = NewestPlace(root, slots);
            Assert.True(File.Exists(place));

            Assert.True(child.Interrupt());
            await child.WaitForExitAsync();

            AssertGivenUp(place);
            Assert.Equal(0, line.Ahead(null, out _));
            Assert.Equal(1, keptWords());
            Assert.Equal(JobStatus.Cancelled, StoredJob(path, JobCommands.TrialKind, write: false).Status);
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
        await Wait.UntilAsync(() => child.HasExited || BatchLines(wordsLog).Length > 1,
            "the Trial to start parsing", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStderr());

        Assert.True(child.HangUp());
        File.WriteAllText(release + ".0", string.Empty);
        await child.WaitForExitAsync();

        Assert.True(child.ExitCode == 0, child.ReadStderr() + child.ReadStdout());
        Assert.Equal(JobStatus.Completed, StoredJob(path, JobCommands.TrialKind, write: false).Status);
    }

    [Fact]
    public async Task AHardKilledTrialKeepsItsFinishedWordsAndLeavesNoLock()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var release = Path.Combine(root, "release");
        var wordsLog = Path.Combine(root, "killed-words.log");
        AddWordformsAndCaptureAgain(path, root, "zzzone", "zzztwo");
        var plain = new { batchWordsLogPath = wordsLog, analysesWithRowsAsInPanGloss1823 = true };
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", plain, new
        {
            batchWordsLogPath = wordsLog, streamProgress = true, holdEachWordUntil = release,
            analysesWithRowsAsInPanGloss1823 = true,
        }, plain);
        var keptWords = InCommandJobs.CountWordsKeptFrom(path);
        using var scope = OwnUpdateGate(out var gate);
        var start = CliProcess.CreateStartInfo(root, parser, true,
            "trial", "--project", path, draftId, "--scope", "all", "--json");
        start.Environment[MotifSettings.MachineScope] = gate;
        using var child = InterruptibleCli.Start(start);
        await Wait.UntilAsync(() => child.HasExited || BatchLines(wordsLog).Length > 1,
            "the Trial to start its After side", TimeSpan.FromMinutes(5));
        File.WriteAllText(release + ".0", string.Empty);
        // A running parse is checkpointed every half minute.
        await Wait.UntilAsync(() => child.HasExited || keptWords() == 1,
            "the finished word to be kept", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStdout() + child.ReadStderr());
        var held = BatchLines(wordsLog)[^1].Trim().Split(',');

        child.Stop();
        await child.WaitForExitAsync();
        var again = CliInProcess.Run(root, parser, true, "trial", "--project", path, draftId, "--scope", "all",
            "--json");

        Assert.True(StoredJob(path, JobCommands.TrialKind).Status == JobStatus.Completed, again.Error + again.Output);
        var resent = BatchLines(wordsLog)[^1].Trim().Split(',');
        Assert.Equal(held.Length - 1, resent.Length);
        using var update = MotifUpdateGate.TryAcquireForUpdate();
        Assert.NotNull(update);
    }

    [Fact]
    public void AnUpdateCannotStartUntilATrialHasEnded()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        using var scope = OwnUpdateGate(out _);
        IDisposable? duringRun = null;

        var outcome = InCommandJobs.Trial(
            new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, draftId),
            new InCommandRun(root, shared.PrepareParser()), BaselineMode.BestEffort, CancellationToken.None,
            onQueued: _ => duringRun = MotifUpdateGate.TryAcquireForUpdate());

        using var taken = duringRun;
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(taken);
    }

    [Fact]
    public void AnUpdateCannotStartUntilADryRunHasEnded()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        using var scope = OwnUpdateGate(out _);
        IDisposable? duringRun = null;

        var outcome = InCommandJobs.DryRun(
            new EnqueueDryRunRequest(path, MotifProductVersion.CurrentText, draftId),
            new InCommandRun(root, shared.PrepareParser()), CancellationToken.None,
            onQueued: _ => duringRun = MotifUpdateGate.TryAcquireForUpdate());

        using var taken = duringRun;
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Null(taken);
    }

    [Fact]
    public void AFailureAfterTheJobIsRecordedEndsIt()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);

        Assert.Throws<InvalidOperationException>(() => InCommandJobs.Trial(
            new EnqueueTrialRequest(path, MotifProductVersion.CurrentText, draftId),
            new InCommandRun(root, shared.PrepareParser()), BaselineMode.BestEffort, CancellationToken.None,
            onQueued: _ => throw new InvalidOperationException("the caller failed")));

        Assert.Equal(JobStatus.Failed, StoredJob(path, JobCommands.TrialKind, write: false).Status);
    }

    [RequiresUnixTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATerminatedOrHungUpTrialRecordsThatItWasCancelled(bool hangUp)
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        using var child = StartHeldTrial(path, root, parser, draftId, out var wordsLog);
        await Wait.UntilAsync(() => child.HasExited || BatchLines(wordsLog).Length > 1,
            "the Trial to start parsing", TimeSpan.FromMinutes(5));
        Assert.False(child.HasExited, child.ReadStderr());

        Assert.True(hangUp ? child.HangUp() : child.Terminate());
        await child.WaitForExitAsync();

        Assert.Matches("It kept [0-9]+ finished words? for a rerun", child.ReadStderr());
        Assert.Equal(JobStatus.Cancelled, StoredJob(path, JobCommands.TrialKind, write: false).Status);
    }

    [Fact]
    public void ATrialWithNoGrammarSnapshotSaysARerunParsesEveryWordAgain()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        FakeParser.BehaveInPhasesBesideExecutable(parser, "grammar-health",
            new { mode = "fail", exitCode = 1, standardError = "no grammar check" });

        var result = CliInProcess.Run(root, parser, true, "trial", "--project", path, draftId, "--json");

        Assert.Contains("parse all words again", result.Output + result.Error, StringComparison.Ordinal);
    }

    private static InterruptibleCli StartHeldTrial(string path, string root, string parser, string draftId,
        out string wordsLog)
    {
        wordsLog = Path.Combine(root, "held-words.log");
        // The before side parses; the after side, which runs once the Trial's record exists, is held.
        FakeParser.BehaveInPhasesBesideExecutable(parser, "batch", new { batchWordsLogPath = wordsLog }, new
        {
            batchWordsLogPath = wordsLog,
            streamProgress = true,
            holdEachWordUntil = Path.Combine(root, "never-released"),
        });
        return InterruptibleCli.Start(CliProcess.CreateStartInfo(root, parser, true,
            "trial", "--project", path, draftId, "--json"));
    }

    // Gives a Trial of every word more than one to parse, which the Baseline must hold too.
    private static void AddWordformsAndCaptureAgain(string path, string root, params string[] words)
    {
        using (var lease = ProjectApplyLease.TryAcquire(path)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(path, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var factory = cache.ServiceLocator.GetInstance<IWfiWordformFactory>();
                foreach (var word in words) factory.Create(TsStringUtils.MakeString(word, cache.DefaultVernWs));
            });
            new FwDataProjectLoader().Save(cache);
        }
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), root);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
    }

    // The lock file of the place last given out, which the line's first number names.
    private static string NewestPlace(string root, IReadOnlyList<string> slots)
    {
        using var scope = AmbientEnvironment.Push(
            new Dictionary<string, string?> { [MotifSettings.WorkerRoot] = root });
        var newest = File.ReadLines(PanGlossSlotHolder.PathFor(slots) + ".line").First();
        return MachineScope.GetLockPath(slots[0] + ".place." + newest, machineWide: true);
    }

    // A waiter that gives its place up removes the place's lock file; the system only unlocks a dead process's.
    private static void AssertGivenUp(string place) =>
        Assert.False(File.Exists(place), "the process ended still holding its place in the line");

    private static string[] BatchLines(string wordsLog)
    {
        if (!File.Exists(wordsLog)) return [];
        using var stream = new FileStream(wordsLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static ProjectLocator Locate(string path) =>
        new(Path.GetFullPath(path), Path.GetFileNameWithoutExtension(path));

    // A writing open records an abandoned job; `write: false` reads the row as it is stored.
    private static JobRecord StoredJob(string path, string kind, bool write = true)
    {
        var jobId = JobProgress.LatestJobId(path, kind)!;
        if (!write) return JobProgress.Read(path, jobId);
        return ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText,
            (database, _) => CommandOutcome<JobRecord>.Success(new JobRepository(database).Get(jobId))).Value!;
    }

    private static SIL.Motif.Host.Store.MotifDatabase OpenStore(string path) =>
        new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current).OpenOwned(Locate(path));

    private static JobRecord? ClaimAsAnOlderRunner(string path)
    {
        using var database = OpenStore(path);
        return new JobClaims(database).Claim(ProjectWorkspaceKey.Compute(Locate(path)), "older-runner",
            DateTime.UtcNow.ToString("O"), TimeSpan.FromMinutes(1));
    }
}
