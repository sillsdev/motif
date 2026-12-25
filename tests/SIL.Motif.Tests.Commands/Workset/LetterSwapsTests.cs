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

    [Fact]
    public void NonLatinSwapsUseDeclaredNaturalClassesInsteadOfLatinGroups()
    {
        var cyrillic = new SegmentClasses(
            vowels: ["а", "е", "и", "о", "у"],
            consonants: ["б", "д", "к", "л", "м", "н", "р", "с", "т"],
            groups: [["д", "р", "л"]]);
        List<CorpusWord> corpus =
            [new("кадан", "unparsed", 1), new("мадан", "unparsed", 1), new("калан", "parsed", 5), new("санан", "unparsed", 1)];
        var made = LetterSwaps.Make("д>р", ["каран"], corpus, Fold, key => corpus.Any(w => w.Form == key), null, 7, cyrillic);

        Assert.Equal("р", made.Gained);
        Assert.Equal("л", made.Letters[0]);
        var swap = Assert.Single(made.Swaps);
        Assert.Equal("калан", swap.Form);
        Assert.True(swap.Attested);
        Assert.All(made.Letters, letter => Assert.DoesNotContain(letter, cyrillic.Vowels));
    }

    [Fact]
    public void NonLatinVowelSwapPicksAnotherVowelFromInventory()
    {
        var greek = new SegmentClasses(vowels: ["α", "ε", "ι", "ο"], consonants: ["κ", "λ", "μ", "ν"]);
        List<CorpusWord> corpus =
            [new("καλα", "unparsed", 1), new("κελε", "unparsed", 1), new("κολο", "unparsed", 1), new("κμν", "unparsed", 1)];
        var made = LetterSwaps.Make("α>ε", ["κελα"], corpus, Fold, _ => false, null, 7, greek);

        Assert.Equal("ε", made.Gained);
        Assert.Equal(["ο"], made.Letters);
        Assert.Equal("κολα", Assert.Single(made.Swaps).Form);
    }

    [Fact]
    public void NonBmpDeseretSwapsCountAndReplaceWholeScalarValues()
    {
        const string vowel = "\U00010428";
        const string c1 = "\U0001043A";
        const string c2 = "\U0001043B";
        const string c3 = "\U0001043C";
        var deseret = new SegmentClasses(vowels: [vowel], consonants: [c1, c2, c3]);
        List<CorpusWord> corpus = [new(c1 + vowel + c3, "unparsed", 1), new(c3 + vowel + c3, "unparsed", 1)];
        var made = LetterSwaps.Make($"{c1}>{c2}", [c2 + vowel + c3], corpus, Fold, _ => false, null, 7, deseret);

        Assert.Equal([c3], made.Letters);
        Assert.Equal(c3 + vowel + c3, Assert.Single(made.Swaps).Form);
    }
}
