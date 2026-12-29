using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Commands.Catalog;

/// <summary>Where the list keeps what it made from a stored document, under a hash of that document.</summary>
internal interface ISummaries
{
    /// <summary>The summary made from the text with this hash, or null when none can be trusted.</summary>
    T? Find<T>(string table, string id, byte[] source) where T : class;

    /// <summary>Keeps a summary; one that cannot be kept is made again by a later list.</summary>
    void Put<T>(string table, string id, byte[] source, T summary);

    /// <summary>Drops the summaries of what the store no longer holds.</summary>
    void Keep(string table, IReadOnlySet<string> ids);
}

/// <summary>
/// What <c>motif proposals</c> keeps about stored documents so that it need not read them again, in a file of its
/// own beside the store. Everything in it can be made again from the store, and only the list reads it.
/// </summary>
/// <remarks>
/// A summary is used only while the SHA-256 of the text it was made from and the build that made it are unchanged, so
/// a writer that knows nothing of this file cannot leave it wrong. The file is not part of the store: a build that
/// predates it opens the store as before. A file that cannot be read or written costs time, never an answer.
/// </remarks>
internal sealed class ProposalSummaries : ISummaries
{
    internal const string Proposals = "ProposalSummaries";
    internal const string Trials = "TrialSummaries";

    /// <summary>The builds of the assemblies whose rules decide what a summary holds.</summary>
    private static readonly string Build = string.Join('.', new[]
        {
            typeof(ProposalSummaries), typeof(ProposalJsonParser), typeof(OperationRegistryBootstrap),
            typeof(TrialJobInput),
        }.Select(type => type.Module.ModuleVersionId.ToString("N")));

    private readonly string _path;
    private readonly Dictionary<string, Dictionary<string, Row>> _stored = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Table, string Id), Row?> _changes = [];

    private sealed record Row(byte[] Source, string Build, byte[] Payload, byte[] Check);

    public ProposalSummaries(string storePath) => _path = PathFor(storePath);

    internal static string PathFor(string storePath) => storePath + ".summaries";

    public static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    /// <summary>The SHA-256 of one stored value, read in pieces so a large document is never held.</summary>
    public static byte[] Hash(SqliteConnection store, string table, string column, long rowId)
    {
        using var blob = new SqliteBlob(store, table, column, rowId, readOnly: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 17);
        try
        {
            for (int read; (read = blob.Read(buffer, 0, buffer.Length)) > 0;) hash.AppendData(buffer, 0, read);
            return hash.GetHashAndReset();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public T? Find<T>(string table, string id, byte[] source) where T : class
    {
        if (!Stored(table).TryGetValue(id, out var row) || row.Build != Build || !row.Source.SequenceEqual(source) ||
            !row.Check.SequenceEqual(CheckOf(id, row.Source, row.Payload)))
            return null;
        try
        {
            using var unpacked = new BrotliStream(new MemoryStream(row.Payload), CompressionMode.Decompress);
            return JsonSerializer.Deserialize<T>(unpacked);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Put<T>(string table, string id, byte[] source, T summary)
    {
        using var packed = new MemoryStream();
        using (var brotli = new BrotliStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            JsonSerializer.Serialize(brotli, summary);
        var payload = packed.ToArray();
        _changes[(table, id)] = new Row(source, Build, payload, CheckOf(id, source, payload));
        Save();
    }

    public void Keep(string table, IReadOnlySet<string> ids)
    {
        foreach (var id in Stored(table).Keys)
            if (!ids.Contains(id)) _changes[(table, id)] = null;
        Save();
    }

    // Saved as each summary is made, so a list that does not finish leaves the next one less to do.
    private void Save()
    {
        if (_changes.Count == 0) return;
        try
        {
            using var connection = Open(SqliteOpenMode.ReadWriteCreate);
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = string.Concat(new[] { Proposals, Trials }.Select(table =>
                $"CREATE TABLE IF NOT EXISTS {table} (Id TEXT PRIMARY KEY, Source BLOB, Build TEXT, Payload BLOB, " +
                "Hash BLOB) WITHOUT ROWID;"));
            command.ExecuteNonQuery();
            foreach (var ((table, id), row) in _changes)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("$id", id);
                if (row is null) command.CommandText = $"DELETE FROM {table} WHERE Id = $id;";
                else
                {
                    command.CommandText = $"REPLACE INTO {table} VALUES ($id, $source, $build, $payload, $check);";
                    command.Parameters.AddWithValue("$source", row.Source);
                    command.Parameters.AddWithValue("$build", row.Build);
                    command.Parameters.AddWithValue("$payload", row.Payload);
                    command.Parameters.AddWithValue("$check", row.Check);
                }
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        catch (SqliteException exception)
        {
            DiscardIfDamaged(exception);
        }
        _changes.Clear();
    }

    private Dictionary<string, Row> Stored(string table)
    {
        if (_stored.TryGetValue(table, out var rows)) return rows;
        rows = _stored[table] = new Dictionary<string, Row>(StringComparer.Ordinal);
        if (!File.Exists(_path)) return rows;
        try
        {
            using var connection = Open(SqliteOpenMode.ReadOnly);
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT Id, Source, Build, Payload, Hash FROM {table};";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                if (reader[1] is byte[] source && reader[2] is string build && reader[3] is byte[] payload &&
                    reader[4] is byte[] check)
                    rows[reader.GetString(0)] = new Row(source, build, payload, check);
        }
        catch (Exception exception) when (exception is SqliteException or InvalidOperationException or
            InvalidCastException)
        {
            rows.Clear();
            if (exception is SqliteException sqlite) DiscardIfDamaged(sqlite);
        }
        return rows;
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Mode = mode, Pooling = false, DefaultTimeout = 1,
        }.ToString());
        try
        {
            connection.Open();
            // A torn write is found by the row hashes or by SQLite, and the file is then made again.
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA synchronous = OFF;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // SQLITE_CORRUPT and SQLITE_NOTADB; a busy or unwritable file is left alone.
    private void DiscardIfDamaged(SqliteException exception)
    {
        if (exception.SqliteErrorCode is not (11 or 26)) return;
        try { File.Delete(_path); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }

    private static byte[] CheckOf(string id, byte[] source, byte[] payload) =>
        SHA256.HashData([.. Encoding.UTF8.GetBytes(id), .. source, .. payload]);
}
