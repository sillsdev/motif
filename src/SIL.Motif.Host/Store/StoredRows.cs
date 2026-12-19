using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>Receives one row's columns, each as a name together with its value.</summary>
internal interface IRowSink
{
    void Put(string column, object? value);

    /// <summary>A column holding the hash of a payload that is stored once in its own table.</summary>
    void PutPayload(string column, StoredPayload? payload);
}

/// <summary>A row of one table; <see cref="Write"/> is the only place its columns are named, each beside its value.</summary>
internal interface IStoredRow
{
    static abstract string Table { get; }

    void Write(IRowSink sink);
}

/// <summary>Bytes that a row stores as their SHA-256 hash, with the bytes kept once in a payload table.</summary>
internal sealed class StoredPayload
{
    public StoredPayload(byte[] bytes)
    {
        Bytes = bytes;
        Hash = SHA256.HashData(bytes);
    }

    private StoredPayload(byte[] hash, bool _)
    {
        Bytes = [];
        Hash = hash;
    }

    /// <summary>Wraps an existing 32-byte payload hash for compaction without re-inserting or decompressing bytes.</summary>
    public static StoredPayload FromExistingHash(byte[] hash) => new(hash, true);

    public const int DefaultMaxDecompressedBytes = 128 * 1024 * 1024;

