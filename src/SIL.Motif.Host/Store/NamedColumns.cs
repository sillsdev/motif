using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

// Reads a result row by column name; the names are resolved once per reader, not per row.
internal sealed class NamedColumns(SqliteDataReader reader)
{
    private readonly Dictionary<string, int> _ordinals = Resolve(reader);

    private static Dictionary<string, int> Resolve(SqliteDataReader reader)
    {
        var ordinals = new Dictionary<string, int>(reader.FieldCount, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < reader.FieldCount; index++)
            if (!ordinals.TryAdd(reader.GetName(index), index))
                throw new InvalidOperationException($"The query returns column '{reader.GetName(index)}' twice; alias one.");
        return ordinals;
    }

    private int At(string column) => _ordinals.TryGetValue(column, out var index)
        ? index : throw new InvalidOperationException($"The query returned no column '{column}'.");

    public bool IsNull(string column) => reader.IsDBNull(At(column));

    public string String(string column) => reader.GetString(At(column));

    public string? OptionalString(string column) { var at = At(column); return reader.IsDBNull(at) ? null : reader.GetString(at); }

    public int Int(string column) => reader.GetInt32(At(column));

    public int? OptionalInt(string column) { var at = At(column); return reader.IsDBNull(at) ? null : reader.GetInt32(at); }

    public long Long(string column) => reader.GetInt64(At(column));

    public long? OptionalLong(string column) { var at = At(column); return reader.IsDBNull(at) ? null : reader.GetInt64(at); }

    public bool Bool(string column) => reader.GetBoolean(At(column));

    public object Value(string column) => reader.GetValue(At(column));
}
