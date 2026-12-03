using SIL.Motif.Commands.Workset;
using SIL.Motif.Contract.Query;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins how letter-swap non-words are made from predicted forms, with no project opened.</summary>
public sealed class LetterSwapsTests
{
    private static string Fold(string text) => text.ToLowerInvariant();

    private static readonly List<CorpusWord> Corpus =
        [new("kadan", "unparsed", 1), new("badan", "unparsed", 1), new("midan", "unparsed", 1), new("lisan", "parsed", 5), new("kalan", "unparsed", 1)];

    private static LetterSwaps.Made Make(string[] forms, int? limit = null, long seed = 7, string change = "d>r") =>
        LetterSwaps.Make(change, forms, Corpus, Fold, key => Corpus.Any(word => word.Form == key), limit, seed);

    [Fact]
    public void ASwapReplacesTheGainedLettersWithALetterOfTheSameClass()
    {
        var made = Make(["karan", "baran"]);
        Assert.Equal("r", made.Gained);
        Assert.All(made.Swaps, swap => Assert.DoesNotContain('r', swap.Form));
        Assert.All(made.Swaps, swap => Assert.EndsWith("an", swap.Form, StringComparison.Ordinal));
        Assert.Equal(["karan", "baran"], made.Swaps.Select(swap => swap.Base));
    }

    [Fact]
    public void ASwapThatIsAnAttestedWordIsMarkedAttested()
    {
        var made = Make(["karan"], change: "d>r");
        Assert.Equal("l", made.Letters[0]);
        var swap = Assert.Single(made.Swaps);
        Assert.Equal("kalan", swap.Form);
        Assert.True(swap.Attested);
    }

    [Fact]
    public void AFormWithoutTheGainedLettersMakesNoSwap()
    {
        Assert.Empty(Make(["kadan", "lisan"]).Swaps);
        Assert.Empty(Make(["karan"], change: "nonsense").Swaps);
    }

    [Fact]
    public void ALimitKeepsASeededSubsetInTheGivenOrderAndTheSameSeedKeepsTheSame()
    {
        string[] forms = [.. Enumerable.Range(0, 30).Select(i => $"ka{(char)('a' + i % 26)}{i:D2}ran")];
        var first = Make(forms, limit: 8, seed: 11);
        var again = Make(forms, limit: 8, seed: 11);
        Assert.Equal(8, first.Swaps.Count);
        Assert.Equal(first.Swaps, again.Swaps);
        Assert.Equal(first.Swaps.Select(swap => swap.Base).OrderBy(b => Array.IndexOf(forms, b)), first.Swaps.Select(swap => swap.Base));
        Assert.NotEqual(first.Swaps.Select(swap => swap.Base), Make(forms, limit: 8, seed: 12).Swaps.Select(swap => swap.Base));
        Assert.Equal(30, Make(forms).Swaps.Count);
    }
}
