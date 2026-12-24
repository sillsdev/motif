using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The one sum of parser work before and after a change, which a Trial's report and <c>motif check</c> both use. It adds
/// only the words whose search finished on both sides, and counts every other word under why it was left out.
/// </summary>
public static class ParserWorkSum
{
    /// <summary>What one side holds of a word: its parser work, and whether its search stopped before it finished.</summary>
    public readonly record struct Side(long? Work, bool Stopped, bool AtLimit = false);

    /// <summary>Sums the words; a null side is a word that side did not parse.</summary>
    public static ParserWorkChange Of(IEnumerable<(string Word, Side? Before, Side? After)> words)
    {
        int compared = 0, increased = 0, stopped = 0, noBaseline = 0, notMeasured = 0, noCount = 0;
        decimal before = 0, after = 0;
        var larger = new List<ParserWorkWord>();
        foreach (var (word, old, now) in words)
        {
            if (old is { Stopped: true } || now is { Stopped: true }) stopped++;
            else if (now is null) notMeasured++;
            else if (old is null) noBaseline++;
            else if (old.Value.Work is not (>= 0 and var was) || now.Value.Work is not (>= 0 and var used)) noCount++;
            else
            {
                compared++;
                before += was;
                after += used;
                if (used <= was) continue;
                increased++;
                larger.Add(new ParserWorkWord(word, was, used));
            }
        }
        return new ParserWorkChange
        {
            WordsCompared = compared,
            WordsWithIncrease = increased,
            WorkBefore = (long)Math.Min(before, long.MaxValue),
            WorkAfter = (long)Math.Min(after, long.MaxValue),
            Ratio = before > 0 ? (double)(after / before) : null,
            OverLimit = before > 0 ? after > before * (decimal)ParserWorkChange.Limit : null,
            LeftOut = new ParserWorkLeftOut(stopped, noBaseline, notMeasured, noCount),
            LargestIncreases = larger.OrderByDescending(item => item.After - item.Before)
                .ThenBy(item => item.Word, StringComparer.Ordinal).Take(ParserWorkChange.ListedWords).ToArray(),
        };
    }

    /// <summary>
    /// Each word of a Trial with what its two sides stored for it: every word the after side holds or the Trial asked
    /// for. A side that is not split by writing system answers for any.
    /// </summary>
    internal static Dictionary<(string? WritingSystemId, string Word), (Side? Before, Side? After)> Pair(
        AssessmentRepository repository,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> before,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> after,
        IEnumerable<(string? WritingSystemId, string Word)> asked)
    {
        var old = repository.ReadWordWorkByPartition(before);
        var now = repository.ReadWordWorkByPartition(after);
        Side? Find(Dictionary<(string? WritingSystemId, string Word), Side> side, (string? WritingSystemId, string Word) key) =>
            side.TryGetValue(key, out var found) || side.TryGetValue((null, key.Word), out found) ? found : null;
        var keys = now.Keys.ToHashSet();
        var parsed = keys.Select(key => key.Word).ToHashSet(StringComparer.Ordinal);
        foreach (var key in asked)
            if (!keys.Contains((null, key.Word)) && (key.WritingSystemId is not null || !parsed.Contains(key.Word))) keys.Add(key);
        return keys.OrderBy(key => key.Word, StringComparer.Ordinal).ThenBy(key => key.WritingSystemId, StringComparer.Ordinal)
            .ToDictionary(key => key, key => (Find(old, key), Find(now, key)));
    }

    /// <summary>The per-word parser work limit every Assessment of a side ran under; null for none or a mixed limit.</summary>
    internal static long? WorkCap(AssessmentRepository repository,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions)
    {
        var caps = partitions.SelectMany(part => part.AssessmentIds).Select(repository.GetHeader)
            .Where(record => record is { Kind: AssessmentKinds.Coverage, Invocation: not null })
            .Select(record => record!.Invocation!.PerWordParserWorkLimit.Work).Distinct().ToArray();
        return caps is [var one] && one > 0 ? one : null;
    }
}
