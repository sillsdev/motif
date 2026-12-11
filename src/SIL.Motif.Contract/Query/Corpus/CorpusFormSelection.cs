using System.Collections;

namespace SIL.Motif.Contract.Query.Corpus;

/// <summary>
/// The word types a corpus query matched, in token-then-form order, as references into the corpus. A <see cref="CorpusFormRow"/>
/// is built when a caller reads it, so enumerating, paging or writing a file holds one row at a time and the whole list is never resident.
/// </summary>
public sealed class CorpusFormSelection : IReadOnlyList<CorpusFormRow>
{
    private readonly IReadOnlyList<CorpusEntry> _entries;
    private readonly Func<CorpusEntry, CorpusFormRow> _row;

    internal CorpusFormSelection(IReadOnlyList<CorpusEntry> entries, Func<CorpusEntry, CorpusFormRow> row)
    {
        _entries = entries;
        _row = row;
    }

    /// <summary>The number of matched types.</summary>
    public int Count => _entries.Count;

    /// <summary>The row at a position, built now.</summary>
    public CorpusFormRow this[int index] => _row(_entries[index]);

    /// <summary>The form at a position, without building its row.</summary>
    public string FormAt(int index) => _entries[index].Form;

    /// <summary>The sum of the matched types' token counts, without building rows.</summary>
    public long TokenSum() => _entries.Sum(entry => entry.Tokens);

    /// <summary>The same selection with each row passed through <paramref name="change"/> as it is built.</summary>
    public CorpusFormSelection Map(Func<CorpusFormRow, CorpusFormRow> change)
    {
        var row = _row;
        return new CorpusFormSelection(_entries, entry => change(row(entry)));
    }

    /// <summary>The rows from <paramref name="skip"/> on, at most <paramref name="take"/>, each built as it is read.</summary>
    public IEnumerable<CorpusFormRow> Page(int skip, int take)
    {
        var end = (int)Math.Min((long)Count, (long)skip + take);
        for (var at = Math.Max(skip, 0); at < end; at++) yield return this[at];
    }

    public IEnumerator<CorpusFormRow> GetEnumerator()
    {
        for (var at = 0; at < _entries.Count; at++) yield return this[at];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
