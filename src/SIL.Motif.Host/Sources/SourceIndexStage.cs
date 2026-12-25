using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Host.Sources;

/// <summary>A disposable in-memory SQLite generation built without holding the project database's write lock.</summary>
public sealed class SourceIndexStage : IDisposable
{
    private SourceIndexStage(SqliteConnection connection, SourceIndexState state) { Connection = connection; State = state; }

    /// <summary>The private in-memory database containing this generation.</summary>
    internal SqliteConnection Connection { get; }

    /// <summary>The generation binding copied at publication.</summary>
    public SourceIndexState State { get; private set; }

    /// <summary>Enumerates and validates all rows into a private staging database.</summary>
    public static SourceIndexStage Create(SourceIndexState state, IEnumerable<SourcePassage> passages,
        IEnumerable<SourceWordform> wordforms, IEnumerable<SourceWordPlace> places)
    {
        using var builder = Begin(state);
        foreach (var row in passages) builder.AddPassage(row);
        foreach (var row in wordforms) builder.AddWordform(row);
        foreach (var row in places) builder.AddPlace(row);
        return builder.Complete(state.SourceDigest);
    }

    /// <summary>
    /// Opens a staging database that rows are appended to as they are produced, so a builder holds one Passage at a
    /// time. A previous published generation of the same project database may be named to copy unchanged Passages.
    /// </summary>
    public static Builder Begin(SourceIndexState state, string? previousDatabasePath = null) => new(state, previousDatabasePath);

    /// <summary>Appends rows to a staging database and seals it into a <see cref="SourceIndexStage"/>.</summary>
    public sealed class Builder : IDisposable
    {
        private readonly SourceIndexStage _stage;
        private readonly SqliteConnection _connection;
        // Once sealed, the stage owns this connection.
        private readonly SqliteTransaction _transaction;
        private readonly StageWriter _writer;
        private readonly bool _hasPrevious;
        private bool _completed;

