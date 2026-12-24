using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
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
    // The text before side reuses a whole Assessment, which also holds another writing system's declared word.
    [Theory]
    [InlineData("complete", 0, ReadingExpectationStates.Green)]
    [InlineData("lost", 0, ReadingExpectationStates.GateFailed)]
    [InlineData("doubled", 0, ReadingExpectationStates.GateFailed)]
    [InlineData("after-timed-out", 1, ReadingExpectationStates.Unmeasured)]
    [InlineData("after-skipped", 1, ReadingExpectationStates.Unmeasured)]
    [InlineData("after-capped", 1, ReadingExpectationStates.Unmeasured)]
    [InlineData("after-missing", 1, ReadingExpectationStates.Unmeasured)]
    [InlineData("before-capped", 1, ReadingExpectationStates.Unmeasured)]
    [InlineData("before-missing", 1, ReadingExpectationStates.Unmeasured)]
    public void ADeclaredWordIsMeasuredByItsOwnWritingSystemsRowsAlone(string variant, int unmeasured, string state)
    {
        using var fixture = new ReviewAcceptanceFixture();
        DeclareGate(fixture.Project, ("gate", "regression", ["decl"]));
        const string jobId = "job/reused-before";
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        AssessedWord Row(string word, string how) => how switch
        {
            "capped" => ProposalCompareExports.SyntheticWord(word, parsed: true, work: 100, stopped: true, signature: Sig(1)),
            "skipped" or "timed-out" => ProposalCompareExports.SyntheticWord(word, parsed: true, work: 100, signature: Sig(1)) with { Outcome = how },
            "lost" => ProposalCompareExports.SyntheticWord(word, parsed: false, work: 100),
            "doubled" => Doubled(word),
            _ => ProposalCompareExports.SyntheticWord(word, parsed: true, work: 100, signature: Sig(1)),
        };
        AssessedWord Doubled(string word)
        {
            var one = ProposalCompareExports.SyntheticWord(word, parsed: true, work: 100, signature: Sig(1));
            var other = ProposalCompareExports.SyntheticWord(word, parsed: true, work: 100, signature: Sig(2));
            return one with { Morphology = one.Morphology! with { Analyses = [.. one.Morphology.Analyses, .. other.Morphology!.Analyses] } };
        }
        // The declared word's row on one side, or none when that side is missing it.
        AssessedWord[] Declared(string side) =>
            variant == side + "-missing" ? [] :
            [Row("decl", variant.StartsWith(side + "-", StringComparison.Ordinal) ? variant[(side.Length + 1)..]
                : side == "after" && variant is "lost" or "doubled" ? variant : "complete")];

        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        ReviewPlannedCase Case(string key, string word, string? writingSystem) => new(key, "wk-" + key, word, writingSystem, null, [], []);
        ReviewPlannedCase[] planned = [Case("t1", "one", null), Case("t2", "two", null), Case("d1", "decl", "en"), Case("d2", "two", "en")];

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            void Measure(string id, params AssessedWord[] rows)
            {
                var words = rows.Select(row => row.Word).ToArray();
                assessments.Record(ProposalCompareExports.NewTestAssessment(id, null, baselineJson,
                    ScopeCodec.Write(new StoredScope.Trial("words", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                    Selection.Create("words", words), invocation with { InvocationId = "inv/" + id }, rows));
            }
            Measure("text-before", Row("one", "complete"));
            Measure("earlier-after", [Row("two", "complete"), .. Declared("before")]);
            Measure("text-after", Row("one", "complete"), Row("two", "complete"));
            Measure("declared-after", [Row("two", "complete"), .. Declared("after")]);

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(proposalJson, null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["text-before", "earlier-after"],
                ReviewCounterSemantics = 1,
                ReviewBaselines =
                [
                    new ReviewBaselinePartition(null, [], ["text-before", "earlier-after"]),
                    new ReviewBaselinePartition("en", [], ["earlier-after"]),
                ],
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "text-after", "declared-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[]
                {
                    new ReviewAfterPartition(null, [], ["text-after"]),
                    new ReviewAfterPartition("en", [], ["declared-after"]),
                },
            }, MotifJson.CreateOptions());
            new JobRepository(database).Create(jobId, projectKey, "trial",
                System.Text.Json.JsonSerializer.Serialize(input, MotifJson.CreateOptions()), "2026-01-01T00:00:00Z");
            using (var connection = database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "UPDATE Jobs SET Status='completed', ArchivedUtc='2026-01-01T00:00:00Z', TrialProposalId=$p, ResultJson=$r WHERE JobId=$j;";
                command.Parameters.AddWithValue("$p", proposalId);
                command.Parameters.AddWithValue("$r", resultJson);
                command.Parameters.AddWithValue("$j", jobId);
                command.ExecuteNonQuery();
            }
            TrialReviewObservation[] Observed(string side) => [.. planned
                .SelectMany(item => (item.Word == "decl" ? Declared(side) : [Row(item.Word, "complete")])
                    .Select(row => new TrialReviewObservation(item.CaseKey, item.Word, row.Outcome, row.Morphology)))];
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, Observed("before"), Observed("after"), [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);
        var request = new ReadTrialDeltaRequest(fixture.Project, JobId: jobId);

        var read = TrialReadingDelta.Read(request);
        var check = TrialReadingDelta.Check(request, new TrialExpectations(MaxDoubledFrac: 0), TestActors.Person);

        Assert.True(check.Succeeded, check.Refusal?.Message);
        Assert.Equal(unmeasured, check.Value!.Counts.Unmeasured);
        Assert.Equal(unmeasured, read.Value!.Counts.Unmeasured);
        Assert.Equal(variant == "doubled" ? 1 : 0, check.Value.Counts.Doubled);
        Assert.Equal(variant == "lost" ? 1 : 0, check.Value.Counts.Lost);
        Assert.Equal(unmeasured > 0, check.Value.Limitations.Contains("form-unfinished"));
        Assert.True(check.Value.Expectations!.State == state, check.Value.Expectations.State + ": " + check.Value.Expectations.Reason);
    }
}
