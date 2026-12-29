using System.Collections.Immutable;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Affected;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.HandAnalysis;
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
    [Fact]
    public void AnEarlierMeasurementOfMoreWordsAddsNoUnmeasuredWords()
    {
        var fixture = sharedAcceptance.Restore();
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        string[] trialWords = ["a", "b", "c"];
        string[] widerWords = ["a", "b", "c", "x", "y"];
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        AssessedWord[] Rows(string[] words) => [.. words.Select(w => ProposalCompareExports.SyntheticWord(w, parsed: true, work: 100, signature: Sig(1)))];
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
        var planned = trialWords.Select((w, i) => new ReviewPlannedCase($"case-{i}", $"wk-{i}", w, "en", null, [], [])).ToArray();
        const string jobId = "job/wider-base";

        var setup = ProjectStoreCommand.Run<string>(fixture.Project, MotifProductVersion.CurrentText, (database, locator) =>
        {
            var projectKey = ProjectWorkspaceKey.Compute(locator);
            ProposalCompareExports.SaveProposal(database, proposalId, proposalJson);
            ProposalCompareExports.RecordCurrentBaseline(database, locator);
            var stored = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
            var baselineJson = System.Text.Json.JsonSerializer.Serialize(stored, MotifJson.CreateOptions());
            var assessments = new AssessmentRepository(database);
            NewAssessmentRecord Measurement(string id, string? baseId, string[] words) =>
                ProposalCompareExports.NewTestAssessment(id, baseId, baselineJson,
                    ScopeCodec.Write(new StoredScope.Trial("words", words, [AssessmentKind.Coverage], TimeSpan.FromMilliseconds(500), new ParserWorkLimit(5000))),
                    Selection.Create("words", words), invocation with { InvocationId = "inv/" + id }, Rows(words),
                    proposalId: baseId is null ? null : CanonicalId.Parse(proposalId),
                    intentDigest: baseId is null ? null : IntentDigest.Compute(ProposalJsonParser.Parse(proposalJson)));
            assessments.Record(Measurement("wide-served", null, widerWords));
            assessments.Record(Measurement("wide-after", "wide-served", trialWords) with { FullUnlessBaseCovered = true });

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
            {
                BaselineAssessmentIds = ["wide-served"],
                ReviewCounterSemantics = 1,
                ReviewBaselines = [new ReviewBaselinePartition("en", [], ["wide-served"])],
            };
            var resultJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                assessmentIds = new[] { "wide-after" },
                reviewCounterSemantics = 1,
                reviewAfter = new[] { new ReviewAfterPartition("en", [], ["wide-after"]) },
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
            var observations = planned.Select(c => new TrialReviewObservation(c.CaseKey, c.Word, Rows([c.Word])[0].Outcome, Rows([c.Word])[0].Morphology)).ToArray();
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, observations, observations, [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message);

        var gate = TrialReadingDelta.Check(new ReadTrialDeltaRequest(fixture.Project, JobId: jobId), new TrialExpectations([], []), TestActors.Person);

        Assert.True(gate.Succeeded, gate.Refusal?.Message);
        Assert.Equal((3, 0), (gate.Value!.Counts.Measured, gate.Value.Counts.Unmeasured));
        Assert.DoesNotContain("form-unfinished", gate.Value.Limitations);
        Assert.True(gate.Value.Expectations!.State == ReadingExpectationStates.Green, gate.Value.Expectations.Reason);
    }
}
