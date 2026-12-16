using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class TypedStoreRowTests
{
    private static StoredPayload Bytes(string text) => new(System.Text.Encoding.UTF8.GetBytes(text));

    private static AssessedWordRow WordWith(StoredPayload? morphology, StoredPayload? correctness, StoredPayload? readingGrades,
        StoredPayload? missed, StoredPayload? comparison) =>
        new(1, "a", 0, "w", "o", null, null, morphology, correctness, null, null, readingGrades, null, missed, false, null,
            comparison, null, null);

    private sealed class RecordingSink : IRowSink
    {
        public List<string> Plain { get; } = [];
        public List<string> Payloads { get; } = [];
        public void Put(string column, object? value) => Plain.Add(column);
        public void PutPayload(string column, StoredPayload? payload) => Payloads.Add(column);
    }

    [Fact]
    public void ThePayloadColumnsOfAWordAreExactlyTheOnesItWritesAsPayloads()
    {
        var sink = new RecordingSink();
        default(AssessedWordRow).Write(sink);

        Assert.Equal(["MorphologyJson", "CorrectnessJson", "ReadingGradesJson", "MissedApprovedJson", "AnalysisComparisonJson"],
            sink.Payloads);
        Assert.DoesNotContain(sink.Plain, sink.Payloads.Contains);
    }

    [Fact]
    public void CollectedPayloadsAreTheFiveColumnsOfAWordOnceEach()
    {
        var shared = Bytes("same");
        var collector = new PayloadCollector();
        WordWith(Bytes("morphology"), Bytes("correctness"), shared, Bytes("missed"), Bytes("comparison")).Write(collector);
        WordWith(shared, null, null, null, null).Write(collector);

        Assert.Equal(5, collector.Payloads.Count);
    }

    [Fact]
    public void PayloadHashesOfFixedBytesMatchTheValuesTheStoreHasAlwaysWritten()
    {
        // SHA-256 of the same bytes, taken before rows were typed.
        Assert.Equal("BE3BE3A7EA1E9C43A444B0336B8B929DC19E69495673AFC700AF02C44D00918E", Bytes("morphology").Key);
        Assert.Equal("92D521B76AD162EC17A3F3D0ADED5CF9444B75E6929994A72937C27224ABF515", Bytes("correctness").Key);
        Assert.Equal("055C6E6948F60F46DE0C6D33ADCB1034AFC7FE6B8E1B0F8575E7723A69AC1685", Bytes("readinggrades").Key);
        Assert.Equal("1C33629A937098EAEF1DC6E2CE9A6348AAC6B541F4E515CC62C0D39690402ACB", Bytes("missed").Key);
        Assert.Equal("C271F2BB931810EEF633F7C736D1DD934FBD6ED5F62AC8D8EA39ADE811190622", Bytes("comparison").Key);
    }

    [Fact]
    public void AnEqualWordSetComparesEqualAndADifferentPayloadDoesNot()
    {
        var left = WordWith(Bytes("m"), null, null, null, null);

        Assert.True(left.SameContent(left with { AssessedWordId = 9, AssessmentId = "other", Morphology = Bytes("m") }));
        Assert.False(left.SameContent(left with { Morphology = Bytes("n") }));
    }

    private readonly record struct ShiftingRow(bool Swap, int Value) : IStoredRow
    {
        public static string Table => "Pair";

        public void Write(IRowSink sink)
        {
            sink.Put(Swap ? "B" : "A", Value);
            sink.Put(Swap ? "A" : "B", Value);
        }
    }

    private readonly record struct ShortRow(bool Short) : IStoredRow
    {
        public static string Table => "Pair";

        public void Write(IRowSink sink)
        {
            sink.Put("A", 1);
            if (!Short) sink.Put("B", 2);
        }
    }

    private static SqliteConnection OpenPair()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE Pair (A INTEGER, B INTEGER);";
        create.ExecuteNonQuery();
        return connection;
    }

    [Fact]
    public void ARowThatWritesItsColumnsInAnotherOrderIsRefusedNotStoredInTheWrongColumns()
    {
        using var connection = OpenPair();
        using var transaction = connection.BeginTransaction();

        Assert.Throws<InvalidOperationException>(() =>
            RowInserter.InsertBatched(connection, transaction, [new ShiftingRow(false, 1), new ShiftingRow(true, 2)], 2));
    }

    [Fact]
    public void ARowThatWritesFewerColumnsThanTheStatementHasIsRefused()
    {
        using var connection = OpenPair();
        using var transaction = connection.BeginTransaction();

        Assert.Throws<InvalidOperationException>(() =>
            RowInserter.InsertBatched(connection, transaction, [new ShortRow(false), new ShortRow(true)], 2));
    }

    [Fact]
    public void RowsWriteTheirValuesToTheColumnsTheyNameInBatchesAndRemainders()
    {
        using var connection = OpenPair();
        using var transaction = connection.BeginTransaction();
        var rows = Enumerable.Range(1, 5).Select(value => new ShiftingRow(false, value)).ToArray();

        RowInserter.InsertBatched(connection, transaction, rows, 2);

        using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT COUNT(*), SUM(A), SUM(B) FROM Pair;";
        using var reader = read.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal([5L, 15L, 15L], new[] { reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2) });
    }

    [Fact]
    public void StoreCodeNeverBuildsPositionalObjectRows()
    {
        var root = SIL.Motif.Tests.TestFixtures.SourceTree.Root;
        var scanned = new[]
        {
            Path.Combine(root, "src", "SIL.Motif.Worker.Runtime", "Store"),
            Path.Combine(root, "src", "SIL.Motif.Host", "Sources"),
            Path.Combine(root, "src", "SIL.Motif.Worker.Runtime", "Sources", "Corpus"),
        }.SelectMany(folder => Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)).ToArray();

        Assert.NotEmpty(scanned);
        var offenders = scanned.Where(path => File.ReadAllText(path).Contains("object?[]", StringComparison.Ordinal)
            || File.ReadAllText(path).Contains("object[]", StringComparison.Ordinal)).ToArray();
        Assert.True(offenders.Length == 0, "Rows are typed (IStoredRow), never object?[]: " + string.Join(", ", offenders));
    }
}
