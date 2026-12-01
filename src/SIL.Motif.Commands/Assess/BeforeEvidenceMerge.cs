using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands.Assess;

/// <summary>
/// Reads a Trial's before side as one record when its before-parse came from several runs: stored words served by an
/// earlier run and the rest parsed afresh (<see cref="BeforeAssessmentReuse.FindPartial"/>). Nothing is stored; the
/// merged record is a view over the runs the Trial already references, so retention is the Trials' own.
/// </summary>
internal static class BeforeEvidenceMerge
{
    /// <summary>
    /// The before record to compare with <paramref name="after"/>: the one run when only one qualifies, else the runs'
    /// rows for the words the Trial measured, joined. Runs that are not comparable with the Trial are left out of the
    /// join, so the result then lacks words and the comparison reports them as unknown rather than guessing.
    /// </summary>
    public static AssessmentRecord? Merge(IReadOnlyList<AssessmentRecord> parts, AssessmentRecord after)
    {
        if (parts.Count <= 1) return parts.FirstOrDefault();
        var wanted = (after.Words ?? []).Select(word => word.Word).ToHashSet(StringComparer.Ordinal);
        var rows = new Dictionary<string, SIL.Motif.Host.Parser.AssessedWord>(StringComparer.Ordinal);
        foreach (var part in parts)
        {
            if (!TrialWorkComparison.AreCompatible(part, after, sameBaseline: true)) continue;
            foreach (var word in part.Words ?? [])
                if (wanted.Contains(word.Word) && !word.IsIncomplete) rows.TryAdd(word.Word, word);
        }
        var first = parts[0];
        return first.Details is AssessmentRecordDetails.Words details
            ? first with { Details = details with { Rows = rows.Values.ToArray() } }
            : first;
    }

    /// <summary>
    /// The Correctness record standing for the candidate's whole selection, joined from the runs that served it; null
    /// when the runs together do not hold every candidate word complete, so the gate never rests on a partial before.
    /// </summary>
    public static AssessmentRecord? MergeCorrectness(IReadOnlyList<AssessmentRecord> parts, AssessmentRecord candidate)
    {
        var rows = new Dictionary<string, SIL.Motif.Host.Parser.AssessedWord>(StringComparer.Ordinal);
        foreach (var part in parts)
            foreach (var word in part.Words ?? [])
                if (word.Correctness is not null && !word.IsIncomplete) rows.TryAdd(word.Word, word);
        var needed = (candidate.Words ?? []).Select(word => word.Word).ToArray();
        if (needed.Length == 0 || needed.Any(word => !rows.ContainsKey(word))) return null;
        var first = parts[0];
        return first.Details is AssessmentRecordDetails.Words details && first.Subject is SIL.Motif.Host.Assess.AssessmentSubject.Words subject
            ? first with
            {
                Subject = subject with { Selection = candidate.Selection },
                Details = details with { Rows = needed.Select(word => rows[word]).ToArray() },
            }
            : null;
    }
}
