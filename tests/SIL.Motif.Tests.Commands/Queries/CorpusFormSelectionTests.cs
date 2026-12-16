using System.Globalization;
using System.Text.Json;
using SIL.Motif.Contract.Query;
using SIL.Motif.Contract.Query.Corpus;
using SIL.Motif.Contract.Query.Readings;
using Xunit;

namespace SIL.Motif.Tests.Commands.Queries;

[CollectionDefinition(CorpusFormSelectionTests.Name, DisableParallelization = true)]
public sealed class CorpusFormSelectionCollection;

/// <summary>Pins that the corpus forms engine keeps no list of rows: same rows in the same order, built as they are read (#1212). Runs alone so the heap reading is its own.</summary>
[Collection(Name)]
public sealed class CorpusFormSelectionTests
{
    internal const string Name = "corpus form selection heap";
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

    // Counts the reads a row makes, so it shows when rows are built without measuring the process heap.
    private sealed class CountingReadings : IReadingSource
    {
        public int Reads;
        public WordReadings? Get(string word)
        {
            Reads++;
            return null;
        }
    }

    [Fact]
    public void TheSelectionHoldsReferencesNotRows()
    {
        var corpus = Corpus(Words);
        var readings = new CountingReadings();

        var selection = CorpusFormsQuery.Run(corpus, null, null, readings);

        Assert.Equal(corpus.TypeCount, selection.Count);
        // No row is built until it is read.
        Assert.Equal(0, readings.Reads);
        var sample = ReadAndDrop(selection, out var first);
        Assert.Equal(sample, readings.Reads);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        // A row read once is not kept by the selection: the selection holds only its entries.
        Assert.False(first.IsAlive, "the selection kept a row it had already handed out");
        GC.KeepAlive(selection);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int ReadAndDrop(CorpusFormSelection selection, out WeakReference first)
    {
        var rows = selection.Page(0, 1000).ToList();
        first = new WeakReference(rows[0]);
        return rows.Count;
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
