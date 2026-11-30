using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Jobs;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Retains a minimal evidence export for a Trial job, one case per word, each carrying its explicit input ordinal.</summary>
public static class TrialExportSeed
{
    public static void Publish(MotifDatabase database, string jobId, string proposalId, IReadOnlyList<string> words, IReadOnlySet<string>? nonExplicit = null)
    {
        var digest = "sha256:" + new string('a', 64);
        var provenance = new TrialExportProvenance(null, proposalId, "test-revision", new("motif-intent-v1", digest),
            new("project", digest, "test", "2026-01-01T00:00:00Z", digest), null, null, new(null, null), new(null, null), null);
        TrialExportArtifact.Publish(database, jobId, new TrialExportDenominators(words.Count, words.Count, 0, new(0, 0), new(0, 0)),
            provenance, [], words.Select((word, index) => new TrialExportWord("case-" + word, null, word, [], [],
                TrialExportStatus.Skipped, "not-measured", []) { ExplicitInput = nonExplicit?.Contains(word) == true ? null : new ExplicitTrialInput(index + 1, word) }));
    }
}
