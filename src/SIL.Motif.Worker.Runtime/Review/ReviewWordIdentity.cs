using System.Text;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>Names the word a case holds: one spelling in one writing system, however many cases hold it.</summary>
internal sealed class ReviewWordIdentity
{
    private readonly Dictionary<string, string> _onlyWritingSystem = new(StringComparer.Ordinal);

    /// <summary>Takes every case's spelling, so a case with no writing system joins the only one spelled so.</summary>
    internal ReviewWordIdentity(IEnumerable<(string Word, string? WritingSystemId)> cases)
    {
        foreach (var spelling in cases.Where(item => item.WritingSystemId is not null)
                     .GroupBy(item => Spelling(item.Word), item => item.WritingSystemId!, StringComparer.Ordinal))
            if (spelling.Distinct(StringComparer.Ordinal).Count() == 1)
                _onlyWritingSystem[spelling.Key] = spelling.First();
    }

    /// <summary>The key two cases share when they hold the same word.</summary>
    internal string Of(string word, string? writingSystemId)
    {
        var spelling = Spelling(word);
        return (writingSystemId ?? _onlyWritingSystem.GetValueOrDefault(spelling)) + "\0" + spelling;
    }

    private static string Spelling(string word) => word.Normalize(NormalizationForm.FormD);
}
