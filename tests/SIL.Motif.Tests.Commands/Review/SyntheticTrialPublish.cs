using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.HandAnalysis;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Publishes the report of a made-up Trial whose words have the readings a test gives them.</summary>
internal static class SyntheticTrialPublish
{
    internal sealed record Published(ReportView Report, ReviewReportWork Work, long ReadingsBuilt, IReadOnlyList<string> Causes);

    private static string Id(int kind, int n) => CanonicalId.FromGuid(new Guid(kind, 0, 0, BitConverter.GetBytes((long)n + 1))).Value;

    private static string Native(string id) => CanonicalId.TryParse(id, out var parsed, out _)
        ? parsed.ToGuid().ToString("D") : throw new InvalidOperationException(id);

    private static ReadingMorpheme Morpheme(int entry, int sense, int allomorph, ImmutableArray<ReadingFeatureValue> features) =>
        new(Id(10, entry), Id(11, sense), [], ReadingSenseStatus.Resolved, Id(12, entry), Id(13, allomorph), null, true, null, features);

    private static ParseAnalysis Analysis(ImmutableArray<ReadingMorpheme> morphemes) =>
        new([.. morphemes.Select(m => new ParseMorph(Native(m.AllomorphId!), Native(m.MsaId!), null, null))])
        {
            Signature = new ReadingSignature(morphemes),
            MorphemeAcceptance = [.. morphemes.Select(_ => ReadingAcceptance.LexiconBacked)],
        };

    /// <summary>A reading of one entry in one sense, through one of its allomorphs.</summary>
    internal static ParseAnalysis Reading(int entry, int sense, int allomorph = 0) =>
        Analysis([Morpheme(entry, sense, (entry * 100) + allomorph, [])]);

    /// <summary>A stem and an affix whose one feature value is <paramref name="value"/>.</summary>
    internal static ParseAnalysis Featured(int word, int affix, int value) => Analysis(
    [
        Morpheme(1_000 + word, 1_000 + word, 1_000 + word, []),
        Morpheme(affix, affix, affix, [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(30, 0)], [Id(31, value)])]),
    ]);

    /// <summary>A word the parser could not split into the grammar's sounds.</summary>
    internal static readonly ParseAnalysis[] Unsegmented = new ParseAnalysis[0];

    /// <summary>A word the parser ran out of time on.</summary>
    internal static readonly ParseAnalysis[] Unfinished = new ParseAnalysis[0];

    /// <summary>Publishes a Trial over <paramref name="words"/> words; a null <paramref name="after"/> leaves a word as it was.</summary>
    /// <param name="refreshedFromTheEarlierRule">
    /// Saves the report as <c>review-v8</c> did, with no counted changes, and returns what a refresh of it gives.
    /// </param>
    internal static async Task<Published> RunAsync(int words, Func<int, ParseAnalysis[]> before,
        Func<int, ParseAnalysis[]?> after, bool refreshedFromTheEarlierRule = false, TrialPhaseLog? phases = null)
    {
        var root = MachineScope.UniqueScratch("motif-publish-work-");
        Directory.CreateDirectory(root);
        try
        {
            using var database = MotifDatabase.OpenOwned(Path.Combine(root, "project.db"),
                new ProjectLocator(Path.Combine(root, "project.fwdata"), "project"), MotifSchema.CurrentSchema, new Version(1, 0));
            var proposal = CanonicalId.Mint("proposal/").Value;
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "INSERT INTO Proposals (ProposalId, CurrentIntentDigest, Status) VALUES ($id, 'sha256:intent', 'proposed');";
                command.Parameters.AddWithValue("$id", proposal);
                command.ExecuteNonQuery();
            }
            var planned = Enumerable.Range(0, words)
                .Select(i => new ReviewPlannedCase($"c/{i}", $"k/{i}", $"word{i}", "ws", null, [], [])).ToList();
            var inputs = new FrozenReviewInputs("project", proposal, "scope", "manifest", null, [], [], planned);
            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
            var reference = ReviewInputArtifacts.Store(database,
                new ReviewInputArtifact(inputs, new Dictionary<string, byte[]>()) { Baseline = baseline });
            var proposalJson = JsonSerializer.Serialize(new
            { contractVersions = new Dictionary<string, string>(), proposalId = proposal, operations = Array.Empty<object>() });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference);
            // The after Assessment's id is what makes the report keep detail for changed words only.
            new JobRepository(database).RecordInterrupted("job/work", "project", "trial",
                JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "{\"assessmentIds\":[\"assessment/after\"]}",
                "2026-01-01T00:00:00Z", JobStatus.Failed);
            TrialReviewObservation Observe(int i, ParseAnalysis[] readings) => new($"c/{i}", $"word{i}",
                ReferenceEquals(readings, Unsegmented) ? "skipped" : ReferenceEquals(readings, Unfinished) ? "timeout"
                    : readings.Length == 0 ? "no-analysis" : "analysed",
                new ParseWordEvidence(ParseMorphEvidence.Schema, 0, $"word{i}", 0, false,
                    ReferenceEquals(readings, Unfinished), ReferenceEquals(readings, Unsegmented), readings, [])
                { SchemaVersion = ParseMorphEvidence.SchemaVersion });
            var old = Enumerable.Range(0, words).Select(i => Observe(i, before(i))).ToArray();
            var current = Enumerable.Range(0, words).Select(i => after(i) is { } readings ? Observe(i, readings) : old[i]).ToArray();
            var ledger = new TrialReviewLedger("job/work", reference, old, current, []);

            var work = new ReviewReportWork();
            ReviewReportRepository.Work.Value = work;
            var built = ReadingSignature.CountBuilds();
            TrialReviewPublisher.AlgorithmForTests.Value = refreshedFromTheEarlierRule ? "review-v8" : null;
            var id = await new TrialReviewPublisher(database) { Phases = phases }
                .PublishAsync(new ReviewPublishRequest("job/work"), ledger, CancellationToken.None);
            var builds = built.Value;
            var reports = new ReviewReportRepository(database);
            if (refreshedFromTheEarlierRule)
            {
                TrialReviewPublisher.AlgorithmForTests.Value = null;
                RemoveCountedChanges(database, reports, id);
                id = await new TrialReviewPublisher(database)
                    .PublishAsync(new ReviewPublishRequest("job/work"), ledger, CancellationToken.None);
            }
            var report = reports.ReadManifest(id)!.Summary;
            var page = reports.ReadPage(new ReviewPageRequest("project", id, "wordforms", Limit: 200));
            return new Published(report, work, builds,
                [.. page.Items.OfType<SIL.Motif.Contract.Review.WordRow>().SelectMany(row => row.Causes).Order(StringComparer.Ordinal)]);
        }
        finally { Directory.Delete(root, true); }
    }

    private static void RemoveCountedChanges(MotifDatabase database, ReviewReportRepository reports, ReviewReportId id)
    {
        var json = JsonSerializer.Serialize(reports.ReadManifest(id)!.Summary with { ChangeFacts = null }, ReviewJson.Options);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE ReviewReports SET SummaryJson = $json, SummaryDigest = $digest WHERE ReportId = $id;";
        command.Parameters.AddWithValue("$json", json);
        command.Parameters.AddWithValue("$digest",
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json))));
        command.Parameters.AddWithValue("$id", id.Value);
        Assert.Equal(1, command.ExecuteNonQuery());
    }
}
