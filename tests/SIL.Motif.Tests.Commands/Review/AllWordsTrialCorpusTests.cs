using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.Scripture;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Which Trials stand for the whole corpus at Apply when an older Trial was limited by --max-words.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AllWordsTrialCorpusTests(PristineProjectFixture pristine) : IClassFixture<PristineProjectFixture>
{
    private static readonly string[] Words = ["motifa", "motifb", "motifc"];
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);
    private static string ProductVersion => MotifProductVersion.CurrentText;

    [Fact]
    public async Task ACompleteAllWordsTrialReplacesAnOlderLimitedTrial()
    {
        using var lane = new Lane(pristine);
        var limited = await lane.Trial(request => request with { Scope = "all", MaxWords = "1" });
        Assert.True(limited.Affected?.MaxWords?.Limited);
        Assert.Equal(RefusalCodes.ApplyTrialLimited, lane.Apply().Refusal?.Code);

        await lane.Trial(request => request with { AllWords = true });

        var applied = lane.Apply();
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public async Task ATrialOfChosenWordsDoesNotReplaceAnOlderLimitedTrial()
    {
        using var lane = new Lane(pristine);
        await lane.Trial(request => request with { Scope = "all", MaxWords = "1" });

        var input = await lane.Trial(request => request with { Words = Words });

        Assert.False(input.WholeCorpus);
        Assert.Equal(RefusalCodes.ApplyTrialLimited, lane.Apply().Refusal?.Code);
    }

    [Fact]
    public async Task DeclaredWordsAddedToAnAllWordsRequestKeepItAWholeCorpusTrial()
    {
        using var lane = new Lane(pristine);

        var input = await lane.Trial(request => request with { AllWords = true, ExpectedLosses = ["motifz"] });

        Assert.True(input.WholeCorpus);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASourceWordThatIsNoWordformIsParsedBeforeTheTrialStandsForTheCorpus(bool unmeasured)
    {
        using var lane = new Lane(pristine, "motifz");
        await lane.Trial(request => request with { Scope = "all", MaxWords = unmeasured ? "all" : "1" });
        if (unmeasured) lane.LeaveUnmeasuredWords();
        var refusal = unmeasured ? RefusalCodes.ApplyUnmeasuredWords : RefusalCodes.ApplyTrialLimited;
        Assert.Equal(refusal, lane.Apply().Refusal?.Code);

        var input = await lane.Trial(request => request with { AllWords = true });

        Assert.True(input.WholeCorpus);
        Assert.Contains("motifz", input.Words!);
        var applied = lane.Apply();
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
    }

    [Fact]
    public void ARefusedSourceListingIsNotAProjectWithoutSources()
    {
        using var lane = new Lane(pristine);
        var calls = 0;
        CommandOutcome<IReadOnlyList<SourceListEntry>> FailsOnce(string path) => calls++ == 0
            ? CommandOutcome<IReadOnlyList<SourceListEntry>>.Refused(new Refusal(
                RefusalCodes.GdrBaselineUnavailable, FailureReason.StoreInconsistent, "The listing failed."))
            : ProjectSources.Entries(path);

        Assert.False(AffectedRunner.SourcesOf(lane.Project, FailsOnce).Succeeded);
        Assert.NotEmpty(AffectedRunner.SourcesOf(lane.Project, FailsOnce).Value!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAllWordsTrialThatDoesNotCoverTheCorpusClearsNoRefusal(bool unmeasured)
    {
        using var lane = new Lane(pristine, "motifz");
        await lane.Trial(request => request with { Scope = "all", MaxWords = unmeasured ? "all" : "1" });
        if (unmeasured) lane.LeaveUnmeasuredWords();
        lane.RemoveSourceFile();

        var input = await lane.Trial(request => request with { AllWords = true });

        Assert.False(input.WholeCorpus);
        var notice = lane.Notice();
        Assert.StartsWith("This Trial does not count for Apply", notice);
        Assert.Contains("Source 'REG'", notice);
        Assert.Equal(unmeasured ? RefusalCodes.ApplyUnmeasuredWords : RefusalCodes.ApplyTrialLimited,
            lane.Apply().Refusal?.Code);
    }

    [Fact]
    public void AnInputSavedWithoutTheFieldReadsAsNotTheWholeCorpus()
    {
        var saved = JsonSerializer.Serialize(new { proposal = (object?)null, scope = (string?)null, words = Words });

        Assert.False(TrialJobInput.Parse(saved).WholeCorpus);
    }

    private sealed class Lane : IDisposable
    {
        private readonly string _path;
        private readonly string _root;
        private readonly string _parser;
        private readonly IDisposable _pin;
        private readonly string _draft;
        private string _job = "";

        public Lane(PristineProjectFixture pristine, params string[] sourceOnly)
        {
            var wordforms = new List<Guid>();
            using var scratch = pristine.NewScratch();
            _path = scratch.ProjectId.Path;
            NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            {
                foreach (var word in Words)
                    wordforms.Add(scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs)).Guid);
            });
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(scratch, _path, [.. Words, .. sourceOnly]);
            new FwDataProjectLoader().SavePrivate(scratch);
            _root = Path.Combine(Path.GetDirectoryName(_path)!, "all-words-root");
            _parser = FakeParser.Copy(Path.Combine(_root, "parser"));
            _pin = AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = _parser });
            File.WriteAllText(Path.ChangeExtension(_path, ".motif.toml"), "[trial]\ncanary = 0\n");
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_path), _root);
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var put = PendingChanges.Put(new PutPendingChangeRequest(_path, ProductVersion,
                PendingChanges.Load(new PendingChangesRequest(_path, ProductVersion)).Value!.Revision,
                new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling",
                    CanonicalId.FromGuid(wordforms[0]).Value, Words[0], OriginPage: "Texts")), TestActors.Person);
            Assert.True(put.Succeeded, put.Refusal?.Message);
            _draft = put.Value!.DraftId!;
        }

        public string Project => _path;

        public async Task<TrialJobInput> Trial(Func<EnqueueTrialRequest, EnqueueTrialRequest> asking)
        {
            await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_root, _parser));
            var queued = await Task.Run(() => TrialWorkflow.Enqueue(
                asking(new EnqueueTrialRequest(_path, ProductVersion, _draft)), _root, _parser, CancellationToken.None));
            Assert.True(queued.Succeeded, queued.Refusal?.Message);
            runner.Start(_path);
            var waited = await JobWait.WaitAsync(_path, queued.Value!.Job.JobId, null, CancellationToken.None,
                StepBound, ProductVersion, wakeRunner: () => runner.Start(_path));
            Assert.Equal(JobStatus.Completed, waited.Value!.Status);
            await Wait.Bound(runner.WhenIdleAsync(), "the runner to go idle", StepBound);
            using var database = ProjectMotifDatabase.Open(_path);
            _job = queued.Value!.Job.JobId;
            return TrialJobInput.Parse(new JobRepository(database).GetWithoutDryRun(_job)!.InputJson);
        }

        /// <summary>What the answer of the latest Trial says about its Apply.</summary>
        public string? Notice()
        {
            using var database = ProjectMotifDatabase.Open(_path);
            return SIL.Motif.Commands.Grammar.GrammarCoverage.ForTrial(database, ProjectStoreCommand.LocateProject(_path).Value!, _job);
        }

        public CommandOutcome<ApplyPendingResult> Apply() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(_path, _draft,
                PendingChanges.Load(new PendingChangesRequest(_path, ProductVersion)).Value!.Revision, TestActors.Person),
            parserPath: _parser);

        public void RemoveSourceFile() =>
            File.Delete(Path.Combine(Path.GetDirectoryName(_path)!, "corpora", "registered-words.txt"));

        /// <summary>Makes the first Trial one that left a corpus word without a Baseline parse.</summary>
        public void LeaveUnmeasuredWords()
        {
            using var database = ProjectMotifDatabase.Open(_path);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE JobPayloads SET InputJson = json_set(InputJson, '$.affected.NoBaselineRow', 1) " +
                "WHERE json_extract(InputJson, '$.affected') IS NOT NULL;";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        public void Dispose() => _pin.Dispose();
    }
}
