using SIL.Motif.Host.Parser;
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
    /// The before record to compare with <paramref name="after"/>: the runs' rows for the words the Trial measured, first
    /// run first, a complete row preferred over an incomplete one so a timed-out word stays visible. With several runs,
    /// those not comparable with the Trial are left out, so the result then lacks words and the comparison reports them
    /// as unknown rather than guessing. Null when no run was given.
    /// </summary>
    public static AssessmentRecord? Merge(IReadOnlyList<AssessmentRecord> parts, AssessmentRecord after)
    {
        if (parts.Count == 0) return null;
        var first = parts[0];
        // A run over exactly the Trial's list is read as stored; any other run holds words the Trial never measured.
        var afterSelection = after.Selection.Words.ToHashSet(StringComparer.Ordinal);
        if (parts.Count == 1 && afterSelection.SetEquals(first.Selection.Words) && SameMarks(first, after)) return first;
        // Which form is another word's lowercase, and how often a word occurs, depend on the words asked for now.
        var marks = (after.Words ?? []).GroupBy(word => word.Word, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var wanted = (after.Words ?? []).Select(word => word.Word).ToHashSet(StringComparer.Ordinal);
        var byWord = new Dictionary<string, (int Part, List<AssessedWord> Rows)>(StringComparer.Ordinal);
        for (var index = 0; index < parts.Count; index++)
        {
            var part = parts[index];
            if (parts.Count > 1 && !TrialWorkComparison.AreCompatible(part, after, sameBaseline: true)) continue;
            foreach (var word in part.Words ?? [])
            {
                if (!wanted.Contains(word.Word)) continue;
                if (!byWord.TryGetValue(word.Word, out var held)) byWord[word.Word] = (index, [word]);
                else if (held.Part == index) held.Rows.Add(word);
                else if (held.Rows.Any(row => row.IsIncomplete) && !word.IsIncomplete) byWord[word.Word] = (index, [word]);
            }
        }
        var rows = byWord.Values.SelectMany(entry => entry.Rows)
            .Select(row => row with
            {
                LowercaseOf = marks[row.Word].LowercaseOf,
                OccurrenceCount = marks[row.Word].OccurrenceCount,
            }).ToArray();
        return first.Details is AssessmentRecordDetails.Words details
            ? first with { Details = details with { Rows = rows } }
            : first;
    }

    private static bool SameMarks(AssessmentRecord before, AssessmentRecord after)
    {
        var marks = (after.Words ?? []).ToLookup(word => word.Word, word => (word.LowercaseOf, word.OccurrenceCount),
            StringComparer.Ordinal);
        return (before.Words ?? []).All(word => !marks.Contains(word.Word) ||
            marks[word.Word].Contains((word.LowercaseOf, word.OccurrenceCount)));
    }

    /// <summary>
    /// The Correctness record standing for the candidate's whole selection, joined from the Trial's own before runs in the
    /// order the Trial lists them. A complete row wins; a timed-out or capped row is kept so the regression check sees it.
    /// <paramref name="uncovered"/> counts candidate words no run holds a row for, which the caller must report.
    /// </summary>
    public static AssessmentRecord? MergeCorrectness(IReadOnlyList<AssessmentRecord> parts, AssessmentRecord candidate,
        out int uncovered)
    {
        uncovered = 0;
        if (parts.Count == 0) return null;
        var rows = new Dictionary<string, AssessedWord>(StringComparer.Ordinal);
        foreach (var part in parts)
            foreach (var word in part.Words ?? [])
            {
                var good = !word.IsIncomplete && word.Correctness is not null;
                if (!rows.TryGetValue(word.Word, out var held) || (held.IsIncomplete || held.Correctness is null) && good)
                    rows[word.Word] = word;
            }
        var needed = (candidate.Words ?? []).Select(word => word.Word).Distinct(StringComparer.Ordinal).ToArray();
        uncovered = needed.Count(word => !rows.ContainsKey(word));
        var first = parts[0];
        return first.Details is AssessmentRecordDetails.Words details &&
            first.Subject is SIL.Motif.Host.Assess.AssessmentSubject.Words subject
            ? first with
            {
                Subject = subject with { Selection = candidate.Selection },
                Details = details with { Rows = needed.Where(rows.ContainsKey).Select(word => rows[word]).ToArray() },
            }
            : null;
    }
}
