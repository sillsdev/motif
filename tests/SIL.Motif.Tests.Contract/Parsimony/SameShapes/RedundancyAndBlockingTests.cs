using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Parsimony.SameShapes;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Contract.Parsimony.SameShapes;

public sealed class RedundancyAndBlockingTests
{
    [Fact]
    public void PolarityFlipsWhenAMajorityOfCandidateHostsCarryTheTag()
    {
        var flips = RedundancyMeasures.PolarityFlips([
            new TagPolarityFacts("d>r", "r1", 400, 395), new TagPolarityFacts("rare", "r1", 400, 20),
            new TagPolarityFacts("empty", "r1", 0, 0)]);
        Assert.Equal("d>r", Assert.Single(flips).TagId);
    }

    [Fact]
    public void ATagIsImpliedOnlyWhenEveryCarrierMatchesTheContext()
    {
        var implied = RedundancyMeasures.ImpliedByContext([
            new TagContextFacts("cluster", "r1", 1205, 1205), new TagContextFacts("other", "r1", 10, 9),
            new TagContextFacts("none", "r1", 0, 0)]);
        Assert.Equal("cluster", Assert.Single(implied).TagId);
    }

    [Fact]
    public void NearDuplicatesFoldCaseAndOnlyTheProjectsRules()
    {
        LexemeForm[] forms = [new("1", "kumpaniya"), new("2", "kumpanya"), new("3", "Nun"), new("4", "nun"), new("5", "same"),
            new("6", "same")];
        Assert.Single(RedundancyMeasures.NearDuplicateLexemes(forms));
        Assert.Equal(2, RedundancyMeasures.NearDuplicateLexemes(forms, [new FoldRule("iy", "y")]).Count);
    }

    [Fact]
    public void TrendSumsObjectsByClass()
    {
        var rows = SweepTrend.Rows(new DateOnly(2026, 11, 13), [
            new ParsimonyMeasureRun("a", ParsimonyMeasureStatus.Computed, 100, 3, "allomorphs", null, null, null),
            new ParsimonyMeasureRun("b", ParsimonyMeasureStatus.Computed, 100, 2, "allomorphs", null, null, null),
            new ParsimonyMeasureRun("c", ParsimonyMeasureStatus.NotAvailable, null, null, "entries", null, null, null)]);
        Assert.Equal(["2026-11-13\tallomorphs\t100\t5"], rows);
    }

    [Fact]
    public void CebScaleChecksDoLinearWork()
    {
        var entries = Enumerable.Range(0, 8000).Select(i => new LexemeForm($"e{i}", i % 50 == 0 ? $"Kumpaniya{i / 2}" : $"w{i}iy")).ToList();
        var variants = Enumerable.Range(0, 62000).Select(i => new AddedObjectShape($"v{i}", "t", ["e"], [],
            StringCorrespondence.Of("kata" + i + "a", "kata" + i + "-"))).ToList();
        var tags = Enumerable.Range(0, 1200).Select(i => new TagPolarityFacts($"t{i}", "r", 500, i % 500)).ToList();
        var reads = new ReadCounter();
        var allocated = WorkBudget.Measure(() =>
        {
            RedundancyMeasures.NearDuplicateLexemes(new CountedList<LexemeForm>(entries, reads));
            SameShapeGroups.Find(new CountedList<AddedObjectShape>(variants, reads));
            RedundancyMeasures.PolarityFlips(new CountedList<TagPolarityFacts>(tags, reads));
        });
        WorkBudget.AssertReads(reads, entries.Count + variants.Count + tags.Count, 1, "the CEB-scale checks");
        WorkBudget.AssertLinear(allocated, entries.Count + variants.Count + tags.Count, 2500, "the CEB-scale checks");
    }
}
