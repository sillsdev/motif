using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary><c>--at retire:</c> with several ids: the joint total stays and each id gets its own lost, reduced and capped counts.</summary>
public sealed class RetirePerIdTests
{
    private sealed class Source(Dictionary<string, WordReadings> words) : IReadingSource
    {
        public WordReadings? Get(string word) => words.GetValueOrDefault(word);
    }

    private static ReadingMorph Morph(string entry) => new(entry + "-form", entry + "-msa", entry, new MorphPlace.Placed([new MorphSpan(0, 1)]), Entry: entry);

    private static WordReading Reading(params string[] entries) => new([.. entries.Select(Morph)]);

    private static ReadingTarget Entry(string id) => new("entry", id);

    private static readonly (string, long)[] Words = [("a", 10), ("b", 20), ("ab", 5), ("abKeep", 7), ("cap", 3)];

    private static Source Parse() => new(new()
    {
        ["a"] = new(ReadingStates.Parsed, [Reading("A")]),
        ["b"] = new(ReadingStates.Parsed, [Reading("B")]),
        ["ab"] = new(ReadingStates.Parsed, [Reading("A", "B")]),
        ["abKeep"] = new(ReadingStates.Parsed, [Reading("A"), Reading("B"), Reading("C")]),
        ["cap"] = new(ReadingStates.Capped, [Reading("A"), Reading("C")]),
    });

    [Fact]
    public void SeveralIdsGetPerIdCountsAndTheJointTotalStays()
    {
        var report = new ReadingSetRetire().Estimate(Parse(), Words, [Entry("A"), Entry("B")], true, 50);
        Assert.Equal(4, report.Affected.Types);
        Assert.Equal(3, report.Lost.Types);
        Assert.Equal(1, report.Reduced.Types);
        Assert.NotNull(report.PerId);
        var a = report.PerId!.Single(item => item.Id == "entry:A");
        Assert.Equal((3, 22L), (a.Affected.Types, a.Affected.Tokens));
        Assert.Equal((2, 15L), (a.Lost.Types, a.Lost.Tokens));
        Assert.Equal((1, 7L), (a.Reduced.Types, a.Reduced.Tokens));
        Assert.Equal((1, 3L), (a.Capped.Types, a.Capped.Tokens));
        var b = report.PerId.Single(item => item.Id == "entry:B");
        Assert.Equal((2, 25L), (b.Lost.Types, b.Lost.Tokens));
        Assert.Equal((1, 7L), (b.Reduced.Types, b.Reduced.Tokens));
        Assert.Equal(0, b.Capped.Types);
        Assert.Equal(new TypesTokens(2, 12), report.Shared);
        Assert.Contains("every id", report.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void OneIdHasNoBreakdown()
    {
        var report = new ReadingSetRetire().Estimate(Parse(), Words, [Entry("A")], true, 50);
        Assert.Null(report.PerId);
        Assert.Null(report.Shared);
        Assert.DoesNotContain("every id", report.Note, StringComparison.Ordinal);
    }
}
