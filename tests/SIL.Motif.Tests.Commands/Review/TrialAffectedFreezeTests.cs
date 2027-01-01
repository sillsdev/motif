using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Pins the canary a Trial draws from outside its Affected Set and the one knob that picks the universe.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class TrialAffectedFreezeTests(PristineProjectFixture pristine)
{
    private static readonly BaselineToken Baseline = new("p", "sha256:" + new string('a', 64), "1", "2026-12-04T00:00:00Z", "sha256:" + new string('a', 64));

    private static IReadOnlyList<UniverseWord> Universe(int count) =>
        AffectedSet.Universe(Enumerable.Range(0, count).Select(index => $"w{index:D4}"), []);

    private static AffectedSetResult Set(IReadOnlyList<UniverseWord> universe, params string[] inside) =>
        AffectedSet.Compute(universe, AffectedMarks.None, null, null, null, null);

    [Fact]
    public void TheCanaryIsDrawnFromOutsideTheSetAndIsTheSameForTheSameProposalAndBaseline()
    {
        var universe = Universe(500);
        string[] inside = [.. universe.Take(40).Select(word => word.Form)];

        var first = TrialAffectedFreeze.Canary(universe, Set(universe), inside, "intent-1", Baseline, 200);
        var again = TrialAffectedFreeze.Canary(universe, Set(universe), inside, "intent-1", Baseline, 200);
        var other = TrialAffectedFreeze.Canary(universe, Set(universe), inside, "intent-2", Baseline, 200);

        Assert.Equal(200, first.Words.Count);
        Assert.Empty(first.Words.Intersect(inside));
        Assert.Equal(first.Words, again.Words);
        Assert.Equal(first.Record.Digest, again.Record.Digest);
        Assert.NotEqual(first.Words, other.Words);
        Assert.Equal(200, first.Record.Size);
    }

    [Fact]
    public void ACanaryOfZeroDrawsNothingAndASmallUniverseGivesWhatIsOutsideTheSet()
    {
        var universe = Universe(30);
        string[] inside = [.. universe.Take(25).Select(word => word.Form)];

        Assert.Empty(TrialAffectedFreeze.Canary(universe, Set(universe), inside, "i", Baseline, 0).Words);
        var small = TrialAffectedFreeze.Canary(universe, Set(universe), inside, "i", Baseline, 200);
        Assert.Equal(5, small.Words.Count);
        Assert.Empty(small.Words.Intersect(inside));
    }

    [Fact]
    public void AProjectWithNoBaselineFreezesNoAffectedClaimBecauseTheTrialMeasuresItsDefaultSelection()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }

        var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(projectPath, "1.0", "proposal/x"), null, null, CancellationToken.None);

        Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
        Assert.Null(frozen.Value!.Affected);
        Assert.Null(frozen.Value.Words);
        Assert.Null(frozen.Value.Canary);
    }

    [Fact]
    public void TheScopeIsAffectedByDefaultAndOnlyAffectedOrAllIsAccepted()
    {
        var plain = new EnqueueTrialRequest("p.fwdata", "1.0", "proposal/x");
        Assert.Equal("auto", TrialAffectedFreeze.ScopeOf(plain).Value);
        Assert.Equal("affected", TrialAffectedFreeze.ScopeOf(plain with { Scope = "affected" }).Value);
        Assert.Equal("all", TrialAffectedFreeze.ScopeOf(plain with { Scope = "all" }).Value);

        var refused = TrialAffectedFreeze.ScopeOf(plain with { Scope = "default" });
        Assert.Equal(RefusalCodes.TrialScopeInvalid, refused.Refusal?.Code);
    }

    private static IReadOnlyList<UniverseWord> Mixed() =>
        [new("kept", [AffectedSet.Texts]), new("heldOnlyByExcluded", [AffectedSet.Texts]),
         new("excludedAndCorpus", [AffectedSet.Texts, AffectedSet.Corpus]), new("fromOperation", [AffectedSet.OperationSource])];

    [Fact]
    public void AffectedScopeDropsWordsOnlyTheDefaultSelectionsExcludedTextsHoldAndRecordsTheSelection()
    {
        var universe = Mixed();
        var set = AffectedSet.Compute(universe, AffectedMarks.None, null, null, null, "scope:all");
        var excluded = Guid.NewGuid();
        var frozen = new FrozenDefaultSelection([Guid.NewGuid()], [excluded]);

        var kept = TrialAffectedFreeze.DropExcludedOnly(frozen, ["kept"], universe, set);

        Assert.Equal(frozen, kept.Frozen);
        Assert.Equal([excluded], kept.Frozen!.ExcludedTextIds);
        Assert.Equal(["kept", "excludedAndCorpus", "fromOperation"], kept.Universe.Select(word => word.Form));
        Assert.Equal(["excludedAndCorpus", "fromOperation", "kept"], kept.Set.Rows.Select(row => row.Form).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AffectedScopeRefusesWhenTheDefaultSelectionsExclusionsCannotBeResolved()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var universe = Mixed();
        var set = AffectedSet.Compute(universe, AffectedMarks.None, null, null, null, "scope:all");

        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, project) =>
        {
            Assert.True(TrialAffectedFreeze.ExcludeDefaultSelection(database, project, universe, set).Succeeded);
            new NamedSelectionRepository(database).SetDefault("Default", [], [], new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null), null,
                excludedTextIds: [Guid.NewGuid()]);
            return CommandOutcome<string>.Refused(TrialAffectedFreeze.ExcludeDefaultSelection(database, project, universe, set).Refusal
                ?? throw new InvalidOperationException("expected a refusal"));
        });

        Assert.Equal(RefusalCodes.SelectionExcludedUnresolved, outcome.Refusal?.Code);
    }

    [Fact]
    public void AnUnreadableProposalFailsClosedToTheWholeCorpusWithTheReasonIntent()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var root = Directory.CreateTempSubdirectory("motif-freeze-intent-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);

            var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(projectPath, "1.0", "proposal/absent"), null, null, CancellationToken.None);

            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            Assert.Equal(TrialUniverse.WholeCorpus, frozen.Value!.Affected!.Universe);
            Assert.Equal(TrialAffectedFreeze.Unavailable + ":intent", frozen.Value.Affected.WholeCorpusReason);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>A screen that waits until its budget stops it.</summary>
    private sealed class HangingSource : IMarkedScreenSource
    {
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            try { Task.Delay(Timeout.Infinite, input.Budget!.Token).Wait(CancellationToken.None); }
            catch (AggregateException) { }
            return new MarkedScreenRun([], [], AffectedBudget.TotalReason, "hung", 0);
        }
    }

    [Fact]
    public void ATrialWhoseAffectedScreenNeverFinishesEndsWithinTheBudgetAsTheWholeCorpusAndNeverWaitsUnbounded()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.FirstForm);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        File.WriteAllText(Path.ChangeExtension(projectPath, ".motif.toml"), "[parser]\naffected-budget-ms = 3000\n");
        var root = Directory.CreateTempSubdirectory("motif-freeze-budget-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);
            Assert.True(SIL.Motif.Commands.ProposalCommands.New(new SIL.Motif.Commands.Requests.NewDraftRequest(projectPath, version, "slow", "slow"), TestActors.Person).Succeeded);
            Assert.True(SIL.Motif.Commands.ProposalCommands.AddDeleteLexemeForm(new SIL.Motif.Commands.Requests.AddDeleteLexemeFormRequest(
                projectPath, version, "slow", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
            DraftRationale.Author(projectPath, "slow", "slow", "Why slow is right.");
            var finalized = SIL.Motif.Tests.TestFixtures.DraftRationale.Finalize(new SIL.Motif.Commands.Requests.FinalizeRequest(projectPath, version, "slow"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            using var _hook1 = SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source.Set(() => new HangingSource());
            var clock = System.Diagnostics.Stopwatch.StartNew();

            var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(projectPath, version, finalized.Value!.ProposalId), null, null, CancellationToken.None);

            Assert.True(clock.Elapsed < TimeSpan.FromMinutes(2), "The Trial's Affected computation did not end near its budget: " + clock.Elapsed);
            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            Assert.Equal(TrialUniverse.WholeCorpus, frozen.Value!.Affected!.Universe);
            // The budget ends either the screen or the after-grammar build.
            var reason = frozen.Value.Affected.WholeCorpusReason!;
            Assert.True(reason.StartsWith("screen-unavailable:budget", StringComparison.Ordinal)
                || reason == TrialAffectedFreeze.Unavailable + ":" + RefusalCodes.QueryStateUnavailable, reason);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CountingSource(Func<MarkedScreenRun> run) : IMarkedScreenSource
    {
        public int Calls { get; private set; }

        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            Calls++;
            return run();
        }
    }

    [Fact]
    public void AnEmptyUniverseSkipsTheAffectedScreenAndPreservesDirectOperationWords()
    {
        string projectPath;
        Guid langProjectId;
        string vernWs;
        using (var cache = pristine.NewScratch())
        {
            langProjectId = cache.LangProject.Guid;
            vernWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var root = Directory.CreateTempSubdirectory("motif-freeze-empty-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);
            Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, version, "empty", "empty"), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
                projectPath, version, "empty", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            using (var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0)))
            {
                var repository = new ProposalRepository(database);
                var draft = System.Text.Json.Nodes.JsonNode.Parse(repository.GetDraft("empty").ProposalJson!)!.AsObject();
                draft["contractVersions"]!["analysis"] = "1.0";
                draft["operations"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["operationId"] = SIL.Motif.Contract.Ids.CanonicalId.Mint().Value,
                    ["kind"] = "analysis/langProject/createWordforms",
                    ["target"] = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(langProjectId).Value,
                    ["entityId"] = SIL.Motif.Contract.Ids.CanonicalId.Mint().Value,
                    ["after"] = new System.Text.Json.Nodes.JsonObject { ["ws"] = vernWs, ["text"] = "directword" },
                });
                repository.SaveDraft("empty", draft.ToJsonString());
            }
            DraftRationale.Author(projectPath, "empty", "empty", "Why empty is right.");
            var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, version, "empty"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            var source = new CountingSource(() => new MarkedScreenRun([], [], "screen-unavailable:before-refused", MarkedScreenSource.Name, 0.1));
            using var hook = SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source.Set(() => source);

            var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(projectPath, version, finalized.Value!.ProposalId), null, null, CancellationToken.None);

            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            Assert.Equal(0, source.Calls);
            Assert.Equal(TrialUniverse.Affected, frozen.Value!.Affected!.Universe);
            Assert.Null(frozen.Value.Affected.WholeCorpusReason);
            Assert.Equal(0, frozen.Value.Affected.UniverseWords);
            Assert.Equal(1, frozen.Value.Affected.Count);
            Assert.Equal("none needed", frozen.Value.Affected.Screen.Backend);
            Assert.Equal(new TrialAffectedMarks(0, 0, 0), frozen.Value.Affected.Marks);
            Assert.Null(frozen.Value.Affected.ScreenDetail);
            Assert.Equal(["directword"], frozen.Value.Words);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AProposalThatAddsOneTextWithANewWordTrialsJustThoseWords()
    {
        string projectPath, ws;
        using (var cache = pristine.NewScratch())
        {
            ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.FirstForm, "elsewhere");
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var root = Directory.CreateTempSubdirectory("motif-freeze-text-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);
            Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, version, "text", "text"), TestActors.Person).Succeeded);
            var authored = ProposalCommands.ComposeIntent(new ComposeIntentRequest(projectPath, version, "text", "compose-author-text", System.Text.Json.JsonSerializer.Serialize(new
            {
                title = "Decisions", ws, paragraphs = new[] { new { segments = new[] { new[] { "newword" } } } },
            })), TestActors.Person);
            Assert.True(authored.Succeeded, authored.Refusal?.Message);
            DraftRationale.Author(projectPath, "text", "text", "Why text is right.");
            var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, version, "text"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

            var frozen = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(projectPath, version, finalized.Value!.ProposalId), null, null, CancellationToken.None);

            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            Assert.Null(frozen.Value!.Affected!.WholeCorpusReason);
            Assert.Equal(1, frozen.Value.Affected.Count);
            // The canary adds words from outside the set, so only the rest are the set itself.
            Assert.Equal(["newword"], frozen.Value.Words!.Except(frozen.Value.CanaryWords ?? []));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(null, 0, "screen-skipped:cost")]
    [InlineData("affected", 1, "baseline-rows-missing")]
    [InlineData("all", 0, "scope:all")]
    public void TheScopeDecidesWhetherACostlyScreenRunsAndTheTrialSaysWhy(string? scope, int screens, string? reason)
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.FirstForm);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var root = Directory.CreateTempSubdirectory("motif-freeze-cost-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);
            Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, version, "cost", "cost"), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
                projectPath, version, "cost", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
            DraftRationale.Author(projectPath, "cost", "cost", "Why cost is right.");
            var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, version, "cost"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            // With no recorded parse times, no screen runs.
            var source = new CostlySource();
            using var hook = SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source.Set(() => source);

            var frozen = TrialAffectedFreeze.Freeze(
                new EnqueueTrialRequest(projectPath, version, finalized.Value!.ProposalId) { Scope = scope }, null, null, CancellationToken.None);

            Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
            var affected = frozen.Value!.Affected!;
            Assert.Equal(scope ?? "auto", affected.Scope);
            Assert.Equal(screens, source.Screens);
            Assert.Equal(reason, affected.WholeCorpusReason);
            Assert.Equal(scope is null, affected.ScreenCost is not null);
            var json = System.Text.Json.JsonSerializer.Serialize(affected, SIL.Motif.Contract.Review.ReviewJson.Output);
            if (scope is null)
            {
                Assert.Equal(TrialUniverse.WholeCorpus, affected.Universe);
                JsonAssert.HasMember(json, "wholeCorpusReason", "screen-skipped:cost");
                Assert.Contains("\"screenCost\"", json, StringComparison.Ordinal);
                // No screen ran, so the Trial parses every word of the Texts and the corpus.
                Assert.NotEqual(0, affected.UniverseWords);
                Assert.Equal(affected.UniverseWords, affected.Count);
                Assert.Equal(affected.UniverseWords, frozen.Value.Words!.Count);
            }
            else JsonAssert.LacksKey(json, "screenCost");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CostlySource : ICostedScreenSource
    {
        public int Screens { get; private set; }
        public string? ParserSha256 => null;
        public string? ParserVersion => null;
        public MarkedScreenRun Screen(MarkedScreenInput input, Action<string> notice, CancellationToken cancellationToken)
        {
            Screens++;
            return new MarkedScreenRun([], [], null, MarkedScreenSource.Name, 0.1);
        }
    }

    [Fact]
    public void ATrialWhoseAffectedScreenFailsExposesScreenDetailAndOmitsItWhenClean()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.FirstForm);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var root = Directory.CreateTempSubdirectory("motif-freeze-detail-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);
            Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, version, "detail", "detail"), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
                projectPath, version, "detail", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value), TestActors.Person).Succeeded);
            DraftRationale.Author(projectPath, "detail", "detail", "Why detail is right.");
            var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, version, "detail"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

            using (SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source.Set(() => new CountingSource(() =>
                new MarkedScreenRun([], [], "screen-unavailable:before-refused", MarkedScreenSource.Name, 0.25)
                {
                    FailureDetail = "pangloss exited 1: empty input",
                })))
            {
                var failed = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(projectPath, version, finalized.Value!.ProposalId), null, null, CancellationToken.None);
                Assert.True(failed.Succeeded, failed.Refusal?.Message);
                Assert.Equal("screen-unavailable:before-refused", failed.Value!.Affected!.WholeCorpusReason);
                Assert.Equal("pangloss exited 1: empty input", failed.Value.Affected.ScreenDetail);
                var json = System.Text.Json.JsonSerializer.Serialize(failed.Value.Affected, SIL.Motif.Contract.Review.ReviewJson.Output);
                JsonAssert.HasMember(json, "screenDetail", "pangloss exited 1: empty input");
            }

            using (SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source.Set(() => new CountingSource(() =>
                new MarkedScreenRun([new MarkedWord(SeededProject.UnanalysedWordForm, "no", [], null)], [], null, MarkedScreenSource.Name, 0.1))))
            {
                var clean = TrialAffectedFreeze.Freeze(new EnqueueTrialRequest(projectPath, version, finalized.Value!.ProposalId), null, null, CancellationToken.None);
                Assert.True(clean.Succeeded, clean.Refusal?.Message);
                Assert.Null(clean.Value!.Affected!.ScreenDetail);
                var json = System.Text.Json.JsonSerializer.Serialize(clean.Value.Affected, SIL.Motif.Contract.Review.ReviewJson.Output);
                JsonAssert.LacksKey(json, "screenDetail");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
    [Fact]
    public void AQuerySubjectThatDoesNotUseScopeRefusesIt()
    {
        var request = new SIL.Motif.Contract.Requests.SubjectQueryRequest("p.fwdata", SIL.Motif.Contract.Query.Subjects.ReadSubjects.Words.Name,
            Scope: "all");

        var outcome = SIL.Motif.Commands.Queries.Subjects.SubjectQueryCommand.Run(request, SIL.Motif.Contract.Requests.Actor.Person("tester"));

        Assert.False(outcome.Succeeded);
        Assert.Contains("--scope is read by affected only, not by words.", outcome.Refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ScopeAllLoadsBaselineOnceAndExportsNoGrammarForBothAffectedRunnerAndFreeze()
    {
        string projectPath;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.FirstForm);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var root = Directory.CreateTempSubdirectory("motif-freeze-scope-all-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
                new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);
            Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, version, "all", "all"), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
                projectPath, version, "all", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value),
                TestActors.Person).Succeeded);
            DraftRationale.Author(projectPath, "all", "all", "Why all is right.");
            var finalized = DraftRationale.Finalize(new FinalizeRequest(projectPath, version, "all"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);

            var project = new SIL.Motif.Contract.Projects.ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            using (var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0)))
            {
                var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
                    .GetCurrent(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project))!;
                var previousWatched = SIL.Motif.Host.LcmUtils.OpenProjects.WatchedForTests.Value;
                var watched = new SIL.Motif.Host.LcmUtils.OpenProjects();
                SIL.Motif.Host.LcmUtils.OpenProjects.WatchedForTests.Value = watched;
                try
                {
                    var corpus = AffectedRunner.SourcesOf(projectPath).Value!;
                    using var tally = CostTally.Start();
                    using var budget = AffectedBudget.Resolve(null, null);
                    var run = AffectedRunner.Compute(database, project, baseline, finalized.Value!.ProposalId,
                        corpus, null, budget, parseLeaseHeld: false,
                        requireBaselineRows: false, CancellationToken.None, scope: TrialUniverse.ScopeAll);
                    Assert.True(run.Succeeded, run.Refusal?.Message);
                    Assert.Equal(TrialAffectedFreeze.ScopeAll, run.Value!.Screen!.WholeCorpusReason);
                    Assert.Equal(1, tally.ProjectLoads);
                    Assert.Equal(0, tally.GrammarExports);
                }
                finally { SIL.Motif.Host.LcmUtils.OpenProjects.WatchedForTests.Value = previousWatched; }
            }

            {
                using var shared = SIL.Motif.Host.Baselines.BaselineReadScope.Begin();
                using var tally = CostTally.Start();
                var frozen = TrialAffectedFreeze.Freeze(
                    new EnqueueTrialRequest(projectPath, version, finalized.Value!.ProposalId) { Scope = TrialUniverse.ScopeAll },
                    null, null, CancellationToken.None);
                Assert.True(frozen.Succeeded, frozen.Refusal?.Message);
                Assert.Equal(TrialAffectedFreeze.ScopeAll, frozen.Value!.Affected!.WholeCorpusReason);
                Assert.Equal(1, tally.ProjectLoads);
                Assert.Equal(0, tally.GrammarExports);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ParseNeutralAndCostSkippedAndListedStemRefusedSkipBuildingAfterGrammar()
    {
        string projectPath;
        Guid senseId;
        string analWs;
        using (var cache = pristine.NewScratch())
        {
            SeededProject.SeedText(cache, pristine.Seed);
            SIL.Motif.Tests.Scripture.SeededSourceList.RegisterWords(cache, cache.ProjectId.Path, SeededProject.FirstForm);
            senseId = pristine.Seed.FirstSenseId;
            analWs = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        var root = Directory.CreateTempSubdirectory("motif-runner-skip-").FullName;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(
                new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);

            // 1. All-inert (gloss-only) Proposal skips after-grammar build.
            Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, version, "gloss", "gloss"), TestActors.Person).Succeeded);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
            using (var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0)))
            {
                var repo = new ProposalRepository(database);
                var draft = System.Text.Json.Nodes.JsonNode.Parse(repo.GetDraft("gloss").ProposalJson!)!.AsObject();
                draft["contractVersions"]!["lexical"] = "1.0";
                draft["operations"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject
                {
                    ["operationId"] = SIL.Motif.Contract.Ids.CanonicalId.Mint().Value,
                    ["kind"] = SIL.Motif.Runner.Operations.LexicalSenseOperationKinds.SetGloss,
                    ["target"] = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(senseId).Value,
                    ["after"] = new System.Text.Json.Nodes.JsonObject { ["ws"] = analWs, ["text"] = "updated" },
                });
                repo.SaveDraft("gloss", draft.ToJsonString());
            }
            DraftRationale.Author(projectPath, "gloss", "gloss", "Update gloss.");
            var glossFinal = DraftRationale.Finalize(new FinalizeRequest(projectPath, version, "gloss"));
            Assert.True(glossFinal.Succeeded, glossFinal.Refusal?.Message);

            // 2. Grammar-affecting Proposal for cost skip & listed-stem-guesses-refused.
            Assert.True(ProposalCommands.New(new NewDraftRequest(projectPath, version, "del", "del"), TestActors.Person).Succeeded);
            Assert.True(ProposalCommands.AddDeleteLexemeForm(new AddDeleteLexemeFormRequest(
                projectPath, version, "del", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value),
                TestActors.Person).Succeeded);
            DraftRationale.Author(projectPath, "del", "del", "Delete form.");
            var delFinal = DraftRationale.Finalize(new FinalizeRequest(projectPath, version, "del"));
            Assert.True(delFinal.Succeeded, delFinal.Refusal?.Message);

            using (var database = MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project, MotifSchema.CurrentSchema, new Version(1, 0)))
            {
                var baseline = new SIL.Motif.Worker.Baselines.BaselineRepository(database)
                    .GetCurrent(SIL.Motif.Worker.Projects.ProjectWorkspaceKey.Compute(project))!;
                var corpus = AffectedRunner.SourcesOf(projectPath).Value!;

                using (var tally = CostTally.Start())
                using (var budget = AffectedBudget.Resolve(null, null))
                {
                    var inertRun = AffectedRunner.Compute(database, project, baseline, glossFinal.Value!.ProposalId,
                        corpus, null, budget, false, false, CancellationToken.None);
                    Assert.True(inertRun.Succeeded, inertRun.Refusal?.Message);
                    Assert.Equal("skipped (parse-neutral)", inertRun.Value!.BuiltFrom);
                    Assert.Empty(inertRun.Value.Set.Rows);
                    Assert.Equal(1, tally.ProjectLoads);
                    Assert.Equal(0, tally.GrammarExports);
                }

                // Cost skip (--scope auto, no stored parse times) skips after-grammar.
                using (SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source.Set(() => new CostlySource()))
                using (var tally = CostTally.Start())
                using (var budget = AffectedBudget.Resolve(null, null))
                {
                    var costRun = AffectedRunner.Compute(database, project, baseline, delFinal.Value!.ProposalId,
                        corpus, null, budget, false, false, CancellationToken.None, scope: TrialUniverse.ScopeAuto);
                    Assert.True(costRun.Succeeded, costRun.Refusal?.Message);
                    Assert.Equal("skipped (cost)", costRun.Value!.BuiltFrom);
                    Assert.Equal(AffectedFallbacks.ScreenSkippedCost, costRun.Value.Screen!.WholeCorpusReason);
                    Assert.Equal(1, tally.ProjectLoads);
                    Assert.Equal(0, tally.GrammarExports);
                }

                // ListedStemGuessesRefused skips after-grammar.
                File.WriteAllText(Path.ChangeExtension(projectPath, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");
                using (var tally = CostTally.Start())
                using (var budget = AffectedBudget.Resolve(null, null))
                {
                    var refusedRun = AffectedRunner.Compute(database, project, baseline, delFinal.Value!.ProposalId,
                        corpus, null, budget, false, false, CancellationToken.None, scope: TrialUniverse.ScopeAffected);
                    Assert.True(refusedRun.Succeeded, refusedRun.Refusal?.Message);
                    Assert.Equal("skipped (listed-stem-guesses-refused)", refusedRun.Value!.BuiltFrom);
                    Assert.Equal(AffectedFallbacks.ListedStemGuessesRefused, refusedRun.Value.Screen!.WholeCorpusReason);
                    Assert.Equal(1, tally.ProjectLoads);
                    Assert.Equal(0, tally.GrammarExports);
                }
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
