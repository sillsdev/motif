using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Parser;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Commands;

/// <summary>Reads the evidence of a Trial that measured its words once in each writing system.</summary>
internal static class WritingSystemEvidence
{
    /// <summary>The before runs of one writing system, or every before run when the Trial did not separate them.</summary>
    internal static IReadOnlyList<string> BeforeRunIds(TrialJobInput input, string? writingSystemId) =>
        input.ReviewBaselines?.FirstOrDefault(part =>
            string.Equals(part.WritingSystemId, writingSystemId, StringComparison.Ordinal))?.AssessmentIds
        ?? input.BaselineAssessmentIds ?? [];

    /// <summary>
    /// One before and after record over every writing system. Each spelling takes both its sides from the writing
    /// system where it fared worst, so a loss in one is not hidden by a good parse of the same spelling in another.
    /// The records are views: they keep the first writing system's identity and nothing is stored.
    /// </summary>
    internal static (AssessmentRecord? Before, AssessmentRecord After) Worst(
        IReadOnlyList<(AssessmentRecord? Before, AssessmentRecord After)> sides)
    {
        if (sides.Count == 1) return sides[0];
        var chosen = new Dictionary<string, (int Rank, AssessedWord[] Before, AssessedWord[] After)>(StringComparer.Ordinal);
        foreach (var side in sides)
        {
            var before = BySpelling(side.Before);
            foreach (var (spelling, after) in BySpelling(side.After))
            {
                var earlier = before.GetValueOrDefault(spelling) ?? [];
                var rank = Rank(earlier, after);
                if (!chosen.TryGetValue(spelling, out var held) || rank > held.Rank)
                    chosen[spelling] = (rank, earlier, after);
            }
        }
        var firstBefore = sides.Select(side => side.Before).FirstOrDefault(record => record is not null);
        return (firstBefore is null ? null : WithRows(firstBefore, chosen.Values.SelectMany(entry => entry.Before)),
            WithRows(sides[0].After, chosen.Values.SelectMany(entry => entry.After)));
    }

    private static Dictionary<string, AssessedWord[]> BySpelling(AssessmentRecord? record) =>
        (record?.Words ?? []).GroupBy(word => word.Word.Normalize(NormalizationForm.FormD), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);

    // Every reading lost, then some lost, then unfinished, then changed, then unparsed on both sides.
    private static int Rank(AssessedWord[] before, AssessedWord[] after)
    {
        var earlier = Readings(before);
        var later = Readings(after);
        var unfinished = after.Any(word => word.IsIncomplete);
        if (!unfinished && earlier.Count > 0 && later.Count == 0) return 5;
        if (!unfinished && earlier.Except(later, StringComparer.Ordinal).Any()) return 4;
        if (unfinished) return 3;
        if (before.Length > 0 && later.Except(earlier, StringComparer.Ordinal).Any()) return 2;
        return later.Count == 0 ? 1 : 0;
    }

    private static HashSet<string> Readings(AssessedWord[] words) => words.SelectMany(word =>
        word.Analyses.Count > 0 ? word.Analyses.Select(analysis => analysis.IdentityDigest)
            // Morphs only: a later run also records repeats and split marks, which alone are no loss.
            : (word.Morphology?.Analyses ?? []).Select(analysis =>
                JsonSerializer.Serialize(analysis with { Occurrences = null, SplitOfListedEntry = null }, MotifJson.CreateOptions())))
        .ToHashSet(StringComparer.Ordinal);

    private static AssessmentRecord WithRows(AssessmentRecord record, IEnumerable<AssessedWord> rows)
    {
        var all = rows.ToArray();
        return record.Details is AssessmentRecordDetails.Words details && record.Subject is AssessmentSubject.Words subject
            ? record with
            {
                Subject = subject with { Selection = Selection.Create("writing systems", all.Select(word => word.Word)) },
                Details = details with { Rows = all },
                RunElapsedMs = null,
            }
            : record;
    }
}
