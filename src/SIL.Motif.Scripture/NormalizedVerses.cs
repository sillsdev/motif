using SIL.Machine.Corpora;
using SIL.Scripture;

namespace SIL.Motif.Scripture;

/// <summary>One scripture Segment: a normalized verse (<c>MAT 1:2</c>) with the verse text that reached it, in source order.</summary>
/// <param name="Id">The verse in <see cref="ScrVers.Original"/>.</param>
/// <param name="Text">The texts of every source verse placed here, joined with one space.</param>
/// <param name="From">The source references, in the text's own numbering, that were placed here.</param>
/// <param name="MergedInto">For a later verse of a bridge: the Segment that holds its text, with <see cref="Text"/> empty; otherwise null.</param>
public sealed record ScriptureSegment(string Id, string Text, IReadOnlyList<string> From, string? MergedInto = null);

/// <summary>Verse text that reached no Segment, reported by reference with the reason, never dropped silently.</summary>
/// <param name="Reference">The reference in the text's own numbering.</param>
/// <param name="Reason">A <see cref="NormalizedVerses"/> reason code.</param>
/// <param name="Characters">The length of the text that reached no Segment.</param>
public sealed record UnplacedText(string Reference, string Reason, int Characters);

/// <summary>The Segments of a scripture text and everything that did not reach one.</summary>
public sealed record SegmentTexts(IReadOnlyList<ScriptureSegment> Segments, IReadOnlyList<UnplacedText> Unplaced)
{
    /// <summary>The unplaced text by book and reason, each with its count and its first references; <see cref="Unplaced"/> is the full list.</summary>
    public IReadOnlyList<UnplacedGroup> Groups(int first = 3) => [.. Unplaced
        .GroupBy(text => (Book: text.Reference[..3], text.Reason))
        .Select(group => new UnplacedGroup(group.Key.Book, group.Key.Reason, group.Count(), group.Sum(text => text.Characters),
            [.. group.Take(first).Select(text => text.Reference)]))];
}

/// <summary>Unplaced verse text of one book for one reason.</summary>
public sealed record UnplacedGroup(string Book, string Reason, int Verses, int Characters, IReadOnlyList<string> First);

/// <summary>
/// A Segment's scripture ID is the normalized verse: the reference in Machine's <see cref="ScrVers.Original"/>, which lists
/// the Segments that exist. Machine converts every verse; Motif holds no versification table.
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

    /// <summary>Machine's reference list, in list order. A line number is only meaningful against the list a file was written for.</summary>
    public static IReadOnlyList<string> Listed => List.Value.Ids;

    /// <summary>The ID of a verse reference in <see cref="ScrVers.Original"/>, with no part letter.</summary>
    public static string Id(VerseRef verse) =>
        $"{Canon.BookNumberToId(verse.BookNum)} {verse.ChapterNum}:{verse.VerseNum}";

    /// <summary>
    /// The Segment a source verse is in, or null with a <paramref name="reason"/> when it has no place in the list. Converting
    /// forward always gives one verse, so a verse is in at most one Segment.
    /// </summary>
    public static string? Place(VerseRef own, out string? reason)
    {
        reason = null;
        if (own.VerseNum < 1) { reason = NoVerseNumber; return null; }
        var converted = own.Clone();
        converted.ChangeVersification(ScrVers.Original);
        var id = Id(converted);
        if (List.Value.Index.ContainsKey(id)) return id;
        reason = List.Value.Books.Contains(converted.BookNum) ? VerseNotListed : BookNotListed;
        return null;
    }

    /// <summary>The report line for a verse row whose text reaches no Segment, or null when it reaches one or is not a verse's text.</summary>
    public static UnplacedText? Unplaced(ScriptureRef reference, string text)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (text.Length == 0 || reference.Path.Count > 0) return null;
        return Place(reference.VerseRef, out var reason) is null ? new(reference.ToString(), reason!, text.Length) : null;
    }

    /// <summary>
    /// Places every verse row of a scripture corpus. Verse texts that share a Segment are joined with one space in source order;
    /// text that reaches no Segment is reported. No text is lost without a report.
    /// </summary>
    public static SegmentTexts Read(ITextCorpus corpus)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        var texts = new Dictionary<int, List<(string Own, string Text)>>();
        var merged = new List<(int Position, string Own, int Holder)>();
        var unplaced = new List<UnplacedText>();
        var holder = -1;
        foreach (var text in corpus.Texts)
        {
            holder = -1;
            foreach (var row in text.GetRows())
            {
                if (row.Ref is not ScriptureRef reference || reference.Path.Count > 0) continue;
                var own = reference.ToString();
                if (row.Text.Length == 0)
                {
                    if (!row.IsInRange || row.IsRangeStart) holder = -1;
                    if (row.IsInRange && !row.IsRangeStart && holder >= 0 && Place(reference.VerseRef, out _) is { } later
                        && List.Value.Index[later] != holder)
                        merged.Add((List.Value.Index[later], own, holder));
                    continue;
                }
                if (Place(reference.VerseRef, out var reason) is not { } id)
                {
                    unplaced.Add(new(own, reason!, row.Text.Length));
                    holder = -1;
                    continue;
                }
                var position = List.Value.Index[id];
                holder = position;
                if (!texts.TryGetValue(position, out var rows)) texts[position] = rows = [];
                rows.Add((own, row.Text));
            }
        }
        var segments = texts.Select(pair => (Position: pair.Key, Segment: new ScriptureSegment(List.Value.Ids[pair.Key],
                string.Join(' ', pair.Value.Select(row => row.Text)), [.. pair.Value.Select(row => row.Own).Distinct()])))
            .Concat(merged.Where(later => texts.ContainsKey(later.Holder) && !texts.ContainsKey(later.Position))
                .GroupBy(later => later.Position).Select(group => (Position: group.Key, Segment: new ScriptureSegment(
                    List.Value.Ids[group.Key], "", [.. group.Select(later => later.Own).Distinct()], List.Value.Ids[group.First().Holder]))))
            .OrderBy(entry => entry.Position).Select(entry => entry.Segment).ToList();
        return new(segments, unplaced);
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