    public static byte[] CompressBytes(byte[] rawBytes)
    {
        using var buffer = new MemoryStream();
        using (var compressed = new System.IO.Compression.BrotliStream(
            buffer, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            compressed.Write(rawBytes);
        return buffer.ToArray();
    }

    public static (byte[] Hash, byte[] Payload, string Digest) CompressWithDigest(byte[] rawBytes)
    {
        var rawDigest = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
        var payload = CompressBytes(rawBytes);
        return (SHA256.HashData(payload), payload, rawDigest);
    }

    public static byte[] DecompressBounded(Stream source, int maxBytes = DefaultMaxDecompressedBytes)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        using var output = new MemoryStream();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            long total = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException($"Compressed payload exceeds the {maxBytes}-byte decompressed limit.");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static byte[] DecompressBytes(byte[] compressedBytes, int maxBytes = DefaultMaxDecompressedBytes)
    {
        using var input = new MemoryStream(compressedBytes, writable: false);
        using var decompressed = new System.IO.Compression.BrotliStream(input, System.IO.Compression.CompressionMode.Decompress);
        return DecompressBounded(decompressed, maxBytes);
    }

    public byte[] Bytes { get; }

    public byte[] Hash { get; }

    public string Key => Convert.ToHexString(Hash);

    public static bool SameBytes(StoredPayload? left, StoredPayload? right) =>
        left is null ? right is null : right is not null && left.Bytes.AsSpan().SequenceEqual(right.Bytes);
}

/// <summary>Inserts typed rows with prepared statements, one statement per batch of rows.</summary>
internal static class RowInserter
{
    /// <summary>Inserts the rows as batches of <paramref name="rowsPerStatement"/> per prepared statement.</summary>
    public static void InsertBatched<TRow>(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<TRow> rows, int rowsPerStatement, string suffix = "") where TRow : struct, IStoredRow
    {
        // The full-batch statement is compiled once and re-run; a shorter remainder gets its own statement.
        var fullBatches = rows.Count / rowsPerStatement;
        var remainder = rows.Count % rowsPerStatement;
        if (fullBatches > 0)
        {
            using var statement = new Statement<TRow>(connection, "INSERT", suffix, rowsPerStatement) { Transaction = transaction };
            for (var batch = 0; batch < fullBatches; batch++) statement.Run(rows, batch * rowsPerStatement);
        }
        if (remainder > 0)
        {
            using var statement = new Statement<TRow>(connection, "INSERT", suffix, remainder) { Transaction = transaction };
            statement.Run(rows, fullBatches * rowsPerStatement);
        }
    }

    private static string[] ColumnsOf<TRow>() where TRow : struct, IStoredRow
    {
        var names = new NameSink();
        default(TRow).Write(names);
        return names.Names.ToArray();
    }

    /// <summary>True when two rows write equal values, apart from the named columns (ids that differ by design).</summary>
    public static bool SameValues<TRow>(in TRow left, in TRow right, params string[] ignoring) where TRow : struct, IStoredRow
    {
        var first = new ValueSink(ignoring);
        var second = new ValueSink(ignoring);
        left.Write(first);
        right.Write(second);
        if (first.Values.Count != second.Values.Count) return false;
        for (var index = 0; index < first.Values.Count; index++)
        {
            var (a, b) = (first.Values[index], second.Values[index]);
            if (a is byte[] bytes ? b is not byte[] other || !bytes.AsSpan().SequenceEqual(other) : !Equals(a, b)) return false;
        }
        return true;
    }

    private sealed class ValueSink(string[] ignoring) : IRowSink
    {
        public List<object?> Values { get; } = [];

        public void Put(string column, object? value)
        {
            if (Array.IndexOf(ignoring, column) < 0) Values.Add(value);
        }

        public void PutPayload(string column, StoredPayload? payload) => Put(column, payload?.Bytes);
    }

    private sealed class NameSink : IRowSink
    {
        public List<string> Names { get; } = [];

        public void Put(string column, object? value) => Names.Add(column);

        public void PutPayload(string column, StoredPayload? payload) => Names.Add(column);
    }

    private sealed class BindSink(SqliteParameterCollection parameters, string[] names) : IRowSink
    {
        private int _next;

        public void Begin(int firstParameter) => _next = firstParameter;

        // A row that wrote fewer or more columns than the statement has would shift every later value.
        public void EndRow(int row)
        {
            if (_next != (row + 1) * names.Length)
                throw new InvalidOperationException("A row wrote a different number of columns than its table's statement.");
        }

        public void Put(string column, object? value)
        {
            var index = _next++;
            if (index >= parameters.Count || !string.Equals(names[index % names.Length], column, StringComparison.Ordinal))
                throw new InvalidOperationException($"A row wrote column '{column}' where the statement expects another.");
            parameters[index].Value = value ?? DBNull.Value;
        }

        public void PutPayload(string column, StoredPayload? payload) => Put(column, payload?.Hash);
    }

    /// <summary>An INSERT of a fixed number of rows of one type, prepared once and run once per batch.</summary>
    public sealed class Statement<TRow> : IDisposable where TRow : struct, IStoredRow
    {
        private readonly SqliteCommand _command;
        private readonly string[] _names = ColumnsOf<TRow>();
        private readonly BindSink _sink;
        private readonly int _rows;
        private bool _prepared;

        public Statement(SqliteConnection connection, string verb, string suffix = "", int rows = 1)
        {
            _rows = rows;
            _command = connection.CreateCommand();
            var sql = new StringBuilder(verb).Append(" INTO ").Append(TRow.Table).Append(" (").AppendJoin(", ", _names)
                .Append(") VALUES ");
            for (var row = 0; row < rows; row++)
            {
                sql.Append(row == 0 ? "(" : ", (");
                for (var column = 0; column < _names.Length; column++)
                {
                    var name = "$p" + (row * _names.Length + column).ToString(CultureInfo.InvariantCulture);
                    sql.Append(column == 0 ? name : ", " + name);
                    _command.Parameters.Add(_command.CreateParameter()).ParameterName = name;
                }
                sql.Append(')');
            }
            _command.CommandText = sql.Append(suffix).Append(';').ToString();
            _sink = new BindSink(_command.Parameters, _names);
        }

        public SqliteTransaction? Transaction
        {
            get => _command.Transaction;
            set => _command.Transaction = value;
        }

        /// <summary>Runs the statement for <see cref="_rows"/> rows starting at <paramref name="start"/>.</summary>
        public void Run(IReadOnlyList<TRow> rows, int start)
        {
            Bind(rows, start);
            Prepare();
            _command.ExecuteNonQuery();
        }

        /// <summary>Runs the one-row statement and returns the first column it returns, as for RETURNING.</summary>
        public object? RunScalar(in TRow row)
        {
            BindOne(row);
            Prepare();
            return _command.ExecuteScalar();
        }

        public void Run(in TRow row)
        {
            BindOne(row);
            Prepare();
            _command.ExecuteNonQuery();
        }

        private void BindOne(in TRow row)
        {
            _sink.Begin(0);
            row.Write(_sink);
            _sink.EndRow(0);
        }

        private void Bind(IReadOnlyList<TRow> rows, int start)
        {
            _sink.Begin(0);
            for (var row = 0; row < _rows; row++)
            {
                rows[start + row].Write(_sink);
                _sink.EndRow(row);
            }
        }

        private void Prepare()
        {
            if (_prepared) return;
            _command.Prepare();
            _prepared = true;
        }

        public void Dispose() => _command.Dispose();
    }
}
