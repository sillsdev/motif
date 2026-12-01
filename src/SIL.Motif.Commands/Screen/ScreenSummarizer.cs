using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SIL.Motif.Contract.Responses;

namespace SIL.Motif.Commands.Screen;

/// <summary>One corpus word type and how often it occurs in the Texts.</summary>
/// <param name="Form">The word type.</param>
/// <param name="Tokens">Its tokens.</param>
public readonly record struct ScreenWord(string Form, long Tokens);

/// <summary>Counts screen rows by outcome, reason and frequency band, weighted by the corpus frequencies.</summary>
public static class ScreenSummarizer
{
    /// <summary>The frequency bands, from rare to common.</summary>
    public static IReadOnlyList<string> BandLabels { get; } = ["1", "2-4", "5-19", "20-99", "100+"];

    /// <summary>The band label of a word with this many tokens.</summary>
    public static string BandOf(long tokens) => tokens switch { <= 1 => "1", <= 4 => "2-4", <= 19 => "5-19", <= 99 => "20-99", _ => "100+" };

    /// <summary>The digest of the word types and their frequencies, which names the corpus a screen ran over.</summary>
    public static string CorpusDigest(IReadOnlyList<ScreenWord> corpus)
    {
        var text = new StringBuilder();
        foreach (var word in corpus.OrderBy(word => word.Form, StringComparer.Ordinal))
            text.Append(word.Form).Append('\t').Append(word.Tokens.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>The counts the rows add up to; <paramref name="rows"/> hold one row per word of <paramref name="corpus"/>, by index.</summary>
    public static (ScreenCounts Types, ScreenCounts Tokens, IReadOnlyList<ScreenUndecidedReason> Undecided, IReadOnlyList<ScreenBand> Bands) Count(
        IReadOnlyList<ScreenRow> rows, IReadOnlyList<ScreenWord> corpus)
    {
        if (rows.Count != corpus.Count) throw new ArgumentException("A screen has one row for each word of the corpus.", nameof(rows));
        var seen = new bool[corpus.Count];
        foreach (var row in rows)
        {
            if (row.Index < 0 || row.Index >= corpus.Count || seen[row.Index])
                throw new ArgumentException($"A screen has one row at each index of the corpus; index {row.Index} is out of range or repeated.", nameof(rows));
            seen[row.Index] = true;
        }
        var bands = BandLabels.ToDictionary(label => label, _ => new long[6], StringComparer.Ordinal);
        var reasons = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
        var all = new long[6];
        foreach (var row in rows)
        {
            var tokens = corpus[row.Index].Tokens;
            var slot = row.Outcome switch { ScreenOutcomes.Yes => 0, ScreenOutcomes.No => 1, _ => 2 };
            all[slot]++;
            all[slot + 3] += tokens;
            var band = bands[BandOf(tokens)];
            band[slot]++;
            band[slot + 3] += tokens;
            if (slot != 2) continue;
            var reason = row.Reason ?? "unspecified";
            if (!reasons.TryGetValue(reason, out var counts)) reasons[reason] = counts = new long[2];
            counts[0]++;
            counts[1] += tokens;
        }
        return (Of(all, 0), Of(all, 3),
            [.. reasons.OrderByDescending(pair => pair.Value[0]).ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new ScreenUndecidedReason(pair.Key, pair.Value[0], pair.Value[1]))],
            [.. BandLabels.Select(label => new ScreenBand(label, Of(bands[label], 0), Of(bands[label], 3)))]);
    }

    private static ScreenCounts Of(long[] counts, int start) => new(counts[start], counts[start + 1], counts[start + 2]);

    /// <summary>
    /// The result in words: may parse X, cannot parse Y, undecided Z by reason, by types and by tokens. It names the screen a screen and
    /// says it is no figure of the real parser's, and it never calls a word type covered.
    /// </summary>
    public static string Statement(string backend, ScreenCounts types, ScreenCounts tokens, IReadOnlyList<ScreenUndecidedReason> undecided)
    {
        string N(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
        var by = undecided.Count == 0 ? "" : " (by reason: " + string.Join(", ", undecided.Select(item => $"{item.Reason} {N(item.Types)}")) + ")";
        return $"Screen ({backend}): of {N(types.MayParse + types.CannotParse + types.Undecided)} word types ({N(tokens.MayParse + tokens.CannotParse + tokens.Undecided)} tokens), " +
            $"may parse {N(types.MayParse)} ({N(tokens.MayParse)} tokens), cannot parse {N(types.CannotParse)} ({N(tokens.CannotParse)} tokens), " +
            $"undecided {N(types.Undecided)} ({N(tokens.Undecided)} tokens){by}. A screen is not a parse figure: it stands beside the real parser's results and is never added to them.";
    }
}
