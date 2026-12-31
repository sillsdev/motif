using System.Collections.Immutable;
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

/// <summary>What publishing a Trial's report does follows the words the change touched, counted at two sizes.</summary>
public sealed class ReportPublishWorkTests
{
    private readonly record struct Counted(long Rows, long Statements, long ReadingsBuilt);

    [Fact]
    public async Task ALongerWordListAddsNoRowsStatementsOrReadingIdentities()
    {
        var small = await PublishAsync(words: 500, changed: 10);
        var large = await PublishAsync(words: 2_000, changed: 10);

        Assert.True(small.Rows == large.Rows && small.Statements == large.Statements,
            $"report-publish, 10 changed words: {small.Rows} rows and {small.Statements} statements in a list of 500, " +
            $"{large.Rows} rows and {large.Statements} statements in a list of 2,000; they must be equal. " +
            "Look in ReviewReportRepository.PublishAsync.");
        Assert.True(small.ReadingsBuilt == 0 && large.ReadingsBuilt == 0,
            $"report-publish, 10 changed words: {small.ReadingsBuilt} reading identities built in a list of 500 and " +
            $"{large.ReadingsBuilt} in a list of 2,000; comparing readings must build none. Look in LostReadingPairing.");
    }

    [Fact]
    public async Task MoreChangedWordsPrepareNoMoreStatements()
    {
        var ten = await PublishAsync(words: 500, changed: 10);
        var forty = await PublishAsync(words: 500, changed: 40);

        Assert.True(forty.Rows > ten.Rows, "The changed words must write detail rows.");
        Assert.True(ten.Statements == forty.Statements,
            $"report-publish: {ten.Statements} statements prepared for 10 changed words and {forty.Statements} for 40; " +
            "they must be equal. Look in ReviewReportRepository.PublishAsync.");
    }

    private static string Id(int kind, int n) => CanonicalId.FromGuid(new Guid(kind, 0, 0, BitConverter.GetBytes((long)n + 1))).Value;

    private static string Native(string id) => CanonicalId.TryParse(id, out var parsed, out _)
        ? parsed.ToGuid().ToString("D") : throw new InvalidOperationException(id);

    private static ParseAnalysis Analysis(int word, int affix, int value)
    {
        ReadingMorpheme Morpheme(int entry, int n, bool stem, ImmutableArray<ReadingFeatureValue> features) =>
            new(Id(entry, n), Id(entry + 1, n), [], ReadingSenseStatus.Resolved, Id(entry + 2, n), Id(entry + 3, n), null, stem, null, features);
        ImmutableArray<ReadingMorpheme> morphemes = [Morpheme(10, word, true, []),
            Morpheme(20, affix, false, [new ReadingFeatureValue(ReadingFeatureRole.Inflection, [Id(30, 0)], [Id(31, value)])])];
        return new ParseAnalysis([.. morphemes.Select(m => new ParseMorph(Native(m.AllomorphId!), Native(m.MsaId!), null, null))])
        {
            Signature = new ReadingSignature(morphemes),
            MorphemeAcceptance = [ReadingAcceptance.LexiconBacked, ReadingAcceptance.LexiconBacked],
        };
    }

    // Every changed word has two readings whose one feature value the change replaces.
    private static async Task<Counted> PublishAsync(int words, int changed)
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
            TrialReviewObservation Observe(int i, int value) => new($"c/{i}", $"word{i}", "analysed",
                new ParseWordEvidence(ParseMorphEvidence.Schema, 0, $"word{i}", 0, false, false, false,
                    [Analysis(i, 1, value), Analysis(i, 2, value)], [])
                { SchemaVersion = ParseMorphEvidence.SchemaVersion });
            var before = Enumerable.Range(0, words).Select(i => Observe(i, 0)).ToArray();
            var after = Enumerable.Range(0, words).Select(i => i < changed ? Observe(i, 1) : before[i]).ToArray();
            var ledger = new TrialReviewLedger("job/work", reference, before, after, []);

            var work = new ReviewReportWork();
            ReviewReportRepository.Work.Value = work;
            var built = ReadingSignature.CountBuilds();
            await new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest("job/work"), ledger, CancellationToken.None);
            return new Counted(work.Rows, work.Statements, built.Value);
        }
        finally { Directory.Delete(root, true); }
    }
}
