using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class ProposalRegressionWordsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SIL.Motif.ProposalRegressionWordsTests", Guid.NewGuid().ToString("N"));
    private readonly TrialsTests.ProjectFixture _fixture;
    private readonly TrialsTests.SavedProposal _proposal;
    private string Path_ => _fixture.Project.FullFwDataPath;

    public ProposalRegressionWordsTests()
    {
        Directory.CreateDirectory(_root);
        _fixture = new TrialsTests.ProjectFixture(_root);
        _proposal = _fixture.SaveProposal();
    }

    public void Dispose()
    {
        _fixture.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private CommandOutcome<ProposalRegressionResponse> Edit(string? reason = "kept", string? id = null, string[]? add = null,
        string[]? setAside = null, string[]? remove = null, string[]? measure = null, string[]? drop = null) =>
        ProposalRegressionCommands.Edit(new ProposalRegressionRequest(Path_, id ?? _proposal.Id.Value, add, setAside, remove,
            measure, drop, reason, "ana"), RegressionCaller.Person);

    private void SeedSelection(int limit, params string[] active)
    {
        var repository = new RegressionSelectionRepository(_fixture.Database);
        repository.Create(limit);
        foreach (var word in active)
            repository.Add(new RegressionWordRecord(word, "Active", "person", "ana", "2026-01-02T00:00:00Z", "kept", null, null,
                [], null, null, RegressionParseStates.NotMeasured));
    }

    private RegressionSelectionResponse Selection() =>
        SelectionCommands.ReadRegression(new ReadRegressionSelectionRequest(Path_, History: true)).Value!;

    [Fact]
    public void ListsAndWorkingSetAreStoredAndShownOnTheProposal()
    {
        var outcome = Edit(add: ["kitabu", "mtoto"], setAside: ["a"], remove: ["b"]);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.True(Edit(reason: null, measure: ["paka"]).Succeeded);

        var view = ProposalRegressionCommands.Read(_fixture.Database, _proposal.Id.Value)!;
        Assert.Equal(["kitabu", "mtoto"], view.Add.Select(w => w.Word));
        Assert.Equal("kept", view.Add[0].Reason);
        Assert.Equal(["a"], view.SetAside.Select(w => w.Word));
        Assert.Equal(["b"], view.Remove.Select(w => w.Word));
        Assert.Equal(["paka"], view.Measure.Select(w => w.Word));
        Assert.Equal(["kitabu", "mtoto", "paka"], view.WorkingSet);
        Assert.Null(ProposalRegressionCommands.Read(_fixture.Database, CanonicalId.Mint("proposal/").Value));
    }

    [Fact]
    public void DroppingAWordTakesItOffTheLists()
    {
        Assert.True(Edit(add: ["kitabu", "mtoto"]).Succeeded);
        Assert.True(Edit(reason: null, drop: ["kitabu"]).Succeeded);
        Assert.Equal(["mtoto"], ProposalRegressionCommands.Read(_fixture.Database, _proposal.Id.Value)!.WorkingSet);
        var again = Edit(reason: null, drop: ["kitabu"]);
        Assert.False(again.Succeeded);
    }

    [Fact]
    public void AddWithoutAReasonIsRefusedAndStoresNothing()
    {
        var outcome = Edit(reason: null, add: ["kitabu"]);
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionInvalid, outcome.Refusal!.Code);
        Assert.Null(ProposalRegressionCommands.Read(_fixture.Database, _proposal.Id.Value));
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData("withdrawn")]
    [InlineData("superseded")]
    public void ClosedProposalChangesNothingInTheSelectionAndTakesNoEdits(string status)
    {
        SeedSelection(10, "a", "b");
        Assert.True(Edit(add: ["kitabu"], setAside: ["a"], remove: ["b"]).Succeeded);
        new ProposalRepository(_fixture.Database).SetStatus(_proposal.Id, status, status == "superseded" ? CanonicalId.Mint("proposal/").Value : null);

        var closed = Edit(add: ["mtoto"]);
        Assert.False(closed.Succeeded);
        Assert.Equal("proposal.invalid-status", closed.Refusal!.Code);
        var selection = Selection();
        Assert.Equal(["a", "b"], selection.Words.Select(w => w.Word));
        Assert.All(selection.Words, w => Assert.Equal("Active", w.State));
        Assert.Equal(2, selection.ActiveCount);
    }

    [Fact]
    public void ADeferredProposalStillTakesEditsAndLeavesTheSelectionAlone()
    {
        SeedSelection(10, "a");
        new ProposalRepository(_fixture.Database).SetStatus(_proposal.Id, "deferred", null);
        Assert.True(Edit(add: ["kitabu"]).Succeeded);
        Assert.Equal(["a"], Selection().Words.Select(w => w.Word));
    }

    [Fact]
    public void CarryAppliesTheListsThroughTheSelectionWithTheProposalIdAsSource()
    {
        SeedSelection(10, "a", "b", "c");
        Assert.True(Edit(add: ["kitabu"], setAside: ["a"], remove: ["b"]).Succeeded);
        Assert.True(Edit(reason: null, measure: ["paka"]).Succeeded);

        Assert.Null(ProposalRegressionCommands.Carry(_fixture.Database, _proposal.Id.Value, null, null));

        var words = Selection().Words.ToDictionary(w => w.Word);
        Assert.False(words.ContainsKey("b"));
        Assert.False(words.ContainsKey("paka"));
        Assert.Equal("Dormant", words["a"].State);
        Assert.Equal("Active", words["kitabu"].State);
        Assert.Equal("proposal", words["kitabu"].AddedSource);
        Assert.Equal(_proposal.Id.Value, words["kitabu"].AddedBy);
        Assert.Empty(new ProposalRegressionWordsRepository(_fixture.Database).WorkingSet(_proposal.Id.Value));
        Assert.All(ProposalRegressionCommands.Read(_fixture.Database, _proposal.Id.Value)!.Add, w => Assert.NotNull(w.AppliedUtc));
    }

    [Fact]
    public void AnAddOverTheLimitIsRefusedWithTheSelectionsOwnCodeAndOptionsAndChangesNothing()
    {
        SeedSelection(2, "a", "b");
        Assert.True(Edit(add: ["kitabu"]).Succeeded);

        var refusal = ProposalRegressionCommands.Check(_fixture.Database, _proposal.Id.Value, null, null);

        Assert.NotNull(refusal);
        Assert.Equal(RefusalCodes.SelectionRegressionOverLimit, refusal!.Code);
        Assert.Equal("3", refusal.Facts["needed"]);
        Assert.Equal("2", refusal.Facts["limit"]);
        Assert.Equal(["a", "b"], Selection().Words.Select(w => w.Word));
        Assert.NotEmpty(new ProposalRegressionWordsRepository(_fixture.Database).WorkingSet(_proposal.Id.Value));

        Assert.NotNull(ProposalRegressionCommands.Carry(_fixture.Database, _proposal.Id.Value, null, null));
        Assert.Equal(["a", "b"], Selection().Words.Select(w => w.Word));
    }

    [Fact]
    public void RaisingTheLimitOrSettingWordsAsideLetsTheAddThrough()
    {
        SeedSelection(2, "a", "b");
        Assert.True(Edit(add: ["kitabu"]).Succeeded);

        Assert.Null(ProposalRegressionCommands.Check(_fixture.Database, _proposal.Id.Value, 3, null));
        Assert.Null(ProposalRegressionCommands.Check(_fixture.Database, _proposal.Id.Value, null, ["a"]));
        Assert.Null(ProposalRegressionCommands.Carry(_fixture.Database, _proposal.Id.Value, 3, null));

        var selection = Selection();
        var raised = RegressionSelectionCommands.Limit(new RegressionLimitRequest(Path_, null, null, "ana"), RegressionCaller.Person).Value!.History.Last();
        Assert.Equal("proposal", raised.Kind);
        Assert.Equal(_proposal.Id.Value, raised.ChangedBy);
        Assert.Equal((2, 3), (raised.OldLimit, raised.NewLimit));
        Assert.False(string.IsNullOrWhiteSpace(raised.Reason));
        Assert.Equal(3, selection.Limit);
        Assert.Equal(3, selection.ActiveCount);
        Assert.Contains(selection.Words, w => w.Word == "kitabu" && w.AddedSource == "proposal");
    }

    [Fact]
    public void ARerunAfterACrashCarriesTheListsExactlyOnce()
    {
        SeedSelection(10, "a");
        Assert.True(Edit(add: ["kitabu"]).Succeeded);

        Assert.Null(ProposalRegressionCommands.Carry(_fixture.Database, _proposal.Id.Value, null, null));
        Assert.Null(ProposalRegressionCommands.Carry(_fixture.Database, _proposal.Id.Value, null, null));

        Assert.Equal(["a", "kitabu"], Selection().Words.Select(w => w.Word));
        Assert.Equal(2, Selection().ActiveCount);
    }

    [Fact]
    public void AnEditThatFailsAfterThePreCheckNamesTheCodeAndTheWordsNotCarried()
    {
        SeedSelection(2, "a");
        Assert.True(Edit(add: ["kitabu"]).Succeeded);
        Assert.Null(ProposalRegressionCommands.Check(_fixture.Database, _proposal.Id.Value, null, null));
        new RegressionSelectionRepository(_fixture.Database).AddWords(["other"], new RegressionAudit("add", "ana", "person", "race", "2026-01-03T00:00:00Z"));

        var note = ProposalRegressionCommands.Carry(_fixture.Database, _proposal.Id.Value, null, null);

        Assert.NotNull(note);
        Assert.Contains(RefusalCodes.SelectionRegressionOverLimit, note);
        Assert.Contains("add kitabu", note);
        Assert.Equal(["kitabu"], new ProposalRegressionWordsRepository(_fixture.Database).WorkingSet(_proposal.Id.Value));
        Assert.DoesNotContain(Selection().Words, w => w.Word == "kitabu");
    }

    [Fact]
    public void ApplyStopsOverTheLimitBeforeTheProjectIsLoaded()
    {
        SeedSelection(2, "a", "b");
        Assert.True(Edit(add: ["kitabu"]).Succeeded);
        _fixture.CreateJob(_proposal.Json, "2026-09-24T14:00:00Z", "trial-b", []);
        var job = Trials.SelectJob(_fixture.Database, ProjectWorkspaceKey.Compute(_fixture.Project), _proposal.Id.Value);
        var anchor = JobCommands.ParsePublishedDryRun(new JobRepository(_fixture.Database).Get(job!.JobId)!.DryRunJson!).Anchor;
        new ProposalRepository(_fixture.Database).SetAnchor(_proposal.Id, JsonSerializer.Serialize(anchor));

        var outcome = ProposalCommands.BuildApplyProjection(_fixture.Database, _fixture.Project, _proposal.Id.Value, force: true);

        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.SelectionRegressionOverLimit, outcome.Refusal!.Code);
        Assert.Equal(["a", "b"], Selection().Words.Select(w => w.Word));
    }

    [Fact]
    public void TheWorkingSetIsMeasuredByATrialAndNeverEntersTheSelection()
    {
        SeedSelection(10, "a");
        Assert.True(Edit(add: ["kitabu"]).Succeeded);
        Assert.True(Edit(reason: null, measure: ["paka"]).Succeeded);

        var set = ProposalRegressionCommands.WorkingSet(Path_, "1.0", _proposal.Id.Value);

        Assert.Equal(["kitabu", "paka"], set);
        Assert.Equal(["a"], Selection().Words.Select(w => w.Word));
    }
}
