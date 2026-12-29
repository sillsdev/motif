using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;

namespace SIL.Motif.Worker.Jobs;

/// <summary>One Assessment's rows and the writing system its words were parsed in; null is the default one.</summary>
internal sealed record TrialExampleRows(string? WritingSystemId, string AssessmentId, IReadOnlyList<AssessedWord> Words)
{
    public static bool Covers(string? parsedIn, string writingSystem, string defaultWritingSystem) =>
        string.Equals(parsedIn ?? defaultWritingSystem, writingSystem, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// A Trial's candidate results for the Guide's example words, from the rows of each writing system's own parse. A word
/// with no candidate row is read from <paramref name="inherited"/>, when the Trial keeps unparsed words' earlier answers.
/// </summary>
internal sealed class TrialExampleEvidence(IReadOnlyList<TrialExampleRows> candidate, string defaultWritingSystem,
    IGdrExampleEvidence? inherited) : IGdrExampleEvidence
{
    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem)
    {
        var wanted = new HashSet<string>(words, StringComparer.Ordinal);
        var found = new Dictionary<string, GdrExampleReading>(StringComparer.Ordinal);
        foreach (var record in candidate)
        {
            if (!TrialExampleRows.Covers(record.WritingSystemId, writingSystem, defaultWritingSystem)) continue;
            foreach (var row in record.Words)
            {
                // A stopped row still takes the word from the list, so an earlier answer never stands in for it.
                if (!wanted.Remove(row.Word)) continue;
                if (GdrExampleEvidenceRepository.Reading(record.AssessmentId, row) is { } reading) found[row.Word] = reading;
            }
        }
        if (inherited is not null && wanted.Count > 0)
            foreach (var (word, reading) in inherited.Read(wanted, writingSystem)) found[word] = reading;
        return found;
    }
}

/// <summary>The Baseline side of a Trial: each writing system's words are read from its own Assessments.</summary>
internal sealed class TrialBaselineExampleEvidence(MotifDatabase database,
    IReadOnlyList<(string? WritingSystemId, IReadOnlyList<string> AssessmentIds)> partitions,
    string defaultWritingSystem) : IGdrExampleEvidence
{
    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem) =>
        new GdrExampleEvidenceRepository(database, partitions
            .Where(part => TrialExampleRows.Covers(part.WritingSystemId, writingSystem, defaultWritingSystem))
            .SelectMany(part => part.AssessmentIds).Distinct(StringComparer.Ordinal).ToArray()).Read(words);
}

/// <summary>Evidence about no word, for a report made before the candidate is parsed.</summary>
internal sealed class NoExamples : IGdrExampleEvidence
{
    public static NoExamples Instance { get; } = new();

    public IReadOnlyDictionary<string, GdrExampleReading> Read(IReadOnlyCollection<string> words, string writingSystem) =>
        new Dictionary<string, GdrExampleReading>();
}
