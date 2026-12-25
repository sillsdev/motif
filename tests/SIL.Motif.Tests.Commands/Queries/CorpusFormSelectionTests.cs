using System.Globalization;
using System.Reflection;
using System.Text.Json;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

/// <summary>Pins that the corpus forms engine keeps no list of rows: same rows in the same order, built as they are read.</summary>
public sealed class CorpusFormSelectionTests
{
    private const int Words = 200_000;

    private static CorpusWordList Corpus(int count) => CorpusWordList.FromCounts(Enumerable.Range(0, count)
        .Select(index => new CorpusEntry("w" + index.ToString("D7", CultureInfo.InvariantCulture), 1 + (index * 7919L) % 101, index % 3 == 0 ? "parsed" : "failed")));

    private static QueryExpr Where(string text)
    {
        Assert.True(QueryExprText.TryParse(text, out var expression, out var refusal), refusal?.Message);
        return expression!;
    }

    // The engine before the change: every matching word sorted by tokens then form, one row each.
    private static List<CorpusFormRow> Reference(CorpusWordList corpus, Func<CorpusEntry, bool> keep) => [.. corpus.Words.Where(keep)
        .OrderByDescending(word => word.Tokens).ThenBy(word => word.Form, StringComparer.Ordinal).Select(word => new CorpusFormRow(word.Form, word.Tokens, word.ParseState))];

    [Fact]
    public void RowsAndOrderMatchTheWholeListEngine()
    {
        var corpus = Corpus(5_000);
        var selection = CorpusFormsQuery.Run(corpus, Where("tokens >= 40"), null);
        var expected = Reference(corpus, word => word.Tokens >= 40);
        Assert.Equal(expected.Count, selection.Count);
        Assert.Equal(expected.Select(row => JsonSerializer.Serialize(row)), selection.Select(row => JsonSerializer.Serialize(row)));
        Assert.Equal(expected.Sum(row => row.Tokens), selection.TokenSum());
        Assert.Equal(expected.Select(row => (row.Form, row.Tokens)), selection.FormsAndTokens);
        Assert.Equal(expected.Skip(7).Take(11).Select(row => row.Form), selection.Page(7, 11).Select(row => row.Form));
        Assert.Equal(Reference(corpus, _ => true).Select(row => row.Form), CorpusFormsQuery.Run(corpus, null, null).Select(row => row.Form));
    }

    [Fact]
    public void TheSelectionHoldsReferencesNotRows()
    {
        var corpus = Corpus(Words);
        var selection = CorpusFormsQuery.Run(corpus, null, null);
        Assert.Equal(corpus.TypeCount, selection.Count);

        var field = typeof(CorpusFormSelection).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var entries = Assert.IsType<List<CorpusEntry>>(field.GetValue(selection));
        Assert.Equal(corpus.TypeCount, entries.Count);

        var known = new HashSet<CorpusEntry>(corpus.Words, ReferenceEqualityComparer.Instance);
        Assert.Equal(0, entries.Count(entry => !known.Contains(entry)));

        // Warm up before measuring thread-local allocation for materializing all rows.
        _ = selection.Page(0, 10).ToList();
        var listBefore = GC.GetAllocatedBytesForCurrentThread();
        var whole = selection.ToList();
        var listBytes = GC.GetAllocatedBytesForCurrentThread() - listBefore;
        Assert.Equal(selection.Count, whole.Count);

        var retained = entries.Capacity * (long)IntPtr.Size + 64;
        Assert.True(retained < 64L * selection.Count && retained * 4 < listBytes,
            $"the selection holds {retained} bytes of references for {selection.Count} words; materializing the row list allocates {listBytes}");
    }

    [Fact]
    public void ReadingAPageBuildsOnlyThatPage()
    {
        var corpus = Corpus(5_000);
        var built = 0;
        var selection = CorpusFormsQuery.Run(corpus, null, null).Map(row => { built++; return row; });
        Assert.Equal(25, selection.Page(100, 25).Count());
        Assert.Equal(25, built);
    }
}
