using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Workset;

/// <summary>
/// Makes synthetic non-words from a hypothesis's predicted forms by swapping the letters its change gains for other letters
/// of the same class. It is a pure function of its inputs: the same forms, corpus, count and seed give the same swaps.
/// </summary>
internal static class LetterSwaps
{
    private const int LetterCount = 5;

    private static readonly string[] LetterGroups = ["pbf", "td", "kgqc", "szxj", "mn", "lr", "wy", "h"];

    /// <summary>One predicted form, the swap made from it, and whether the swap is in fact an attested word.</summary>
    internal readonly record struct Swap(string Base, string Form, bool Attested);

    /// <summary>The swaps made, the letters swapped in, and the letters the change gains.</summary>
    internal sealed record Made(IReadOnlyList<Swap> Swaps, IReadOnlyList<string> Letters, string Gained);

    /// <summary>
    /// Swaps the gained letters of each form that holds them. With a <paramref name="limit"/> below the number of such forms, a
    /// seeded hash picks which forms are swapped; the others are left out and the kept ones stay in their given order.
    /// </summary>
    internal static Made Make(string change, IReadOnlyList<string> forms, IReadOnlyList<CorpusWord> corpus, Func<string, string> fold,
        Func<string, bool> isAttested, int? limit, long seed)
    {
        var letters = LettersFor(change, corpus, fold, out var gained);
        if (gained.Length == 0 || letters.Count == 0) return new Made([], letters, gained);
        var candidates = new List<(int Index, string Form, int At)>();
        for (var index = 0; index < forms.Count; index++)
            if (fold(forms[index]).LastIndexOf(gained, StringComparison.Ordinal) is var at and >= 0)
                candidates.Add((index, forms[index], at));
        if (limit is { } keep && keep < candidates.Count)
        {
            var prefix = seed.ToString(CultureInfo.InvariantCulture) + ":";
            candidates = [.. candidates
                .OrderBy(c => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix + fold(c.Form)))), StringComparer.Ordinal)
                .Take(keep).OrderBy(c => c.Index)];
        }
        var swaps = new List<Swap>(candidates.Count);
        foreach (var (index, form, at) in candidates)
        {
            var folded = fold(form);
            var swap = folded[..at] + letters[index % letters.Count] + folded[(at + gained.Length)..];
            swaps.Add(new Swap(form, swap, isAttested(swap)));
        }
        return new Made(swaps, letters, gained);
    }

    private static List<string> LettersFor(string change, IReadOnlyList<CorpusWord> corpus, Func<string, string> fold, out string gained)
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
            .Take(LetterCount).Select(c => c.ToString())];
    }
}
