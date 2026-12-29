using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

public sealed partial class TrialReadingDeltaTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WordsWithoutAWritingSystemReadTheSameWhetherOrNotTheirUnchangedCasesAreStored(bool anyChange)
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var words = new[] { "alpha", "beta", "gamma", "delta" };
        AssessedWord Row(string word, bool after) => ProposalCompareExports.SyntheticWord(word,
            parsed: word != "beta" && !(anyChange && (word == "gamma" && after || word == "delta" && !after)),
            work: 100, signature: Sig(1));
        var baseRows = words.Select(w => Row(w, after: false)).ToArray();
        var afterRows = words.Select(w => Row(w, after: true)).ToArray();
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        // "alpha" is planned twice, so one spelling has two case keys.
        var planned = words.Select((w, i) => new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, null, null, [], []))
            .Append(new ReviewPlannedCase("case-0b", "wk-0b", "alpha", null, null, [], [])).ToArray();
        const string fullJob = "job/nows-full";
        const string sparseJob = "job/nows-sparse";
        var stored = new Dictionary<string, int>(StringComparer.Ordinal);

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var baseline = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(baseline, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            var scope = ScopeCodec.Write(new StoredScope.Trial("all", words, [AssessmentKind.Coverage],
                TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000)));
            assessments.Record(ProposalCompareExports.NewTestAssessment("nows-b", null, baselineJson, scope,
                Selection.Create("all", words), invocation, baseRows));
            assessments.Record(ProposalCompareExports.NewTestAssessment("nows-a", "nows-b", baselineJson, scope,
                Selection.Create("all", words), invocation with { InvocationId = "inv/a" }, afterRows,
                proposalId: CanonicalId.Parse(proposalId),
                intentDigest: IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson))));
            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = baseline });
            var keys = planned.Select(p => p.CaseKey).ToArray();
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "nows-a" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition(null, keys, ["nows-a"]) },
            }, MotifJson.CreateOptions());
            TrialReviewObservation Observation(ReviewPlannedCase item, AssessedWord[] side)
            {
                var word = side.Single(w => w.Word == item.Word);
                return new TrialReviewObservation(item.CaseKey, word.Word, word.Outcome, word.Morphology);
            }
            foreach (var (jobId, capped) in new[] { (fullJob, words), (sparseJob, null) })
            {
                var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
                {
                    BaselineAssessmentIds = ["nows-b"],
                    ReviewCounterSemantics = 1,
                    ReviewBaselines = [new ReviewBaselinePartition(null, keys, ["nows-b"])],
                    // Naming every word as expected-capped keeps every case stored.
                    ExpectedCapped = capped,
                };
                new JobRepository(database).Create(jobId, projectKey, "trial",
                    System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
                using (var conn = database.OpenConnection())
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                    cmd.Parameters.AddWithValue("$p", proposalId);
                    cmd.Parameters.AddWithValue("$r", resultJson);
                    cmd.Parameters.AddWithValue("$j", jobId);
                    cmd.ExecuteNonQuery();
                }
                var reportId = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                    new TrialReviewLedger(jobId, reference,
                        planned.Select(c => Observation(c, baseRows)).ToArray(),
                        planned.Select(c => Observation(c, afterRows)).ToArray(), [])).GetAwaiter().GetResult();
                using var count = database.OpenConnection();
                using var select = count.CreateCommand();
                select.CommandText = "SELECT COUNT(*) FROM ReviewReportCases WHERE ReportId=$r;";
                select.Parameters.AddWithValue("$r", reportId.Value);
                stored[jobId] = Convert.ToInt32(select.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);
        Assert.Equal(planned.Length, stored[fullJob]);
        Assert.Equal(anyChange ? 2 : 0, stored[sparseJob]);

        (ReadingDeltaCounts Counts, string Limitations, string Classes) Read(string jobId)
        {
            var read = TrialReadingDelta.Read(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId,
                Classes: ReadingDeltaClasses.All));
            Assert.True(read.Succeeded, read.Refusal?.Message);
            return (read.Value!.Counts, string.Join(",", read.Value.Limitations),
                System.Text.Json.JsonSerializer.Serialize(read.Value.Classes));
        }
        var full = Read(fullJob);
        Assert.Equal(anyChange ? 1 : 0, full.Counts.Lost);
        Assert.Equal(full, Read(sparseJob));

        // The words a read measured are what expectations and gate checks look a word up in.
        string Measured(string jobId)
        {
            var read = TrialReadingDelta.ReadMeasured(fixture.Project, jobId, new ManifestOptions(AliasCreated: false),
                needCauses: false, beforeIsBaseline: false, patterns: false, measure => CommandOutcome<string>.Success(
                    string.Join(",", measure.Measured.MeasuredWords.Order(StringComparer.Ordinal)) + " | " +
                    string.Join(",", measure.Measured.Unmeasured.Order(StringComparer.Ordinal))));
            Assert.True(read.Succeeded, read.Refusal?.Message);
            return read.Value!;
        }
        Assert.Equal("alpha,beta,delta,gamma | ", Measured(fullJob));
        Assert.Equal(Measured(fullJob), Measured(sparseJob));
    }
}
