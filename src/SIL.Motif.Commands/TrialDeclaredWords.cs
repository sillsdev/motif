using System.Text;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Commands;

/// <summary>
/// The words a Trial's author declares (<c>--expect-loss</c>, <c>--expect-gold-doubled</c>, <c>--expect-capped</c>, <c>--expect-gain</c> and <c>--expect-open</c>). A declared word is a word the
/// author wants judged, so it always joins the Trial's measured set, outside any sample cap and never trimmed.
/// </summary>
public static class TrialDeclaredWords
{
    private static string Key(string word) => word.Normalize(NormalizationForm.FormD);

    /// <summary>The distinct declared words, in declaration order: the loss words, the gold-doubled words, the capped words, the gain targets, then the open words.</summary>
    public static IReadOnlyList<string> Of(IEnumerable<string>? expectedLosses, IEnumerable<string>? expectedGoldDoubled, IEnumerable<string>? expectedCapped = null, IEnumerable<string>? expectedGain = null,
        IEnumerable<string>? expectedOpen = null, IEnumerable<string>? expectedLostReadings = null)
    {
        var words = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? word)
        {
            var text = word?.Trim();
            if (!string.IsNullOrEmpty(text) && seen.Add(Key(text))) words.Add(text);
        }
        foreach (var line in expectedLosses ?? []) Add(line.Split('\t', 2)[0]);
        foreach (var line in expectedGoldDoubled ?? []) Add(line.Split('\t', 2)[0]);
        foreach (var line in expectedCapped ?? []) Add(line.Split('\t', 2)[0]);
        foreach (var line in expectedGain ?? []) Add(line.Split('\t', 2)[0]);
        foreach (var line in expectedOpen ?? []) Add(line.Split('\t', 2)[0]);
        foreach (var line in expectedLostReadings ?? [])
            if (!SIL.Motif.Contract.Review.LostReadingCauses.IsCause(line.Trim())) Add(line.Split('\t', 2)[0]);
        return words;
    }

    /// <summary>The sample first and in its order, then the declared words it does not already hold.</summary>
    public static IReadOnlyList<string> Merge(IEnumerable<string> sample, IEnumerable<string> declared)
    {
        var words = sample.ToList();
        var seen = words.Select(Key).ToHashSet(StringComparer.Ordinal);
        foreach (var word in declared) if (seen.Add(Key(word))) words.Add(word);
        return words;
    }
}
