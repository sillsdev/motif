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
    [InlineData("never-parsed", 0, ReadingExpectationStates.GateFailed)]
    public void ADeclaredWordIsMeasuredByItsOwnWritingSystemsRowsAlone(string variant, int unmeasured, string state)
    {
        var fixture = sharedAcceptance.Restore();
        DeclareGate(fixture.Project, ("gate", variant == "never-parsed" ? "negative" : "regression", ["decl"]));
        // The declared word's row on one side, or none when that side is missing it.
        AssessedWord[] Declared(string side) =>
            variant == side + "-missing" ? [] :
            [Row("decl", variant.StartsWith(side + "-", StringComparison.Ordinal) ? variant[(side.Length + 1)..]
                : side == "after" && variant is "lost" or "doubled" ? variant
                : side == "before" && variant == "never-parsed" ? "lost" : "complete")];

        var (read, check) = CheckReusedBefore(fixture,
            [Case("t1", "one", null), Case("t2", "two", null), Case("d1", "decl", "en"), Case("d2", "two", "en")],
            [Row("one", "complete")], [Row("two", "complete"), .. Declared("before")],
            [Row("one", "complete"), Row("two", "complete")], [Row("two", "complete"), .. Declared("after")]);

        Assert.Equal(unmeasured, check.Counts.Unmeasured);
        Assert.Equal(unmeasured, read.Counts.Unmeasured);
        Assert.Equal(variant == "doubled" ? 1 : 0, check.Counts.Doubled);
        Assert.Equal(variant == "lost" ? 1 : 0, check.Counts.Lost);
        Assert.Equal(unmeasured > 0, check.Limitations.Contains("form-unfinished"));
        Assert.True(check.Expectations!.State == state, check.Expectations.State + ": " + check.Expectations.Reason);
        if (variant == "never-parsed")
            Assert.Equal("newly-parsing", Assert.Single(check.Expectations.Sets.Single(set => set.Id == "gate").Findings).Kind);
    }

    // The text asks the lowercase spelling too, so only the capital can make its own system ask it.
    [Theory]
    [InlineData("lost", 1, 0)]
    [InlineData("capped", 0, 1)]
    public void ACapitalisedDeclaredWordsLowercaseTwinIsJudgedInItsOwnWritingSystem(string after, int lost, int unmeasured)
    {
        var fixture = sharedAcceptance.Restore();
        DeclareGate(fixture.Project, ("gate", "regression", ["Decl"]));
        AssessedWord[] Twin(string how) => [Row("Decl", "complete"), Row("decl", how) with { LowercaseOf = "Decl" }];

        var (_, check) = CheckReusedBefore(fixture,
            [Case("t1", "one", null), Case("t2", "decl", null), Case("d1", "Decl", "en")],
            [Row("one", "complete"), Row("decl", "complete")], Twin("complete"),
            [Row("one", "complete"), Row("decl", "complete")], Twin(after));

        Assert.Equal(lost, check.Counts.Lost);
        Assert.Equal(unmeasured, check.Counts.Unmeasured);
    }

    // A run that parsed the lowercase spelling as written stores no origin; the captured form does.
    [Fact]
    public void ACapturedLowercaseFormWithNoRecordedOriginIsStillAskedOfItsOwnWritingSystem()
    {
        var fixture = sharedAcceptance.Restore();
        DeclareGate(fixture.Project, ("gate", "regression", ["Decl"]));

        var (_, check) = CheckReusedBefore(fixture,
            [Case("t1", "one", null), Case("t2", "decl", null), Case("d1", "Decl", "en")],
            [Row("one", "complete"), Row("decl", "complete")], [Row("Decl", "complete"), Row("decl", "complete")],
            [Row("one", "complete"), Row("decl", "complete")], [Row("Decl", "complete"), Row("decl", "capped")],
            new Dictionary<string, string> { ["d1"] = "decl" });

        Assert.Equal(1, check.Counts.Unmeasured);
    }

    private static ReviewPlannedCase Case(string key, string word, string? writingSystem) =>
        new(key, "wk-" + key, word, writingSystem, null, [], []);

    private static AssessedWord Row(string word, string how)
    {
        var one = ProposalCompareExports.SyntheticWord(word, parsed: how != "lost", work: 100,
            stopped: how == "capped", signature: how == "lost" ? null : Sig(1));
        if (how is "skipped" or "timed-out") return one with { Outcome = how };
        if (how != "doubled") return one;
        var other = ProposalCompareExports.SyntheticWord(word, parsed: true, work: 100, signature: Sig(2));
        return one with { Morphology = one.Morphology! with { Analyses = [.. one.Morphology.Analyses, .. other.Morphology!.Analyses] } };
    }

    // The declared system's only before run is a whole earlier one the text's side reuses too.
    private static (ReadingDelta Read, ReadingDelta Check) CheckReusedBefore(
        ReviewAcceptanceFixture fixture, ReviewPlannedCase[] planned, AssessedWord[] textBefore,
        AssessedWord[] earlierAfter, AssessedWord[] textAfter, AssessedWord[] declaredAfter,
        IReadOnlyDictionary<string, string>? expansions = null)
    {
        const string jobId = "job/reused-before";
        var parserSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("fake-pangloss"u8));
        var invocation = new BatchInvocationEvidence("inv/b", null, "sha256:src", parserSha,
            null, "sha256:w", null, "sha256:t", null, "sha256:e", 500, 5000, 1);
        var proposalId = CanonicalId.Mint("proposal/").Value;
        var proposalJson = ProposalCompareExports.OtherProposalJson(proposalId);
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
            Measure("text-before", textBefore);
            Measure("earlier-after", earlierAfter);
            Measure("text-after", textAfter);
            Measure("declared-after", declaredAfter);

            var reference = ReviewInputArtifacts.Store(database, new ReviewInputArtifact(
                new FrozenReviewInputs(projectKey, proposalId, "scope", "manifest", null, [], [], planned) { ParserDigest = parserSha },
                new Dictionary<string, byte[]>()) { Baseline = stored, BeforeExpansionForms = expansions });
            var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson), null, ReviewInputs: reference)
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
            TrialReviewObservation[] Observed(AssessedWord[] text, AssessedWord[] declared) => [.. planned
                .SelectMany(item => (item.WritingSystemId is null ? text : declared)
                    .Where(row => row.Word == item.Word)
                    .Select(row => new TrialReviewObservation(item.CaseKey, item.Word, row.Outcome, row.Morphology)))
                .DistinctBy(item => item.CaseKey)];
            _ = new TrialReviewPublisher(database).PublishAsync(new ReviewPublishRequest(jobId),
                new TrialReviewLedger(jobId, reference, Observed([.. textBefore, .. earlierAfter], earlierAfter),
                    Observed(textAfter, declaredAfter), [])).GetAwaiter().GetResult();
            return CommandOutcome<string>.Success("");
        });
        Assert.True(setup.Succeeded, setup.Refusal?.Message + string.Join(" ; ", setup.Refusal?.Facts?.Values ?? []));
        var request = new ReadTrialDeltaRequest(fixture.Project, JobId: jobId);

        var read = TrialReadingDelta.Read(request);
        var check = TrialReadingDelta.Check(request, new TrialExpectations(MaxDoubledFrac: 0), TestActors.Person);

        Assert.True(check.Succeeded, check.Refusal?.Message + string.Join(" ; ", check.Refusal?.Facts?.Values ?? []));
        return (read.Value!, check.Value!);
    }
}
