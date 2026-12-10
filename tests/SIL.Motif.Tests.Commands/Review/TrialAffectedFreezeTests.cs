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
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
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
        Assert.Equal("affected", TrialAffectedFreeze.ScopeOf(plain).Value);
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
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().Save(cache);
            projectPath = cache.ProjectId.Path;
        }
        var version = SIL.Motif.Host.MotifProductVersion.CurrentText;
        File.WriteAllText(Path.ChangeExtension(projectPath, ".motif.toml"), "[parser]\naffected-budget-ms = 3000\n");
        var root = Directory.CreateTempSubdirectory("motif-freeze-budget-").FullName;
        var previous = SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source;
        try
        {
            Assert.True(SIL.Motif.Commands.Baselines.BaselineCaptureCommand.Capture(new SIL.Motif.Commands.Baselines.BaselineCaptureRequest(projectPath), root).Succeeded);
            Assert.True(SIL.Motif.Commands.ProposalCommands.New(new SIL.Motif.Commands.Requests.NewDraftRequest(projectPath, version, "slow", "slow")).Succeeded);
            Assert.True(SIL.Motif.Commands.ProposalCommands.AddDeleteLexemeForm(new SIL.Motif.Commands.Requests.AddDeleteLexemeFormRequest(
                projectPath, version, "slow", SIL.Motif.Contract.Ids.CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value)).Succeeded);
            DraftRationale.Author(projectPath, "slow", "slow", "Why slow is right.");
            var finalized = SIL.Motif.Commands.ProposalCommands.Finalize(new SIL.Motif.Commands.Requests.FinalizeRequest(projectPath, version, "slow"));
            Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
            SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source = () => new HangingSource();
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
            SIL.Motif.Commands.Queries.Subjects.AffectedSubject.Source = previous;
            Directory.Delete(root, recursive: true);
        }
    }
}
