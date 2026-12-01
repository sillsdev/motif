using SIL.Motif.App;
using System.Linq;
using System.Text.Json;
using SIL.Motif.App.Services;
using SIL.Motif.App.ViewModels;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.App;

/// <summary>
/// Pins <see cref="StatisticsViewModel"/> against opaque FakePanGloss rows: the six group choices, that
/// sort and filter never call <see cref="FakeCommandClient.StatsAsync"/> a second time, numeric versus
/// string sort, unknown JSON properties retained in a row's details map, and that a refusal leaves the
/// last successful result visible but marked stale rather than blanking it.
/// </summary>
public sealed class StatisticsViewModelTests
{
    private const string ProjectPath = @"C:\projects\one.fwdata";

    private static JsonElement Row(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static StatsCommandResponse RowsResponse(params string[] rows) =>
        new("assessment/one", "grammar.json", "cache.sqlite", null, rows.Select(Row).ToList());

    private static (FakeCommandClient Fake, StatisticsViewModel Statistics) NewViewModel()
    {
        var fake = new FakeCommandClient();
        var statistics = new StatisticsViewModel(fake) { ProjectPath = ProjectPath };
        return (fake, statistics);
    }

    [Fact]
    public void TheStatisticsGroupsAreTheSixTheStatsCommandOffers()
    {
        var statistics = new StatisticsViewModel(new FakeCommandClient());

        Assert.Equal(
            ["word", "object", "allomorph", "morpheme", "group", "never-fires"],
            statistics.Groups);
    }

    [UiThreadFact]
    public async Task LoadingForwardsTheSelectedGroupAndPopulatesRows()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"abc","attempts":3,"passes":1,"elapsed_ns":12500000,"work":1234}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        var request = Assert.Single(fake.StatsRequests);
        Assert.Equal(ProjectPath, request.ProjectPath);
        Assert.Null(request.AssessmentId);
        Assert.Equal(StatsOutputKind.JsonRows, request.Output);
        Assert.Equal(["--group", "word"], request.ForwardedArguments);