        internal Builder(SourceIndexState state, string? previousDatabasePath)
        {
            state = state with { SourceId = state.SourceId.ToUpperInvariant() };
            _connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = ":memory:", Pooling = false, ForeignKeys = true }.ToString());
            _stage = new SourceIndexStage(_connection, state);
            try
            {
                _connection.Open();
                if (previousDatabasePath is not null)
                {
                    using var attach = _connection.CreateCommand();
                    attach.CommandText = "ATTACH DATABASE $path AS previous;";
                    attach.Parameters.AddWithValue("$path", previousDatabasePath);
                    attach.ExecuteNonQuery();
                    _hasPrevious = true;
                }
                _transaction = _connection.BeginTransaction();
                using (var schema = _connection.CreateCommand())
                {
                    schema.Transaction = _transaction;
                    schema.CommandText = MotifSchema.SourceIndexDdl;
                    schema.ExecuteNonQuery();
                }
                _writer = new StageWriter(_connection, _transaction);
                _writer.Insert(new SourceIndexStateRow
                {
                    SourceId = state.SourceId, Kind = state.Kind, Generation = state.Generation,
                    SourceDigest = state.SourceDigest, IdentityJson = state.IdentityJson, Status = state.Status,
                    TokenizerVersion = state.TokenizerVersion, AnchorVersion = state.AnchorVersion,
                });
            }
            catch { Dispose(); throw; }
        }

        /// <summary>Appends a Passage row; its places must follow.</summary>
        public void AddPassage(SourcePassage row) =>
            _writer.Insert(new SourcePassageRow
            {
                SourceId = _stage.State.SourceId, PassageId = row.PassageId, Locator = row.Locator,
                ContentHash = row.ContentHash, TotalPlaces = row.TotalPlaces, EligiblePlaces = row.EligiblePlaces,
            });

        /// <summary>Appends a wordform; a key already staged is kept as it is.</summary>
        public void AddWordform(SourceWordform row) =>
            _writer.Insert(new SourceWordformRow
            {
                SourceId = _stage.State.SourceId, WordformKey = row.WordformKey, WritingSystem = row.WritingSystem,
                Normalized = row.Normalized, Display = row.Display, FieldWorksId = row.FieldWorksId,
            }, "INSERT OR IGNORE");

        /// <summary>Appends one place of an already appended Passage.</summary>
        public void AddPlace(SourceWordPlace row) =>
            _writer.Insert(new SourceWordPlaceRow
            {
                SourceId = _stage.State.SourceId, PassageId = row.PassageId, Ordinal = row.Ordinal, Anchor = row.Anchor,
                Verse = row.Verse, Surface = row.Surface, WordformKey = row.WordformKey, ReadingKey = row.ReadingKey,
                Signature = row.Signature, State = row.State,
            });

        /// <summary>
        /// Copies one Passage, its places and their wordforms from the previous generation, when that generation still
        /// holds exactly the expected passage and place count. Returns false and stages nothing otherwise.
        /// </summary>
        public bool TryCopyPassage(SourcePassage expected)
        {
            if (!_hasPrevious) return false;
            var source = _stage.State.SourceId;
            using (var count = Command("SELECT (SELECT COUNT(*) FROM previous.SourceWordPlaces WHERE SourceId=$s AND PassageId=$p) AS PlaceCount," +
                "(SELECT COUNT(*) FROM previous.SourcePassages WHERE SourceId=$s AND PassageId=$p AND ContentHash=$h " +
                "AND TotalPlaces=$t AND EligiblePlaces=$e) AS PassageCount;", source, expected))
            using (var reader = count.ExecuteReader())
            {
                if (!reader.Read()) return false;
                var counts = new NamedColumns(reader);
                if (counts.Int("PlaceCount") != expected.TotalPlaces || counts.Int("PassageCount") != 1) return false;
            }
            Run("INSERT INTO SourcePassages SELECT * FROM previous.SourcePassages WHERE SourceId=$s AND PassageId=$p;", source, expected);
            Run("INSERT OR IGNORE INTO SourceWordforms SELECT * FROM previous.SourceWordforms WHERE SourceId=$s AND WordformKey IN " +
                "(SELECT WordformKey FROM previous.SourceWordPlaces WHERE SourceId=$s AND PassageId=$p);", source, expected);
            Run("INSERT INTO SourceWordPlaces SELECT * FROM previous.SourceWordPlaces WHERE SourceId=$s AND PassageId=$p;", source, expected);
            return true;
        }

        /// <summary>Validates counts, records the Source digest and seals the staging database.</summary>
        public SourceIndexStage Complete(string sourceDigest, string? identityJson = null)
        {
            using (var update = _connection.CreateCommand())
            {
                update.Transaction = _transaction;
                update.CommandText = identityJson is null
                    ? "UPDATE SourceIndexState SET SourceDigest=$digest;"
                    : "UPDATE SourceIndexState SET SourceDigest=$digest, IdentityJson=$identity;";
                update.Parameters.AddWithValue("$digest", sourceDigest);
                if (identityJson is not null) update.Parameters.AddWithValue("$identity", identityJson);
                update.ExecuteNonQuery();
            }
            using (var validate = _connection.CreateCommand())
            {
                validate.Transaction = _transaction;
                validate.CommandText = "SELECT 1 FROM SourcePassages p LEFT JOIN " +
                    "(SELECT SourceId, PassageId, COUNT(*) AS Total FROM SourceWordPlaces GROUP BY SourceId, PassageId) w " +
                    "ON w.SourceId=p.SourceId AND w.PassageId=p.PassageId WHERE p.TotalPlaces<>COALESCE(w.Total,0) LIMIT 1;";
                if (validate.ExecuteScalar() is not null)
                    throw new InvalidDataException("A Source Passage count does not match its indexed places.");
            }
            _transaction.Commit();
            _stage.State = identityJson is null
                ? _stage.State with { SourceDigest = sourceDigest }
                : _stage.State with { SourceDigest = sourceDigest, IdentityJson = identityJson };
            _completed = true;
            Dispose();
            return _stage;
        }

        /// <summary>Abandons an unfinished staging database.</summary>
        public void Dispose()
        {
            _writer?.Dispose();
            _transaction?.Dispose();
            if (!_completed) _connection.Dispose();
        }

        private void Execute(string sql)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private SqliteCommand Command(string sql, string source, SourcePassage passage)
        {
            var command = _connection.CreateCommand();
            command.Transaction = _transaction;
            command.CommandText = sql;
            command.Parameters.AddWithValue("$s", source);
            command.Parameters.AddWithValue("$p", passage.PassageId);
            if (sql.Contains("$h", StringComparison.Ordinal))
            {
                command.Parameters.AddWithValue("$h", passage.ContentHash);
                command.Parameters.AddWithValue("$t", passage.TotalPlaces);
                command.Parameters.AddWithValue("$e", passage.EligiblePlaces);
            }
            return command;
        }

        private void Run(string sql, string source, SourcePassage passage)
        {
            using var command = Command(sql, source, passage);
            command.ExecuteNonQuery();
        }
    }

    private sealed class StageWriter(SqliteConnection connection, SqliteTransaction transaction) : IDisposable
    {
        private readonly Dictionary<string, IDisposable> _statements = new(StringComparer.Ordinal);

        public void Insert<TRow>(TRow row, string verb = "INSERT") where TRow : struct, IStoredRow
        {
            var cacheKey = verb + " " + TRow.Table;
            if (!_statements.TryGetValue(cacheKey, out var cached))
            {
                cached = new RowInserter.Statement<TRow>(connection, verb) { Transaction = transaction };
                _statements.Add(cacheKey, cached);
            }
            ((RowInserter.Statement<TRow>)cached).Run(row);
        }

        public void Dispose()
        {
            foreach (var statement in _statements.Values) statement.Dispose();
        }
    }

    /// <summary>Frees the staged generation after publication or abandonment.</summary>
    public void Dispose() => Connection.Dispose();
}
