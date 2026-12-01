using System.Text;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Runtime.Review;

/// <summary>
/// One line of an intended-loss declaration made after the Trial: a bare <c>word</c>, or <c>word</c>, TAB, analysis id. Unlike
/// a start-time <c>--expect-loss</c> word, which excuses whatever the word lost, a later line must be shown by the retained
/// evidence to be a planned removal.
/// </summary>
internal sealed record AfterTrialLossDeclaration(string Word, string? AnalysisId)
{
    /// <summary>The line as recorded: the NFC word, and the analysis id after a TAB when one was named.</summary>
    internal string Line => AnalysisId is null ? Word : Word + "\t" + AnalysisId;

    private static string Key(string word) => word.Normalize(NormalizationForm.FormC);

    /// <summary>Reads declaration lines, ignoring blanks; a line is a word or a word, TAB and analysis id.</summary>
    internal static IReadOnlyList<AfterTrialLossDeclaration> Parse(IEnumerable<string> lines)
    {
        var result = new List<AfterTrialLossDeclaration>();
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var parts = raw.Split('\t', 2);
            var word = Key(parts[0].Trim());
            if (word.Length == 0) continue;
            var id = parts.Length > 1 && parts[1].Trim().Length > 0 ? parts[1].Trim() : null;
            var item = new AfterTrialLossDeclaration(word, id);
            if (!result.Contains(item)) result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// The declared words the retained rows excuse. A bare line excuses a word that lost every Reading in every measured case;
    /// lines naming analysis ids excuse a word whose every lost Reading is named. A word with no complete signature rows, or
    /// when the retirement evidence is incomplete, is never excused.
    /// </summary>
    internal static IReadOnlyList<string> Excused(IReadOnlyList<AfterTrialLossDeclaration> declared,
        IReadOnlyList<TrialLostReading> rows, bool evidenceComplete)
    {
        if (!evidenceComplete) return [];
        var excused = new List<string>();
        foreach (var group in declared.GroupBy(item => item.Word, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var lost = rows.Where(row => row.Signature is not null && Key(row.Word) == group.Key).ToArray();
            if (lost.Length == 0) continue;
            var named = group.Where(item => item.AnalysisId is not null).Select(item => item.AnalysisId!).ToHashSet(StringComparer.Ordinal);
            var wholeWord = group.Any(item => item.AnalysisId is null) && lost.All(row => row.RemainingReadingCount == 0);
            if (wholeWord || named.Count > 0 && lost.All(row => named.Contains(row.ReadingIdentity))) excused.Add(group.Key);
        }
        return excused;
    }
}
