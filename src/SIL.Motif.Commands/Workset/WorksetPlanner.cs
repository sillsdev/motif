using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Workset;

/// <summary>
/// Chooses the words of a working set from a hypothesis and the corpus. It is a pure function of its inputs: the same
/// hypothesis, corpus, cap and seed give the same words in the same order.
/// </summary>
internal static class WorksetPlanner
{
    internal const int DefaultMax = 500;
    internal const int MaximumMax = 5000;
    internal const int DefaultSanity = 100;
    internal const int MaximumSanity = 1000;

    private const int EndingLength = 2;
    private const int EndingsUsed = 3;
    private const int PagesPerEnding = 5;
    private const int ControlLetters = 5;

    private static readonly string[] LetterGroups = ["pbf", "td", "kgqc", "szxj", "mn", "lr", "wy", "h"];

    /// <summary>The seed a hypothesis gets when the caller names none: FNV-1a over its id, so one hypothesis gives one set.</summary>
    internal static long DefaultSeed(string hypothesisId)
    {
        var hash = 2166136261u;
        foreach (var unit in Encoding.UTF8.GetBytes(hypothesisId.Trim().ToUpperInvariant()))
            hash = (hash ^ unit) * 16777619u;
        return hash;
    }

    internal static WorksetBuildResponse Plan(string hypothesisId, string change, IReadOnlyList<string> predictions,
        IReadOnlyList<CorpusWord> corpus, Func<string, string> fold, int max, int sanity, long seed, IReadOnlyList<string> corpusNotes)
    {
        var notes = new List<string>(corpusNotes);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var words = new List<string>();
        var attested = new Dictionary<string, CorpusWord>(StringComparer.Ordinal);
        foreach (var word in corpus)
            if (fold(word.Form) is { Length: > 0 } key && !attested.ContainsKey(key)) attested[key] = word;

        bool Take(string word, List<string> into)
        {
            var key = fold(word);
            if (key.Length == 0 || word.Any(char.IsWhiteSpace) || !used.Add(key)) return false;
            into.Add(word);
            return true;
        }

        var cluster = new List<string>();
        foreach (var prediction in predictions) Take(prediction.Trim(), cluster);
        var inCorpus = cluster.Count(word => attested.ContainsKey(fold(word)));
        if (cluster.Count == 0)
            notes.Add("The hypothesis records no predicted forms, so the cluster and the controls are empty; add them with hypothesis add.");

        var negatives = new List<string>();
        var swapped = 0;
        var swappedAttested = 0;
        var letters = ControlLettersFor(change, corpus, fold, out var gained);
        if (gained.Length > 0 && letters.Count > 0)
            for (var index = 0; index < cluster.Count; index++)
            {
                var form = cluster[index];
                var at = fold(form).LastIndexOf(gained, StringComparison.Ordinal);
                if (at < 0) continue;
                swapped++;
                var folded = fold(form);
                var swap = folded[..at] + letters[index % letters.Count] + folded[(at + gained.Length)..];
                if (attested.ContainsKey(swap)) { swappedAttested++; continue; }
                Take(swap, negatives);
            }
        else notes.Add($"The change '{change}' names no gained letters or no control letter was found, so there are no controls.");
        if (swappedAttested > 0)
            notes.Add($"{swappedAttested} control swaps are attested words, so they are evidence, not controls, and were left out.");

        var remaining = max - cluster.Count - negatives.Count;
        var siblingPool = SiblingPool(corpus, cluster, fold, used);
        var offered = siblingPool.Select(fold).ToHashSet(StringComparer.Ordinal);
        var sanityPool = SanityPool(attested, used, offered, seed);
        var sanityWanted = Math.Min(sanity, sanityPool.Count);
        var sanityBudget = Math.Clamp(remaining, 0, sanityWanted);
        var siblingBudget = Math.Max(0, remaining - sanityBudget);

        var siblings = new List<string>();
        foreach (var word in siblingPool)
        {
            if (siblings.Count >= siblingBudget) break;
            Take(word, siblings);
        }
        var sanitySample = new List<string>();
        foreach (var word in sanityPool)
        {
            if (sanitySample.Count >= sanityBudget) break;
            Take(word, sanitySample);
        }
        var siblingTrimmed = siblingPool.Count - siblings.Count;
        var sanityTrimmed = sanityWanted - sanitySample.Count;
        var all = cluster.Concat(negatives).Concat(siblings).Concat(sanitySample).ToList();
        var over = all.Count - max;
        var shortfall = siblingTrimmed + sanityTrimmed;
        if (over > 0)
            notes.Add($"The cluster and the controls alone are {cluster.Count + negatives.Count} words, {over} over the cap of {max}; " +
                "they are never dropped, so the set is over the cap and the siblings and the sanity sample are empty.");
        if (shortfall > 0)
            notes.Add($"The cap of {max} left out {siblingTrimmed} siblings and {sanityTrimmed} sanity words.");
        if (sanityPool.Count == 0) notes.Add("No corpus word has parse state parsed, so there is no sanity sample.");

        WorksetPart[] parts =
        [
            new("cluster", cluster.Count, $"hypothesis {hypothesisId} predicted forms; {inCorpus} of {cluster.Count} are word types of the Texts", 0),
            new("negatives", negatives.Count, $"control swaps of the gained letters '{gained}' for {string.Join(", ", letters)} in {swapped} predicted forms", 0),
            new("siblings", siblings.Count, $"same stem or same {EndingLength}-letter ending as a cluster word, from the group engine", siblingTrimmed),
            new("sanity", sanitySample.Count, $"seeded sample of word types whose parse state is parsed (seed {seed.ToString(CultureInfo.InvariantCulture)})", sanityTrimmed),
        ];
        return new WorksetBuildResponse(hypothesisId, parts, all.Count, shortfall > 0 || over > 0, shortfall, seed, notes, all);
    }

