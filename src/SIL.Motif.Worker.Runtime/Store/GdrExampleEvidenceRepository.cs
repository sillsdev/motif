using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Reads the newest stored parse outcome of example words from the Assessment rows a Trial or Assessment already wrote
/// (ADR 0005). It never parses. Newest first, at most <see cref="AssessmentCap"/> Assessments are tried, and each is asked
/// only for the words still unsettled, through the one word reader: O(examples log rows) per Assessment.
/// </summary>
public sealed class GdrExampleEvidenceRepository(MotifDatabase database) : IGdrExampleEvidence
{
    /// <summary>How many of the newest word Assessments are tried before the remaining words are called unverified.</summary>
    public const int AssessmentCap = 25;

    private readonly MotifDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <inheritdoc />
    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var found = new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
        if (words.Count == 0) return found;
        using var connection = _database.OpenConnection();
        var assessments = new List<string>();
        using (var list = connection.CreateCommand())
        {
            list.CommandText = "SELECT AssessmentId FROM Assessments WHERE SubjectKind = 'words' AND Kind IN ($a, $b) " +
                "ORDER BY SavedUtc DESC, AssessmentId DESC LIMIT $cap;";
            list.Parameters.AddWithValue("$a", AssessmentKind.Coverage.ToStoredKind());
            list.Parameters.AddWithValue("$b", AssessmentKind.Correctness.ToStoredKind());
            list.Parameters.AddWithValue("$cap", AssessmentCap);
            using var reader = list.ExecuteReader();
            while (reader.Read()) assessments.Add(reader.GetString(0));
        }

        var remaining = new HashSet<string>(words, StringComparer.Ordinal);
        foreach (var assessment in assessments)
        {
            if (remaining.Count == 0) break;
            foreach (var row in WordReader.Facts(connection, null, assessment, [.. remaining]))
            {
                var parsed = row.Outcome == "analysed";
                var conclusive = parsed || row.Outcome == "no-analysis";
                // A timed-out, capped or skipped word settles nothing, so an older Assessment may still answer it.
                if (!conclusive) continue;
                found[row.Word] = new GdrExampleReading(assessment, parsed, true, []);
                remaining.Remove(row.Word);
            }
        }
        return found;
    }
}
