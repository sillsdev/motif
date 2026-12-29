using SIL.Motif.Contract.Ids;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;

namespace SIL.Motif.Worker.Store;

/// <summary>
/// Reads the newest stored parse outcome of example words from the Assessment rows a Trial or Assessment already wrote
/// (ADR 0005). It never parses. Newest first, at most <see cref="AssessmentCap"/> Assessments are tried, and each is asked
/// only for the words still unsettled, through the one word reader: O(examples log rows) per Assessment.
/// Given <paramref name="only"/>, it reads those Assessments alone, in that order.
/// </summary>
public sealed class GdrExampleEvidenceRepository(MotifDatabase database, IReadOnlyCollection<string>? only = null)
    : IGdrExampleEvidence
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
        var assessments = new List<string>(only ?? []);
        if (only is null)
        {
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
        }

        var remaining = new HashSet<string>(words, StringComparer.Ordinal);
        foreach (var assessment in assessments)
        {
            if (remaining.Count == 0) break;
            foreach (var row in WordReader.Read(connection, null, assessment, remaining,
                AssessmentRepository.WordProjection.MorphologyOnly))
            {
                // A timed-out, capped or skipped word settles nothing, so an older Assessment may still answer it.
                if (Reading(assessment, row) is not { } reading) continue;
                found[row.Word] = reading;
                remaining.Remove(row.Word);
            }
        }
        return found;
    }

    /// <summary>What one parsed row says about its word; null when the parser stopped before an answer.</summary>
    internal static GdrExampleReading? Reading(string assessmentId, AssessedWord row) =>
        row.Outcome is "analysed" or "no-analysis"
            ? new GdrExampleReading(assessmentId, row.Outcome == "analysed", true, ExtractAnalyses(row))
            : null;

    private static IReadOnlyList<IReadOnlyList<Guid>> ExtractAnalyses(AssessedWord row)
    {
        if (row.Outcome != "analysed" || row.Morphology is not { Analyses.Count: > 0 } morphology) return [];
        var analyses = new List<IReadOnlyList<Guid>>(morphology.Analyses.Count);
        foreach (var analysis in morphology.Analyses)
        {
            var ids = new List<Guid>();
            foreach (var morph in analysis.Morphs)
            {
                AddGuid(ids, morph.Form);
                AddGuid(ids, morph.Msa);
            }
            if (analysis.Signature is { } signature)
                foreach (var morpheme in signature.Morphemes)
                {
                    AddGuid(ids, morpheme.EntryId);
                    AddGuid(ids, morpheme.SenseId);
                    AddGuid(ids, morpheme.MsaId);
                    AddGuid(ids, morpheme.AllomorphId);
                }
            if (ids.Count > 0) analyses.Add(ids);
        }
        return analyses;
    }

    private static void AddGuid(List<Guid> target, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        Guid guid;
        if (Guid.TryParse(value, out guid) || (CanonicalId.TryParse(value, out var canonical) && (guid = canonical.ToGuid()) != Guid.Empty))
        {
            if (!target.Contains(guid)) target.Add(guid);
        }
    }
}
