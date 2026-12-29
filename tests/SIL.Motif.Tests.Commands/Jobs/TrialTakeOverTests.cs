using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A repeated Trial of one Proposal takes the earlier Trial's settled words only while nothing they rest on changed.</summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class TrialTakeOverTests(PristineProjectFixture pristine) : IDisposable
{
    private static readonly string Digest = new('a', 64);
    private static readonly string[] Words = [SeededProject.FirstForm, "kappa", "delta"];
    private readonly WalkthroughProject _project = new(pristine);
    private string? _parser;
    private string? _proposalId;

    private string Parser => _parser!;
    private string BatchLog => Path.Combine(_project.ManagedRoot, "batch-words.log");

    public void Dispose() => _project.Dispose();

    [Fact]
    public async Task ATrialRepeatedAfterASaveThatKeptTheGrammarParsesNoWordAndAnswersTheSame()
    {
        Prepare();
        var first = await TrialAsync(Words);
        var parsed = Batches();
        SaveAWordformAndCaptureAgain();

        var second = await TrialAsync(Words);

        Assert.Null(first.TakenOver);
        Assert.Equal(new TrialTakenOver(Words.Length, first.JobId, 0, 0), second.TakenOver);
        Assert.Equal(parsed, Batches());
        Assert.Equal(first.Answers, second.Answers);
    }

    [Fact]
    public async Task ASampleOfTheTakenWordsIsParsedWithTheOthers()
    {
        Prepare();
        var first = await TrialAsync(Words[..2]);
        var parsed = Batches().Count;

        var second = await TrialAsync(Words);

        // Fewer words than a sample holds are all parsed again.
        Assert.Equal(new TrialTakenOver(0, first.JobId, 2, 0), second.TakenOver);
        Assert.Contains(Batches().Skip(parsed), batch => Names(batch, Words));
    }

    [Fact]
    public async Task ASampledWordThatAnswersDifferentlyDropsTheWholeTakeOver()
    {
        Prepare();
        var first = await TrialAsync(Words[..2]);
        // Listing any word replaces the fake's own answer for the first form, so it is listed again.
        Behave(new
        {
            words = new object[]
            {
                new { word = SeededProject.FirstForm, outcome = "complete" }, new { word = "kappa", outcome = "capped" },
            },
        });

        var second = await TrialAsync(Words);

        Assert.Equal(0, second.TakenOver!.Words);
        Assert.Equal(first.JobId, second.TakenOver.SourceTrialJobId);
        Assert.Equal(1, second.TakenOver.SampleDifferences);
        Assert.Contains("kappa capped", second.Answers);
    }

    [Theory]
    [InlineData("grammar")]
    [InlineData("work-limit")]
    [InlineData("parser")]
    public async Task NothingIsTakenOnceTheGrammarTheLimitOrTheParserChanged(string change)
    {
        Prepare();
        await TrialAsync(Words);
        var parsed = Batches().Count;
        TrialLimits? limits = null;
        if (change == "grammar") FakeParser.WriteGrammarDigest(Parser, new string('b', 64));
        else if (change == "work-limit") limits = new TrialLimits(TimeSpan.FromSeconds(60), new ParserWorkLimit(123_456));
        else
        {
            _parser = FakeParser.CopyReportingVersion(Path.Combine(_project.ManagedRoot, "other-parser"), "9.9.9");
            FakeParser.WriteGrammarDigest(Parser, Digest);
            Behave(new { });
        }

        var second = await TrialAsync(Words, limits);

        Assert.Null(second.TakenOver);
        Assert.Contains(Batches().Skip(parsed), batch => Names(batch, Words));
    }

    private static bool Names(string batch, string[] words) =>
        batch.Split(',').Order(StringComparer.Ordinal).SequenceEqual(words.Order(StringComparer.Ordinal));

    private void Prepare()
    {
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_project.ManagedRoot, "parser"));
        FakeParser.WriteGrammarDigest(Parser, Digest);
        Behave(new { });
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(_project.FwDataPath), _project.ManagedRoot).Succeeded);
        var created = ProposalCommands.New(new(_project.FwDataPath, MotifProductVersion.CurrentText,
            "take-over", "A Trial run twice."), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var edited = ProposalCommands.AddSetGloss(new AddSetGlossRequest(_project.FwDataPath,
            MotifProductVersion.CurrentText, "take-over",
            SIL.Motif.Contract.Ids.CanonicalId.FromGuid(_project.Seed.FirstSenseId).Value,
            "en", "measured gloss"), TestActors.Person);
        Assert.True(edited.Succeeded, edited.Refusal?.Message);
        _proposalId = created.Value!.ProposalId;
    }

    // A wordform is no part of the grammar, so only the Baseline changes.
    private void SaveAWordformAndCaptureAgain()
    {
        var loader = new FwDataProjectLoader();
        using (var lease = ProjectApplyLease.TryAcquire(_project.FwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_project.FwDataPath, lease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                    TsStringUtils.MakeString("epsilon", cache.DefaultVernWs)));
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(
            new BaselineCaptureRequest(_project.FwDataPath), _project.ManagedRoot).Succeeded);
    }

    // Every batch logs its words; the file is written again with the log path whenever a test changes the answers.
    private void Behave(object behaviour)
    {
        var node = JsonSerializer.SerializeToNode(behaviour)!.AsObject();
        node["batchWordsLogPath"] = BatchLog;
        FakeParser.BehaveBesideExecutable(Parser, node);
    }

    // Both sides' batches, so a test counts from after the first Trial.
    private IReadOnlyList<string> Batches() => File.Exists(BatchLog) ? File.ReadAllLines(BatchLog) : [];

    private async Task<(string JobId, TrialTakenOver? TakenOver, IReadOnlyList<string> Answers)> TrialAsync(
        string[] words, TrialLimits? limits = null)
    {
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_project.FwDataPath,
            MotifProductVersion.CurrentText, _proposalId!, Words: words, Limits: limits),
            _project.ManagedRoot, Parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        var project = new ProjectLocator(Path.GetFullPath(_project.FwDataPath),
            Path.GetFileNameWithoutExtension(_project.FwDataPath));
        using var database = ProjectMotifDatabase.Open(_project.FwDataPath);
        var baselines = new BaselineRepository(database);
        var workspaceKey = ProjectWorkspaceKey.Compute(project);
        using var lanes = new ProjectLaneRegistry(key => baselines.GetCurrent(key)!.Token);
        using var invoker = new PanGlossInvoker(Parser);
        var loop = ProjectJobHandlers.CreateLoop(database, baselines, workspaceKey, project,
            new RunnerOptions { Root = Path.Combine(_project.ManagedRoot, "runner"), ParserPath = Parser },
            invoker, "take-over-runner", lanes);
        await loop.RunUntilIdleAsync(CancellationToken.None);

        var job = new JobRepository(database).Get(queued.Value!.Job.JobId)!;
        Assert.Equal(JobStatus.Completed, job.Status);
        using var result = JsonDocument.Parse(job.ResultJson!);
        var takenOver = result.RootElement.TryGetProperty("takenOver", out var taken)
            ? taken.Deserialize<TrialTakenOver>(SIL.Motif.Contract.MotifJson.CreateOptions()) : null;
        var assessments = new AssessmentRepository(database);
        var coverage = result.RootElement.GetProperty("assessmentIds").EnumerateArray()
            .Select(id => assessments.Get(id.GetString()!)).First(record => record.Kind == "Coverage");
        return (job.JobId, takenOver,
            coverage.Words!.Select(word => word.Word + " " + word.Outcome).Order(StringComparer.Ordinal).ToArray());
    }
}
