using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class RegressionSelectionLimitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "motif-regression-limit", Guid.NewGuid().ToString("N"));
    private readonly string _project;

    public RegressionSelectionLimitTests()
    {
        Directory.CreateDirectory(_root);
        _project = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(_project, "placeholder");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private void Seed(int limit, params (string Word, string[] Objects, string? Changed)[] active)
    {
        var outcome = ProjectStoreCommand.Run(_project, "1.0", (database, _) =>
        {
            var repository = new RegressionSelectionRepository(database);
            repository.Create(limit);
            foreach (var (word, objects, changed) in active)
                repository.Add(new RegressionWordRecord(word, "Active", "lane", "swh", "2026-01-02T00:00:00Z", "kept", null, null,
                    objects, changed, objects.Length > 0 || changed is not null ? "sha256:" + word : null,
                    objects.Length > 0 ? RegressionParseStates.Parsed : changed is not null ? RegressionParseStates.NoParse : RegressionParseStates.NotMeasured));
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
    }

    private void SeedPlain(int limit, params string[] active) =>
        Seed(limit, active.Select(word => (word, Array.Empty<string>(), (string?)null)).ToArray());

    private CommandOutcome<RegressionEditResponse> Add(string[] words, int? raise = null, string[]? setAside = null) =>
        RegressionSelectionCommands.Add(new AddRegressionWordsRequest(_project, words, "new reading", "ana", raise, setAside), RegressionCaller.Person);

    private CommandOutcome<RegressionEditResponse> Restore(string[] words, int? raise = null, string[]? setAside = null) =>
        RegressionSelectionCommands.Restore(new RestoreRegressionWordsRequest(_project, words, "ana", raise, setAside), RegressionCaller.Person);

    private RegressionSelectionResponse Show() =>
        SelectionCommands.ReadRegression(new ReadRegressionSelectionRequest(_project, History: true)).Value!;

    private RegressionLimitResponse Limit(int? set = null, string? reason = null) =>
        RegressionSelectionCommands.Limit(new RegressionLimitRequest(_project, set, reason, "ana"), RegressionCaller.Person).Value!;

    [Fact]
    public void AnAddThatLandsExactlyOnTheLimitIsAccepted()
    {
        SeedPlain(3, "a", "b");

        var outcome = Add(["c"]);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(3, outcome.Value!.ActiveCount);
        Assert.Equal(0, outcome.Value.Headroom);
    }

    [Fact]
    public void AnAddOverTheLimitIsRefusedWithTheCountTheLimitAndSuggestionsAndChangesNothing()
    {
        SeedPlain(3, "a", "b");

        var outcome = Add(["c", "d"]);

        Assert.False(outcome.Succeeded);
        var refusal = outcome.Refusal!;
        Assert.Equal(RefusalCodes.SelectionRegressionOverLimit, refusal.Code);
        Assert.Equal("4", refusal.Facts["needed"]);
        Assert.Equal("3", refusal.Facts["limit"]);
        Assert.Equal("1", refusal.Facts["over"]);
        Assert.Contains("4 Active words against a limit of 3", refusal.Message);
        Assert.Contains("--raise-limit", refusal.Message);
        Assert.Contains("--set-aside", refusal.Message);
        Assert.Equal(["a", "b"], refusal.Facts["suggested"].Split(' ').Order(StringComparer.Ordinal));
        Assert.DoesNotContain("covered", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("safe", refusal.Message, StringComparison.OrdinalIgnoreCase);
        var shown = Show();
        Assert.Equal(["a", "b"], shown.Words.Select(word => word.Word));
        Assert.All(shown.Words, word => Assert.Equal("Active", word.State));
        Assert.Empty(shown.History!);
    }

    [Fact]
    public void AnOverLimitAddNeverSetsAnythingAsideBecauseSuggestionsOnlyListWords()
    {
        SeedPlain(2, "a", "b");

        Add(["c"]);

        Assert.Equal(2, Show().ActiveCount);
        Assert.Equal(0, Show().DormantCount);
    }

    [Fact]
    public void AnAddOverTheLimitProceedsWhenItNamesWordsToSetAsideAndBothAreRecorded()
    {
        SeedPlain(3, "a", "b", "c");

        var outcome = Add(["d", "e"], setAside: ["a", "b"]);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(["a", "b"], outcome.Value!.SetAside);
        Assert.Equal(["d", "e"], outcome.Value.Changed);
        Assert.Equal(3, outcome.Value.ActiveCount);
        Assert.Equal(2, outcome.Value.DormantCount);
        var shown = Show();
        Assert.Equal("Dormant", shown.Words.Single(word => word.Word == "a").State);
        Assert.Equal("Active", shown.Words.Single(word => word.Word == "c").State);
        Assert.Contains("word limit", shown.Words.Single(word => word.Word == "a").SetAsideReason);
        Assert.Equal(["add", "add", "set-aside", "set-aside"], shown.History!.Select(edit => edit.Operation));
        Assert.Equal(["d", "e", "a", "b"], shown.History!.Select(edit => edit.Word));
        Assert.All(shown.History!, edit => Assert.Equal("ana", edit.EditedBy));
    }

    [Fact]
    public void NamingTooFewWordsToSetAsideIsStillRefusedAndTheNamedWordsStayActive()
    {
        SeedPlain(3, "a", "b", "c");

        var outcome = Add(["d", "e"], setAside: ["a"]);

        Assert.Equal(RefusalCodes.SelectionRegressionOverLimit, outcome.Refusal!.Code);
        Assert.Equal("1", outcome.Refusal.Facts["over"]);
        Assert.DoesNotContain("a", outcome.Refusal.Facts["suggested"].Split(' '));
        Assert.Equal(3, Show().ActiveCount);
    }

    [Fact]
    public void ANamedWordThatIsNotActiveRefusesTheWholeEdit()
    {
        SeedPlain(3, "a", "b", "c");

        var missing = Add(["d", "e"], setAside: ["a", "nope"]);

        Assert.Equal(RefusalCodes.SelectionRegressionWordNotFound, missing.Refusal!.Code);
        Assert.Equal(3, Show().ActiveCount);
    }

    [Fact]
    public void AnAddOverTheLimitProceedsWhenItRaisesTheLimitAndTheRaiseIsRecorded()
    {
        SeedPlain(2, "a", "b");

        var outcome = Add(["c", "d"], raise: 10);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(10, outcome.Value!.Limit);
        Assert.Equal(2, outcome.Value.LimitRaisedFrom);
        Assert.Equal(6, outcome.Value.Headroom);
        var limit = Limit();
        Assert.Equal(10, limit.Limit);
        var change = Assert.Single(limit.History);
        Assert.Equal((2, 10, "person", "ana"), (change.OldLimit, change.NewLimit, change.Kind, change.ChangedBy));
        Assert.Equal("new reading", change.Reason);
    }

    [Fact]
    public void ARaiseThatIsStillTooSmallIsRefusedAndTheLimitStaysPut()
    {
        SeedPlain(2, "a", "b");

        var outcome = Add(["c", "d"], raise: 3);

        Assert.Equal(RefusalCodes.SelectionRegressionOverLimit, outcome.Refusal!.Code);
        Assert.Equal("3", outcome.Refusal.Facts["limit"]);
        Assert.Equal("4", outcome.Refusal.Facts["needed"]);
        Assert.Equal(2, Limit().Limit);
        Assert.Empty(Limit().History);
    }

    [Fact]
    public void ARaiseThatDoesNotExceedTheCurrentLimitIsAnInvalidArgument()
    {
        SeedPlain(5, "a");

        var outcome = Add(["b"], raise: 5);

        Assert.Equal(RefusalCodes.SelectionInvalid, outcome.Refusal!.Code);
        Assert.Equal(1, Show().ActiveCount);
    }

    [Fact]
    public void ARestoreOverTheLimitIsRefusedAndProceedsWithARaiseOrSetAside()
    {
        SeedPlain(2, "a", "b");
        RegressionSelectionCommands.Add(new AddRegressionWordsRequest(_project, ["c"], "x", "ana", 5), RegressionCaller.Person);
        RegressionSelectionCommands.SetAside(new SetAsideRegressionWordsRequest(_project, ["c"], "rare", "ana"), RegressionCaller.Person);
        Limit(2, "tighten");

        var refused = Restore(["c"]);
        Assert.Equal(RefusalCodes.SelectionRegressionOverLimit, refused.Refusal!.Code);
        Assert.Contains("Restoring 1 word", refused.Refusal.Message);

        var raised = Restore(["c"], raise: 3);
        Assert.True(raised.Succeeded, raised.Refusal?.Message);
        Assert.Equal(3, raised.Value!.ActiveCount);

        RegressionSelectionCommands.SetAside(new SetAsideRegressionWordsRequest(_project, ["c"], "again", "ana"), RegressionCaller.Person);
        var swapped = Restore(["c"], setAside: ["a"]);
        Assert.True(swapped.Succeeded, swapped.Refusal?.Message);
        Assert.Equal(["a"], swapped.Value!.SetAside);
        Assert.Equal("Dormant", Show().Words.Single(word => word.Word == "a").State);
    }

    [Fact]
    public void LimitShowsTheDefaultForAProjectWithNoSelectionAndNoCost()
    {
        var shown = Limit();

        Assert.False(shown.Exists);
        Assert.Equal(5000, shown.Limit);
        Assert.Equal(0, shown.ActiveCount);
        Assert.Null(shown.Cost.EstimatedSeconds);
    }

    [Fact]
    public void SettingTheLimitIsRecordedAndALimitBelowTheActiveCountRefusesGrowthButNotSettingAside()
    {
        SeedPlain(10, "a", "b", "c");

        var set = Limit(2, "the machine is slow");
        Assert.Equal(10, set.PreviousLimit);
        Assert.Equal(-1, set.Headroom);
        Assert.Equal("the machine is slow", Assert.Single(set.History).Reason);

        Assert.Equal(RefusalCodes.SelectionRegressionOverLimit, Add(["d"]).Refusal!.Code);
        Assert.True(Add(["a"]).Succeeded, "adding nothing new does not grow the Selection");
        Assert.True(RegressionSelectionCommands.SetAside(
            new SetAsideRegressionWordsRequest(_project, ["a"], "rare", "ana"), RegressionCaller.Person).Succeeded);
        Assert.True(Add(["d"], setAside: ["b"]).Succeeded);
    }

    [Fact]
    public void SettingTheLimitNeedsAReasonAndAPositiveNumber()
    {
        SeedPlain(10, "a");

        Assert.Equal(RefusalCodes.SelectionInvalid, RegressionSelectionCommands.Limit(new RegressionLimitRequest(_project, 5, null, "ana")).Refusal!.Code);
        Assert.Equal(RefusalCodes.SelectionInvalid, RegressionSelectionCommands.Limit(new RegressionLimitRequest(_project, 0, "why", "ana")).Refusal!.Code);
        Assert.Equal(10, Limit().Limit);
    }

    [Fact]
    public void SettingTheLimitOnAProjectWithNoSelectionCreatesItEmpty()
    {
        var set = Limit(40, "start small");

        Assert.True(set.Exists);
        Assert.Equal(40, set.Limit);
        Assert.Equal(5000, set.PreviousLimit);
        Assert.Equal(0, Show().ActiveCount);
    }

    [Fact]
    public void SuggestionsRankRedundantWordsFirstThenTheLongestUnchangedResultThenWordOrder()
    {
        Seed(7,
            ("alpha", ["o1", "o2"], "2026-05-01T00:00:00Z"),
            ("bravo", ["o1"], "2026-03-01T00:00:00Z"),
            ("charlie", ["o2"], "2026-04-01T00:00:00Z"),
            ("delta", ["o9"], "2026-01-01T00:00:00Z"),
            ("echo", ["o3"], "2026-02-01T00:00:00Z"),
            ("foxtrot", [], null),
            ("golf", ["o1", "o2"], "2026-03-01T00:00:00Z"));

        var outcome = Add(["new1", "new2", "new3"]);

        Assert.Equal("bravo golf charlie alpha delta echo foxtrot", outcome.Refusal!.Facts["suggested"]);
    }

    [Fact]
    public void SuggestionsAreTheSameOnEveryAskOfTheSameStore()
    {
        Seed(3, ("a", ["o1"], "2026-01-01T00:00:00Z"), ("b", ["o1"], "2026-01-01T00:00:00Z"), ("c", ["o2"], "2026-01-01T00:00:00Z"));

        var first = Add(["x"]).Refusal!.Facts["suggested"];
        var second = Add(["x"]).Refusal!.Facts["suggested"];

        Assert.Equal(first, second);
        Assert.Equal("a b c", first);
    }

    [Fact]
    public void AWordNeverMeasuredOrWithNoParseIsNeverCalledRedundant()
    {
        var ranked = RegressionSetAsideSuggestions.Rank(
        [
            Word("unmeasured", [], null, RegressionParseStates.NotMeasured),
            Word("noparse", [], "2026-01-01T00:00:00Z", RegressionParseStates.NoParse),
            Word("one", ["o1"], "2026-02-01T00:00:00Z", RegressionParseStates.Parsed),
            Word("two", ["o1"], "2026-03-01T00:00:00Z", RegressionParseStates.Parsed),
        ]);

        Assert.Equal(["one", "two", "noparse", "unmeasured"], ranked.Select(suggestion => suggestion.Word));
        Assert.Equal([true, true, false, false], ranked.Select(suggestion => suggestion.Redundant));
    }

    [Fact]
    public void DerivedObjectsCountTowardsWhatAWordUses()
    {
        var derived = new SIL.Motif.Host.PanGloss.RegressionDerivedSource("msa:1", ["slot:s1"], null);
        var ranked = RegressionSetAsideSuggestions.Rank(
        [
            Word("one", ["o1"], "2026-02-01T00:00:00Z", RegressionParseStates.Parsed, derived),
            Word("two", ["o1"], "2026-03-01T00:00:00Z", RegressionParseStates.Parsed),
        ]);

        Assert.Equal(["two", "one"], ranked.Select(suggestion => suggestion.Word));
        Assert.Equal([true, false], ranked.Select(suggestion => suggestion.Redundant));
    }

    private static RegressionWordRecord Word(string word, string[] objects, string? changed, string parse,
        SIL.Motif.Host.PanGloss.RegressionDerivedSource? derived = null) =>
        new(word, "Active", "lane", "swh", "2026-01-02T00:00:00Z", "kept", null, null, objects, changed,
            parse == RegressionParseStates.NotMeasured ? null : "sha256:" + word, parse, derived is null ? [] : [derived]);
}
