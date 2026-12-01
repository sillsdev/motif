using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>The window's Review and <c>motif apply</c> must reach the same Readiness verdict from the same store.</summary>
public sealed class ReviewReadinessParityTests : IDisposable
{
    private static readonly string[] ReadinessRefusals = ["apply.not-ready", "apply.regression", "apply.dry-run-missing", "apply.dropped-grammar"];

    private readonly string _root = Path.Combine(Path.GetTempPath(), "SIL.Motif.ReviewReadinessParityTests",
        Guid.NewGuid().ToString("N"));

    public ReviewReadinessParityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public void ReviewReadinessMatchesApplyAfterBaselineMoves()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = CurrentToken(fixture);
        var promoted = Record(fixture, proposal: null, before);
        new AssessmentRepository(fixture.Database).PromoteToCurrent(promoted);
        var moved = fixture.RecordBaseline("sha256:" + new string('c', 64), "2026-09-24T13:00:00Z",
            semanticDigest: "sha256:" + new string('d', 64));
        var measured = Record(fixture, proposal, moved);
        fixture.CreateJob(proposal.Json, "2026-09-24T14:00:00Z", "trial-b", [measured], baseline: moved);
        Bind(fixture, proposal.Id);

        Assert.True(AppliesWithoutForce(fixture, proposal.Id));
        Assert.True(ReviewIsReady(fixture, proposal.Id));
    }

    [Fact]
    public void ReusedBeforeAndFreshBeforeGiveTheSameReadiness()
    {
        using var fresh = new TrialsTests.ProjectFixture(_root);
        using var reused = new TrialsTests.ProjectFixture(_root);
        var expected = ArrangeBefore(fresh, false);
        var actual = ArrangeBefore(reused, true);

        var first = ProposalReview.Read(fresh.Database, fresh.Project, expected.Value).Value!.Readiness!;
        var second = ProposalReview.Read(reused.Database, reused.Project, actual.Value).Value!.Readiness!;
        Assert.Equal(first.IsReady, second.IsReady);
        Assert.Equal(first.Reasons, second.Reasons);
        Assert.Contains(first.Reasons, reason => reason.Contains("regression", StringComparison.Ordinal));
    }

    [Fact]
    public void ReusedBeforeKeepsRegressionGateAfterNewerAssessmentsAndSemanticRecapture()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var token = CurrentToken(fixture);
        var old = new BaselineToken(token.ProjectIdentity, token.SemanticSnapshotDigest, token.ProjectionVersion,
            "2026-09-23T10:00:00Z", "sha256:" + new string('b', 64));
        var invocation = new BatchInvocationEvidence("before-invocation", "source", "sha256:source", "sha256:parser",
            "words", "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr", 1000, 200000, 1, false);
        var correctness = Record(fixture, null, old, "cat", AssessmentKinds.Correctness, invocation);
        var parse = Record(fixture, null, old, "cat", AssessmentKinds.ParseTime, invocation);
        var candidate = Record(fixture, proposal, token, "cat", matched: false);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", [candidate],
            baseline: token, baselineAssessmentIds: [parse]);
        Bind(fixture, proposal.Id);
        var before = ProposalReview.Read(fixture.Database, fixture.Project, proposal.Id.Value).Value!.Readiness!;
        Assert.False(before.IsReady);
        for (var i = 0; i < 51; i++)
        {
            var other = Record(fixture, null, token, "dog" + i, AssessmentKinds.Correctness);
            using var connection = fixture.Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Assessments SET SavedUtc='2099-01-01T00:00:00.0000000Z' WHERE AssessmentId=$id";
            command.Parameters.AddWithValue("$id", other);
            command.ExecuteNonQuery();
        }
        Assert.NotNull(new AssessmentRepository(fixture.Database).GetHeader(correctness));
        var after = ProposalReview.Read(fixture.Database, fixture.Project, proposal.Id.Value).Value!.Readiness!;
        Assert.Equal(before.IsReady, after.IsReady);
        Assert.Equal(before.Reasons, after.Reasons);
        Assert.Contains(after.Reasons, reason => reason.Contains("regression", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("purge")]
    [InlineData("sweep")]
    public void ReleasingTrialConsumersPrunesExcessBindingsAndKeepsStillHeldPairs(string release)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var token = CurrentToken(fixture);
        var bindings = new BeforeAssessmentBindingRepository(fixture.Database);
        var jobs = new SIL.Motif.Worker.Jobs.JobRepository(fixture.Database);
        var ids = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var invocation = new BatchInvocationEvidence("invocation-" + i, "source", "sha256:source", "sha256:parser",
                "words", "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr", 1000, 200000, 1, false);
            var correctness = Record(fixture, null, token, "cat", AssessmentKinds.Correctness, invocation);
            var parse = Record(fixture, null, token, "cat", AssessmentKinds.ParseTime, invocation);
            var jobId = "holding-trial-" + i;
            ids.Add(jobId);
            fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", jobId, [], baseline: token, baselineAssessmentIds: [parse]);
            var identity = new BaselineSemanticIdentity(token.ProjectIdentity, "sha256:" + i.ToString("x64"), token.ProjectionVersion);
            bindings.Bind(correctness, identity);
            bindings.Bind(parse, identity);
        }
        long Count()
        {
            using var connection = fixture.Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM BeforeAssessmentBinding";
            return (long)command.ExecuteScalar()!;
        }
        Assert.Equal(40, Count());
        if (release == "delete")
        {
            foreach (var id in ids.Skip(1)) jobs.DeleteArchived(id);
            Assert.InRange(Count(), 10, 12);
            var lastIdentity = new BaselineSemanticIdentity(token.ProjectIdentity, "sha256:" + 0.ToString("x64"), token.ProjectionVersion);
            Assert.NotNull(bindings.Find(lastIdentity, AssessmentKinds.Correctness));
            Assert.NotNull(bindings.Find(lastIdentity, AssessmentKinds.ParseTime));
            jobs.DeleteArchived(ids[0]);
        }
        else if (release == "purge")
        {
            var policy = (ArchivePolicy)Activator.CreateInstance(typeof(ArchivePolicy),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, [0], null)!;
            Assert.Equal(20, jobs.PurgeArchived(policy));
        }
        else
        {
            using (var connection = fixture.Database.OpenConnection())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "DELETE FROM Jobs";
                command.ExecuteNonQuery();
            }
            using var lease = SIL.Motif.Host.Store.ProjectParseLease.TryAcquire(fixture.Database)!;
            Assert.NotNull(lease);
            var result = StorePruneCommand.RunHeld(fixture.Database, fixture.Project, lease, 1,
                managedRoot: _root, byteBudget: long.MaxValue);
            Assert.True(result.Succeeded, result.Refusal?.Message);
        }
        Assert.Equal(10, Count());
    }

    private const string CouldNotCover = "its regression check could not cover every word";

    private sealed record BeforeRun(AssessedWord[] Words, bool Bound = false, bool Stored = true);

    private static AssessedWord Row(string word, bool matched, bool timedOut = false) =>
        timedOut ? CorrectnessFixture.Word(word, matched) with { Outcome = "timed-out", IsIncomplete = true }
            : CorrectnessFixture.Word(word, matched);

    private static string RecordRun(TrialsTests.ProjectFixture fixture, TrialsTests.SavedProposal? proposal,
        BaselineToken token, string kind, BatchInvocationEvidence? invocation, AssessedWord[] words)
    {
        var id = CanonicalId.Mint("assessment/").Value;
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(
            AssessmentId: id, ProposalId: proposal?.Id, ProposalIntentDigest: proposal?.Digest, Assessor: "pangloss",
            Kind: kind,
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:" + new string('a', 64),
            Subject: new AssessmentSubject.Words(Selection.Create("test", words.Select(word => word.Word)), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(token, MotifJson.CreateOptions()),
            OutcomeDigest: "sha256:" + new string('b', 64), SemanticDigest: "sha256:" + new string('c', 64),
            GrammarSourceSha256: "sha256:" + new string('d', 64), ModelFingerprint: "model", Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words, null, null, []) { Invocation = invocation }));
        return id;
    }

    // The current Assessment sits on an older Baseline; each Bound run is the Apply-bound one on the new identity.
    private static ReadinessProjection ReadinessOfTrial(TrialsTests.ProjectFixture fixture,
        IReadOnlyList<BeforeRun> runs, AssessedWord[] after)
    {
        var proposal = fixture.SaveProposal();
        var token = CurrentToken(fixture);
        var old = new BaselineToken(token.ProjectIdentity, "sha256:" + new string('b', 64), token.ProjectionVersion,
            token.CapturedUtc, token.BundleDigest);
        new AssessmentRepository(fixture.Database).PromoteToCurrent(
            RecordRun(fixture, null, old, RegressionChecker.RequiredKind, null, [Row("cat", true)]));
        var bindings = new BeforeAssessmentBindingRepository(fixture.Database);
        var parseIds = new List<string>();
        for (var index = 0; index < runs.Count; index++)
        {
            var run = runs[index];
            var invocation = new BatchInvocationEvidence("before-invocation-" + index, "source", "sha256:source",
                "sha256:parser", "words", "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr", 1000, 200000, 1, false);
            var runToken = run.Bound ? old : token;
            var correctness = RecordRun(fixture, null, runToken, RegressionChecker.RequiredKind, invocation, run.Words);
            var parse = RecordRun(fixture, null, runToken, AssessmentKinds.ParseTime, invocation, run.Words);
            if (run.Bound)
            {
                bindings.Bind(correctness, token.SemanticIdentity);
                bindings.Bind(parse, token.SemanticIdentity);
            }
            if (run.Stored) parseIds.Add(parse);
            else parseIds.Add("assessment/pruned-" + index);
        }
        var measured = RecordRun(fixture, proposal, token, RegressionChecker.RequiredKind, null, after);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", [measured], baselineAssessmentIds: parseIds);
        Bind(fixture, proposal.Id);
        return ProposalReview.Read(fixture.Database, fixture.Project, proposal.Id.Value).Value!.Readiness!;
    }

    [Fact]
    public void AfterAnApplyALongerTrialReusesTheBoundBeforeAndTheGateFlagsAPlantedRegression()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var readiness = ReadinessOfTrial(fixture,
            [new BeforeRun([Row("cat", true)], Bound: true), new BeforeRun([Row("dog", true)])],
            [Row("cat", false), Row("dog", true)]);
        Assert.False(readiness.IsReady);
        Assert.Contains(readiness.Reasons, reason => reason.Contains("regression", StringComparison.Ordinal));
        Assert.DoesNotContain(readiness.Reasons, reason => reason.Contains(CouldNotCover, StringComparison.Ordinal));
    }

    [Fact]
    public void ALongerTrialWithoutARegressionIsReadyWhenEveryWordIsCovered()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var readiness = ReadinessOfTrial(fixture,
            [new BeforeRun([Row("cat", true)], Bound: true), new BeforeRun([Row("dog", true)])],
            [Row("cat", true), Row("dog", true)]);
        Assert.DoesNotContain(readiness.Reasons, reason => reason.Contains("regression", StringComparison.Ordinal));
        Assert.DoesNotContain(readiness.Reasons, reason => reason.Contains(CouldNotCover, StringComparison.Ordinal));
    }

    [Fact]
    public void ABeforeWordHeldByNoRunLeavesTheProposalNotReady()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var readiness = ReadinessOfTrial(fixture, [new BeforeRun([Row("cat", true)], Bound: true)],
            [Row("cat", true), Row("dog", true)]);
        Assert.False(readiness.IsReady);
        Assert.Contains(readiness.Reasons, reason => reason.Contains(CouldNotCover, StringComparison.Ordinal));
    }

    [Fact]
    public void ABeforeRunThatWasPrunedLeavesTheProposalNotReady()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var readiness = ReadinessOfTrial(fixture,
            [new BeforeRun([Row("cat", true)], Bound: true), new BeforeRun([Row("dog", true)], Stored: false)],
            [Row("cat", true), Row("dog", true)]);
        Assert.False(readiness.IsReady);
        Assert.Contains(readiness.Reasons, reason => reason.Contains(CouldNotCover, StringComparison.Ordinal));
    }

    [Fact]
    public void ATimedOutBeforeWordInAReusedRunStillReachesTheRegressionChecker()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var readiness = ReadinessOfTrial(fixture,
            [new BeforeRun([Row("cat", true)], Bound: true), new BeforeRun([Row("dog", true, timedOut: true)])],
            [Row("cat", true), Row("dog", false)]);
        Assert.False(readiness.IsReady);
        Assert.Contains(readiness.Reasons, reason => reason.Contains("regression", StringComparison.Ordinal));
        Assert.DoesNotContain(readiness.Reasons, reason => reason.Contains(CouldNotCover, StringComparison.Ordinal));
    }

    [Fact]
    public void TheGateUsesTheTrialsOwnExactRunAndNotAnOlderRunWithTimeouts()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var token = CurrentToken(fixture);
        var old = new BaselineToken(token.ProjectIdentity, "sha256:" + new string('b', 64), token.ProjectionVersion,
            token.CapturedUtc, token.BundleDigest);
        new AssessmentRepository(fixture.Database).PromoteToCurrent(
            RecordRun(fixture, null, old, RegressionChecker.RequiredKind, null, [Row("cat", true)]));
        var bindings = new BeforeAssessmentBindingRepository(fixture.Database);
        string Run(string name, AssessedWord[] words)
        {
            var invocation = new BatchInvocationEvidence(name, "source", "sha256:source", "sha256:parser", "words",
                "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr", 1000, 200000, 1, false);
            var correctness = RecordRun(fixture, null, old, RegressionChecker.RequiredKind, invocation, words);
            var parse = RecordRun(fixture, null, old, AssessmentKinds.ParseTime, invocation, words);
            bindings.Bind(correctness, token.SemanticIdentity);
            bindings.Bind(parse, token.SemanticIdentity);
            return parse;
        }
        // The older run holds the same list with timeouts; the Trial's own run is complete and matched.
        Run("older-with-timeouts", [Row("cat", false, timedOut: true), Row("dog", false, timedOut: true)]);
        var own = Run("trial-own", [Row("cat", true), Row("dog", true)]);
        var measured = RecordRun(fixture, proposal, token, RegressionChecker.RequiredKind, null,
            [Row("cat", false), Row("dog", true)]);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", [measured], baselineAssessmentIds: [own]);
        Bind(fixture, proposal.Id);

        var readiness = ProposalReview.Read(fixture.Database, fixture.Project, proposal.Id.Value).Value!.Readiness!;
        Assert.False(readiness.IsReady);
        Assert.Contains(readiness.Reasons, reason => reason.Contains("regression", StringComparison.Ordinal));
    }

    private static CanonicalId ArrangeBefore(TrialsTests.ProjectFixture fixture, bool reuse)
    {
        var proposal = fixture.SaveProposal();
        var token = CurrentToken(fixture);
        var old = new BaselineToken(token.ProjectIdentity, "sha256:" + new string('b', 64), token.ProjectionVersion,
            token.CapturedUtc, token.BundleDigest);
        var invocation = new BatchInvocationEvidence("before-invocation", "source", "sha256:source", "sha256:parser",
            "words", "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr", 1000, 200000, 1, false);
        var correctness = Record(fixture, null, old, "cat", RegressionChecker.RequiredKind, invocation);
        new AssessmentRepository(fixture.Database).PromoteToCurrent(correctness);
        var parse = Record(fixture, null, old, "cat", AssessmentKinds.ParseTime, invocation);
        if (reuse)
        {
            var bindings = new BeforeAssessmentBindingRepository(fixture.Database);
            bindings.Bind(correctness, token.SemanticIdentity);
            bindings.Bind(parse, token.SemanticIdentity);
        }
        else Record(fixture, null, token);
        var measured = Record(fixture, proposal, token, "cat", matched: false);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", [measured], baselineAssessmentIds: [parse]);
        Bind(fixture, proposal.Id);
        return proposal.Id;
    }

    [Fact]
    public void ReviewKeepsDryRunEvidenceCurrentWhenTrialParserPinsAreUnknown()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = Arrange(fixture, "ready");

        var review = ProposalReview.Read(fixture.Database, fixture.Project, id.Value).Value!;

        Assert.True(review.Readiness!.IsReady);
        Assert.Equal(TrialFreshness.Unknown, review.Trial!.Freshness);
        Assert.True(review.Trial.DryRun!.EvidenceCurrent);
    }

    [Fact]
    public void ReviewDoesNotInferPublishedDryRunBaselineAfterAssessmentFailureAndBaselineMove()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var sourceBaseline = CurrentToken(fixture);
        fixture.CreateAssessmentFailureJobAfterDryRun(proposal.Json, "2026-09-24T11:00:00Z", "assessment-failed");
        var currentBaseline = fixture.RecordBaseline("sha256:" + new string('c', 64),
            "2026-09-24T13:00:00Z", semanticDigest: "sha256:" + new string('d', 64));

        Assert.NotEqual(sourceBaseline, currentBaseline);
        var review = ProposalReview.Read(fixture.Database, fixture.Project, proposal.Id.Value).Value!;

        Assert.Equal(proposal.Digest, review.Trial!.IntentDigest);
        Assert.Equal(JobStatus.CompletedWithAssessmentFailure, review.Trial.Status);
        Assert.Equal(TrialFreshness.Incomplete, review.Trial.Freshness);
        Assert.Equal(proposal.Digest, review.Trial.DryRun!.IntentDigest);
        Assert.False(review.Trial.DryRun.EvidenceCurrent);
    }

    [Theory]
    [InlineData("baseline-moved-without-a-new-trial", TrialFreshness.BaselineMoved)]
    [InlineData("stale-trial-digest", TrialFreshness.ProposalChanged)]
    public void ReviewProjectsDryRunEvidenceAsNotCurrentWhenItsContextMoves(string scenario,
        TrialFreshness expectedFreshness)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = Arrange(fixture, scenario);

        var review = ProposalReview.Read(fixture.Database, fixture.Project, id.Value).Value!;

        Assert.False(review.Readiness!.IsReady);
        Assert.Equal(expectedFreshness, review.Trial!.Freshness);
        Assert.False(review.Trial.DryRun!.EvidenceCurrent);
    }

    [Theory]
    [InlineData("ready", true)]
    [InlineData("baseline-moved-without-a-new-trial", false)]
    [InlineData("stale-trial-digest", false)]
    [InlineData("judgment-only-anchored", true)]
    [InlineData("judgment-only-anchor-mismatch", false)]
    [InlineData("no-anchor", false)]
    public void ReviewReadinessIsApplyAuthorizationInEveryCase(string scenario, bool expected)
    {
        using var parser = UseParser();
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = Arrange(fixture, scenario);

        var applies = AppliesWithoutForce(fixture, id);
        var review = ReviewIsReady(fixture, id);

        Assert.Equal(expected, applies);
        Assert.Equal(applies, review);
    }

    private const string NoCoveringAssessment =
        "no Assessment covers its current content, so nothing has measured what it would do";

    private const string NoDryRunBound = "no Dry Run is bound to it, so nothing has shown what it would change";

    [Theory]
    [InlineData("baseline-moved-without-a-new-trial", "its Assessment was measured against a different project state than the current one, so it has not been re-run since the project moved")]
    [InlineData("stale-trial-digest", NoCoveringAssessment)]
    [InlineData("judgment-only-anchor-mismatch", NoCoveringAssessment)]
    [InlineData("no-anchor", NoDryRunBound)]
    public void ReviewGivesTheExactReasonForEachNotReadyCase(string scenario, string expected)
    {
        using var parser = UseParser();
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = Arrange(fixture, scenario);

        var reasons = ProposalReview.Read(fixture.Database, fixture.Project, id.Value).Value!.Readiness!.Reasons;

        Assert.Equal(expected, string.Join(" | ", reasons));
    }

    [Fact]
    public void APendingDraftChangedAfterItsTrialIsNotReadyInReviewAndRefusedByPendingApply()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var id = CanonicalId.Mint("proposal/");
        var tried = Draft(id, "before");
        var proposals = new ProposalRepository(fixture.Database);
        proposals.CreateDraft(PendingChanges.DraftName, id, JsonSerializer.Serialize(tried, DraftOptions),
            ProposalRoles.PendingChanges);
        fixture.CreateJob(ProposalCommands.BuildProposalJson(tried), "2026-09-24T11:00:00Z", "trial", []);
        proposals.SaveDraft(PendingChanges.DraftName, JsonSerializer.Serialize(Draft(id, "after"), DraftOptions));

        var readiness = ProposalReview.Read(fixture.Database, fixture.Project, id.Value).Value!.Readiness!;
        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(fixture.Project.FullFwDataPath, id.Value, null));

        Assert.False(readiness.IsReady);
        Assert.Equal(NoDryRunBound, string.Join(" | ", readiness.Reasons));
        Assert.Equal("apply.trial-stale", applied.Refusal?.Code);
    }

    [Theory]
    [InlineData("introduced", false, "apply.dropped-grammar")]
    [InlineData("unchecked", false, "apply.not-ready")]
    [InlineData("clean", true, null)]
    public void ApplyJudgesTheAssessmentByTheDroppedGrammarOfTheTrialThatRecordedIt(string scenario, bool ready,
        string? refusal)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var assessmentId = Record(fixture, proposal, CurrentToken(fixture));
        DroppedGrammar? dropped = scenario switch
        {
            "introduced" => new DroppedGrammar([new("grammar.environment.invalid", [], "dropped")], 0),
            "clean" => new DroppedGrammar([], 0),
            _ => DroppedGrammar.NotChecked("no parser"),
        };
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", [assessmentId], droppedGrammar: dropped);
        new ProposalRepository(fixture.Database).SetAnchor(proposal.Id, TrialAnchorJson(fixture, proposal.Id));

        var outcome = ProposalCommands.BuildApplyProjection(fixture.Database, fixture.Project, proposal.Id.Value);

        // A ready Proposal can still be refused later for drift, which this fixture project cannot satisfy.
        if (refusal is null) Assert.DoesNotContain(outcome.Refusal?.Code, ReadinessRefusals);
        else Assert.Equal(refusal, outcome.Refusal?.Code);
        Assert.Equal(ready, ReviewIsReady(fixture, proposal.Id));
    }

    [Fact]
    public void AnAssessmentWhoseTrialIsNoLongerStoredIsNotCheckedAndTheProposalCanBeTriedAgain()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var measured = Record(fixture, proposal, CurrentToken(fixture));
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", [measured]);
        new ProposalRepository(fixture.Database).SetAnchor(proposal.Id, TrialAnchorJson(fixture, proposal.Id));
        Assert.True(ReviewIsReady(fixture, proposal.Id));
        using (var connection = fixture.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM Jobs WHERE JobId = 'trial';";
            command.ExecuteNonQuery();
        }

        var outcome = ProposalCommands.BuildApplyProjection(fixture.Database, fixture.Project, proposal.Id.Value);
        var review = ProposalReview.Read(fixture.Database, fixture.Project, proposal.Id.Value).Value!;
        var standing = TrialStanding.Of(Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value));

        Assert.Equal("apply.not-ready", outcome.Refusal?.Code);
        Assert.Contains("The Trial that made this Assessment is no longer stored", outcome.Refusal!.Message,
            StringComparison.Ordinal);
        Assert.False(review.Readiness?.IsReady ?? false);
        Assert.Equal(TrialStandingKind.NotTried, standing.Kind);
        Assert.True(standing.CanTryAgain);
    }

    private static CanonicalId Arrange(TrialsTests.ProjectFixture fixture, string scenario)
    {
        var proposals = new ProposalRepository(fixture.Database);
        if (scenario.StartsWith("judgment-only", StringComparison.Ordinal))
        {
            var (json, effects) = JudgmentProposal();
            var judgment = ProposalJsonParser.Parse(json);
            var digest = IntentDigest.Compute(judgment);
            proposals.SaveRevision(new ProposalRevisionRecord(judgment.ProposalId, digest, json,
                "proposed", null, null, null));
            var before = fixture.RecordPinnedAssessmentPair(new TrialsTests.SavedProposal(judgment.ProposalId, json, digest),
                "trial-after", AssessmentKinds.ParseTime);
            fixture.CreateJob(json, "2026-09-24T11:00:00Z", "trial", ["trial-after"], effects: effects,
                baselineAssessmentIds: [before]);
            Bind(fixture, judgment.ProposalId, mismatched: scenario.EndsWith("mismatch", StringComparison.Ordinal));
            return judgment.ProposalId;
        }

        var proposal = fixture.SaveProposal();
        var token = CurrentToken(fixture);
        var measured = Record(fixture, proposal, token);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", [measured]);
        var anchor = TrialAnchorJson(fixture, proposal.Id);
        switch (scenario)
        {
            case "baseline-moved-without-a-new-trial":
                fixture.RecordBaseline("sha256:" + new string('c', 64), "2026-09-24T13:00:00Z",
                    semanticDigest: "sha256:" + new string('d', 64));
                break;
            case "stale-trial-digest":
                var changed = ProposalCommands.BuildProposalJson(Draft(proposal.Id, "changed after the trial"));
                proposals.SaveRevision(new ProposalRevisionRecord(proposal.Id,
                    IntentDigest.Compute(ProposalJsonParser.Parse(changed)), changed, "proposed", null, null, null));
                break;
        }
        if (scenario != "no-anchor") proposals.SetAnchor(proposal.Id, anchor);
        return proposal.Id;
    }

    private static bool AppliesWithoutForce(TrialsTests.ProjectFixture fixture, CanonicalId id)
    {
        try
        {
            var outcome = ProposalCommands.BuildApplyProjection(fixture.Database, fixture.Project, id.Value);
            return outcome.Refusal is null || !ReadinessRefusals.Contains(outcome.Refusal.Code);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool ReviewIsReady(TrialsTests.ProjectFixture fixture, CanonicalId id) =>
        ProposalReview.Read(fixture.Database, fixture.Project, id.Value).Value!.Readiness?.IsReady == true;

    private static BaselineToken CurrentToken(TrialsTests.ProjectFixture fixture) =>
        new BaselineRepository(fixture.Database).GetCurrent(ProjectWorkspaceKey.Compute(fixture.Project))!.Token;

    private static IDisposable UseParser() => AmbientEnvironment.Push(new Dictionary<string, string?>
    {
        [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
    });

    private static SIL.Motif.Model.DryRun.DryRun PublishedDryRun(TrialsTests.ProjectFixture fixture, CanonicalId id)
    {
        var job = Trials.SelectJob(fixture.Database, ProjectWorkspaceKey.Compute(fixture.Project), id.Value);
        return JobCommands.ParsePublishedDryRun(job!.DryRunJson!);
    }

    private static string TrialAnchorJson(TrialsTests.ProjectFixture fixture, CanonicalId id) =>
        JsonSerializer.Serialize(PublishedDryRun(fixture, id).Anchor);

    private static void Bind(TrialsTests.ProjectFixture fixture, CanonicalId id, bool mismatched = false)
    {
        var anchor = PublishedDryRun(fixture, id).Anchor;
        if (mismatched) anchor = anchor with { EffectDigest = "sha256:" + new string('9', 64) };
        new ProposalRepository(fixture.Database).SetAnchor(id, JsonSerializer.Serialize(anchor));
    }

    private static string Record(TrialsTests.ProjectFixture fixture, TrialsTests.SavedProposal? proposal,
        BaselineToken token) => Record(fixture, proposal, token, "cat");

    private static string Record(TrialsTests.ProjectFixture fixture, TrialsTests.SavedProposal? proposal,
        BaselineToken token, string word, string? kind = null, BatchInvocationEvidence? invocation = null,
        bool matched = true)
    {
        var id = CanonicalId.Mint("assessment/").Value;
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(
            AssessmentId: id,
            ProposalId: proposal?.Id,
            ProposalIntentDigest: proposal?.Digest,
            Assessor: "pangloss",
            Kind: kind ?? RegressionChecker.RequiredKind,
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:" + new string('a', 64),
            Subject: new AssessmentSubject.Words(Selection.Create("test", [word]), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(token, MotifJson.CreateOptions()),
            OutcomeDigest: "sha256:" + new string('b', 64),
            SemanticDigest: "sha256:" + new string('c', 64),
            GrammarSourceSha256: "sha256:" + new string('d', 64),
            ModelFingerprint: "model",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words([CorrectnessFixture.Word(word, matched)], null, null, [])
                { Invocation = invocation }));
        return id;
    }

    private static readonly JsonSerializerOptions DraftOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static DraftDocument Draft(CanonicalId proposalId, string text)
    {
        using var after = JsonDocument.Parse(JsonSerializer.Serialize(new { ws = "en", text }));
        return new DraftDocument
        {
            ProposalId = proposalId.Value,
            ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["lexical"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = CanonicalId.Mint("operation/").Value,
                    Kind = "lexical/lexSense/setGloss",
                    Target = CanonicalId.Mint("lexSense/").Value,
                    After = after.RootElement.EnumerateObject()
                        .ToDictionary(property => property.Name, property => property.Value.Clone(),
                            StringComparer.Ordinal),
                },
            ],
        };
    }

    // One Notebook record carrying a judgment: the smallest Proposal the judgment-only exemption accepts.
    private static (string Json, IReadOnlyList<ExpectedEffect> Effects) JudgmentProposal()
    {
        string Mint(string prefix) => CanonicalId.Mint(prefix).Value;
        JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
        var notebook = Mint("notebook/");
        var record = Mint("record/");
        var description = Mint("description/");
        var paragraph = Mint("paragraph/");
        DraftOperation Op(string kind, string target, string? entity, object after) => new()
        {
            OperationId = Mint("operation/"), Kind = kind, Target = target, EntityId = entity,
            After = Json(after).EnumerateObject().ToDictionary(property => property.Name,
                property => property.Value.Clone(), StringComparer.Ordinal),
        };
        var operations = new List<DraftOperation>
        {
            Op(RnResearchNbkRecordsOperationKinds.Create, notebook, record, new { }),
            Op(RnGenericRecTypeOperationKinds.SetType, record, null, new { @ref = Mint("type/") }),
            Op(RnGenericRecTitleOperationKinds.Set, record, null, new { ws = "en", text = "A judgment" }),
            Op(RnGenericRecDescriptionOperationKinds.Create, record, description, new { }),
            Op(StTextParagraphsOperationKinds.Create, description, paragraph, new { @class = "StTxtPara" }),
            Op(StTxtParaContentsOperationKinds.Set, paragraph, null, new { ws = "en", text = "The sentence." }),
            Op(HumanJudgmentCustomFieldOperationKinds.Set, record, null, new { text = "data" }),
        };
        var draft = new DraftDocument
        {
            ProposalId = Mint("proposal/"),
            ContractVersions = operations.Select(operation => operation.Kind.Split('/')[0]).Distinct()
                .ToDictionary(group => group, _ => "1.0", StringComparer.Ordinal),
            Operations = operations,
        };
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RnResearchNbkRecordsOperationKinds.Create] = SnapshotFields.RnResearchNbkRecords,
            [RnGenericRecDescriptionOperationKinds.Create] = SnapshotFields.RnGenericRecDescription,
            [StTextParagraphsOperationKinds.Create] = SnapshotFields.StTextParagraphs,
            [RnGenericRecTypeOperationKinds.SetType] = SnapshotFields.RnGenericRecType,
            [RnGenericRecTitleOperationKinds.Set] = SnapshotFields.RnGenericRecTitle,
            [StTxtParaContentsOperationKinds.Set] = SnapshotFields.StTxtParaContents,
            [HumanJudgmentCustomFieldOperationKinds.Set] = SnapshotFields.RnGenericRecMotifHumanJudgment,
        };
        var empty = new Dictionary<string, string>();
        var effects = operations.Select(operation => new ExpectedEffect(CanonicalId.Parse(operation.Target!),
            fields[operation.Kind], empty, new Dictionary<string, string> { ["x"] = operation.OperationId })).ToArray();
        return (ProposalCommands.BuildProposalJson(draft), effects);
    }
}
