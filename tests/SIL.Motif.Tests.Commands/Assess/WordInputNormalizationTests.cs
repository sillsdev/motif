using System.Text;
using SIL.Motif.Commands.Assess;
using Xunit;

namespace SIL.Motif.Tests.Commands.Assess;

/// <summary>ADR 0037, issue #313: a word typed, pasted or read from a file in either form names the same word.</summary>
public sealed class WordInputNormalizationTests
{
    public static TheoryData<string> TamilWords => new() { "கொ", "கோ", "கௌ", "கொண்டு" };

    private static string Nfd(string text) => text.Normalize(NormalizationForm.FormD);

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void InlineWordsMatchWhicheverFormTheyAreGivenIn(string word)
    {
        var composed = WordListFile.ResolveWithCounts([word], null).Value!.Words;
        var decomposed = WordListFile.ResolveWithCounts([Nfd(word)], null).Value!.Words;
        Assert.Equal(decomposed, composed);
        Assert.Equal(Nfd(word), composed[0]);
    }

    [Theory]
    [MemberData(nameof(TamilWords))]
    public void AWordsFileMatchesWhicheverFormItIsWrittenIn(string word)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, word + "\t3\n" + Nfd(word) + "\t4\n", new UTF8Encoding(false));
            var contents = WordListFile.ResolveWithCounts(null, path).Value!;
            Assert.All(contents.Words, listed => Assert.Equal(Nfd(word), listed));
            Assert.Equal(7, contents.List!.Counts[Nfd(word)]);
        }
        finally { File.Delete(path); }
    }
}
