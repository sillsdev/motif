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
    private readonly record struct Counted(long Rows, long Statements, long ReadingsBuilt, long CasesRead);

    [Fact]
    public async Task ALongerWordListAddsNoRowsStatementsOrReadingIdentities()
    {
        var small = await PublishAsync(words: 500, changed: 10);
        var large = await PublishAsync(words: 2_000, changed: 10);

        Assert.True(small.Rows == large.Rows && small.Statements == large.Statements,
            $"report-publish, 10 changed words: {small.Rows} rows and {small.Statements} statements in a list of 500, " +
            $"{large.Rows} rows and {large.Statements} statements in a list of 2,000; they must be equal. " +
            "Look in ReviewReportRepository.PublishAsync.");
        Assert.True(small.CasesRead == large.CasesRead && small.CasesRead == 10,
            $"report-publish, 10 changed words: {small.CasesRead} cases read in a list of 500 and " +
            $"{large.CasesRead} in a list of 2,000; only changed words may be read (10). " +
            "Look in TrialReviewPublisher.BuildAndStoreAsync and ReviewReportRepository.PublishAsync.");
        Assert.True(small.ReadingsBuilt == 0 && large.ReadingsBuilt == 0,
            $"report-publish, 10 changed words: {small.ReadingsBuilt} reading identities built in a list of 500 and " +
            $"{large.ReadingsBuilt} in a list of 2,000; comparing readings must build none. Look in LostReadingPairing.");
    }

    [Fact]
    public async Task DirectPublishWritesSameRowsAndMakesAtMostOnePassOverTheWordList()
    {
        var small = await DirectPublishAsync(words: 500, changed: 10);
        var large = await DirectPublishAsync(words: 2_000, changed: 10);

        Assert.True(small.Rows == large.Rows,
            $"direct report-publish, 10 changed words: {small.Rows} rows in a list of 500 and {large.Rows} in a list of 2,000; " +
            "they must be equal. Look in ReviewReportRepository.PublishAsync.");
        Assert.True(small.CasesRead <= 500 && large.CasesRead <= 2_000 && small.StreamYielded == 500 && large.StreamYielded == 2_000,
            $"direct report-publish, 10 changed words: read {small.CasesRead} (yielded {small.StreamYielded}) of 500 and " +
            $"{large.CasesRead} (yielded {large.StreamYielded}) of 2,000; publishing must make at most one pass over the word list. " +
            "Look in ReviewReportRepository.PublishAsync.");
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

    [Fact]
    public async Task PublisherRecordsSubStageTimingsAndWorkCountsInPhases()
    {
        var phases = new TrialPhaseLog();
        var published = await SyntheticTrialPublish.RunAsync(500,
            i => [SyntheticTrialPublish.Featured(i, 1, 0), SyntheticTrialPublish.Featured(i, 2, 0)],
            i => i < 10 ? [SyntheticTrialPublish.Featured(i, 1, 1), SyntheticTrialPublish.Featured(i, 2, 1)] : null,
            phases: phases);

        var stages = phases.SnapshotStages(TrialPhaseNames.Refresh);
        var counts = phases.SnapshotCounts(TrialPhaseNames.ReportPublish);
        Assert.NotNull(stages);
        Assert.True(stages!.ContainsKey(TrialPhaseNames.Load));
        Assert.True(stages.ContainsKey(TrialPhaseNames.Classify));
        Assert.True(stages.ContainsKey(TrialPhaseNames.Digest));
        Assert.True(stages.ContainsKey(TrialPhaseNames.Store));
        Assert.NotNull(counts);
        Assert.Equal(published.Work.Rows, counts!["rows"]);
        Assert.Equal(published.Work.Statements, counts["statements"]);
        Assert.Equal(published.Work.CasesRead, counts["casesRead"]);
        Assert.Equal(10, counts["casesRead"]);
        Assert.Equal(published.ReadingsBuilt, counts["readingsBuilt"]);
        Assert.Equal(0, counts["readingsBuilt"]);
    }

    // Every changed word has two readings whose one feature value the change replaces.
    private static async Task<Counted> PublishAsync(int words, int changed)
    {
        var published = await SyntheticTrialPublish.RunAsync(words,
            i => [SyntheticTrialPublish.Featured(i, 1, 0), SyntheticTrialPublish.Featured(i, 2, 0)],
            i => i < changed ? [SyntheticTrialPublish.Featured(i, 1, 1), SyntheticTrialPublish.Featured(i, 2, 1)] : null);
        return new Counted(published.Work.Rows, published.Work.Statements, published.ReadingsBuilt, published.Work.CasesRead);
    }

    private static async Task<(long Rows, long CasesRead, long StreamYielded)> DirectPublishAsync(int words, int changed)
    {
        var root = MachineScope.UniqueScratch("motif-direct-publish-");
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
            var digest = "sha256:" + new string('a', 64);
            var baseline = new BaselineToken("project", digest, "v1", "2026-01-01T00:00:00Z", digest);
            var pins = new ReportPins("project", proposal, null, "sha256:intent", null, [], "job/direct",
                baseline, new CandidatePin("job/direct", null, null), null, [], 0, digest, digest,
                new WarningCheckPins(null, null), [], digest, "review-v11");
            var emptySide = new IncompleteSide(0, 0, []);
            var emptyCoverage = new Coverage(0, 0, 0, 0, null, CoveragePrecision.Exact, []);
            var summary = new ReviewSummary("No red flags means only 'not bad', never 'good'.", [],
                new IncompleteSummary("Incomplete", words, 0, emptySide, emptySide, [], 0),
                new WordformSummary(words, emptyCoverage, emptyCoverage, 0, 0),
                new ApprovedSummary(0, 0, 0, 0, 0),
                new CoverageSummary(0, emptyCoverage, emptyCoverage, null),
                new CoverageSummary(0, emptyCoverage, emptyCoverage, null),
                [],
                new NegativeSummary(0, 0, 0, 0),
                new ParserWorkChange(),
                new WarningSummary(0, 0, 0),
                [],
                new EffectsSummary(null, false),
                []);
            var flagEvidence = Enum.GetValues<ReviewFlagId>()
                .Select(id => new FlagEvidence(id, EvidenceState.Complete, [], 0)).ToArray();
            var report = new ReportView("motif.proposal-review-report", 1, "pending", digest, DetailLevel.Summary,
                pins, new Freshness(FreshnessRelation.Unknown, []), summary, flagEvidence, [], DetailAvailability.Available, [], null, null, null, []);
            var publication = new ReviewReportPublication("project", proposal, "job/direct", digest, report, [], 0)
            {
                IsDeltaIndexed = true,
            };
            var work = new ReviewReportWork();
            var yielded = 0L;
            async IAsyncEnumerable<ReviewCaseDelta> StreamAll()
            {
                for (var i = 0; i < words; i++)
                {
                    yielded++;
                    var isChanged = i < changed;
                    yield return new ReviewCaseDelta($"c/{i}", $"k/{i}", $"word{i}", "ws",
                        false, false, false, [], [], [], [])
                    {
                        Changed = isChanged,
                        Before = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []) { Outcome = "analysed" },
                        After = new ReviewCaseSideFacts(Completion.Complete, true, [], [], [], []) { Outcome = "analysed" },
                    };
                    await Task.CompletedTask;
                }
            }
            var previous = ReviewReportRepository.Work.Value;
            ReviewReportRepository.Work.Value = work;
            try
            {
                await new ReviewReportRepository(database).PublishAsync(publication, StreamAll(), CancellationToken.None);
            }
            finally
            {
                ReviewReportRepository.Work.Value = previous;
            }
            return (work.Rows, work.CasesRead, yielded);
        }
        finally { Directory.Delete(root, true); }
    }
}
