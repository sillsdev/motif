using System.Collections.Concurrent;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A default Trial builds its candidate once: the command hands the runner the one it built to find the words.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialCandidateHandoverTests : IDisposable
{
    private readonly string _fwDataPath;
    private readonly string _managedRoot = MachineScope.UniqueScratch("motif-handover-");
    private readonly string _parser;
    private readonly SeededProject _seed;
    private readonly IDisposable _screen;
    private readonly ConcurrentQueue<(string Kind, string Path)> _opened = new();
    private readonly IDisposable _observed;
    private readonly IDisposable _environment;

    public TrialCandidateHandoverTests(PristineProjectFixture pristine)
    {
        using (var cache = pristine.NewScratch())
        {
            _seed = pristine.Seed;
            SeededProject.SeedText(cache, _seed);
            new FwDataProjectLoader().Save(cache);
            _fwDataPath = cache.ProjectId.Path;
        }
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "parser"));
        // The runner stamps its build from the configured parser, which must be the one the command stamps.
        _environment = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(
            new Dictionary<string, string?> { [SIL.Motif.Host.Parser.PanGlossExecutable.PathVariable] = _parser });
        _screen = AffectedSubject.Source.Set(() => new AllNoSource());
        _observed = FwDataProjectLoader.Observed.Set((kind, path) => _opened.Enqueue((kind, path)));
    }

    public void Dispose()
    {
        _observed.Dispose();
        _screen.Dispose();
        _environment.Dispose();
        try { if (Directory.Exists(_managedRoot)) Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class AllNoSource : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken) =>
            new([.. input.Words.Select(word => new MarkedWord(word, "no", [], null))], [], null, MarkedScreenSource.Name, 0.1);
    }

    [Fact]
    public async Task TheRunnerTakesTheCommandsCandidateAndGetsTheResultItWouldHaveBuilt()
    {
        var proposalId = NewProposal("once");
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_managedRoot));

        _opened.Clear();
        var handed = Queue(proposalId);
        var folder = TrialScratchPath.ForJob(handed);
        Assert.True(TrialCandidate.IsUnused(folder));
        var taken = Run(runner, handed);
        var handedSaves = Saves();
        var runnerLoads = _opened.Count(entry => entry.Kind == "load" && Under(folder, entry.Path));

        Assert.StartsWith(folder, Assert.Single(handedSaves));
        // The command's build and the runner's one read of it.
        Assert.Equal(2, runnerLoads);
        Assert.False(TrialCandidate.IsUnused(folder));
        Assert.Contains(taken.Phases, phase => phase.Note?.Contains(TrialPhaseNames.Reused) == true && phase.Name == TrialPhaseNames.ScratchPrepare);

        // Without the first Trial's copy to read, the command builds the same Proposal again.
        TrialScratchRetention.DeleteJobs([handed]);
        _opened.Clear();
        var discarded = Queue(proposalId);
        File.AppendAllText(TrialScratchPath.ProjectFile(TrialScratchPath.ForJob(discarded))!, "\n");
        var rebuilt = Run(runner, discarded);

        Assert.Equal(2, Saves().Count);
        Assert.DoesNotContain(rebuilt.Phases, phase => phase.Name == TrialPhaseNames.ScratchPrepare && phase.Note is not null);
        Assert.Equal(SameRun(rebuilt.DryRun, discarded), SameRun(taken.DryRun, handed));
        Assert.Equal(rebuilt.Words, taken.Words);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("baseline")]
    [InlineData("intent")]
    [InlineData("prerequisite")]
    [InlineData("motif")]
    [InlineData("parser")]
    [InlineData("file")]
    public void ACandidateIsTakenOnlyWhenItProvablyMatchesTheJob(string wrong)
    {
        var jobId = Queue(NewProposal("match"));
        var folder = TrialScratchPath.ForJob(jobId);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var input = TrialJobInput.Parse(new JobRepository(database).Get(jobId)!.InputJson);
        var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
            .GetCurrentPublished(ProjectWorkspaceKey.Compute(new(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath))))!.Token;
        var intent = SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(
            SIL.Motif.Contract.Parsing.ProposalJsonParser.Parse(input.ProposalJson));
        var runner = input.Build!;
        if (wrong == "file") File.AppendAllText(TrialScratchPath.ProjectFile(folder)!, "\n");

        var taken = TrialCandidate.Take(folder,
            wrong == "baseline" ? new BaselineToken(baseline.ProjectIdentity, baseline.SemanticSnapshotDigest, baseline.ProjectionVersion,
                baseline.CapturedUtc, "sha256:" + new string('0', 64)) : baseline,
            wrong == "intent" ? "sha256:other" : intent,
            wrong == "prerequisite" ? ["sha256:other"] : [],
            wrong == "motif" ? runner with { MotifSourceSha = "other", UnstampedBuildId = null }
                : wrong == "parser" ? runner with { PanglossVersion = "other" } : runner);

        Assert.Equal(wrong == "none", taken is not null);
        Assert.False(TrialCandidate.IsUnused(folder));
        TrialScratchRetention.DeleteJobs([jobId]);
    }

    [Fact]
    public void CancellingATrialThatNeverStartedLeavesNothing()
    {
        var jobId = Queue(NewProposal("cancelled"));
        Assert.True(Directory.Exists(TrialScratchPath.ForJob(jobId)));

        var cancelled = JobCommands.Cancel(new CancelJobRequest(_fwDataPath, jobId, MotifProductVersion.CurrentText));

        Assert.True(cancelled.Succeeded, cancelled.Refusal?.Message);
        Assert.False(Directory.Exists(TrialScratchPath.ForJob(jobId)));
    }

    [Fact]
    public void TheSweepKeepsAQueuedCandidateAndRemovesOneWhoseTrialEndedWithoutTakingIt()
    {
        var jobId = Queue(NewProposal("swept"));
        var folder = TrialScratchPath.ForJob(jobId);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var workspace = ProjectWorkspaceKey.Compute(new(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));

        TrialScratchRetention.Sweep([(database, workspace)]);
        Assert.True(Directory.Exists(folder));

        var jobs = new JobRepository(database);
        jobs.Transition(jobId, JobStatus.Running);
        jobs.Transition(jobId, JobStatus.Failed);
        TrialScratchRetention.Sweep([(database, workspace)]);

        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void ACommandThatQueuesNoTrialRemovesWhatItBuilt()
    {
        var proposalId = NewProposal("abandoned");
        using var cancelling = SIL.Motif.Commands.Review.TrialAffectedFreeze.RepairOverride.Set(_ => (_, _, _) =>
            SIL.Motif.Contract.Commands.CommandOutcome<AssessCommandResponse>.Refused(new SIL.Motif.Contract.Commands.Refusal(
                "assessment.cancelled", SIL.Motif.Contract.Responses.FailureReason.Cancelled, "Cancelled.")));
        // One saved parse, so the other words are repaired after the candidate is built.
        Assert.True(TrialBaselines.Assess(_fwDataPath, ["alpha"], _managedRoot, _parser, CancellationToken.None).Succeeded);
        _opened.Clear();

        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposalId),
            _managedRoot, _parser, BaselineMode.Required, CancellationToken.None);

        Assert.Equal("assessment.cancelled", queued.Refusal?.Code);
        var built = Path.GetDirectoryName(Path.GetDirectoryName(Assert.Single(Saves())))!;
        Assert.StartsWith(TrialScratchPath.Root, built, StringComparison.Ordinal);
        Assert.False(Directory.Exists(built));
    }

    // Each job has its own folder, which the Dry Run names beside the time it was made.
    private static string SameRun(string dryRun, string jobId) => System.Text.RegularExpressions.Regex.Replace(
        dryRun.Replace(Path.GetFileName(TrialScratchPath.ForJob(jobId)), "-"), @"\d{8}T\d{6}Z", "-");

    private IReadOnlyList<string> Saves() => _opened.Where(entry => entry.Kind == "save" && Under(TrialScratchPath.Root, entry.Path))
        .Select(entry => entry.Path).ToArray();

    private static bool Under(string root, string path) => Path.GetFullPath(path).StartsWith(root, StringComparison.Ordinal);

    private string Queue(string proposalId)
    {
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposalId,
            NoBackground: true), _managedRoot, _parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        return queued.Value!.Job.JobId;
    }

    private (string DryRun, string Words, IReadOnlyList<TrialPhase> Phases) Run(InProcessRunnerLauncher runner, string jobId)
    {
        runner.Start(_fwDataPath);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(_fwDataPath, jobId, MotifProductVersion.CurrentText,
            TimeSpan.FromMinutes(5)), () => runner.Start(_fwDataPath));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var job = new JobRepository(database).Get(jobId)!;
        var completion = TrialJobHandler.TryParseCompletionReview(job.ResultJson!)!;
        var assessments = new AssessmentRepository(database);
        var words = JsonSerializer.Serialize(completion.AssessmentIds.SelectMany(id => assessments.Get(id).Words!)
            .Select(word => new { word.Word, word.Outcome, word.ProjectStanding }));
        return (job.DryRunJson!, words, completion.Phases!);
    }

    private string NewProposal(string name)
    {
        var version = MotifProductVersion.CurrentText;
        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, version, name, name), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
            _fwDataPath, version, name, CanonicalId.FromGuid(_seed.FirstEntryId).Value), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        DraftRationale.Author(_fwDataPath, name, name, "Why " + name + " is right.");
        return created.Value!.ProposalId;
    }
}
