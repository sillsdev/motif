using System.Runtime.CompilerServices;
using SIL.Machine.Corpora;
using SIL.Scripture;

namespace SIL.Motif.Scripture;

/// <summary>One scripture Segment: a normalized verse (<c>MAT 1:2</c>) with the verse text that reached it, in source order.</summary>
/// <param name="Id">The verse in <see cref="ScrVers.Original"/>.</param>
/// <param name="Text">The texts of every source verse placed here, joined with one space.</param>
/// <param name="From">The source references, in the text's own numbering, that were placed here.</param>
public sealed record ScriptureSegment(string Id, string Text, IReadOnlyList<string> From);

/// <summary>Verse text that reached no Segment, reported by reference with the reason, never dropped silently.</summary>
/// <param name="Reference">The reference in the text's own numbering.</param>
/// <param name="Reason">A <see cref="NormalizedVerses"/> reason code.</param>
/// <param name="Characters">The length of the text that reached no Segment.</param>
public sealed record UnplacedText(string Reference, string Reason, int Characters);

/// <summary>The Segments of a scripture text and everything that did not reach one.</summary>
public sealed record SegmentTexts(IReadOnlyList<ScriptureSegment> Segments, IReadOnlyList<UnplacedText> Unplaced);

/// <summary>
/// A Segment's scripture ID is the normalized verse: the reference in Machine's <see cref="ScrVers.Original"/>, which lists
/// the Segments that exist. Machine converts every verse; Motif holds no versification table (ADR 0024 D19).
/// </summary>
public static class NormalizedVerses
{
    /// <summary>The verse number is 0 or below.</summary>
    public const string NoVerseNumber = "no-verse-number";

    /// <summary>The verse is outside any book of Machine's list.</summary>
    public const string BookNotListed = "book-not-listed";

    /// <summary>The book is listed, but no Segment is at the verse's place.</summary>
    public const string VerseNotListed = "verse-not-listed";

    private static readonly Lazy<(string[] Ids, Dictionary<string, int> Index, HashSet<int> Books)> List = new(BuildList);

    private static readonly ConditionalWeakTable<ScrVers, Dictionary<string, List<int>>> Reaches = new();

    /// <summary>Machine's reference list, in list order. A line number is only meaningful against the list a file was written for.</summary>
    public static IReadOnlyList<string> Listed => List.Value.Ids;

    /// <summary>Whether a Segment exists in Machine's list.</summary>
    public static bool IsListed(string id) => List.Value.Index.ContainsKey(id);

    /// <summary>The ID of a verse reference in <see cref="ScrVers.Original"/>, with no part letter.</summary>
    public static string Id(VerseRef verse) =>
        $"{Canon.BookNumberToId(verse.BookNum)} {verse.ChapterNum}:{verse.VerseNum}";

    /// <summary>
    /// The Segments a source verse reaches, in list order: none when it has no place in the list (<paramref name="reason"/> then
    /// says why), one for most verses, two when the versification maps one source verse onto two.
    /// </summary>
    public static IReadOnlyList<string> Place(VerseRef own, out string? reason)
    {
        reason = null;
        if (own.VerseNum < 1) { reason = NoVerseNumber; return []; }
        var hits = new SortedSet<int>();
        foreach (var verse in own.AllVerses())
        {
            var key = Key(verse);
            if (Reaches.GetValue(own.Versification, ReachFrom).TryGetValue(key, out var found))
                foreach (var position in found) hits.Add(position);
            var converted = verse.Clone();
            converted.ChangeVersification(ScrVers.Original);
            if (List.Value.Index.TryGetValue(Id(converted), out var listed)) hits.Add(listed);
        }
        if (hits.Count > 0) return [.. hits.Select(position => List.Value.Ids[position])];
        var book = own.Clone();
        book.ChangeVersification(ScrVers.Original);
        reason = List.Value.Books.Contains(book.BookNum) ? VerseNotListed : BookNotListed;
        return [];
    }

    /// <summary>
    /// Places every verse row of a scripture corpus. Verse texts that share a Segment are joined with one space in source order;
    /// a verse that reaches two Segments is placed in both; text that reaches none is reported. No text is lost without a report.
    /// </summary>
    public static SegmentTexts Read(ITextCorpus corpus)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        var texts = new Dictionary<int, List<(string Own, string Text)>>();
        var unplaced = new List<UnplacedText>();
        foreach (var text in corpus.Texts)
        foreach (var row in text.GetRows())
        {
            if (row.Ref is not ScriptureRef reference || row.Text.Length == 0 || reference.Path.Count > 0) continue;
            var own = reference.ToString();
            var placed = Place(reference.VerseRef, out var reason);
            if (placed.Count == 0)
            {
                unplaced.Add(new(own, reason!, row.Text.Length));
                continue;
            }
            foreach (var id in placed)
            {
                var position = List.Value.Index[id];
                if (!texts.TryGetValue(position, out var rows)) texts[position] = rows = [];
                rows.Add((own, row.Text));
            }
        }
        var segments = texts.OrderBy(pair => pair.Key).Select(pair => new ScriptureSegment(List.Value.Ids[pair.Key],
            string.Join(' ', pair.Value.Select(row => row.Text)), [.. pair.Value.Select(row => row.Own).Distinct()])).ToList();
        return new(segments, unplaced);
    }

    private static string Key(VerseRef verse) => $"{verse.BookNum} {verse.ChapterNum}:{verse.VerseNum}";

    // The listed verses that convert into each source verse: this is how Machine spreads one source verse over two Segments.
    private static Dictionary<string, List<int>> ReachFrom(ScrVers own)
    {
        var map = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var position = 0; position < List.Value.Ids.Length; position++)
        {
            var listed = new VerseRef(List.Value.Ids[position], ScrVers.Original);
            var converted = listed.Clone();
            converted.ChangeVersificationWithSegments(own);
            foreach (var verse in converted.AllVerses())
            {
                var key = Key(verse);
                if (!map.TryGetValue(key, out var positions)) map[key] = positions = [];
                if (!positions.Contains(position)) positions.Add(position);
            }
        }
        return map;
    }

    private static (string[], Dictionary<string, int>, HashSet<int>) BuildList()
    {
        var ids = ScriptureTextCorpus.CreateVersificationRefCorpus().GetRows()
            .Select(row => Id(((ScriptureRef)row.Ref).VerseRef)).ToArray();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var position = 0; position < ids.Length; position++) index[ids[position]] = position;
        return (ids, index, [.. ids.Select(id => Canon.BookIdToNumber(id[..3])).Distinct()]);
    }
}
