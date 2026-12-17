using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Sources;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Sources;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class TypedStoreRowTests
{
    private static StoredPayload Bytes(string text) => new(System.Text.Encoding.UTF8.GetBytes(text));

    private static AssessedWordRow WordWith(StoredPayload? morphology, StoredPayload? correctness, StoredPayload? readingGrades,
        StoredPayload? missed, StoredPayload? comparison) => new()
    {
        AssessedWordId = 1, AssessmentId = "a", OrdinalIndex = 0, Word = "w", Outcome = "o", IsIncomplete = false,
        ElapsedMs = null, RawSignature = null, ProjectStanding = null, OccurrenceCount = null, MissedApprovedCount = null,
        Attempts = null, ParserWork = null, LowercaseOf = null,
        Morphology = morphology, Correctness = correctness, ReadingGrades = readingGrades, MissedApproved = missed,
        AnalysisComparison = comparison,
    };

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
    public void EachSourceIndexAndCorpusColumnHoldsTheValueWrittenForItsName()
    {
        var root = Path.Combine(Path.GetTempPath(), "motif-typed-rows-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "p.motif.db"),
                new ProjectLocator(Path.Combine(root, "p.fwdata"), "p"), MotifSchema.CurrentSchema, new Version(1, 0));
            using var connection = database.OpenConnection();
            Execute(connection, "PRAGMA foreign_keys=OFF;");
            using var transaction = connection.BeginTransaction();

            AssertColumns(connection, transaction, new SourceIndexStateRow
            {
                SourceId = "s1", Kind = "k2", Generation = "g3", SourceDigest = "d4", IdentityJson = "i5", Status = "t6",
                TokenizerVersion = "v7", AnchorVersion = "a8",
            }, ("SourceId", "s1"), ("Kind", "k2"), ("Generation", "g3"), ("SourceDigest", "d4"), ("IdentityJson", "i5"),
                ("Status", "t6"), ("TokenizerVersion", "v7"), ("AnchorVersion", "a8"));
            AssertColumns(connection, transaction, new SourcePassageRow
            {
                SourceId = "s1", PassageId = "p2", Locator = "l3", ContentHash = "h4", TotalPlaces = 5, EligiblePlaces = 4,
            }, ("SourceId", "s1"), ("PassageId", "p2"), ("Locator", "l3"), ("ContentHash", "h4"), ("TotalPlaces", 5L),
                ("EligiblePlaces", 4L));
            AssertColumns(connection, transaction, new SourceWordformRow
            {
                SourceId = "s1", WordformKey = "k2", WritingSystem = "w3", Normalized = "n4", Display = "d5", FieldWorksId = "f6",
            }, ("SourceId", "s1"), ("WordformKey", "k2"), ("WritingSystem", "w3"), ("Normalized", "n4"), ("Display", "d5"),
                ("FieldWorksId", "f6"));
            AssertColumns(connection, transaction, new SourceWordPlaceRow
            {
                SourceId = "s1", PassageId = "p2", Ordinal = 3, Anchor = "a4", Verse = "v5", Surface = "u6",
                WordformKey = "k7", ReadingKey = "r8", Signature = "g9", State = "t10",
            }, ("SourceId", "s1"), ("PassageId", "p2"), ("Ordinal", 3L), ("Anchor", "a4"), ("Verse", "v5"),
                ("Surface", "u6"), ("WordformKey", "k7"), ("ReadingKey", "r8"), ("Signature", "g9"), ("State", "t10"));
            AssertColumns(connection, transaction, new CorpusOccurrenceRow
            {
                ShardId = 11, Ordinal = 12, FormId = 13, Segment = 14, Word = 15, ByteOffset = 16, ByteLength = 17,
                Verse = "v18", Surface = "s19",
            }, ("ShardId", 11L), ("Ordinal", 12L), ("FormId", 13L), ("Segment", 14L), ("Word", 15L), ("ByteOffset", 16L),
                ("ByteLength", 17L), ("Verse", "v18"), ("Surface", "s19"));
            AssertColumns(connection, transaction, new CorpusFormRow { FormKey = "k1", WritingSystem = "w2", FormNfd = "n3" },
                ("FormKey", "k1"), ("WritingSystem", "w2"), ("FormNfd", "n3"));
            AssertColumns(connection, transaction, new CorpusDocumentRow
            {
                Generation = "g1", Ordinal = 2, DocumentId = "d3", Container = "c4", Position = 5, RawHash = "r6",
                TextHash = "t7", Metadata = "m8", ShardId = 9, Tokens = 10,
            }, ("Generation", "g1"), ("Ordinal", 2L), ("DocumentId", "d3"), ("Container", "c4"), ("Position", 5L),
                ("RawHash", "r6"), ("TextHash", "t7"), ("Metadata", "m8"), ("ShardId", 9L), ("Tokens", 10L));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void AssertColumns<TRow>(SqliteConnection connection, SqliteTransaction transaction, TRow row,
        params (string Column, object Expected)[] expected) where TRow : struct, IStoredRow
    {
        RowInserter.InsertBatched(connection, transaction, [row], 100);
        foreach (var (column, value) in expected)
        {
            using var read = connection.CreateCommand();
            read.Transaction = transaction;
            read.CommandText = $"SELECT {column} FROM {TRow.Table};";
            Assert.True(value.Equals(read.ExecuteScalar()), $"{TRow.Table}.{column} did not hold {value}.");
        }
    }
}