        var row = Assert.Single(statistics.Rows);
        Assert.Equal("word", row.Kind);
        Assert.Null(row.Object);
        Assert.Equal("abc", row.Word);
        Assert.Equal(3, row.Attempts);
        Assert.Equal(1, row.Passes);
        Assert.Equal(1234, row.ParserWork);
        Assert.Equal("1,234", row.WorkText);
        Assert.False(statistics.IsStale);
        Assert.Null(statistics.Refusal);
        var entry = Assert.Single(fake.UsageEntries);
        Assert.Equal("stats", entry.Command);
        Assert.Equal(new[] { "fwDataPath:text", "group:text" }, entry.ArgumentShape);
    }

    [UiThreadFact]
    public async Task AnUnknownJsonPropertyIsRetainedInTheRowsDetailsMapRatherThanDropped()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"abc","attempts":3,"confidence":0.87,"note":"new-field"}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        var row = Assert.Single(statistics.Rows);
        Assert.Equal(2, row.Details.Count);
        Assert.Equal(0.87, row.Details["confidence"].GetDouble());
        Assert.Equal("new-field", row.Details["note"].GetString());
        Assert.DoesNotContain("kind", row.Details.Keys);
    }

    [UiThreadFact]
    public async Task FilteringAndSortingNeverIssueASecondStatsRequest()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"alpha","attempts":9}""",
            """{"kind":"word","form":"beta","attempts":10}"""));

        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.Single(fake.StatsRequests);

        statistics.FilterText = "alpha";
        statistics.SortBy("attempts");
        statistics.SortBy("attempts");

        Assert.Single(fake.StatsRequests);
        Assert.Single(fake.UsageEntries);
    }

    [UiThreadFact]
    public async Task WordRowsUseTheTimingSelectionAndKeepOneSelectedWordScale()
    {
        var (fake, statistics) = NewViewModel();
        statistics.WordScope = ["beta", "gamma"];
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"alpha","attempts":2,"elapsed_ns":10000000,"work":100}""",
            """{"kind":"word","form":"beta","attempts":4,"elapsed_ns":20000000,"work":200}""",
            """{"kind":"word","form":"gamma","attempts":8,"elapsed_ns":40000000,"work":400}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal(["beta", "gamma"], statistics.Rows.Select(row => row.Word));
        Assert.Equal(2, statistics.RowCount);
        Assert.Equal(0.7, statistics.Rows.Single(row => row.Word == "gamma").WorkHeat, precision: 6);
        Assert.Equal("By word · the same 2 words selected in Timing.", statistics.ScopeNote);
    }

    [Fact]
    public void WordStatisticsExplainAnEmptyTimingSelection()
    {
        var (_, statistics) = NewViewModel();
        statistics.WordScope = [];

        Assert.Equal("By word · no words selected in Timing.", statistics.ScopeNote);
    }

    [UiThreadFact]
    public async Task NonWordStatisticsNameTheirCompleteParseScope()
    {
        var (fake, statistics) = NewViewModel();
        statistics.SelectedGroup = "object";
        statistics.WordScope = ["beta"];
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"morph_rule","label":"first","attempts":2,"time_ns":10000000}""",
            """{"kind":"morph_rule","label":"second","attempts":4,"time_ns":20000000}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal(["first", "second"], statistics.Rows.Select(row => row.Object));
        Assert.Equal("By grammar object · all rows from the complete parse; selected words do not filter them.",
            statistics.ScopeNote);
    }

    [UiThreadFact]
    public async Task FilteringKeepsOnlyRowsWhoseRawTextContainsTheFilterText()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"alpha"}""",
            """{"kind":"word","form":"beta"}"""));

        await statistics.LoadCommand.ExecuteAsync(null);
        statistics.FilterText = "alpha";

        var row = Assert.Single(statistics.Rows);
        Assert.Equal("alpha", row.Word);
    }

    [UiThreadFact]
    public async Task SortingANumericColumnOrdersByValueRatherThanText()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"a","attempts":10}""",
            """{"kind":"word","form":"b","attempts":9}"""));

        await statistics.LoadCommand.ExecuteAsync(null);
        statistics.SortBy("attempts");

        Assert.Equal([9, 10], statistics.Rows.Select(row => row.Attempts));

        statistics.SortBy("attempts");
        Assert.Equal([10, 9], statistics.Rows.Select(row => row.Attempts));
    }

    [UiThreadFact]
    public async Task SortingATextColumnOrdersLexicographicallyRatherThanNumerically()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"10"}""",
            """{"kind":"word","form":"9"}"""));

        await statistics.LoadCommand.ExecuteAsync(null);
        statistics.SortBy("word");

        // Lexicographic order: "10" sorts before "9" because '1' precedes '9'; a numeric sort would reverse this.
        Assert.Equal(["10", "9"], statistics.Rows.Select(row => row.Word));
    }

    [UiThreadFact]
    public async Task ARefusalLeavesTheLastSuccessfulResultVisibleButMarkedStale()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse("""{"kind":"word","form":"abc"}"""));
        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.False(statistics.IsStale);

        var refusal = new Refusal("stats.no-assessment", FailureReason.NotFound, "No Assessment recorded yet.");
        fake.StatsRefusesWith(refusal);
        await statistics.LoadCommand.ExecuteAsync(null);

        var row = Assert.Single(statistics.Rows);
        Assert.Equal("abc", row.Word);
        Assert.True(statistics.IsStale);
        Assert.Same(refusal, statistics.Refusal);
    }

    [UiThreadFact]
    public async Task ANewSuccessfulRunClearsStaleResultsAndReplacesTheRows()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse("""{"kind":"word","form":"abc"}"""));
        await statistics.LoadCommand.ExecuteAsync(null);

        fake.StatsRefusesWith(new Refusal("stats.no-assessment", FailureReason.NotFound, "Gone for now."));
        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.True(statistics.IsStale);

        fake.StatsCompletesWith(RowsResponse("""{"kind":"word","form":"fresh"}"""));
        await statistics.LoadCommand.ExecuteAsync(null);

        var row = Assert.Single(statistics.Rows);
        Assert.Equal("fresh", row.Word);
        Assert.False(statistics.IsStale);
        Assert.Null(statistics.Refusal);
    }

    [Fact]
    public void LoadIsDisabledUntilAProjectIsChosen()
    {
        var statistics = new StatisticsViewModel(new FakeCommandClient());

        Assert.False(statistics.LoadCommand.CanExecute(null));

        statistics.ProjectPath = ProjectPath;

        Assert.True(statistics.LoadCommand.CanExecute(null));
    }
    [UiThreadFact]
    public async Task CapturedStatisticsRetainMetadataAndProjectRealWordAndObjectColumns()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"engine":"hc","filters":{"by_kind":false,"direction":null,"exclude_censored":false,"kind":null,"object":null,"sort":null,"stratum":null,"top":null,"word":null},"grammar_hash":"acc80fced0c2a72bb26b2a14c02280c96f2eeb0b9a19d2fb13d9a155ca172d37","meta":true,"orientation":"word","totals":{"attempts":0,"rows":3,"time_ns":322800},"unmeasured":{}}""",
            """{"attempts":0,"capped":false,"elapsed_ns":122200,"form":"motifa","passes":1,"timed_out":false,"work":4321}"""));
        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.Equal("word", Assert.Single(statistics.Metadata).GetProperty("orientation").GetString());
        var word = Assert.Single(statistics.Rows);
        Assert.Equal("motifa", word.Word);
        Assert.Equal(4321, word.ParserWork);
        Assert.Equal(1, word.Passes);
        Assert.Equal("Search completed", word.CompletionStatus);

        fake.StatsCompletesWith(RowsResponse(
            """{"engine":"hc","filters":{"by_kind":false,"direction":null,"exclude_censored":false,"kind":null,"object":null,"sort":null,"stratum":null,"top":null,"word":null},"grammar_hash":"acc80fced0c2a72bb26b2a14c02280c96f2eeb0b9a19d2fb13d9a155ca172d37","meta":true,"orientation":"object","totals":{"attempts_by_kind":{"lex_entry":2,"root_index":9},"attributed_pct":4.368029739776952,"rows":5,"rows_shown":5,"run_elapsed_ns":322800,"time_ns":14100,"uses":2},"unmeasured":{}}""",
            """{"amp":null,"attempts":1,"identity_quality":"authored","kind":"lex_entry","label":"lex_entry: first seeded gloss","no_root":null,"not_applied":null,"outputs":null,"surface_mismatch":0,"time_ns":7600,"uses":1,"work":99}"""));
        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.Equal("object", Assert.Single(statistics.Metadata).GetProperty("orientation").GetString());
        var item = Assert.Single(statistics.Rows);
        Assert.Equal("lex_entry: first seeded gloss", item.Object);
        Assert.Equal("lex_entry", item.Kind);
        // An object row's work is the grammar object's own count in a different unit, not parser steps.
        Assert.Null(item.ParserWork);
        Assert.Equal(99, item.Details["work"].GetInt32());
        Assert.Null(item.Passes);
        Assert.Null(item.CompletionStatus);
        Assert.Equal("authored", item.Details["identity_quality"].GetString());
        Assert.Equal(1, item.Details["uses"].GetInt32());
    }

    [UiThreadTheory]
    [InlineData(true, false, "step or memory limit")]
    [InlineData(false, true, "time safety net")]
    [InlineData(true, true, "step or memory limit and time safety net")]
    public async Task PartialFindingsRemainIncompleteAndLaterWordsCanComplete(bool capped, bool timedOut, string reason)
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            JsonSerializer.Serialize(new { form = "partial", passes = 1, capped, timed_out = timedOut }),
            """{"form":"later","passes":0,"capped":false,"timed_out":false}"""));
        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.True(statistics.Rows[0].IsIncomplete);
        Assert.Equal($"INCOMPLETE — parsing did not finish ({reason})", statistics.Rows[0].CompletionStatus);
        Assert.False(statistics.Rows[1].IsIncomplete);
        Assert.Equal("Search completed", statistics.Rows[1].CompletionStatus);
        Assert.Equal(reason switch
        {
            "step or memory limit" => "The parser reached a step or memory limit before finishing.",
            "time safety net" => "Stopped at the time safety net · Increase Seconds per word.",
            _ => "The parser reached a step or memory limit, and the time safety net also stopped a search.",
        }, statistics.IncompleteDetail);
    }

    [UiThreadFact]
    public async Task StatisticsCompletionUsesItsOwnRowsWhenAssessmentCompletionDisagrees()
    {
        var (fake, statistics) = NewViewModel();
        var words = new AssessWordsViewModel();
        words.Load(
        [
            new AssessmentWordResult("slow", "timed-out", true, "INCOMPLETE — parsing did not finish (time safety net)", 1000, null),
            new AssessmentWordResult("quick", "analysed", false, "Search completed", 3, null),
        ]);
        Func<string, AssessWordRowViewModel?> assessmentLookup = words.Find;
        typeof(StatisticsViewModel).GetProperty("AssessedWord")?.SetValue(statistics, assessmentLookup);
        // The statistics pass parsed again and finished "slow", then ran out of time on "quick".
        fake.StatsCompletesWith(RowsResponse(
            """{"form":"slow","attempts":9,"passes":0,"elapsed_ns":1000000000,"capped":false,"timed_out":false}""",
            """{"form":"quick","attempts":5,"passes":0,"elapsed_ns":900000000,"capped":false,"timed_out":true}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.False(statistics.Rows.Single(row => row.Word == "slow").IsIncomplete);
        Assert.True(statistics.Rows.Single(row => row.Word == "quick").IsIncomplete);
        Assert.Equal(1, statistics.IncompleteCount);
        Assert.False(statistics.AnyPasses);
        Assert.Equal("Stopped 1", statistics.IncompleteHeadline);
    }

    [UiThreadFact]
    public async Task StoppedStatisticsDoNotAddAnotherSlowestWordSummary()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"form":"stopped","attempts":5,"elapsed_ns":700000000,"capped":true,"timed_out":false}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal("Stopped 1", statistics.IncompleteHeadline);
        Assert.Equal("The parser reached a step or memory limit before finishing.", statistics.IncompleteDetail);
        Assert.Equal("Step or memory limit", statistics.Rows[0].CompletionShort);
        Assert.DoesNotContain("Raise", statistics.IncompleteDetail, StringComparison.Ordinal);
    }

    [UiThreadFact]
    public async Task ANoParseWithNoLimitIsNotCountedAsStopped()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"form":"no-parse","attempts":148,"elapsed_ns":48000000,"capped":false,"timed_out":false}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal(0, statistics.IncompleteCount);
        Assert.Equal("Completed", statistics.Rows.Single().CompletionShort);
        Assert.Equal("Search completed", statistics.Rows.Single().CompletionStatus);
    }

    [UiThreadFact]
    public async Task MultipleReadingsDoNotSuggestWhyTheParserBuiltThem()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse("""{"form":"alpha","passes":4}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal("Sort by Analyses to see these words.", statistics.AnalysesDetail);
    }

    [Theory]
    [InlineData("{\"form\":\"unknown\",\"passes\":1}")]
    [InlineData("{\"form\":\"unknown\",\"capped\":false}")]
    [InlineData("{\"form\":\"unknown\",\"timed_out\":false}")]
    public void MissingCompletionFlagsNeverClaimSearchCompleted(string json)
    {
        Assert.Equal("Completion unavailable", new StatsRowViewModel(Row(json)).CompletionStatus);
    }

    [UiThreadFact]
    public async Task TheSelectedAssessmentIsForwardedAndThereIsNoProposalSelector()
    {
        var (fake, statistics) = NewViewModel();
        statistics.AssessmentId = "assessment/displayed";
        fake.StatsCompletesWith(RowsResponse());
        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.Equal("assessment/displayed", Assert.Single(fake.StatsRequests).AssessmentId);
        statistics.AssessmentId = "assessment/selected";
        await statistics.LoadCommand.ExecuteAsync(null);
        Assert.Equal("assessment/selected", fake.StatsRequests[1].AssessmentId);
        statistics.Reset();
        Assert.Null(statistics.AssessmentId);
        Assert.Empty(statistics.Metadata);
    }

    [UiThreadFact]
    public async Task WordRowsCountSearchStepsAndWholeWordTime()
    {
        using var culture = new CultureScope(System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"form":"slow","attempts":148,"passes":1,"elapsed_ns":48000000,"capped":false,"timed_out":false}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MotifAppStrings.StatsHeaderAnalysisAttempts, statistics.CountHeader);
        Assert.Equal(MotifAppStrings.StatsHeaderParserWork, statistics.WorkHeader);
        Assert.DoesNotContain("statistics pass", statistics.ShadingNote, StringComparison.Ordinal);
    }

    [UiThreadFact]
    public async Task AWordWithNoWorkCountSaysParserWorkNotRecordedAndNeverShowsMilliseconds()
    {
        using var culture = new CultureScope(System.Globalization.CultureInfo.GetCultureInfo("en-US"));
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"counted","attempts":3,"elapsed_ns":12500000,"work":1234}""",
            """{"kind":"word","form":"uncounted","attempts":3,"elapsed_ns":12500000}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal("1,234", statistics.Rows.Single(row => row.Word == "counted").WorkText);
        var uncounted = statistics.Rows.Single(row => row.Word == "uncounted");
        Assert.Null(uncounted.ParserWork);
        Assert.Equal(MotifAppStrings.ParserWorkNotRecorded, uncounted.WorkText);
        Assert.Equal(0, uncounted.WorkHeat);
        Assert.DoesNotContain("ms", MotifAppStrings.StatsHeaderParserWork, StringComparison.Ordinal);
        Assert.DoesNotContain("ms)", statistics.WorkHeader, StringComparison.Ordinal);
    }

    [UiThreadFact]
    public async Task SortingByParserWorkOrdersWordsByTheirWork()
    {
        var (fake, statistics) = NewViewModel();
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"word","form":"big","attempts":1,"work":900}""",
            """{"kind":"word","form":"small","attempts":9,"work":5}""",
            """{"kind":"word","form":"middle","attempts":5,"work":70}"""));

        await statistics.LoadCommand.ExecuteAsync(null);
        statistics.SortBy("parserWork");

        Assert.Equal(["small", "middle", "big"], statistics.Rows.Select(row => row.Word));
    }

    [UiThreadFact]
    public async Task ObjectAttemptsAreShadedOnlyAgainstTheirOwnKind()
    {
        var (fake, statistics) = NewViewModel();
        statistics.SelectedGroup = "object";
        fake.StatsCompletesWith(RowsResponse(
            """{"kind":"lex_entry","label":"entry","attempts":2,"time_ns":7600}""",
            """{"kind":"root_index","label":"roots","attempts":900,"time_ns":1000}""",
            """{"kind":"root_index","label":"more roots","attempts":450,"time_ns":1000}"""));

        await statistics.LoadCommand.ExecuteAsync(null);

        Assert.Equal(MotifAppStrings.StatsHeaderAttempts, statistics.CountHeader);
        Assert.False(statistics.ShowsParserWork);
        var entry = statistics.Rows.Single(row => row.Object == "entry");
        var roots = statistics.Rows.Single(row => row.Object == "roots");
        var moreRoots = statistics.Rows.Single(row => row.Object == "more roots");
        // An entry match and a root lookup are different events, so each is the largest of its own kind.
        Assert.Equal(roots.AttemptsHeat, entry.AttemptsHeat);
        Assert.True(moreRoots.AttemptsHeat < roots.AttemptsHeat);
        Assert.Contains("own kind", statistics.ShadingNote, StringComparison.Ordinal);
    }

    private const string OtherPath = @"C:\projects\two.fwdata";

    private static (StatisticsViewModel Statistics, ProjectViewMemory Memory, CountingPreferencesStore Store) Remembering(
        CountingPreferencesStore? store = null, string? open = ProjectPath)
    {
        store ??= new CountingPreferencesStore(new MemoryUserPreferencesStore());
        var memory = new ProjectViewMemory(store);
        memory.OpenProject(open);
        var statistics = new StatisticsViewModel(new FakeCommandClient()) { ProjectPath = open, Memory = memory };
        statistics.RestoreView();
        return (statistics, memory, store);
    }

    [Fact]
    public void SortAndFilterAreRememberedPerProject()
    {
        var (statistics, memory, _) = Remembering();
        statistics.SortBy("attempts");
        statistics.SortBy("attempts");
        statistics.FilterText = "rare";

        memory.OpenProject(null);
        statistics.Reset();
        memory.OpenProject(OtherPath);
        statistics.RestoreView();
        Assert.Null(statistics.SortColumn);
        Assert.False(statistics.SortDescending);
        Assert.Equal(string.Empty, statistics.FilterText);

        memory.OpenProject(null);
        statistics.Reset();
        memory.OpenProject(ProjectPath);
        statistics.RestoreView();
        Assert.Equal("attempts", statistics.SortColumn);
        Assert.True(statistics.SortDescending);
        Assert.Equal("rare", statistics.FilterText);
    }

    [Fact]
    public void AFreshViewModelOnTheSameStoreRestoresSortAndFilter()
    {
        var (first, _, store) = Remembering();
        first.SortBy("word");
        first.FilterText = "abc";

        var (second, _, _) = Remembering(store);

        Assert.Equal("word", second.SortColumn);
        Assert.False(second.SortDescending);
        Assert.Equal("abc", second.FilterText);
    }

    [Fact]
    public void AnUnknownSavedSortColumnFallsBackToFetchedOrder()
    {
        var store = new CountingPreferencesStore(new MemoryUserPreferencesStore());
        store.SetViewState(ProjectPreferenceKey.For(null, ProjectPath), "Statistics", new ViewState("columnFromTheFuture", true, "x"));

        var (statistics, _, _) = Remembering(store);

        Assert.Null(statistics.SortColumn);
        Assert.False(statistics.SortDescending);
        Assert.Equal("x", statistics.FilterText);

        store.SetViewState(ProjectPreferenceKey.For(null, ProjectPath), "Statistics", new ViewState("passes", true, "x"));
        var (known, _, _) = Remembering(store);
        Assert.Equal("passes", known.SortColumn);
        Assert.True(known.SortDescending);
    }

    [Fact]
    public void RestoringAndResettingNeverWriteButEachUserChangeDoes()
    {
        var (statistics, _, store) = Remembering();
        Assert.Equal(0, store.Updates);

        statistics.FilterText = "rare";
        Assert.Equal(1, store.Updates);
        statistics.SortBy("kind");
        Assert.Equal(2, store.Updates);

        statistics.RestoreView();
        statistics.Reset();
        Assert.Equal(2, store.Updates);
        Assert.Equal("rare", statistics.FilterText);
    }

    [Fact]
    public void ClearingTheFilterIsRememberedAsCleared()
    {
        var (statistics, _, store) = Remembering();
        statistics.SortBy("kind");
        statistics.FilterText = "rare";
        statistics.FilterText = string.Empty;

        var (second, _, _) = Remembering(store);

        Assert.Equal(string.Empty, second.FilterText);
        Assert.Equal("kind", second.SortColumn);
    }

    [Fact]
    public void AViewModelLeftOverFromAnotherProjectNeverSavesIntoTheOpenOne()
    {
        var (statistics, memory, store) = Remembering();
        memory.OpenProject(OtherPath);

        statistics.FilterText = "stale";

        Assert.Equal(0, store.Updates);
        Assert.Null(store.GetViewState(ProjectPreferenceKey.For(null, OtherPath), "Statistics"));
        Assert.Null(store.GetViewState(ProjectPreferenceKey.For(null, ProjectPath), "Statistics"));

        memory.OpenProject(ProjectPath);
        statistics.FilterText = "current";
        Assert.Equal(1, store.Updates);
        Assert.Equal("current", store.GetViewState(ProjectPreferenceKey.For(null, ProjectPath), "Statistics")!.Filter);
    }

    [Fact]
    public void WithNoProjectOpenNothingIsRestoredOrSaved()
    {
        var (statistics, _, store) = Remembering(open: null);

        statistics.FilterText = "x";

        Assert.Equal(0, store.Updates);
        var (open, _, openStore) = Remembering();
        open.FilterText = "x";
        Assert.Equal(1, openStore.Updates);
    }

    [Fact]
    public void AProjectWithAnIdKeepsItsViewWhenItMovesAndOneWithoutKeepsThePathFallback()
    {
        const string id = "6f1c2d3e-0000-4000-8000-00000000abcd";
        var (statistics, memory, store) = Remembering(open: null);
        memory.OpenProject(ProjectPath, id);
        statistics.RestoreView();
        statistics.SortBy("passes");
        statistics.FilterText = "moved";

        memory.OpenProject(@"D:\elsewhere\renamed.fwdata", id);
        var (moved, _, _) = (new StatisticsViewModel(new FakeCommandClient()) { Memory = memory }, memory, store);
        moved.RestoreView();
        Assert.Equal("passes", moved.SortColumn);
        Assert.Equal("moved", moved.FilterText);

        memory.OpenProject(ProjectPath);
        moved.RestoreView();
        Assert.Null(moved.SortColumn);
        Assert.Equal(string.Empty, moved.FilterText);

        moved.FilterText = "by path";
        memory.OpenProject(@"D:\elsewhere\renamed.fwdata");
        moved.RestoreView();
        Assert.Equal(string.Empty, moved.FilterText);
        memory.OpenProject(ProjectPath);
        moved.RestoreView();
        Assert.Equal("by path", moved.FilterText);
    }
}
