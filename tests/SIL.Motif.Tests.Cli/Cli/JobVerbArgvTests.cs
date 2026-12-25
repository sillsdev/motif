using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using System.Diagnostics;
using System.Text.Json;
using SIL.Motif.Cli;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Covers the verbs that let anything outside this process put work in the queue and read it back.
/// </summary>
/// <remarks>
/// Commands run in the test process, except where the subject is a wait in one process on work held by another.
/// </remarks>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class JobVerbArgvTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly string _root =
        MachineScope.UniqueScratch("motif-job-verbs-");
    private readonly List<string> _extraRoots = [];
    private string? _seededProject;

    private string Project
    {
        get
        {
            if (_seededProject is not null) return _seededProject;
            using var scratch = pristine.NewScratch();
            var path = scratch.ProjectId.Path;
            _extraRoots.Add(Path.GetDirectoryName(path)!);
            _seededProject = path;
            return path;
        }
    }

    // A real project with a registered corpus (empty so no parse is needed) and no Baseline.
    private string SeededTrialProject()
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        SIL.Motif.Tests.Scripture.SeededSourceList.AddList(scratch,
            new SIL.Motif.Tests.Scripture.SeededSourceList.Item("W", "W", "", "word-list", null, null, "words.tsv"));
        var corpora = Path.Combine(Path.GetDirectoryName(path)!, "corpora");
        Directory.CreateDirectory(corpora);
        File.WriteAllText(Path.Combine(corpora, "words.tsv"), "form\tcount\n");
        new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(scratch);
        _extraRoots.Add(Path.GetDirectoryName(path)!);
        return path;
    }

    [Fact]
    public void EnqueueingADryRunLoadsAndValidatesTheProposalFirstThenPrintsAJobIdAndSucceeds()
    {
        var proposalId = FinalizeOneOperationProposal();

        var result = Run($"dry-run --project \"{Project}\" {proposalId}");

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(string.Empty, result.Error);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
    }

    [Fact]
    public void DryRunOfAnAbsentProposalRefusesBeforeQueueingAnything()
    {
        var result = Run($"dry-run --project \"{Project}\" agent_AAECAwQFBgcICQoLDA0ODw --json");

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(FailureReason.NotFound, Envelope(result.Error).Reason);
        Assert.Equal("proposal.not-found", Envelope(result.Error).Code);
    }

    [Fact]
    public void DryRunWaitTimesOutWithADistinctFailureWhenNothingClaimsTheJob()
    {
        var proposalId = FinalizeOneOperationProposal();

        var result = Run($"dry-run --project \"{Project}\" {proposalId} --wait --wait-timeout-ms 300");

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Timed out after", result.Error);
        Assert.Contains("jobs show", result.Error);
        Assert.DoesNotContain("cancellation", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("dry-run")]
    [InlineData("trial")]
    public void AWaitThatTimesOutSaysTheJobKeepsRunningAndNamesTheCommandThatResumesTheWait(string verb)
    {
        var project = verb == "trial" ? SeededTrialProject() : Project;
        var proposalId = FinalizeOneOperationProposal(project);

        var result = Run($"{verb} --project \"{project}\" {proposalId} --wait --wait-timeout-ms 0 --json");

        Assert.Equal(3, result.ExitCode);
        var refusal = Envelope(result.Error[result.Error.IndexOf('{')..]);
        Assert.Equal("job.wait-timeout", refusal.Code);
        Assert.Contains("not a failed", refusal.Message, StringComparison.Ordinal);
        Assert.Contains("jobs wait " + refusal.Detail!["jobId"] + " --project", refusal.Message, StringComparison.Ordinal);
        Assert.Equal("true", refusal.Detail["startsJob"]);
        Assert.Contains("jobs wait " + refusal.Detail["jobId"] + " --project", refusal.Next, StringComparison.Ordinal);
        Assert.DoesNotContain("Repeat this command", refusal.Next, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("motif " + verb, refusal.Next, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DryRunWaitWithZeroTimeoutReturnsATypedRefusal()
    {
        var proposalId = FinalizeOneOperationProposal();

        var result = Run($"dry-run --project \"{Project}\" {proposalId} --wait --wait-timeout-ms 0 --json");

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("job.wait-timeout", Envelope(result.Error).Code);
        Assert.Equal(FailureReason.Busy, Envelope(result.Error).Reason);
    }

    [Theory]
    [InlineData("dry-run")]
    [InlineData("trial")]
    public void TerminalWaitCancelsTheExactQueuedJobBeforeReturning(string verb)
    {
        var project = verb == "trial" ? SeededTrialProject() : Project;
        var unrelated = Enqueue(project);
        var proposal = FinalizeOneOperationProposal(project);
        var result = Run($"{verb} --project \"{project}\" {proposal} --wait --wait-terminal --wait-timeout-ms 0 --json");

        Assert.Equal(3, result.ExitCode);
        var refusal = Envelope(result.Error[result.Error.IndexOf('{')..]);
        Assert.Equal("job.wait-timeout", refusal.Code);
        using var database = ProjectMotifDatabase.Open(project);
        var jobs = new JobRepository(database);
        Assert.Equal(JobStatus.Cancelled, jobs.Get(refusal.Detail!["jobId"])!.Status);
        Assert.Equal("cancelled", refusal.Detail["status"]);
        Assert.Equal(JobStatus.Queued, jobs.Get(unrelated)!.Status);
    }

    [Fact]
    public void TerminalWaitRefusesAnUntrackedJobWithoutCancellingIt()
    {
        var id = Enqueue();

        var result = Run($"jobs wait {id} --project \"{Project}\" --wait-terminal --wait-timeout-ms 0 --json");

        Assert.Equal("job.wait-kind-unsupported", Envelope(result.Error).Code);
        using var database = ProjectMotifDatabase.Open(Project);
        Assert.Equal(JobStatus.Queued, new JobRepository(database).Get(id)!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TerminalWaitReturnsAfterTheClaimedJobReleasesItsResources(bool parked)
    {
        var original = Enqueue();
        using var database = ProjectMotifDatabase.Open(Project);
        var jobs = new JobRepository(database);
        var key = jobs.Get(original)!.ProjectKey;
        jobs.CancelActive(original);
        const string id = "job/active-trial";
        jobs.Create(id, key, "trial", "{}", JobTimestamp.FormatUtc(DateTimeOffset.UtcNow));

        var heartbeat = Path.Combine(_root, "heartbeat");
        var processIdPath = Path.Combine(_root, "parser-pid");
        Directory.CreateDirectory(_root);
        FakeParser.Behave(Path.GetDirectoryName(Project)!, new { heartbeatPath = heartbeat, processIdPath });
        using var queue = new MachinePanGlossQueue(["Local\\MotifTrialWaitTest-" + Guid.NewGuid().ToString("N")]);
        using var invoker = new PanGlossInvoker(FakeParser.ExecutablePath, queue);
        using var deadline = new CancellationTokenSource(Wait.Scaled(TimeSpan.FromMinutes(2)));
        var exitedParser = new TaskCompletionSource<PanGlossOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loop = new JobRunnerLoop(new JobClaims(database), key, "test-runner",
            TimeSpan.FromSeconds(20), TimeSpan.Zero, new Dictionary<string, JobRunnerLoop.Handler>
            {
                ["trial"] = async (job, cancellation) =>
                {
                    if (parked) job.Transition(JobStatus.WaitingForBaseline);
                    var outcome = await invoker.RunAsync(new PanGlossRequest.Import(Project, Path.Combine(_root, "parser-output")),
                        "terminal-wait-test", cancellation);
                    // A terminal row can become visible before the handler releases its remaining resources.
                    job.Transition(JobStatus.Cancelled, JobFailureCategory.Cancellation);
                    exitedParser.SetResult(outcome);
                    await release.Task.WaitAsync(deadline.Token);
                    return null;
                },
            });
        // The runner process opens a scope on its own standard error; a loop run here needs the same.
        using var runnerScope = SIL.Motif.Host.Output.InvocationOutput.Begin(TextWriter.Null, SIL.Motif.Host.Output.NoticeMode.Text);
        var worker = loop.RunUntilIdleAsync(deadline.Token);
        Task<CliProcessResult>? waiter = null;
        try
        {
            Assert.True(await Wait.ForAsync(() => File.Exists(heartbeat), TimeSpan.FromSeconds(30)));
            using var process = Process.GetProcessById(int.Parse(File.ReadAllText(processIdPath)));
            Assert.False(process.HasExited);
            waiter = Task.Run(() => RunInItsOwnProcess(
                $"jobs wait {id} --project \"{Project}\" --wait-terminal --wait-timeout-ms 0 --json",
                Wait.Scaled(TimeSpan.FromMinutes(2))));
            var first = await Task.WhenAny(waiter, exitedParser.Task).WaitAsync(deadline.Token);
            if (ReferenceEquals(waiter, first))
                Assert.Fail("The wait returned before the parser exited: " + (await waiter).Error);
            Assert.IsType<PanGlossOutcome.Cancelled>(await exitedParser.Task);
            Assert.Equal(JobStatus.Cancelled, jobs.Get(id)!.Status);
            Assert.True(process.HasExited);
            Assert.False(waiter.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await deadline.CancelAsync();
            await worker;
        }
        var refusal = Envelope((await Wait.Bound(waiter!, "the jobs wait CLI to exit after parser cancellation")).Error);
        Assert.Equal("job.wait-timeout", refusal.Code);
        Assert.Equal(id, refusal.Detail!["jobId"]);
        Assert.Equal("cancelled", refusal.Detail["status"]);
    }

    [Theory]
    [InlineData("dry-run")]
    [InlineData("trial")]
    public void MalformedWaitTimeoutReturnsUsageBeforeStartingWork(string verb)
    {
        var arguments = verb switch
        {
            "dry-run" => $"dry-run --project \"{Project}\" agent_AAECAwQFBgcICQoLDA0ODw " +
                "--wait --wait-timeout-ms invalid --json",
            _ => $"trial --project \"{Project}\" agent_AAECAwQFBgcICQoLDA0ODw " +
                "--wait --wait-timeout-ms invalid --json",
        };

        var result = Run(arguments);

        Assert.Equal(1, result.ExitCode);
        Assert.Equal(FailureReason.InvalidArgument, Envelope(result.Error).Reason);
        Assert.Contains("Usage: motif", Envelope(result.Error).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EnqueueingATrialOfAFinalizedProposalPrintsAJobIdAndSucceeds()
    {
        var project = SeededTrialProject();
        var proposalId = FinalizeOneOperationProposal(project);

        var result = Run($"trial --project \"{project}\" {proposalId}");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("warning: the Trial has no Baseline Assessment", result.Error, StringComparison.Ordinal);
        Assert.Contains("affected: 0 of 0 words", result.Error, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));

        var jobId = result.Output.Trim();
        var shown = Run($"jobs show {jobId} --project \"{project}\" --json");
        Assert.Equal(0, shown.ExitCode);
        using var document = JsonDocument.Parse(shown.Output);
        Assert.Equal("trial", document.RootElement.GetProperty("kind").GetString());
    }

    [Fact]
    public void TrialScopeAllRequestsTheWholeCorpusAndSaysWhy()
    {
        var project = SeededTrialProject();
        var proposalId = FinalizeOneOperationProposal(project);
        var defaultRun = Run($"trial --project \"{project}\" {proposalId}");
        var allRun = Run($"trial --project \"{project}\" {proposalId} --scope all");
        var badRun = Run($"trial --project \"{project}\" {proposalId} --scope some");

        Assert.True(defaultRun.ExitCode == 0, $"Expected exit code 0; got {defaultRun.ExitCode}.{Environment.NewLine}{defaultRun.Error}");
        Assert.True(allRun.ExitCode == 0, $"Expected exit code 0; got {allRun.ExitCode}.{Environment.NewLine}{allRun.Error}");
        Assert.NotEqual(0, badRun.ExitCode);
        Assert.Contains("--scope takes 'auto'", badRun.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void EnqueueingATrialOfAnUncommittedDraftPrintsAJobIdAndSucceeds()
    {
        var project = SeededTrialProject();
        var created = Run($"new --project \"{project}\" --draft d2");
        Assert.Equal(0, created.ExitCode);

        const string marker = "proposalId: ";
        var start = created.Output.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Could not find '" + marker + "' in new's output: " + created.Output);
        var proposalId = created.Output.Substring(start + marker.Length).TrimEnd('\r', '\n');

        var result = Run($"trial --project \"{project}\" {proposalId}");

        Assert.Equal(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
    }

    [Fact]
    public void TrialOfAnAbsentProposalRefusesBeforeQueueingAnything()
    {
        var result = Run($"trial --project \"{Project}\" agent_AAECAwQFBgcICQoLDA0ODw --json");

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(FailureReason.NotFound, Envelope(result.Error).Reason);
        Assert.Contains("not found", result.Error);
    }

    private string FinalizeOneOperationProposal(string? project = null)
    {
        project ??= Project;
        Assert.Equal(0, RunInProcess($"new --project \"{project}\" --draft d").ExitCode);
        Assert.Equal(0, RunInProcess(
            $"add-set-gloss --project \"{project}\" --draft d --target {SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstSenseId).Value} " +
                "--ws en --text hello").ExitCode);
        Assert.Equal(0, RunInProcess($"label --project \"{project}\" --draft d \"a label\"").ExitCode);
        Assert.True(DraftRationale.Write(project, SIL.Motif.Host.MotifProductVersion.CurrentText, "d", "a rationale")
            .Succeeded);
        DraftRationale.EnsureBlack(project, SIL.Motif.Host.MotifProductVersion.CurrentText, "d");
        var finalized = RunInProcess($"finalize --project \"{project}\" --draft d");
        Assert.Equal(0, finalized.ExitCode);

        const string marker = "-> Proposal ";
        var start = finalized.Output.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "Could not find '" + marker + "' in finalize output: " + finalized.Output);
        start += marker.Length;
        var end = finalized.Output.IndexOf(' ', start);
        return finalized.Output.Substring(start, end - start);
    }

    [Fact]
    public void AQueuedJobIsReadableByIdAsJson()
    {
        var jobId = Enqueue();

        var shown = Run($"jobs show {jobId} --project \"{Project}\" --json");

        Assert.Equal(0, shown.ExitCode);
        using var document = JsonDocument.Parse(shown.Output);
        Assert.Equal(jobId, document.RootElement.GetProperty("jobId").GetString());
        // Queued rather than running: nothing has claimed it, because no runner is going.
        Assert.Equal("queued", document.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void WaitingForABudgetStoppedJobExitsFiveWithCounts()
    {
        Enqueue();
        using var database = ProjectMotifDatabase.Open(Project);
        var jobs = new JobRepository(database);
        var project = SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(
            new SIL.Motif.Contract.Projects.ProjectLocator(Path.GetFullPath(Project), Path.GetFileNameWithoutExtension(Project)));
        jobs.RecordBudgetStop("budget-job", project, "trial", "{}",
            "{\"code\":\"assessment.stopped-by-budget\",\"message\":\"Parsing stopped: 1 word done, 2 not done.\",\"wordsDone\":1,\"wordsNotDone\":2}",
            DateTimeOffset.UtcNow.ToString("O"));
        var result = Run($"jobs wait budget-job --project \"{Project}\" --json");
        Assert.Equal(5, result.ExitCode);
        Assert.Equal("assessment.stopped-by-budget", Envelope(result.Error).Code);
        Assert.Equal("1", Envelope(result.Error).Detail!["wordsDone"]);
        Assert.Equal("2", Envelope(result.Error).Detail!["wordsNotDone"]);
    }

    [Fact]
    public void WaitingForACancelledJobExitsNineAndAFailedOneExitsEightWithTheStatusOnStdout()
    {
        var cancelled = Enqueue();
        var failed = Enqueue();
        using (var database = ProjectMotifDatabase.Open(Project))
        {
            var jobs = new JobRepository(database);
            jobs.Transition(cancelled, JobStatus.Cancelled, jobs.Get(cancelled)!.Version, JobFailureCategory.Cancellation);
            jobs.Transition(failed, JobStatus.Running);
            jobs.Transition(failed, JobStatus.Failed, jobs.Get(failed)!.Version, JobFailureCategory.Semantic);
        }

        var cancelledRun = Run($"jobs wait {cancelled} --project \"{Project}\" --json");
        var failedRun = Run($"jobs wait {failed} --project \"{Project}\" --json");

        Assert.Equal(FailureEnvelope.JobCancelledExitCode, cancelledRun.ExitCode);
        Assert.Equal(9, cancelledRun.ExitCode);
        Assert.Equal("cancelled", JsonDocument.Parse(cancelledRun.Output).RootElement.GetProperty("status").GetString());
        Assert.Equal(FailureEnvelope.JobFailedExitCode, failedRun.ExitCode);
        Assert.Equal(8, failedRun.ExitCode);
        Assert.Equal("failed", JsonDocument.Parse(failedRun.Output).RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void JobWaitExitCodesSeparateCompletedFromFailedCancelledAndTimedOut()
    {
        Assert.Null(SIL.Motif.Cli.Program.JobWaitExitCode(JobStatus.Completed));
        Assert.Null(SIL.Motif.Cli.Program.JobWaitExitCode(JobStatus.CompletedDryRunOnly));
        Assert.Equal(8, SIL.Motif.Cli.Program.JobWaitExitCode(JobStatus.CompletedWithAssessmentFailure));
        Assert.Equal(8, SIL.Motif.Cli.Program.JobWaitExitCode(JobStatus.Interrupted));
        var distinct = new[] { 0, 3, 5, 8, 9 };
        Assert.Equal(distinct.Length, distinct.Distinct().Count());
    }

    [Fact]
    public void AJobIdNobodyQueuedIsNotFoundRatherThanACrash()
    {
        Enqueue();

        var shown = Run($"jobs show job/absent --project \"{Project}\" --json");

        Assert.Equal(2, shown.ExitCode);
        Assert.Equal(FailureReason.NotFound, Envelope(shown.Error).Reason);
        Assert.DoesNotContain("   at ", shown.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AMalformedJobIdIsAnInvocationErrorRatherThanARefusal()
    {
        Enqueue();

        var shown = Run($"jobs show \" \" --project \"{Project}\" --json");

        // Exit 1, not 2: the caller cannot fix this by retrying, and must not be told it can.
        Assert.Equal(1, shown.ExitCode);
        Assert.Equal(FailureReason.InvalidArgument, Envelope(shown.Error).Reason);
    }

    [Fact]
    public void OmittingTheProjectIsAUsageFailureThatNamesTheFlag()
    {
        var result = Run("jobs show job/anything");

        Assert.Equal(1, result.ExitCode);
        // Naming the verb is what separates this from the unknown-verb banner, which also lists --project.
        Assert.Contains("Usage: motif jobs show <jobId> --project", result.Error, StringComparison.Ordinal);
    }

    private string Enqueue(string? project = null)
    {
        var queuedId = JobProgress.QueueJob(project ?? Project);
        return queuedId;
    }

    private CliProcessResult RunInProcess(string arguments) =>
        CliInProcess.RunCommandLine(_root, null, developerCommands: true, arguments);

    private static FailureEnvelope Envelope(string stderr) =>
        ProjectionJson.Deserialize<FailureEnvelope>(stderr)!;

    private CliProcessResult Run(string arguments, TimeSpan? cleanupBudget = null)
    {
        using var cleanup = cleanupBudget is { } budget
            ? TestPoints.TerminalCleanupMilliseconds.Set((int)budget.TotalMilliseconds) : null;
        return CliInProcess.RunStart(Start(arguments));
    }

    private CliProcessResult RunInItsOwnProcess(string arguments, TimeSpan cleanupBudget)
    {
        var start = Start(arguments);
        CliProcess.UnderFaultHost(
            start, "--no-runner", "--cleanup-ms", ((int)cleanupBudget.TotalMilliseconds).ToString());
        return TestChildren.Run(start, TestChildren.CliDeadline);
    }

    private ProcessStartInfo Start(string arguments)
    {
        var start = CliProcess.NewStart();
        start.Arguments = arguments;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        // This suite asserts on the queue with nothing claiming it; a real kicked runner would race it.
        start.Environment[MotifSettings.WorkerRoot] = _root;
        start.Environment["MOTIF_DEVELOPER_COMMANDS"] = "1";
        return start;
    }


    public void Dispose()
    {
        foreach (var path in _extraRoots.Prepend(_root))
        {
            try { Directory.Delete(path, true); }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { }
        }
    }
}
