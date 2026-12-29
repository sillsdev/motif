using SIL.Motif.Host.Gdr;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>
/// A Trial's candidate results for the Guide's example words, from the rows it is about to record. A word with no
/// candidate row is read from <paramref name="inherited"/>, when the Trial keeps unparsed words' earlier answers.
/// </summary>
internal sealed class TrialExampleEvidence(IReadOnlyList<NewAssessmentRecord> candidate, IGdrExampleEvidence? inherited)
    : IGdrExampleEvidence
{
    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words)
    {
        var wanted = new HashSet<string>(words, StringComparer.Ordinal);
        var found = new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
        foreach (var record in candidate)
            foreach (var row in record.Words)
            {
                // A stopped row still takes the word from the list, so an earlier answer never stands in for it.
                if (!wanted.Remove(row.Word)) continue;
                if (GdrExampleEvidenceRepository.Reading(record.AssessmentId, row) is { } reading) found[row.Word] = reading;
            }
        if (inherited is not null && wanted.Count > 0)
            foreach (var (word, reading) in inherited.Read(wanted)) found[word] = reading;
        return found;
    }
}

/// <summary>Evidence about no word, for a report made before the candidate is parsed.</summary>
internal sealed class NoExamples : IGdrExampleEvidence
{
    public static NoExamples Instance { get; } = new();

    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words) =>
        new Dictionary<string, GdrExampleReading>();
}
