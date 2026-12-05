using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Tests.TestFixtures;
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
}
