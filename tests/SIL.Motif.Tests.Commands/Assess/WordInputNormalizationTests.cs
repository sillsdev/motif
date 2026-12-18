using System.Text;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Assess;

/// <summary>ADR 0037, issue #313: a word typed, pasted or read from a file in either form names the same word.</summary>
public sealed class WordInputNormalizationTests
{
    public static TheoryData<string> TamilWords => new() { "கொ", "கோ", "கௌ", "கொண்டு" };

    private static string Nfd(string text) => text.Normalize(NormalizationForm.FormD);

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void InlineWordsKeepTheirFormAndMatchOnNfd(string word)
    {
        var composed = WordListFile.ResolveWithCounts([word], null).Value!.Words;
        var decomposed = WordListFile.ResolveWithCounts([Nfd(word)], null).Value!.Words;
        // The list keeps the form typed (a Trial records it as the submitted form); the consumers match on NFD.
        Assert.Equal(word, composed[0]);
        Assert.Equal(Nfd(word), decomposed[0]);
        Assert.Equal(Nfd(composed[0]), Nfd(decomposed[0]));
    }

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void AWordsFileCountsEitherFormAsTheSameWord(string word)
    {
        using var temp = TestTempDirectory.Create("motif-word-norm-");
        var path = temp.Combine("words.tsv");
        File.WriteAllText(path, word + "\t3\n" + Nfd(word) + "\t4\n", new UTF8Encoding(false));
        var contents = WordListFile.ResolveWithCounts(null, path).Value!;
        Assert.Equal([word, Nfd(word)], contents.Words);
        Assert.Equal(7, contents.List!.Counts[Nfd(word)]);
    }
}
