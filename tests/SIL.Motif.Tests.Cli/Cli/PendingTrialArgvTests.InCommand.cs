using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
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
    public async Task ATrialRunAgainAfterItWasCancelledSendsOnlyTheUnfinishedWords()
    {
        var (path, root, draftId) = shared.RestorePending(pristine);
        var parser = shared.PrepareParser();
        var release = Path.Combine(root, "release");
        var wordsLog = Path.Combine(root, "words.log");
        var plain = new { batchWordsLogPath = wordsLog };
        var held = new { batchWordsLogPath = wordsLog, streamProgress = true, holdEachWordUntil = release };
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
        Assert.Equal(JobStatus.Cancelled, StoredJob(path, JobCommands.TrialKind).Status);
        // This fake writes each analysis as it goes, so the one word it finished is kept.
        Assert.Equal(1, keptWords());

        var again = InCommandJobs.Trial(request, run, BaselineMode.BestEffort, CancellationToken.None);

        Assert.True(again.Succeeded, again.Refusal?.Message);
        Assert.Equal(JobStatus.Completed, StoredJob(path, JobCommands.TrialKind).Status);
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

    private static JobRecord? ClaimAsAnOlderRunner(string path)
    {
        using var database = new ProjectDatabaseCatalog(MotifSchema.CurrentSchema, MotifProductVersion.Current)
            .OpenOwned(Locate(path));
        return new JobClaims(database).Claim(ProjectWorkspaceKey.Compute(Locate(path)), "older-runner",
            DateTime.UtcNow.ToString("O"), TimeSpan.FromMinutes(1));
    }
}
