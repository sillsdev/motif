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

    /// <summary>The verse has a Segment, but Machine's alignment left its text out of every Segment.</summary>
    public const string NotAligned = "not-aligned";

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

    /// <summary>
    /// Reads a scripture corpus against Machine's reference list. Machine converts each verse to <see cref="ScrVers.Original"/>,
    /// joins the texts that share a verse and flags the later verses of a range; this keeps its rows as Segments and reports every
    /// verse with text that Machine did not place.
    /// </summary>
    public static SegmentTexts Read(ITextCorpus corpus)
    {
        ArgumentNullException.ThrowIfNull(corpus);
        var segments = new List<ScriptureSegment>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        string? holder = null;
        var book = -1;
        var aligned = new NParallelTextCorpus([ScriptureTextCorpus.CreateVersificationRefCorpus(), corpus]) { AllRows = [true, false] };
        foreach (var row in aligned.GetRows())
        {
            if (row.NRefs[0].FirstOrDefault() is not ScriptureRef reference || !reference.IsVerse) continue;
            if (reference.BookNum != book) { book = reference.BookNum; holder = null; }
            var own = row.NRefs[1].Select(each => each.ToString()!).Distinct().ToList();
            foreach (var each in own) placed.Add(each);
            var id = Id(reference.VerseRef);
            if (row.Text(1).Length > 0)
            {
                holder = id;
                segments.Add(new(id, row.Text(1), own));
            }
            else if (row.IsInRange(1) && !row.IsRangeStart(1) && holder is not null && own.Count > 0)
                segments.Add(new(id, "", own, holder));
            else holder = null;
        }
        var unplaced = new List<UnplacedText>();
        foreach (var text in corpus.Texts)
        foreach (var row in text.GetRows())
            if (row.Ref is ScriptureRef reference && reference.Path.Count == 0 && row.Text.Length > 0 && !placed.Contains(reference.ToString()))
            {
                Place(reference.VerseRef, out var reason);
                unplaced.Add(new(reference.ToString(), reason ?? NotAligned, row.Text.Length));
            }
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
