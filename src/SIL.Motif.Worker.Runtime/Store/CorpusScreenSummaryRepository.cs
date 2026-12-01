using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>One stored corpus screen: what identifies it, and the summary document it holds.</summary>
/// <param name="GrammarKind">How the grammar identity was made.</param>
/// <param name="GrammarDigest">The grammar identity.</param>
/// <param name="CorpusDigest">The digest of the word types and frequencies screened.</param>
/// <param name="Backend">What produced the screen.</param>
/// <param name="ParserIdentity">The parser build.</param>
/// <param name="BaselineDigest">The semantic digest of the current Baseline when it was made, or null.</param>
/// <param name="TakenUtc">When it was made, ISO 8601 UTC.</param>
/// <param name="SummaryJson">The summary the caller serialized.</param>
public sealed record StoredCorpusScreen(string GrammarKind, string GrammarDigest, string CorpusDigest, string Backend,
    string ParserIdentity, string? BaselineDigest, string TakenUtc, string SummaryJson);

/// <summary>
/// The corpus screens of one store. A screen of the same grammar, corpus, backend and parser build replaces the last one, so
/// the history holds one row per measurement. This class owns the rows; what a summary says lives in <c>CorpusScreen</c>.
/// </summary>
public sealed class CorpusScreenSummaryRepository(MotifDatabase database)
{
    /// <summary>The most screens one store keeps; a write past it removes the oldest.</summary>
    public const int Capacity = 200;

    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>Writes the screen, replacing a screen with the same identity.</summary>
    public void Record(StoredCorpusScreen screen)
    {
        ArgumentNullException.ThrowIfNull(screen);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO CorpusScreenSummaries
                (GrammarKind, GrammarDigest, CorpusDigest, Backend, ParserIdentity, BaselineDigest, TakenUtc, SummaryJson)
            VALUES ($kind, $grammar, $corpus, $backend, $parser, $baseline, $taken, $json)
            ON CONFLICT (GrammarKind, GrammarDigest, CorpusDigest, Backend, ParserIdentity) DO UPDATE SET
                BaselineDigest = excluded.BaselineDigest, TakenUtc = excluded.TakenUtc, SummaryJson = excluded.SummaryJson;
            """;
        command.Parameters.AddWithValue("$kind", screen.GrammarKind);
        command.Parameters.AddWithValue("$grammar", screen.GrammarDigest);
        command.Parameters.AddWithValue("$corpus", screen.CorpusDigest);
        command.Parameters.AddWithValue("$backend", screen.Backend);
        command.Parameters.AddWithValue("$parser", screen.ParserIdentity);
        command.Parameters.AddWithValue("$baseline", (object?)screen.BaselineDigest ?? DBNull.Value);
        command.Parameters.AddWithValue("$taken", screen.TakenUtc);
        command.Parameters.AddWithValue("$json", screen.SummaryJson);
        command.ExecuteNonQuery();
        using var evict = connection.CreateCommand();
        evict.Transaction = transaction;
        evict.CommandText = """
            DELETE FROM CorpusScreenSummaries WHERE SummaryId NOT IN
                (SELECT SummaryId FROM CorpusScreenSummaries ORDER BY TakenUtc DESC, SummaryId DESC LIMIT $capacity);
            """;
        evict.Parameters.AddWithValue("$capacity", Capacity);
        evict.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>The stored screens, newest first, at most <paramref name="limit"/>; a seek on the time index.</summary>
    public IReadOnlyList<StoredCorpusScreen> List(int limit)
    {
        using var connection = _database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT GrammarKind, GrammarDigest, CorpusDigest, Backend, ParserIdentity, BaselineDigest, TakenUtc, SummaryJson
            FROM CorpusScreenSummaries ORDER BY TakenUtc DESC, SummaryId DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", Math.Max(1, limit));
        using var reader = command.ExecuteReader();
        var rows = new List<StoredCorpusScreen>();
        while (reader.Read())
            rows.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetString(6), reader.GetString(7)));
        return rows;
    }
}
