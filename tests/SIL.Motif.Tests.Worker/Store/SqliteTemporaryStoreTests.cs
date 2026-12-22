using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Store;

public sealed class SqliteTemporaryStoreTests : IDisposable
{
    private const long Memory = 2;

    private readonly string _root = MachineScope.UniqueScratch("motif-temp-store-");
    private readonly string _path;
    private readonly MotifDatabase _database;

    public SqliteTemporaryStoreTests()
    {
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "project.motif.db");
        _database = MotifDatabase.OpenOwned(_path,
            new ProjectLocator(Path.Combine(_root, "project.fwdata"), "project"), MotifSchema.CurrentSchema, new Version(1, 0));
    }

    public void Dispose()
    {
        _database.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void EveryOpenKeepsTemporaryDataInMemory()
    {
        using (var first = _database.OpenConnection())
        {
            Assert.Equal(Memory, Number(first, "PRAGMA temp_store;"));
            Execute(first, "PRAGMA temp_store = FILE;");
        }

        using var reopened = _database.OpenConnection();
        Assert.Equal(Memory, Number(reopened, "PRAGMA temp_store;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactionLeavesTemporaryDataInMemoryWhetherOrNotItSucceeds(bool blocked)
    {
        using var connection = _database.OpenConnection();
        Execute(connection, "CREATE TABLE Bulk (Value BLOB); INSERT INTO Bulk VALUES (zeroblob(40000000)); DELETE FROM Bulk;");
        using var other = _database.OpenConnection();
        if (blocked) Execute(other, "BEGIN IMMEDIATE;");

        var compacted = StoreCompaction.CompactWhenWorthwhile(connection, _path);

        Assert.Equal(!blocked, compacted);
        Assert.Equal(Memory, Number(connection, "PRAGMA temp_store;"));
        if (blocked) Execute(other, "ROLLBACK;");
    }

    [Fact]
    public void ReadingWordsNeverSortsTheirPayloads()
    {
        var statements = Enum.GetValues<AssessmentRepository.WordProjection>().Select(AssessmentRepository.WordReadSql)
            .Append(AssessmentRepository.CompactHopSql)
            .Append(AssessmentRepository.TimeoutHopSql)
            .Append(AssessmentRepository.BaselineBudgetSql);
        using var connection = _database.OpenConnection();
        foreach (var sql in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            command.Parameters.AddWithValue("$id", "assessment");
            command.Parameters.AddWithValue("$forms", DBNull.Value);
            using var reader = command.ExecuteReader();
            while (reader.Read())
                Assert.NotEqual("USE TEMP B-TREE FOR ORDER BY", reader.GetString(3));
        }
    }

    private static long Number(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
