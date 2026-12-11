using System.Text.Json;
using SIL.Motif.Commands.Grammar;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Parser;
using Xunit;
using static SIL.Motif.Tests.Commands.StoredWords;

namespace SIL.Motif.Tests.Commands;

/// <summary>The doubled-word counts and the per-pattern duplication rows of one stored parse (#1462).</summary>
public sealed class DoubledWordStatisticsTests
{
    private static Guid G(int value) => new(value, 0, 0, [1, 2, 3, 4, 5, 6, 7, 8]);

    private static string Id(int value) => CanonicalId.FromGuid(G(value)).Value;

    // A stem of the one entry, then one affix analysis (msa) when given.
    private static ReadingSignature Reading(int? affixMsa) => new([
        new ReadingMorpheme(Id(1000), Id(900001), [], ReadingSenseStatus.Resolved, Id(1), Id(1001), null, true, null, []),
        .. affixMsa is { } msa ? new[] { new ReadingMorpheme(Id(2000 + msa), Id(900002), [], ReadingSenseStatus.Resolved, Id(msa), Id(3000 + msa), null, false, null, []) } : []]);

    private static AssessedWord Word(string word, string[]? grades, params int[] affixes)
    {
        var parsed = Parsed(word, affixes.Length);
        return parsed with
        {
            Morphology = parsed.Morphology! with { Analyses = [.. affixes.Select(msa => new ParseAnalysis([]) { Signature = Reading(msa) })] },
            ReadingGrades = grades ?? parsed.ReadingGrades,
        };
    }

    private static GdrPattern Pattern(int number, string name, params int[] formMsas) =>
        new(G(number), G(5000), name, null, [.. formMsas.Select(msa => new GdrPatternForm(G(7000 + msa), "form " + msa, [G(msa)], null, []))], GdrPattern.Ok, []);

    private static StoredParse ParseOf(PatternRead? patterns, params AssessedWord[] words) =>
        new("S", "sha", [.. words.Select(word => word.Word)], null, words.ToDictionary(word => word.Word, StringComparer.Ordinal), null, null) { Patterns = patterns };

    private static PatternRead Read(params GdrPattern[] patterns) => new(patterns, GuidePatternMatcher.Of(patterns), null, words => words.Where(word => word == "disapproved").ToHashSet());

    private static readonly string[] Plain = [ReadingGrade.NoOpinion, ReadingGrade.NoOpinion];

    [Fact]
    public void ACoveredWordIsAccountedForUnlessAPersonDisapprovedAReadingAndAOneWayWordWithAFormIsPatternOnly()
    {
        var pattern = Pattern(1, "A or B", 10, 11);
        var parse = ParseOf(Read(pattern),
            Word("covered", Plain, 10, 11),
            Word("disapproved", Plain, 10, 11),
            Word("approved", [ReadingGrade.Approved, ReadingGrade.Approved], 12, 13),
            Word("stray", Plain, 12, 13),
            Word("only", [ReadingGrade.NoOpinion], 10),
            Word("plain", [ReadingGrade.NoOpinion], 12));

        var statistics = DoubledWords.Measure(parse);

        Assert.Equal((4, 2, 2, 1, 1, null), (statistics.Counts.Total, statistics.Counts.AccountedFor, statistics.Counts.Unaccounted,
            statistics.Counts.PatternOnly, statistics.Counts.Patterns, statistics.Counts.Note));
        var row = Assert.Single(statistics.Patterns);
        Assert.Equal((2, 1, 1, 1), (row.Covers, row.Excuses, row.PatternOnly, row.OneSided));
        Assert.Equal(1d / 3, row.OneSidedShare);
    }

    [Fact]
    public void AWordAllOfWhoseReadingsAreApprovedIsCoveredButNotExcused()
    {
        var parse = ParseOf(Read(Pattern(1, "A or B", 10, 11)), Word("both", [ReadingGrade.Approved, ReadingGrade.Approved], 10, 11));

        var statistics = DoubledWords.Measure(parse);

        Assert.Equal((1, 1), (statistics.Counts.Total, statistics.Counts.AccountedFor));
        Assert.Equal((1, 0), (statistics.Patterns[0].Covers, statistics.Patterns[0].Excuses));
    }

    [Fact]
    public void WithNoPatternReadTheCountsStandAndTheNoteSaysWhy()
    {
        var parse = ParseOf(PatternRead.None("no Baseline"), Word("covered", Plain, 10, 11), Word("approved", [ReadingGrade.Approved, ReadingGrade.Approved], 10, 11));

        var statistics = DoubledWords.Measure(parse);

        Assert.Equal((2, 1, 1, 0), (statistics.Counts.Total, statistics.Counts.AccountedFor, statistics.Counts.Unaccounted, statistics.Counts.PatternOnly));
        Assert.Equal("no Baseline", statistics.Counts.Note);
        Assert.Empty(statistics.Patterns);
    }

    [Fact]
    public void ProgressMeasureNineCarriesTheDoubledWordBlock()
    {
        var parse = ParseOf(Read(Pattern(1, "A or B", 10, 11)), Word("covered", Plain, 10, 11), Word("one", [ReadingGrade.NoOpinion], 10));

        var value = JsonSerializer.SerializeToElement(GrammarProgressMeasures.DoubledShare(parse).Value!, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        var block = value.GetProperty("doubledWords");
        Assert.Equal((1, 1, 0, 1), (block.GetProperty("total").GetInt32(), block.GetProperty("accountedFor").GetInt32(),
            block.GetProperty("unaccounted").GetInt32(), block.GetProperty("patternOnly").GetInt32()));
    }

    [Fact]
    public void TheReportPagesWithinTheBudgetAndNamesTheNextPage()
    {
        var patterns = Enumerable.Range(0, 120).Select(number => Pattern(100 + number, new string('n', 60) + number, 10, 11)).ToArray();
        var report = new GrammarDuplicationResponse(GrammarDuplicationSchema.Id, "P", DoubledWords.Measure(ParseOf(Read(patterns))).Counts,
            DoubledWords.Measure(ParseOf(Read(patterns))).Patterns);

        Func<GrammarDuplicationResponse, GrammarDuplicationResponse> step = p => p.WithNextStep(cursor => "motif grammar duplication --cursor " + cursor);
        var page = step(SIL.Motif.Contract.Query.Subjects.ReadBudget.Fit(200, rows => report.Window(0, rows), step,
            reserve: SIL.Motif.Contract.Query.Subjects.ReadBudget.EnvelopeReserve));

        Assert.InRange(page.Patterns.Count, 1, 119);
        Assert.NotNull(page.NextCursor);
        Assert.Contains(page.NextCursor!, page.NextStep);
        Assert.True(SIL.Motif.Contract.Query.Subjects.ReadBudget.EmittedBytes(page) <= SIL.Motif.Contract.Query.Subjects.ReadBudget.Bytes);
    }
}
