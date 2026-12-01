using SIL.Motif.Commands.Workset;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins how a working set is chosen from a hypothesis and a corpus, with no project opened.</summary>
public sealed class WorksetPlannerTests
{
    private static string Fold(string text) => text.ToLowerInvariant();

    private static CorpusWord Word(string form, string state = "unparsed", int tokens = 1) => new(form, state, tokens);

    private static List<CorpusWord> Corpus(int parsed = 0) =>
    [
        Word("kadan"), Word("badan"), Word("midan"), Word("kaban"), Word("lisan", "parsed", 5), Word("tuban", "unparsed", 2),
        .. Enumerable.Range(0, parsed).Select(i => Word($"parsed{i:D2}x", "parsed")),
    ];

    private static readonly string[] Predictions = ["karan", "baran", "miran"];

    private static WorksetBuildResponse Plan(List<CorpusWord>? corpus = null, int max = 500, int sanity = 100, long seed = 7,
        string change = "d>r", string[]? predictions = null) =>
        WorksetPlanner.Plan("H-1", change, predictions ?? Predictions, corpus ?? Corpus(), Fold, max, sanity, seed, []);

    private static WorksetPart Part(WorksetBuildResponse set, string name) => set.Parts.Single(part => part.Name == name);

    [Fact]
    public void TheClusterIsThePredictedFormsAndSaysHowManyAreWordsOfTheTexts()
    {
        var set = Plan(Corpus(), predictions: ["karan", "kadan", "karan"]);
        Assert.Equal(2, Part(set, "cluster").Count);
        Assert.Equal(["karan", "kadan"], set.Words.Take(2));
        Assert.Contains("1 of 2 are word types", Part(set, "cluster").Source, StringComparison.Ordinal);
    }

    [Fact]
    public void ANegativeSwapsTheGainedLettersForAControlLetterOfTheSameClass()
    {
        var set = Plan(Corpus(), predictions: ["karan", "baran"]);
        var negatives = set.Words.Skip(2).Take(Part(set, "negatives").Count).ToList();
        Assert.Equal(2, negatives.Count);
        Assert.All(negatives, word => Assert.DoesNotContain('r', word));
        Assert.All(negatives, word => Assert.EndsWith("an", word, StringComparison.Ordinal));
    }

    [Fact]
    public void ASwapThatIsAnAttestedWordIsEvidenceNotAControl()
    {
        var set = Plan([.. Corpus(), Word("kalan")], predictions: ["karan"]);
        Assert.Equal(0, Part(set, "negatives").Count);
        Assert.Contains(set.Notes, note => note.Contains("attested words", StringComparison.Ordinal));
    }

    [Fact]
    public void SiblingsShareAStemOrTheTwoLetterEndingOfAClusterWord()
    {
        var set = Plan(Corpus(), sanity: 0);
        var siblings = set.Words.Skip(Part(set, "cluster").Count + Part(set, "negatives").Count).ToList();
        Assert.Equal(Part(set, "siblings").Count, siblings.Count);
        Assert.Contains("kadan", siblings);
        Assert.Contains("lisan", siblings);
        Assert.All(siblings, word => Assert.EndsWith("an", word, StringComparison.Ordinal));
    }

    [Fact]
    public void SanityIsASampleOfParsedWordsOnly()
    {
        var set = Plan(Corpus(parsed: 30), sanity: 10, max: 500);
        var sanity = set.Words.TakeLast(Part(set, "sanity").Count).ToList();
        Assert.Equal(10, sanity.Count);
        Assert.All(sanity, word => Assert.True(word.StartsWith("parsed", StringComparison.Ordinal) || word == "lisan", word));
    }

    [Fact]
    public void WordsAreNeverRepeatedAcrossParts()
    {
        var set = Plan(Corpus(parsed: 30));
        Assert.Equal(set.Words.Count, set.Words.Select(Fold).Distinct().Count());
        Assert.Equal(set.Total, set.Words.Count);
    }

    [Fact]
    public void TheCapTrimsSiblingsAndSanityAndReportsWhatItLeftOut()
    {
        var uncapped = Plan(Corpus(parsed: 30), max: 500, sanity: 10);
        var capped = Plan(Corpus(parsed: 30), max: 12, sanity: 5);
        Assert.False(uncapped.Capped);
        Assert.Equal(0, uncapped.Shortfall);
        Assert.True(capped.Capped);
        Assert.Equal(12, capped.Total);
        Assert.Equal(Part(capped, "siblings").Trimmed + Part(capped, "sanity").Trimmed, capped.Shortfall);
        Assert.True(capped.Shortfall > 0);
        Assert.Equal(6, Part(capped, "cluster").Count + Part(capped, "negatives").Count);
    }

    [Fact]
    public void ASanitySampleIsKeptBeforeSiblingsFillTheCap()
    {
        var set = Plan(Corpus(parsed: 30), max: 12, sanity: 5);
        Assert.Equal(5, Part(set, "sanity").Count);
        Assert.Equal(1, Part(set, "siblings").Count);
    }

    [Fact]
    public void TheClusterAndTheNegativesAreNeverDroppedEvenOverTheCap()
    {
        var set = Plan(Corpus(parsed: 30), max: 4);
        Assert.Equal(3, Part(set, "cluster").Count);
        Assert.Equal(3, Part(set, "negatives").Count);
        Assert.Equal(6, set.Total);
        Assert.True(set.Capped);
        Assert.Equal(0, Part(set, "siblings").Count);
        Assert.Equal(0, Part(set, "sanity").Count);
        Assert.Contains(set.Notes, note => note.Contains("over the cap of 4", StringComparison.Ordinal));
    }

    [Fact]
    public void ASeedGivesTheSameSampleAndAnotherSeedGivesAnother()
    {
        var corpus = Corpus(parsed: 60);
        var first = Plan(corpus, sanity: 8, seed: 11).Words;
        Assert.Equal(first, Plan(corpus, sanity: 8, seed: 11).Words);
        Assert.NotEqual(first, Plan(corpus, sanity: 8, seed: 12).Words);
    }

    [Fact]
    public void TheDefaultSeedIsAStableHashOfTheHypothesisId()
    {
        Assert.Equal(WorksetPlanner.DefaultSeed("H-3"), WorksetPlanner.DefaultSeed("h-3"));
        Assert.NotEqual(WorksetPlanner.DefaultSeed("H-3"), WorksetPlanner.DefaultSeed("H-4"));
        Assert.Equal(WorksetPlanner.DefaultSeed("H-3"), WorksetPlanner.DefaultSeed("H-3"));
    }

    [Fact]
    public void AHypothesisWithoutPredictionsHasAnEmptyClusterAndSaysSo()
    {
        var set = Plan(Corpus(), predictions: []);
        Assert.Equal(0, Part(set, "cluster").Count);
        Assert.Equal(0, Part(set, "negatives").Count);
        Assert.Contains(set.Notes, note => note.Contains("records no predicted forms", StringComparison.Ordinal));
    }

    [Fact]
    public void AChangeWithNoGainedLettersHasNoControls()
    {
        var set = Plan(Corpus(), change: "d>");
        Assert.Equal(0, Part(set, "negatives").Count);
    }
}