    private static List<string> ControlLettersFor(string change, IReadOnlyList<CorpusWord> corpus, Func<string, string> fold, out string gained)
    {
        gained = "";
        var arrow = change.IndexOf('>', StringComparison.Ordinal);
        if (arrow < 0) return [];
        var dropped = fold(change[..arrow].Trim());
        var target = fold(change[(arrow + 1)..].Split('@', 2)[0].Trim());
        gained = target;
        if (target.Length == 0) return [];
        var frequency = new Dictionary<char, int>();
        foreach (var word in corpus)
            foreach (var letter in fold(word.Form))
                if (char.IsLetter(letter)) frequency[letter] = frequency.GetValueOrDefault(letter) + 1;
        var vowel = target.Length == 1 && "aeiou".Contains(target[0], StringComparison.Ordinal);
        var group = LetterGroups.FirstOrDefault(g => g.Contains(target, StringComparison.Ordinal)) ?? "";
        return [.. frequency.Keys
            .Where(c => !(dropped.Length == 1 && dropped[0] == c) && !(target.Length == 1 && target[0] == c) &&
                "aeiou".Contains(c, StringComparison.Ordinal) == vowel)
            .OrderBy(c => group.Length > 0 && group.Contains(c, StringComparison.Ordinal) ? 0 : 1)
            .ThenByDescending(c => frequency[c]).ThenBy(c => c)
            .Take(ControlLetters).Select(c => c.ToString())];
    }

    private static List<string> SanityPool(Dictionary<string, CorpusWord> attested, HashSet<string> used, HashSet<string> offered, long seed)
    {
        var prefix = seed.ToString(CultureInfo.InvariantCulture) + ":";
        return [.. attested.Where(pair => pair.Value.ParseState == WordGrouping.Parsed && !used.Contains(pair.Key) && !offered.Contains(pair.Key))
            .Select(pair => (Word: pair.Value.Form, Order: Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix + pair.Key)))))
            .OrderBy(item => item.Order, StringComparer.Ordinal).ThenBy(item => item.Word, StringComparer.Ordinal)
            .Select(item => item.Word)];
    }

    private static List<string> SiblingPool(IReadOnlyList<CorpusWord> corpus, List<string> cluster, Func<string, string> fold,
        HashSet<string> excluded)
    {
        var inCluster = cluster.Select(fold).ToHashSet(StringComparer.Ordinal);
        var endings = cluster.Select(fold).Where(key => key.Length > EndingLength).Select(Ending)
            .GroupBy(ending => ending, StringComparer.Ordinal).OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal).Take(EndingsUsed).Select(group => group.Key).ToList();
        var sameStem = new List<string>();
        var sameEnding = new List<string>();
        foreach (var ending in endings)
        {
            string? cursor = null;
            for (var page = 0; page < PagesPerEnding; page++)
            {
                var result = WordGrouping.Group(corpus, [], new GroupSpec(WordGrouping.Suffix, ending, null, WordGrouping.All,
                    WordGrouping.MaxLimit, cursor), fold, "workset", "workset", []);
                foreach (var group in result.Rows)
                {
                    var holdsCluster = group.Words.Any(word => inCluster.Contains(fold(word.Word)));
                    if (holdsCluster) sameStem.AddRange(group.Siblings);
                    sameEnding.AddRange(group.Words.Select(word => word.Word));
                }
                cursor = result.NextCursor;
                if (cursor is null) break;
            }
        }
        var seen = new HashSet<string>(excluded, StringComparer.Ordinal);
        return [.. sameStem.Concat(sameEnding).Where(word => seen.Add(fold(word)))];
    }

    private static string Ending(string key)
    {
        var elements = StringInfo.ParseCombiningCharacters(key);
        return elements.Length <= EndingLength ? key : key[elements[^EndingLength]..];
    }
}
