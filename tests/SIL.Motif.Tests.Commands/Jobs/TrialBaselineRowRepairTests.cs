using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Commands.Queries;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Queries.Subjects;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Jobs;

/// <summary>A Trial measures the words whose saved Baseline parses are gone, and never passes with any left unmeasured.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class TrialBaselineRowRepairTests : IDisposable
{
    private readonly string _fwDataPath;
    private readonly string _managedRoot = MachineScope.UniqueScratch("motif-row-repair-");
    private readonly string _parser;
    private readonly SeededProject _seed;
    private readonly IDisposable _screen;

    public TrialBaselineRowRepairTests(PristineProjectFixture pristine)
    {
        Guid textId;
        using (var cache = pristine.NewScratch())
        {
            _seed = pristine.Seed;
            textId = SeededProject.SeedText(cache, _seed).TextId;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var form in new[] { "gamma", "delta", "kappa" })
                    cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                        TsStringUtils.MakeString(form, cache.DefaultVernWs));
            });
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            _fwDataPath = cache.ProjectId.Path;
        }
        File.WriteAllText(Path.ChangeExtension(_fwDataPath, ".motif.toml"), "[trial]\ncanary = 0\n");
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_fwDataPath, "Default", [textId], [],
            SelectionLimitPolicy.Estimated(ParserWorkLimit.Default), null));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        _parser = FakeParser.CopyRecordingInvocations(Path.Combine(_managedRoot, "parser"));
        _screen = AffectedSubject.Source.Set(() => new AllNoSource());
    }

    public void Dispose()
    {
        _screen.Dispose();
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
    public void ATrialParsesTheWordsWhoseBaselineRowsAreGoneAndTheNextTrialFindsThem()
    {
        var universe = Universe();
        AssessWords([universe[0]]);

        var firstProposal = NewProposal("first");
        Assert.Equal(universe.Count - 1, QueriedNoBaselineRow(firstProposal));

        var first = Enqueue(firstProposal);

        Assert.Equal(0, QueriedNoBaselineRow(firstProposal));

        Assert.Equal(0, first.NoBaselineRow);
        // The wider repair run pushes the one-word run out of retention, so its word is parsed too.
        Assert.Equal(universe.Count, first.RepairedBaselineRows);

        // A later standalone run must not evict the repaired rows.
        AssessWords([universe[0]]);
        var saved = StandaloneAssessments();

        var second = Enqueue(NewProposal("second"));

        Assert.Equal(0, second.NoBaselineRow);
        Assert.Equal(0, second.RepairedBaselineRows);
        var repeated = StandaloneAssessments().Except(saved).SelectMany(WordsOf).Intersect(universe.Skip(1)).ToArray();
        Assert.Empty(repeated);
    }

    [Fact]
    public void AStoreWithNoBaselineRowsStillMeasuresTheWholeCorpus()
    {
        var affected = Enqueue(NewProposal("none"));

        Assert.Equal(TrialUniverse.WholeCorpus, affected.Universe);
        Assert.Equal("baseline-rows-missing", affected.WholeCorpusReason);
        Assert.Equal(0, affected.NoBaselineRow);
        Assert.Equal(0, affected.RepairedBaselineRows);
    }

    [Fact]
    public async Task ARepairThatFailsLeavesTheTrialUnmeasuredAndApplyRefuses()
    {
        var universe = Universe();
        AssessWords([universe[0]]);
        var proposalId = NewProposal("broken");
        using var failing = SIL.Motif.Commands.Review.TrialAffectedFreeze.RepairOverride.Set(() => (_, _) =>
            CommandOutcome<AssessCommandResponse>.Refused(new Refusal(
                RefusalCodes.AssessParserUnavailable, FailureReason.Refused, "The parser broke.")));
        var version = MotifProductVersion.CurrentText;
        Assert.True(ProposalCommands.Finalize(new FinalizeRequest(_fwDataPath, version, "broken")).Succeeded);
        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(_managedRoot));

        var trial = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, version, proposalId, NoBackground: true),
            _managedRoot, _parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(trial.Succeeded, trial.Refusal?.Message);
        Assert.Equal(universe.Count - 1, trial.Value!.Affected!.NoBaselineRow);
        Assert.Equal(0, trial.Value.Affected.RepairedBaselineRows);
        runner.Start(_fwDataPath);
        var waited = JobCommands.WaitForJob(new WaitForJobRequest(_fwDataPath, trial.Value.Job.JobId, version,
            TimeSpan.FromMinutes(5)), () => runner.Start(_fwDataPath));
        Assert.Equal(JobStatus.Completed, waited.Value!.Status);

        var read = SIL.Motif.Commands.Review.TrialReviewReads.ReadJobAfterWait(_fwDataPath, version, proposalId,
            trial.Value.Job.JobId, TimeSpan.FromMinutes(1));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var available = Assert.IsType<AvailableTrialResult>(read.Value);
        Assert.Equal(TrialGateState.Unmeasured, available.Gate!.State);
        Assert.Contains("no saved Baseline parse", available.Gate.Reason);

        var dry = JobCommands.EnqueueDryRun(new EnqueueDryRunRequest(_fwDataPath, version, proposalId));
        Assert.True(dry.Succeeded, dry.Refusal?.Message);
        runner.Start(_fwDataPath);
        var measured = JobCommands.WaitForDryRun(new WaitForDryRunRequest(_fwDataPath, version, proposalId, dry.Value!.JobId,
            TimeSpan.FromMinutes(2)));
        Assert.True(measured.Succeeded, measured.Refusal?.Message);

        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, version, proposalId, TestActors.Person, Force: true));

        Assert.Equal(RefusalCodes.ApplyUnmeasuredWords, applied.Refusal?.Code);
        Assert.Contains("motif assess ", applied.Refusal!.Message);
        Assert.Contains("--all-wordforms --no-background", applied.Refusal.Message);
        Assert.Contains("motif trial --project", applied.Refusal.Message);
    }

    private int QueriedNoBaselineRow(string proposalId)
    {
        var answer = SIL.Motif.Commands.Queries.Subjects.SubjectQueryCommand.Run(
            new SubjectQueryRequest(_fwDataPath, "affected", At: proposalId), TestActors.Person);
        Assert.True(answer.Succeeded, answer.Refusal?.Message);
        return (int)answer.Value!["affected"]!["noBaselineRow"]!;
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

    private TrialAffected Enqueue(string proposalId)
    {
        var queued = TrialWorkflow.Enqueue(new EnqueueTrialRequest(_fwDataPath, MotifProductVersion.CurrentText, proposalId),
            _managedRoot, _parser, BaselineMode.Required, CancellationToken.None);
        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        return queued.Value!.Affected!;
    }

    private IReadOnlyList<string> Universe()
    {
        Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
            new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(_fwDataPath), _managedRoot).Succeeded);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        using var cache = SIL.Motif.Host.Baselines.BaselineReadCache.Open(baseline.FwDataPath);
        var words = AffectedSet.UniverseOf(SIL.Motif.Host.Corpus.LcmWordformCorpus.ExtractForms(cache.Cache), [])
            .Select(word => word.Form).ToArray();
        Assert.True(words.Length > 2, "The seeded Text needs several words for some rows to be missing.");
        return words;
    }

    private void AssessWords(IReadOnlyList<string> words)
    {
        var assessed = TrialBaselines.Assess(_fwDataPath, words, _managedRoot, _parser, CancellationToken.None);
        Assert.True(assessed.Succeeded, assessed.Refusal?.Message);
    }

    private IReadOnlyList<string> StandaloneAssessments()
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return [.. new AssessmentRepository(database).ListRecentBaselineHeaders(AssessmentKinds.Coverage, 100).Select(item => item.AssessmentId)];
    }

    private IEnumerable<string> WordsOf(string assessmentId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        return [.. new AssessmentRepository(database).Get(assessmentId).Words!.Select(word => AffectedSet.Normalize(word.Word))];
    }
}
