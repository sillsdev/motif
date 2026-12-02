using System.Text.Json;
using Microsoft.Data.Sqlite;
using SIL.LCModel;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Resolves, when a Baseline is published, what the MSAs declare for every Regression Selection word (Dormant included), so a
/// read never opens a Baseline cache. The resolve runs before the publish transaction; the write rides in it.
/// </summary>
public static class RegressionObjectsPublish
{
    /// <summary>What <see cref="Prepare"/> found for one word: its new derived-objects JSON.</summary>
    public sealed record Row(string Word, string DerivedJson);

    /// <summary>Resolves each word's recorded morphemes against <paramref name="cache"/>; <paramref name="publishId"/> names this publish.</summary>
    public static IReadOnlyList<Row> Prepare(MotifDatabase database, LcmCache cache, string publishId)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Word, GrammarObjectsJson, DerivedObjectsJson FROM RegressionWords;";
        var rows = new List<Row>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var recorded = JsonSerializer.Deserialize<string[]>(reader.GetString(1))!;
            var previous = JsonSerializer.Deserialize<RegressionDerivedSource[]>(reader.GetString(2))!;
            rows.Add(new Row(reader.GetString(0),
                JsonSerializer.Serialize(RegressionObjectResolver.Derive(cache, recorded, previous, publishId))));
        }
        return rows;
    }

    /// <summary>Stores the prepared rows inside the publish transaction.</summary>
    internal static void Write(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<Row> rows)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE RegressionWords SET DerivedObjectsJson = $json WHERE Word = $word;";
        var word = command.Parameters.Add("$word", SqliteType.Text);
        var json = command.Parameters.Add("$json", SqliteType.Text);
        foreach (var row in rows)
        {
            word.Value = row.Word;
            json.Value = row.DerivedJson;
            command.ExecuteNonQuery();
        }
    }
}
