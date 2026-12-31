using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// How every word of one list stood under one grammar, parser build and pair of limits: one character per word in list
/// order. It holds no word, so it is small and can outlive the Assessments it was composed from.
/// </summary>
/// <param name="List">The hash of the word list and its counts.</param>
/// <param name="Grammar">The grammar digest the words stand under.</param>
/// <param name="Parser">The sha256 of the parser build.</param>
/// <param name="WorkLimit">The per-word parser work limit, null when unbounded.</param>
/// <param name="TimeLimitMs">The per-word time limit, null when it had none.</param>
/// <param name="AppliesSinceWholeList">Applies composed since every word was last parsed.</param>
/// <param name="Words">One <see cref="CoverageWord"/> per word of the list.</param>
public sealed record CoverageState(string List, string Grammar, string Parser, long? WorkLimit, int? TimeLimitMs,
    int AppliesSinceWholeList, string Words);

/// <summary>The characters of <see cref="CoverageState.Words"/>.</summary>
public static class CoverageWord
{
    /// <summary>Parsed with one reading.</summary>
    public const char Parsed = 'a';

    /// <summary>Parsed with two or more readings.</summary>
    public const char Doubled = 'd';

    /// <summary>Not parsed.</summary>
    public const char Unparsed = 'n';

    /// <summary>Stopped at the parser work limit.</summary>
    public const char Stopped = 'i';

    /// <summary>Stopped at a time or memory limit, so the same grammar may answer differently on another run.</summary>
    public const char StoppedByClock = 't';

    /// <summary>Skipped by the parser.</summary>
    public const char Skipped = 's';
}

/// <summary>
/// Keeps <see cref="CoverageState"/>s among the content-addressed payloads, named by the Apply events that recorded them.
/// The newest <see cref="Kept"/> survive every clean-up, so an undo can go back to an earlier grammar's state.
/// </summary>
public static class CoverageStateStore
{
    /// <summary>How many of the newest states are kept.</summary>
    public const int Kept = 8;

    /// <summary>The hashes of the states that clean-up must keep, as one column of blobs.</summary>
    internal static readonly string HeldHashes =
        "SELECT unhex(State) FROM (SELECT json_extract(EventJson, '$.coverageState') AS State FROM ProgressEvents " +
        $"WHERE json_extract(EventJson, '$.coverageState') IS NOT NULL ORDER BY EventId DESC LIMIT {Kept})";

    /// <summary>The bytes to keep for <paramref name="state"/> and the key an event names them by.</summary>
    public static (string Key, byte[] Payload) Encode(CoverageState state)
    {
        using var buffer = new MemoryStream();
        using (var zip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(zip, state);
        var payload = buffer.ToArray();
        return (Convert.ToHexStringLower(SHA256.HashData(payload)), payload);
    }

    /// <summary>Writes the state inside the caller's transaction; a state already held is left as it is.</summary>
    public static void Write(SqliteConnection connection, SqliteTransaction transaction, string key, byte[] payload)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR IGNORE INTO AssessmentWordPayloads (Hash, Payload) VALUES ($hash, $payload);";
        command.Parameters.AddWithValue("$hash", Convert.FromHexString(key));
        command.Parameters.AddWithValue("$payload", payload);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The states the newest events name, newest first; <paramref name="lost"/> counts those named but no longer held,
    /// as after a store upgrade, which keeps the events and drops the saved results.
    /// </summary>
    public static IReadOnlyList<CoverageState> Read(SqliteConnection connection, out int lost)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT p.Payload FROM (SELECT EventId, json_extract(EventJson, '$.coverageState') AS State " +
            "FROM ProgressEvents WHERE json_extract(EventJson, '$.coverageState') IS NOT NULL " +
            $"ORDER BY EventId DESC LIMIT {Kept}) e LEFT JOIN AssessmentWordPayloads p ON p.Hash = unhex(e.State) " +
            "ORDER BY e.EventId DESC;";
        using var reader = command.ExecuteReader();
        var states = new List<CoverageState>();
        lost = 0;
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) { lost++; continue; }
            using var zip = new GZipStream(new MemoryStream((byte[])reader[0]), CompressionMode.Decompress);
            states.Add(JsonSerializer.Deserialize<CoverageState>(zip)!);
        }
        return states;
    }
}
