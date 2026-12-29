using SIL.Motif.Commands.Decisions;
using SIL.Motif.Host.Corpus;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class SentencePickerTests
{
    [Theory]
    [InlineData(1_469)]
    [InlineData(20_000)]
    public void EveryWordIsFoundInOneReadingOfTheSentences(int rows)
    {
        var words = Enumerable.Range(0, rows).Select(number => "w" + Letters(number)).ToArray();
        var readings = 0;
        var read = 0;
        IEnumerable<SourceSentence> Sentences()
        {
            readings++;
            foreach (var word in words.Append("after"))
            {
                read++;
                yield return new("S", "a.txt:1", $"mutu {word} sita.");
            }
        }

        var picked = SentencePicker.Pick(words, Sentences(), new WhitespaceAndPunctuationTokeniser());

        Assert.Equal((rows, 1, rows), (picked.Count, readings, read));
    }

    private static string Letters(int number) => new(number.ToString("D5").Select(digit => (char)('a' + digit - '0')).ToArray());
}
