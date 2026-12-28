using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// The one sum of parser work before and after a change, which a Trial's report and <c>motif check</c> both use. It adds
/// only the words both sides searched to an answer that no limit stopped, and counts every other word under why it was
/// left out. A word the sound screen rejected was not searched, so parsing it for the first time is not a rise.
/// </summary>
public static class ParserWorkSum
{
    /// <summary>What one side holds of a word.</summary>
    /// <param name="Work">The parser work recorded, or null.</param>
    /// <param name="Stopped">A work, time or memory limit stopped the search, so its work is not the word's cost.</param>
    /// <param name="AtLimit">The limit that stopped it was the work limit.</param>
    /// <param name="NoAnswer">No limit stopped it and the parser still gave no answer.</param>
    /// <param name="InPart">The grammar this side parsed with loaded only in part.</param>
    /// <param name="Screened">The sound screen rejected the word, so this side did not search it.</param>
    public readonly record struct Side(long? Work, bool Stopped, bool AtLimit = false, bool NoAnswer = false,
        bool InPart = false, bool Screened = false)
    {
        /// <summary>Whether the search finished with an answer.</summary>
        public bool Finished => !Stopped && !NoAnswer;
    }

    /// <summary>Sums the words; a null side is a word that side did not parse.</summary>
    public static ParserWorkChange Of(IEnumerable<(string Word, Side? Before, Side? After)> words)
    {
        int compared = 0, increased = 0, stopped = 0, stoppedOnlyAfter = 0, noAnswer = 0, noBaseline = 0, notMeasured = 0,
            noCount = 0, screened = 0;
        var inPart = false;
        decimal before = 0, after = 0;
        var larger = new List<ParserWorkWord>();
        foreach (var (word, old, now) in words)
        {
            inPart |= old is { InPart: true } || now is { InPart: true };
            if (old is { Screened: true } || now is { Screened: true }) screened++;
            else if (old is { Finished: true } && now is { Stopped: true }) stoppedOnlyAfter++;
            else if (old is { Stopped: true } || now is { Stopped: true }) stopped++;
            else if (old is { NoAnswer: true } || now is { NoAnswer: true }) noAnswer++;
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
        // Words newly stopped can only have cost more, so without them a ratio under the limit proves nothing.
        bool? over = before <= 0 ? null : after > before * (decimal)ParserWorkChange.Limit ? true
            : stoppedOnlyAfter > 0 ? null : false;
        return new ParserWorkChange
        {
            WordsCompared = compared,
            WordsWithIncrease = increased,
            WorkBefore = (long)Math.Min(before, long.MaxValue),
            WorkAfter = (long)Math.Min(after, long.MaxValue),
            Ratio = before > 0 ? (double)(after / before) : null,
            OverLimit = over,
            LeftOut = new ParserWorkLeftOut(stopped, stoppedOnlyAfter, noAnswer, noBaseline, notMeasured, noCount, screened),
            GrammarLoadedInPart = inPart,
            LargestIncreases = larger.OrderByDescending(item => item.After - item.Before)
                .ThenBy(item => item.Word, StringComparer.Ordinal).Take(ParserWorkChange.ListedWords).ToArray(),
        };
    }

    /// <summary>
    /// Each word of a Trial with what its two sides stored for it: every word the after side holds or the Trial asked
    /// for, once per writing system. A spelling asked both with and without a writing system counts under the named one,
    /// and a side that is not split by writing system answers for any.
    /// </summary>
    internal static Dictionary<(string? WritingSystemId, string Word), (Side? Before, Side? After)> Pair(
        AssessmentRepository repository,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> before,
        IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> after,
        IEnumerable<(string? WritingSystemId, string Word)> asked)
    {
        static string Spelling(string word) => word.Normalize(System.Text.NormalizationForm.FormD);
        var old = repository.ReadWordWorkByPartition(before).ToLookup(pair => Spelling(pair.Key.Word));
        var now = repository.ReadWordWorkByPartition(after);
        var held = now.ToLookup(pair => Spelling(pair.Key.Word));
        static Side? Find(IEnumerable<KeyValuePair<(string? WritingSystemId, string Word), Side>> side, string? writingSystem)
        {
            var all = side.ToArray();
            var match = all.Where(pair => pair.Key.WritingSystemId == writingSystem).ToArray();
            if (match.Length == 0) match = all.Where(pair => pair.Key.WritingSystemId is null).ToArray();
            if (match.Length == 0 && writingSystem is null && all.Length == 1) match = all;
            return match.Length == 0 ? null : match[0].Value;
        }
        var keys = now.Keys.Concat(asked).GroupBy(key => Spelling(key.Word), StringComparer.Ordinal).SelectMany(spelling =>
        {
            var named = spelling.Where(key => key.WritingSystemId is not null).DistinctBy(key => key.WritingSystemId).ToArray();
            return named.Length > 0 ? named : spelling.Take(1);
        });
        return keys.OrderBy(key => key.Word, StringComparer.Ordinal).ThenBy(key => key.WritingSystemId, StringComparer.Ordinal)
            .ToDictionary(key => key, key => (Find(old[Spelling(key.Word)], key.WritingSystemId),
                Find(held[Spelling(key.Word)], key.WritingSystemId)));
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
