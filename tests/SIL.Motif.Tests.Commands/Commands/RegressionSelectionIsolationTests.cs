using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// A project that already has Regression words runs an Assessment, a Trial and an Apply, and its set and edit history come
/// out exactly as they went in: none of those paths adds, sets aside, restores or removes a word.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class RegressionSelectionIsolationTests(PristineProjectFixture pristine) : IDisposable
{
    private static readonly TimeSpan StepBound = TimeSpan.FromMinutes(5);
    private readonly string _parent = Path.Combine(Path.GetTempPath(), "SIL.Motif.RegressionIsolation", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_parent, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string ProductVersion => MotifProductVersion.CurrentText;

    private static void SeedRegressionWords(string project)
    {
        Assert.True(RegressionSelectionCommands.Add(new AddRegressionWordsRequest(project, ["balay", "kitabu", "mtoto"], "kept", "ana"),
            RegressionCaller.Person).Succeeded);
        Assert.True(RegressionSelectionCommands.SetAside(new SetAsideRegressionWordsRequest(project, ["kitabu"], "rare", "ana"),
            RegressionCaller.Person).Succeeded);
    }

    private static string Snapshot(string project)
    {
        var shown = SelectionCommands.ReadRegression(new ReadRegressionSelectionRequest(project, null, History: true));
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        // The measured fields move when a Baseline parse measures a word; the rest is the set and its history.
        var value = shown.Value!;
        return JsonSerializer.Serialize(new
        {
            Words = value.Words.Select(word => word with { ResultChangedUtc = null, ParseState = "not-measured" }),
            value.ActiveCount, value.DormantCount, value.Limit, value.History,
        });
    }

    private static RegressionWordProjection Word(string project, string word) =>
        SelectionCommands.ReadRegression(new ReadRegressionSelectionRequest(project, null)).Value!.Words.Single(entry => entry.Word == word);

    [Fact]
    public void AnAssessmentRecordsMeasurementsButLeavesMembershipAndHistory()
    {
        using var scratch = pristine.NewScratch();
        SeededProject.SeedText(scratch, pristine.Seed);
        new FwDataProjectLoader().Save(scratch);
        var project = scratch.ProjectId.Path;
        SeedRegressionWords(project);
        var before = Snapshot(project);
        var parser = FakeParser.Copy(Path.Combine(_parent, "parser"));
        FakeParser.BehaveBesideExecutable(parser, new { words = new[] { new { word = "balay", outcome = "complete" } } });
        var root = Path.Combine(_parent, "root");
        Directory.CreateDirectory(root);

        var outcome = AssessCommand.AssessWithLimits(new AssessRequest(project, new SelectionRequest(false, [], ["balay"], false, null)),
            root, parser, null, CancellationToken.None, new TrialLimits(TimeSpan.FromSeconds(1), ParserWorkLimit.Default),
            reuseBefore: true);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        // A Baseline parse measures the word it parsed, and only that; the set and the history stay as they were.
        var measured = Word(project, "balay");
        Assert.NotEqual("not-measured", measured.ParseState);
        Assert.NotNull(measured.ResultChangedUtc);
        Assert.Equal("not-measured", Word(project, "kitabu").ParseState);
        Assert.Equal("not-measured", Word(project, "mtoto").ParseState);
        Assert.Equal(before, Snapshot(project));
    }

    private (string Path, string DraftId, string Revision) NewPendingChange(string word)
    {
        using var scratch = pristine.NewScratch();
        var path = scratch.ProjectId.Path;
        var wordformId = Guid.Empty;
        NonUndoableUnitOfWorkHelper.Do(scratch.ActionHandlerAccessor, () =>
            wordformId = scratch.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(word, scratch.DefaultVernWs)).Guid);
        new FwDataProjectLoader().Save(scratch);
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), RootFor(path)).Succeeded);
        var pending = PendingChanges.Put(new PutPendingChangeRequest(path, ProductVersion,
            PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Revision,
            new ChangeIntent(CanonicalId.Mint().Value, "incorrect-spelling", CanonicalId.FromGuid(wordformId).Value,
                word, OriginPage: "Texts"))).Value!;
        return (path, pending.DraftId!, pending.Revision);
    }

    [Fact]
    public void EnqueuingATrialLeavesTheRegressionSelectionAndItsHistoryAsTheyWere()
    {
        const string word = "regression-enqueue";
        var (path, draftId, _) = NewPendingChange(word);
        SeedRegressionWords(path);
        var before = Snapshot(path);

        var queued = JobCommands.EnqueueTrial(new EnqueueTrialRequest(path, ProductVersion, draftId, Words: [word]));

        Assert.True(queued.Succeeded, queued.Refusal?.Message);
        Assert.Equal(before, Snapshot(path));
    }

    [Fact]
    public async Task MeasuringATrialAndApplyingLeaveTheRegressionSelectionAndItsHistoryAsTheyWere()
    {
        const string word = "regression-isolation";
        var (path, draftId, revision) = NewPendingChange(word);
        SeedRegressionWords(path);
        var before = Snapshot(path);

        await using var runner = new InProcessRunnerLauncher(IsolatedRunner.Options(RootFor(path)));
        var measured = await PendingChangesWorkflow.Measure(new MeasurePendingRequest(path, draftId, revision, [word]),
            new Progress<MeasureProgress>(), CancellationToken.None, StepBound, runner).WaitAsync(StepBound + TimeSpan.FromSeconds(30));
        Assert.True(measured.Succeeded, measured.Refusal?.Message);
        await runner.WhenIdleAsync().WaitAsync(StepBound);
        Assert.Equal(before, Snapshot(path));
        var tried = PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!;
        var applied = await Task.Run(() => PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(path, tried.DraftId!, tried.Revision), parserPath: FakeParser.ExecutablePath)).WaitAsync(StepBound);
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.True(applied.Value!.Applied);

        Assert.Equal(before, Snapshot(path));
    }

    private static string RootFor(string projectPath)
    {
        var root = Path.Combine(Path.GetDirectoryName(projectPath)!, "regression-isolation-root");
        Directory.CreateDirectory(root);
        return root;
    }
}
