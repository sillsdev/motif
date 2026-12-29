using Microsoft.Data.Sqlite;
using SIL.Motif.Host.Parser;

namespace SIL.Motif.Worker.Store;

/// <summary>The one way from an Assessment to its stored words: its layer, read by <see cref="WordLayers"/>.</summary>
internal static class WordReader
{
    /// <summary>The Assessment's layer, or null when it holds no words.</summary>
    /// <exception cref="InvalidDataException">The Assessment is not stored.</exception>
    public static long? LayerOf(SqliteConnection connection, SqliteTransaction? transaction, string assessmentId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT LayerId FROM Assessments WHERE AssessmentId = $id;";
        command.Parameters.AddWithValue("$id", assessmentId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException($"Assessment '{assessmentId}' is missing.");
        return reader.IsDBNull(0) ? null : reader.GetInt64(0);
    }

    /// <summary>The Assessment's words, or those of <paramref name="wordForms"/> it holds, in its own order.</summary>
    public static List<AssessedWord> Read(SqliteConnection connection, SqliteTransaction? transaction,
        string assessmentId, IReadOnlySet<string>? wordForms = null,
        AssessmentRepository.WordProjection projection = AssessmentRepository.WordProjection.Full)
    {
        RepositoryReadCounters.QueryExecuted();
        if (LayerOf(connection, transaction, assessmentId) is not { } layer) return [];
        var words = WordLayers.Read(connection, transaction, layer, wordForms is null ? null : [.. wordForms],
            layerOrder: true);
        for (var i = 0; i < words.Count; i++)
        {
            RepositoryReadCounters.RecordDeserialized();
            words[i] = Project(words[i], projection);
        }

        return words;
    }

    /// <summary>
    /// The morphology of those of <paramref name="wordForms"/> the Assessment holds, decoded a batch at a time so that
    /// a whole corpus is never held as full words at once.
    /// </summary>
    public static IEnumerable<AssessedWord> StreamMorphology(SqliteConnection connection, SqliteTransaction? transaction,
        string assessmentId, IReadOnlySet<string> wordForms)
    {
        RepositoryReadCounters.QueryExecuted();
        if (LayerOf(connection, transaction, assessmentId) is not { } layer) yield break;
        foreach (var batch in WordLayers.ReadBatches(connection, transaction, layer, [.. wordForms], layerOrder: true))
            foreach (var word in batch)
            {
                RepositoryReadCounters.RecordDeserialized();
                yield return Project(word, AssessmentRepository.WordProjection.MorphologyOnly);
            }
    }

    /// <summary>The chain's winning raw rows for <paramref name="wordForms"/> (or every word when null), without decoding morphs or judgements.</summary>
    public static Dictionary<string, WordLayers.RawRow> ReadRaw(SqliteConnection connection, SqliteTransaction? transaction,
        string assessmentId, IReadOnlySet<string>? wordForms = null)
    {
        RepositoryReadCounters.QueryExecuted();
        return LayerOf(connection, transaction, assessmentId) is { } layer
            ? WordLayers.ReadRaw(connection, transaction, layer, wordForms)
            : new Dictionary<string, WordLayers.RawRow>(StringComparer.Ordinal);
    }

    /// <summary>What the rows of the Assessment's words say without decoding their readings, in its own order.</summary>
    public static List<LayerFacts> Facts(SqliteConnection connection, SqliteTransaction? transaction,
        string assessmentId, IReadOnlyList<string>? wordForms = null)
    {
        RepositoryReadCounters.QueryExecuted();
        return LayerOf(connection, transaction, assessmentId) is { } layer
            ? WordLayers.Facts(connection, transaction, layer, wordForms) : [];
    }

    /// <summary>Every word in the Assessment carrying a <c>lowercaseOf</c> link, without loading readings or unchanged rows.</summary>
    public static Dictionary<string, string> LowercasePairs(SqliteConnection connection, SqliteTransaction? transaction,
        string assessmentId)
    {
        RepositoryReadCounters.QueryExecuted();
        return LayerOf(connection, transaction, assessmentId) is { } layer
            ? WordLayers.LowercasePairs(connection, transaction, layer) : new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>The subset of <paramref name="words"/> present in the Assessment, without decoding readings.</summary>
    public static HashSet<string> PresentWords(SqliteConnection connection, SqliteTransaction? transaction,
        string assessmentId, IReadOnlyCollection<string> words)
    {
        RepositoryReadCounters.QueryExecuted();
        return LayerOf(connection, transaction, assessmentId) is { } layer
            ? WordLayers.PresentWords(connection, transaction, layer, words) : new HashSet<string>(StringComparer.Ordinal);
    }

    // A caller of a narrow projection sees only what it asked for.
    private static AssessedWord Project(AssessedWord word, AssessmentRepository.WordProjection projection) =>
        projection switch
        {
            AssessmentRepository.WordProjection.MorphologyOnly => word with
            {
                Correctness = null, ProjectStanding = null, OccurrenceCount = null, ReadingGrades = null,
                AnalysisComparison = null, MissedApprovedCount = null, MissedApproved = null,
            },
            AssessmentRepository.WordProjection.CorrectnessOnly => word with
            {
                ProjectStanding = null, OccurrenceCount = null, ReadingGrades = null, AnalysisComparison = null,
                MissedApprovedCount = null, MissedApproved = null,
            },
            AssessmentRepository.WordProjection.OverviewOnly => word with { Correctness = null, MissedApproved = null },
            _ => word,
        };
}
