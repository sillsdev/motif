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

    /// <summary>The declared words the evidence excuses, and a reason for each word it does not.</summary>
    internal sealed record Judgement(IReadOnlyList<string> Excused, IReadOnlyList<string> Refused);

    /// <summary>
    /// Judges each declared word on its own rows. A bare line excuses a word that lost every Reading, in every measured case of
    /// that spelling; lines naming analysis ids excuse a word whose every lost Reading is named. A word the Trial did not
    /// measure, or whose own evidence is incomplete, is refused with its reason as <c>word</c>, TAB, reason; other words are unaffected.
    /// </summary>
    internal static Judgement Judge(IReadOnlyList<AfterTrialLossDeclaration> declared, IReadOnlyList<TrialLostReading> rows,
        TrialRetirementEvidence evidence)
    {
        var excused = new List<string>();
        var refused = new List<string>();
        foreach (var group in declared.GroupBy(item => item.Word, StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            string? Reason()
            {
                if (evidence.CasesOf(group.Key) == 0) return "not-measured: the Trial measured no case of this spelling. Next: re-run the Trial with this word in --expect-loss, which always measures it";
                if (evidence.LimitationsOf(group.Key).Count > 0)
                    return "incomplete-evidence: " + string.Join(", ", evidence.LimitationsOf(group.Key).Order(StringComparer.Ordinal));
                var lost = rows.Where(row => row.Signature is not null && Key(row.Word) == group.Key).ToArray();
                if (lost.Length == 0) return "no-lost-reading: the Trial shows this spelling losing no Reading";
                var named = group.Where(item => item.AnalysisId is not null).Select(item => item.AnalysisId!).ToHashSet(StringComparer.Ordinal);
                var lostIds = lost.Select(row => row.ReadingIdentity).ToHashSet(StringComparer.Ordinal);
                var allGone = lost.All(row => row.RemainingReadingCount == 0);
                var everyCase = lost.Select(row => row.CaseKey).Distinct(StringComparer.Ordinal).Count() == evidence.CasesOf(group.Key);
                if (group.Any(item => item.AnalysisId is null) && allGone && everyCase) return null;
                if (named.Count > 0 && lostIds.IsSubsetOf(named)) return null;
                var notes = new List<string>();
                if (group.Any(item => item.AnalysisId is null))
                    notes.Add(!allGone ? "partial-loss: the word still parses, so name each lost Reading as word<TAB>analysisId"
                        : "unaffected-cases: some measured cases of this spelling lost nothing, so name each lost Reading as word<TAB>analysisId");
                if (named.Except(lostIds).Any()) notes.Add("analysis-id-not-lost: " + string.Join(", ", named.Except(lostIds).Order(StringComparer.Ordinal)));
                if (named.Count > 0 && lostIds.Except(named).Any()) notes.Add("unnamed-lost-readings: " + string.Join(", ", lostIds.Except(named).Order(StringComparer.Ordinal)));
                return string.Join("; ", notes);
            }
            if (Reason() is { } reason) refused.Add(group.Key + "\t" + reason);
            else excused.Add(group.Key);
        }
        return new Judgement(excused, refused);
    }
}
