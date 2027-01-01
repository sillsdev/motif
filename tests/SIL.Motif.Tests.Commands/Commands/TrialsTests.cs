using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host.Texts;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Commands;

public sealed class TrialsTests : IDisposable
{
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private readonly string _root = MachineScope.Scratch("SIL.Motif.TrialsTests",
        Guid.NewGuid().ToString("N"));

    public TrialsTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    [InlineData("older-build")]
    public void ACompletedTrialWhoseContentCannotBeReadIsShownAndRefusesApply(string cause)
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "after", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"]);
        MakeContentUnreadable(fixture, proposal.Id.Value, cause);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.NotNull(trial);
        Assert.Equal(("trial", proposal.Id.Value, proposal.Digest, JobStatus.Completed),
            (trial.JobId, trial.ProposalId, trial.IntentDigest, trial.Status));
        Assert.Equal("after", trial.AssessmentIds[AssessmentKinds.Coverage]);
        Assert.NotNull(trial.CompletedUtc);
        Assert.Equal("ContentUnreadable", trial.Freshness.ToString());
        Assert.Equal(TrialStandingKind.NeedsAnotherTry, TrialStanding.Of(trial).Kind);
        Assert.False(trial.HasComparableNumbers);
        Assert.Single(Trials.ListFor(fixture.Database, fixture.Project, proposal.Id.Value));
        Assert.Equal("trial.content-unreadable",
            PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, proposal.Id, null)?.Code);
    }

    [Fact]
    public void AWorkingSetTrialWhoseContentIsGoneStillCannotStandAsEvidence()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "after", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"],
            sample: TrialSampleKind.WorkingSet);
        MakeContentUnreadable(fixture, proposal.Id.Value, "missing");

        Assert.Contains("after",
            Trials.WorkingSetAssessmentIds(fixture.Database, fixture.Project, proposal.Id));
    }

    private static void MakeContentUnreadable(ProjectFixture fixture, string proposalId, string cause)
    {
        if (cause == "older-build")
        {
            var input = JsonSerializer.Serialize(new { proposalJson = JsonSerializer.Serialize(new { proposalId }) });
            using var connection = fixture.Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE JobPayloads SET InputJson = $input;";
            command.Parameters.AddWithValue("$input", input);
            Assert.Equal(1, command.ExecuteNonQuery());
            return;
        }
        var file = Assert.Single(Directory.GetFiles(fixture.Database.FullPath + ".job-inputs", "*.proposal.json.gz"));
        if (cause == "missing") File.Delete(file);
        else File.WriteAllText(file, "not the content");
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("token-format", true)]
    [InlineData("assessor", false)]
    [InlineData("token", false)]
    [InlineData("executable", false)]
    [InlineData("missing-executable", false)]
    [InlineData("parser-work-limit", false)]
    public void TrialProjectionComparesOnlyCompatibleAssessments(string mismatch, bool comparable)
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordWorkAssessment(proposal, "before", true, mismatch);
        fixture.RecordWorkAssessment(proposal, "after", false, mismatch);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["after"],
            baselineAssessmentIds: ["before"]);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        Assert.NotNull(trial.Work);
        Assert.Equal(comparable ? 100L : null, trial.Work.BaselineWork);
        Assert.Equal(comparable ? 110L : null, trial.Work.TrialParserWork);
        Assert.False(trial.Work.WorkIncreaseWarning);
        Assert.Equal(JobStatus.Completed, trial.Status);

        // Each word carries both sides' work and the delta, only when the two Assessments are comparable (#482).
        var detailed = Trials.Read(new ReadTrialRequest(fixture.Project.FullFwDataPath, proposal.Id.Value,
            IncludeWordResults: true)).Value!;
        var word = Assert.Single(detailed.WordResults);
        Assert.Equal(110L, word.ParserWork);
        Assert.Equal(comparable ? 100L : null, word.BaselineWorkUnits);
    }

    [Fact]
    public void LatestForReadsTheNewestCompletedTrialOfTheProposal()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "correctness", AssessmentKinds.Correctness);
        var first = fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "first",
            ["correctness"], allWords: false, baselineAssessmentIds: [before]);
        var latest = fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "latest",
            ["correctness"], allWords: true, baselineAssessmentIds: [before]);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath);

        Assert.NotNull(trial);
        Assert.Equal(latest, trial.JobId);
        Assert.NotEqual(first, trial.JobId);
        Assert.Equal(proposal.Digest, trial.IntentDigest);
        Assert.Equal("correctness", trial.AssessmentIds[AssessmentKinds.Correctness]);
        Assert.Equal(["cat"], trial.Words);
        Assert.True(trial.AllWords);
        Assert.Equal(proposal.Digest, trial.DryRun!.IntentDigest);
        Assert.Equal(TrialFreshness.Current, trial.Freshness);
    }

    [Theory]
    [InlineData(JobStatus.Failed, JobFailureCategory.Unknown)]
    [InlineData(JobStatus.Cancelled, JobFailureCategory.Cancellation)]
    public void LatestForSelectsTheNewestJobEvenWhenItStopped(JobStatus terminalStatus,
        JobFailureCategory failureCategory)
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "completed", ["coverage"]);
        fixture.CreateTerminalJob(proposal.Json, "2026-09-24T12:00:00Z", "newer", terminalStatus,
            failureCategory);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.Equal("newer", trial!.JobId);
        Assert.Equal(terminalStatus, trial.Status);
    }

    [Fact]
    public void LatestForKeepsTheNewestFailureWhenNoCompletedTrialExists()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateTerminalJob(proposal.Json, "2026-09-24T11:00:00Z", "first", JobStatus.Failed,
            JobFailureCategory.Unknown);
        fixture.CreateTerminalJob(proposal.Json, "2026-09-24T12:00:00Z", "newest", JobStatus.Cancelled,
            JobFailureCategory.Cancellation);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.Equal("newest", trial!.JobId);
        Assert.Equal(JobStatus.Cancelled, trial.Status);
    }

    [Fact]
    public void FreshnessRemainsCurrentAfterRecapturingTheSameSemanticBaseline()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["coverage"], baselineAssessmentIds: [before]);
        fixture.RecordBaseline("sha256:" + new string('c', 64), "2026-09-24T13:00:00Z");

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath);

        Assert.Equal(TrialFreshness.Current, trial!.Freshness);
    }

    [Fact]
    public void FreshnessIsBaselineMovedWhenTheCurrentBaselineSemanticsDiffer()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", []);
        fixture.RecordBaseline("sha256:" + new string('c', 64), "2026-09-24T13:00:00Z",
            semanticDigest: "sha256:" + new string('2', 64));

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.Equal(TrialFreshness.BaselineMoved, trial!.Freshness);
    }

    [Fact]
    public void FreshnessIsProposalChangedWhenTheDraftDigestDiffers()
    {
        using var fixture = new ProjectFixture(_root);
        var id = CanonicalId.Mint("proposal/");
        var before = Draft(id, "before");
        var beforeJson = ProposalCommands.BuildProposalJson(before);
        var digest = IntentDigest.Compute(ProposalJsonParser.Parse(beforeJson));
        var proposals = new ProposalRepository(fixture.Database);
        proposals.CreateDraft("draft", id, JsonSerializer.Serialize(before, DraftOptions), TestActors.Person.Identity);
        fixture.CreateJob(beforeJson, "2026-09-24T11:00:00Z", "trial", []);
        proposals.SaveDraft("draft", JsonSerializer.Serialize(Draft(id, "after"), DraftOptions));

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, id.Value);

        Assert.Equal(digest, trial!.IntentDigest);
        Assert.Equal(TrialFreshness.ProposalChanged, trial.Freshness);
    }

    [Fact]
    public void FreshnessIsIncompleteWhileTheJobRuns()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateRunningJob(proposal.Json, "2026-09-24T11:00:00Z", "running");

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.Equal(TrialFreshness.Incomplete, trial!.Freshness);
        Assert.Equal(JobStatus.Running, trial.Status);
        Assert.Null(trial.CompletedUtc);
    }

    [Fact]
    public void ATrialRecordedBeforeTheSampleFieldReadsAsStratified()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "old-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "old", ["old-root"], baselineAssessmentIds: [before]);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath)!;

        Assert.Equal(TrialSampleKind.Stratified, trial.Sample);
        Assert.Null(trial.ScopeLabel);
        Assert.Equal(TrialStanding.Current, trial.Standing);
    }

    [Fact]
    public void AWorkingSetTrialStandsAsWorkingSetOnlyAndLabelsItsNumbers()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "ws-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "ws", ["ws-root"], baselineAssessmentIds: [before],
            sample: TrialSampleKind.WorkingSet);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;

        Assert.Equal(TrialStanding.WorkingSetOnly, trial.Standing);
        Assert.StartsWith("working set", trial.ScopeLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void TheStratifiedReadSkipsAWorkingSetTrialThatIsNewer()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "full-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "full", ["full-root"], baselineAssessmentIds: [before]);
        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "ws", ["full-root"], baselineAssessmentIds: [before],
            sample: TrialSampleKind.WorkingSet);

        Assert.Equal("ws", Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!.JobId);
        Assert.Equal("full",
            Trials.LatestStratifiedFor(fixture.Database, fixture.Project, proposal.Id.Value)!.JobId);
    }

    [Fact]
    public void AnotherProposalsNewerTrialDoesNotDisplaceTheGateTrial()
    {
        using var fixture = new ProjectFixture(_root);
        var gated = fixture.SaveProposal();
        var other = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(gated, "gate-root", AssessmentKinds.Coverage);
        var otherBefore = fixture.RecordPinnedAssessmentPair(other, "other-root", AssessmentKinds.Coverage);
        fixture.CreateJob(gated.Json, "2026-09-24T11:00:00Z", "gate", ["gate-root"], baselineAssessmentIds: [before]);
        fixture.CreateJob(other.Json, "2026-09-24T12:00:00Z", "other", ["other-root"], baselineAssessmentIds: [otherBefore]);

        var trial = Trials.LatestStratifiedFor(fixture.Database, fixture.Project, gated.Id.Value, FakeParser.ExecutablePath)!;

        Assert.Equal("gate", trial.JobId);
        Assert.Equal(TrialFreshness.Current, trial.Freshness);
    }

    [Fact]
    public void AWordListTrialOfTheSameProposalDoesNotDisplaceTheGateTrial()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "gate-root", AssessmentKinds.Coverage);
        var wsBefore = fixture.RecordPinnedAssessmentPair(proposal, "ws-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "gate", ["gate-root"], baselineAssessmentIds: [before]);
        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "ws", ["ws-root"], baselineAssessmentIds: [wsBefore],
            sample: TrialSampleKind.WorkingSet);

        var gate = Trials.ListFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath)
            .Single(record => record.JobId == "gate");

        Assert.Equal(TrialFreshness.Current, gate.Freshness);
        Assert.Equal("gate", Trials.SelectGateJob(fixture.Database, ProjectWorkspaceKey.Compute(fixture.Project),
            proposal.Id.Value)!.JobId);
    }

    [Fact]
    public void ANewerGateTrialOfTheSameProposalDisplacesTheOlderOne()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var first = fixture.RecordPinnedAssessmentPair(proposal, "first-root", AssessmentKinds.Coverage);
        var second = fixture.RecordPinnedAssessmentPair(proposal, "second-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "first", ["first-root"], baselineAssessmentIds: [first]);
        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "second", ["second-root"], baselineAssessmentIds: [second]);

        var trials = Trials.ListFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath);

        Assert.Equal(TrialFreshness.Historical, trials.Single(record => record.JobId == "first").Freshness);
        Assert.Equal(TrialFreshness.Current, trials.Single(record => record.JobId == "second").Freshness);
    }

    [Fact]
    public void AGrammarEditDisplacesTheGateTrial()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "gate-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "gate", ["gate-root"], baselineAssessmentIds: [before]);
        fixture.RecordBaseline("sha256:" + new string('c', 64), "2026-09-24T13:00:00Z",
            semanticDigest: "sha256:" + new string('2', 64));

        var trial = Trials.LatestStratifiedFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath)!;

        Assert.Equal(TrialFreshness.BaselineMoved, trial.Freshness);
    }

    [Fact]
    public void AGateTrialFollowedByAWordListTrialStillPassesTheTrialCheck()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "gate-root", AssessmentKinds.Coverage);
        var wsBefore = fixture.RecordPinnedAssessmentPair(proposal, "ws-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "gate", ["gate-root"], baselineAssessmentIds: [before]);
        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "ws", ["ws-root"], baselineAssessmentIds: [wsBefore],
            sample: TrialSampleKind.WorkingSet);

        var gate = Trials.GateTrialFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath)!;

        Assert.Equal("gate", gate.JobId);
        Assert.Equal(TrialFreshness.Current, gate.Freshness);
        Assert.Null(PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, proposal.Id, FakeParser.ExecutablePath));
        Assert.Equal("ws", Trials.NewerWorkingSetJob(fixture.Database, ProjectWorkspaceKey.Compute(fixture.Project),
            proposal.Id.Value, "gate")!.JobId);
    }

    [Fact]
    public void AWordListTrialOnAnEditedProposalDoesNotRescueTheStaleGateTrial()
    {
        using var fixture = new ProjectFixture(_root);
        var id = CanonicalId.Mint("proposal/");
        var beforeJson = ProposalCommands.BuildProposalJson(Draft(id, "before"));
        var proposals = new ProposalRepository(fixture.Database);
        proposals.CreateDraft("draft", id, JsonSerializer.Serialize(Draft(id, "before"), DraftOptions), TestActors.Person.Identity);
        fixture.CreateJob(beforeJson, "2026-09-24T11:00:00Z", "gate", []);
        proposals.SaveDraft("draft", JsonSerializer.Serialize(Draft(id, "after"), DraftOptions));
        fixture.CreateJob(ProposalCommands.BuildProposalJson(Draft(id, "after")), "2026-09-24T12:00:00Z", "ws", [],
            sample: TrialSampleKind.WorkingSet);

        var gate = Trials.GateTrialFor(fixture.Database, fixture.Project, id.Value, FakeParser.ExecutablePath)!;
        var refusal = PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, id, FakeParser.ExecutablePath);

        Assert.Equal("gate", gate.JobId);
        Assert.Equal(TrialFreshness.ProposalChanged, gate.Freshness);
        Assert.Equal("apply.trial-stale", refusal?.Code);
        Assert.DoesNotContain("working-set", refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AWorkingSetTrialPublishesNoDryRunForApplyToBindAndIsRefusedByTheTrialCheck()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "ws-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "ws", ["ws-root"], baselineAssessmentIds: [before],
            sample: TrialSampleKind.WorkingSet);

        Assert.Null(ProposalCommands.TrialDryRun(fixture.Database, fixture.Project, proposal.Id));
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        Assert.Equal("trial.working-set-not-a-gate", Trials.WorkingSetRefusal(trial, "apply this Proposal")!.Code);
    }

    [Fact]
    public void TheApplyTrialCheckAcceptsAnOrdinaryTrialEvenWhenAWordListTrialIsNewer()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "full-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "full", ["full-root"], baselineAssessmentIds: [before]);
        Assert.Null(PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, proposal.Id,
            FakeParser.ExecutablePath));

        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "ws", ["full-root"], baselineAssessmentIds: [before],
            sample: TrialSampleKind.WorkingSet);

        // A newer word-list Trial leaves the ordinary Trial as the gate.
        Assert.Null(PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, proposal.Id,
            FakeParser.ExecutablePath));
    }

    [Fact]
    public void TheApplyTrialCheckRefusesAProposalWhoseOnlyTrialIsAWordListTrial()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "ws-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "ws", ["ws-root"], baselineAssessmentIds: [before],
            sample: TrialSampleKind.WorkingSet);

        var refusal = PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, proposal.Id,
            FakeParser.ExecutablePath);
        Assert.Equal("trial.working-set-not-a-gate", refusal?.Code);
        Assert.Contains("working-set Trial", refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheApplyTrialCheckNamesTheListedStemSettingWhenItChanged()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "setting-root", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "setting", ["setting-root"], baselineAssessmentIds: [before]);
        File.WriteAllText(Path.ChangeExtension(fixture.Project.FullFwDataPath, ".motif.toml"),
            "[parser]\nrefuse-listed-stem-guesses = true\n");

        var refusal = PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, proposal.Id,
            FakeParser.ExecutablePath);

        Assert.Equal("apply.trial-stale", refusal?.Code);
        Assert.Contains("refuse-listed-stem-guesses", refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheApplyTrialCheckAcceptsAfterDifferingBySettingOnlyWhenCandidateGuessRootsOffIsRecorded()
    {
        using var fixture = new ProjectFixture(_root);
        File.WriteAllText(Path.ChangeExtension(fixture.Project.FullFwDataPath, ".motif.toml"),
            "[parser]\nrefuse-listed-stem-guesses = true\n");
        var raw = ParserIdentity.KeyOf(FakeParser.ExecutablePath)!;
        var hashed = SIL.Motif.Host.PanGloss.ListedStemGuesses.ParserKey(raw, true);

        SIL.Motif.Contract.Commands.Refusal? Run(bool recordGuessRootsOff)
        {
            var proposal = fixture.SaveProposal();
            BatchInvocationEvidence Inv(string id, string digest) => new("inv-" + id, "src", "src-h", digest,
                "w", "w-h", "t", "t-h", "e", "e-h", null, ParserWorkLimit.Default, 1);
            var afterId = (recordGuessRootsOff ? "off-" : "plain-") + "after";
            var beforeId = (recordGuessRootsOff ? "off-" : "plain-") + "before";
            fixture.RecordAssessment(proposal, afterId, AssessmentKinds.Coverage, invocation: Inv(afterId, raw));
            fixture.RecordProjectAssessment(beforeId, AssessmentKinds.Coverage, Inv(beforeId, hashed),
                [new AssessedWord("cat", "analysed", [])]);
            fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "job-" + afterId, [afterId],
                baselineAssessmentIds: [beforeId], candidateGuessRootsOff: recordGuessRootsOff ? true : null);
            return PendingChangesWorkflow.CheckTrial(fixture.Database, fixture.Project, proposal.Id,
                FakeParser.ExecutablePath);
        }

        Assert.Null(Run(recordGuessRootsOff: true));
        var refusal = Run(recordGuessRootsOff: false);
        Assert.Equal("apply.trial-stale", refusal?.Code);
        Assert.Contains("refuse-listed-stem-guesses", refusal!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AProposalWithNoTrialIsNotTried()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();

        Assert.Equal(TrialStanding.NotTried,
            TrialStanding.Of(Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)));
        Assert.False(Trials.LatestForAll(fixture.Database, fixture.Project).ContainsKey(proposal.Id.Value));
    }

    [Fact]
    public void ARunningTrialIsTryingAndCannotBeTriedAgain()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "completed", ["coverage"]);
        fixture.CreateRunningJob(proposal.Json, "2026-09-24T12:00:00Z", "running");

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.Equal("running", trial!.JobId);
        Assert.Equal(TrialStanding.Trying, trial.Standing);
        Assert.False(trial.Standing.CanTryAgain);
        Assert.False(trial.HasComparableNumbers);
    }

    [Fact]
    public void ATrialThatOnlyFailedIsFailed()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateTerminalJob(proposal.Json, "2026-09-24T11:00:00Z", "failed", JobStatus.Failed,
            JobFailureCategory.Unknown);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.Equal(TrialStanding.Failed, trial!.Standing);
        Assert.True(trial.Standing.CanTryAgain);
    }

    [Fact]
    public void AFailedRetryAfterAGoodTrialSupersedesItsStandingInBothReads()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "good", ["coverage"]);
        fixture.CreateTerminalJob(proposal.Json, "2026-09-24T12:00:00Z", "retry", JobStatus.Failed,
            JobFailureCategory.Unknown);

        var one = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);
        var all = Trials.LatestForAll(fixture.Database, fixture.Project)[proposal.Id.Value];

        Assert.Equal("retry", one!.JobId);
        Assert.Equal("retry", all.JobId);
        Assert.Equal(TrialStanding.Failed, one.Standing);
        Assert.Equal(one.Standing, all.Standing);
    }

    [Fact]
    public void StatusReadersCannotPreferAnOlderDroppedGrammarResultForAnAssessment()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial-a", ["coverage"]);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial-z", ["coverage"],
            droppedGrammar: DroppedGrammar.NotChecked("The newest recorded check was not available."));
        fixture.CreateTerminalJob(proposal.Json, "2026-09-24T12:00:00Z", "retry", JobStatus.Failed,
            JobFailureCategory.Infrastructure);

        var index = Trials.DroppedGrammarByAssessment(fixture.Database, fixture.Project, proposal.Id);

        Assert.False(index["coverage"].Checked);
    }

    [Fact]
    public void StatusReadersCannotCallUnpinnedTrialEvidenceCurrent()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["coverage"]);

        var single = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var bulk = Trials.LatestForAll(fixture.Database, fixture.Project)[proposal.Id.Value];

        Assert.NotEqual(TrialFreshness.Current, single.Freshness);
        Assert.Equal(single.Freshness, bulk.Freshness);
        Assert.True(single.Standing.CanTryAgain);
    }

    [Fact]
    public void TheWindowReadAndTheReviewReadAgreeOnTheJobAndTheParserFreshness()
    {
        var changedParser = FakeParser.Copy(Path.Combine(_root, "changed-parser"));
        using (var append = new FileStream(changedParser, FileMode.Append)) append.WriteByte(1);

        foreach (var newer in new[] { "completed", "cancelled" })
        foreach (var parser in new[] { FakeParser.ExecutablePath, changedParser })
        {
            using var fixture = new ProjectFixture(Path.Combine(_root, newer + "-" + Path.GetFileName(Path.GetDirectoryName(parser))));
            var proposal = fixture.SaveProposal();
            var firstBefore = fixture.RecordPinnedAssessmentPair(proposal, "first", AssessmentKinds.Coverage);
            fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "first-job", ["first"],
                baselineAssessmentIds: [firstBefore]);
            if (newer == "completed")
            {
                var secondBefore = fixture.RecordPinnedAssessmentPair(proposal, "second", AssessmentKinds.Coverage);
                fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "second-job", ["second"],
                    baselineAssessmentIds: [secondBefore]);
            }
            else
                fixture.CreateTerminalJob(proposal.Json, "2026-09-24T12:00:00Z", "second-job", JobStatus.Cancelled,
                    JobFailureCategory.Cancellation);

            var record = Trials.Read(new ReadTrialRequest(fixture.Project.FullFwDataPath, proposal.Id.Value), parser).Value!;
            var review = new SIL.Motif.Commands.Review.TrialReviewCommands(fixture.Database, parser).Read(
                new SIL.Motif.Contract.Review.ReviewReadRequest(ProjectWorkspaceKey.Compute(fixture.Project),
                    proposal.Id.Value)).Value;

            var label = $"{newer} newer job, parser {Path.GetFileName(Path.GetDirectoryName(parser))}";
            Assert.Equal("second-job", record.JobId);
            var reviewJob = review switch
            {
                SIL.Motif.Contract.Review.AvailableTrialResult available => available.Report.ReportId.Split('/').Last(),
                SIL.Motif.Contract.Review.TrialJobResult job => job.JobId,
                _ => throw new Xunit.Sdk.XunitException(label + ": unexpected " + review?.GetType().Name),
            };
            Assert.Equal(record.JobId, reviewJob);
            if (review is not SIL.Motif.Contract.Review.AvailableTrialResult shown) continue;
            var freshness = shown.Report.Freshness;
            var parserChanged = freshness.Reasons.Contains("parser-changed");
            Assert.Equal(parser == changedParser, parserChanged);
            Assert.Equal(parserChanged, record.Freshness == TrialFreshness.ParserChanged);
            Assert.Equal(freshness.Relation == SIL.Motif.Contract.Review.FreshnessRelation.Current,
                record.Freshness == TrialFreshness.Current);
        }
    }

    [Fact]
    public void WithNoParserNamedTheReadUsesTheRunnersResolverAndSoAgreesWhenItsParserChanges()
    {
        var configured = FakeParser.Copy(Path.Combine(_root, "configured-parser"));
        using (var append = new FileStream(configured, FileMode.Append)) append.WriteByte(1);
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "only", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "only-job", ["only"], baselineAssessmentIds: [before]);

        using var _ = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = configured });
        Assert.Equal(configured, JobRunnerLaunchOptions.ResolveParserPath());
        Assert.Equal(configured, JobRunnerLaunchOptions.FromEnvironment().ParserPath);

        var unnamed = Trials.Read(new ReadTrialRequest(fixture.Project.FullFwDataPath, proposal.Id.Value)).Value!;
        var named = Trials.Read(new ReadTrialRequest(fixture.Project.FullFwDataPath, proposal.Id.Value),
            JobRunnerLaunchOptions.ResolveParserPath()).Value!;

        Assert.Equal(TrialFreshness.ParserChanged, unnamed.Freshness);
        Assert.Equal(named.Freshness, unnamed.Freshness);
    }

    [Fact]
    public void WithNoParserFoundTheReadReportsUnknownFreshness()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "only", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "only-job", ["only"], baselineAssessmentIds: [before]);

        // A configured parser that does not exist is authoritative: discovery stops and finds none.
        using var _ = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = Path.Combine(_root, "no-such-parser") });
        Assert.Null(JobRunnerLaunchOptions.ResolveParserPath());

        var record = Trials.Read(new ReadTrialRequest(fixture.Project.FullFwDataPath, proposal.Id.Value)).Value!;

        Assert.Equal(TrialFreshness.Unknown, record.Freshness);
    }

    [Theory]
    [InlineData("recorded-none")]
    [InlineData("timed-out")]
    public void ACompletedTrialWhoseDroppedGrammarWasNotCheckedNeedsAnotherTry(string how)
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var before = fixture.RecordPinnedAssessmentPair(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["coverage"],
            baselineAssessmentIds: [before], droppedGrammar: how == "timed-out"
                ? DroppedGrammar.NotChecked("The grammar check did not finish within 10 minutes.") : null,
            recordDroppedGrammar: how == "timed-out");

        var one = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value, FakeParser.ExecutablePath)!;
        var all = Trials.LatestForAll(fixture.Database, fixture.Project, FakeParser.ExecutablePath)[proposal.Id.Value];

        Assert.Equal(TrialFreshness.Current, one.Freshness);
        Assert.Equal(TrialStanding.NeedsAnotherTry(TrialStaleReason.DroppedGrammarNotChecked), one.Standing);
        Assert.True(one.Standing.CanTryAgain);
        Assert.Equal(one.Standing, all.Standing);
    }

    [Fact]
    public void AStaleTrialNeedsAnotherTryAndSaysWhy()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["coverage"]);
        fixture.RecordBaseline("sha256:" + new string('c', 64), "2026-09-24T13:00:00Z",
            semanticDigest: "sha256:" + new string('2', 64));

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);

        Assert.Equal(TrialStanding.NeedsAnotherTry(TrialStaleReason.BaselineMoved), trial!.Standing);
        Assert.True(trial.HasComparableNumbers);
    }

    [Fact]
    public void LatestForAllChoosesEachProposalsTrialAsLatestForDoes()
    {
        using var fixture = new ProjectFixture(_root);
        var first = fixture.SaveProposal();
        var second = fixture.SaveProposal();
        var untried = fixture.SaveProposal();
        fixture.RecordAssessment(first, "first-parse-time", AssessmentKinds.Coverage);
        fixture.CreateJob(first.Json, "2026-09-24T11:00:00Z", "first-good", ["first-parse-time"]);
        fixture.CreateTerminalJob(first.Json, "2026-09-24T12:00:00Z", "first-failed", JobStatus.Cancelled,
            JobFailureCategory.Cancellation);
        fixture.CreateTerminalJob(second.Json, "2026-09-24T11:30:00Z", "second-failed", JobStatus.Failed,
            JobFailureCategory.Unknown);
        fixture.CreateRunningJob(second.Json, "2026-09-24T12:30:00Z", "second-running");

        var all = Trials.LatestForAll(fixture.Database, fixture.Project);

        Assert.Equal(2, all.Count);
        foreach (var proposal in new[] { first, second })
        {
            var one = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value);
            Assert.Equal(one!.JobId, all[proposal.Id.Value].JobId);
            Assert.Equal(one.Standing, all[proposal.Id.Value].Standing);
        }
        Assert.Equal("second-running", all[second.Id.Value].JobId);
        Assert.Equal(TrialStanding.NotTried, TrialStanding.Of(all.GetValueOrDefault(untried.Id.Value)));
    }

    [Fact]
    public void ATrialRecordsWhetherItMeasuredChosenWordsOrAllWords()
    {
        using var fixture = new ProjectFixture(_root);
        var chosen = fixture.SaveProposal();
        var all = fixture.SaveProposal();
        fixture.CreateJob(chosen.Json, "2026-09-24T11:00:00Z", "chosen", []);
        fixture.CreateJob(all.Json, "2026-09-24T11:00:00Z", "all", [], allWords: true);

        Assert.Equal(TrialWordScope.ChosenWords,
            Trials.LatestFor(fixture.Database, fixture.Project, chosen.Id.Value)!.WordScope);
        Assert.Equal(TrialWordScope.AllWords,
            Trials.LatestFor(fixture.Database, fixture.Project, all.Id.Value)!.WordScope);
    }

    [Fact]
    public void ATrialQueuedWithTypedComposedWordsReadsBackTheirNfdSpelling()
    {
        const string composed = "\u0BAA\u0BCA\u0BA9\u0BCD";
        var decomposed = composed.Normalize(System.Text.NormalizationForm.FormD);
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateRunningJob(proposal.Json, "2026-09-24T11:00:00Z", "typed", [composed, decomposed, "cat"]);

        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;

        Assert.Equal([decomposed, "cat"], trial.Words);
    }

    [Fact]
    public void ATrialOfTheDefaultSelectionSaysSo()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateRunningJob(proposal.Json, "2026-09-24T11:00:00Z", "selection", words: null);

        Assert.Equal(TrialWordScope.DefaultSelection,
            Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!.WordScope);
    }

    [Fact]
    public void LatestForIsNullWithoutATrial()
    {
        using var fixture = new ProjectFixture(_root);

        Assert.Null(Trials.LatestFor(fixture.Database, fixture.Project, CanonicalId.Mint().Value));
    }

    [Fact]
    public void ForTrialBuildsASetWithTrialOriginAndTheSourceBaselineToken()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage);
        fixture.RecordAssessment(proposal, "correctness", AssessmentKinds.Correctness);
        var jobId = fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial",
            ["coverage", "correctness"]);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;

        var result = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(fixture.Token, result.Value!.Baseline);
        Assert.Equal("coverage", result.Value.RootAssessmentId);
        Assert.Equal("correctness", result.Value.MeasurementIds[AssessmentKinds.Correctness]);
        Assert.Equal(EvidenceOriginKind.Trial, result.Value.Origin.Kind);
        Assert.Equal(proposal.Id.Value, result.Value.Origin.ProposalId);
        Assert.Equal(proposal.Digest, result.Value.Origin.IntentDigest);
        Assert.Equal(jobId, result.Value.Origin.JobId);
    }

    [Fact]
    public void TrialWordResultsAreLoadedOnlyWhenRequested()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "coverage", AssessmentKinds.Coverage,
            projectStanding: ProjectStanding.Approved);
        var tokenJson = JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions());
        var grammar = new GrammarCheckResponse([], HasBaseline: true);
        new TrialGrammarCheckRepository(fixture.Database).Save(fixture.Token, proposal.Id, proposal.Digest,
            "sha256:selection", grammar);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["coverage"]);

        var summary = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var read = Trials.Read(new ReadTrialRequest(fixture.Project.FullFwDataPath, proposal.Id.Value,
            IncludeWordResults: true));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var trial = read.Value!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);

        Assert.Empty(summary.WordResults);
        Assert.Equal(ProjectStanding.Approved, Assert.Single(trial.WordResults).ProjectStanding);
        Assert.Equal("trial:" + proposal.Id.Value + ":" + proposal.Digest, trial.GrammarCheckId);
        Assert.Equal(trial.GrammarCheckId, set.Value!.GrammarCheckId);
        Assert.Null(new GrammarCheckRepository(fixture.Database).GetLatest(tokenJson));
    }

    [Fact]
    public void TrialGrammarChecksRemainScopedToTheDigestThatProducedThem()
    {
        using var fixture = new ProjectFixture(_root);
        var first = fixture.SaveProposal();
        var secondJson = ProposalCommands.BuildProposalJson(Draft(first.Id, "second revision"));
        var secondDigest = IntentDigest.Compute(ProposalJsonParser.Parse(secondJson));
        var second = new SavedProposal(first.Id, secondJson, secondDigest);
        fixture.RecordAssessment(first, "root/first", AssessmentKinds.Coverage);
        fixture.RecordAssessment(second, "root/second", AssessmentKinds.Coverage);
        fixture.CreateJob(first.Json, "2026-09-24T11:00:00Z", "trial/first", ["root/first"]);
        fixture.CreateJob(second.Json, "2026-09-24T12:00:00Z", "trial/second", ["root/second"]);
        var checks = new TrialGrammarCheckRepository(fixture.Database);
        checks.Save(fixture.Token, first.Id, first.Digest, "sha256:first-selection",
            new GrammarCheckResponse([], HasBaseline: true));
        checks.Save(fixture.Token, second.Id, second.Digest, "sha256:second-selection",
            new GrammarCheckResponse([], HasBaseline: false));
        var tokenJson = JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions());

        var repository = new GrammarCheckRepository(fixture.Database);

        Assert.True(repository.GetLatest(tokenJson, first.Id.Value, first.Digest)!.HasBaseline);
        Assert.False(repository.GetLatest(tokenJson, second.Id.Value, second.Digest)!.HasBaseline);
        Assert.Null(repository.GetLatest(tokenJson, first.Id.Value, "sha256:unknown"));
        var trials = Trials.ListFor(fixture.Database, fixture.Project, first.Id.Value);
        Assert.Equal(2, trials.Count);
        Assert.Contains(trials, trial => trial.IntentDigest == first.Digest &&
            trial.GrammarCheckId == "trial:" + first.Id.Value + ":" + first.Digest);
        Assert.Contains(trials, trial => trial.IntentDigest == second.Digest &&
            trial.GrammarCheckId == "trial:" + second.Id.Value + ":" + second.Digest);
    }

    [Fact]
    public void ANewestTrialWhoseAssessmentRowsWerePrunedReadsAsNotTriedNotAsTheOlderOne()
    {
        using var fixture = new ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "root/valid", AssessmentKinds.Coverage);
        var validJob = fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/valid", ["root/valid"]);
        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "trial/pruned", ["root/pruned"]);

        Assert.Null(Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value));
        Assert.Equal([validJob], Trials.ListFor(fixture.Database, fixture.Project, proposal.Id.Value)
            .Select(trial => trial.JobId));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static JsonSerializerOptions DraftOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private static DraftDocument Draft(CanonicalId proposalId, string text, int operations = 1)
    {
        using var after = JsonDocument.Parse(JsonSerializer.Serialize(new { ws = "en", text }));
        return new DraftDocument
        {
            ProposalId = proposalId.Value,
            ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["lexical"] = "1.0" },
            Operations = [.. Enumerable.Range(0, operations).Select(_ => new DraftOperation
            {
                OperationId = CanonicalId.Mint("operation/").Value,
                Kind = "lexical/lexSense/setGloss",
                Target = CanonicalId.Mint("lexSense/").Value,
                After = after.RootElement.EnumerateObject()
                    .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal),
            })],
        };
    }

    internal sealed class ProjectFixture : IDisposable
    {
        private readonly string _root;
        private readonly string _tokenJson;
        private readonly ProposalRepository _proposals;
        private readonly JobRepository _jobs;
        private readonly AssessmentRepository _assessments;
        private readonly Guid _textId = Guid.NewGuid();
        private readonly bool _includeIndexedText;
        private readonly bool _includeSecondWord;

        public ProjectFixture(string testRoot, bool includeIndexedText = false, bool includeSecondWord = false)
        {
            _includeIndexedText = includeIndexedText;
            _includeSecondWord = includeSecondWord;
            _root = Path.Combine(testRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_root);
            var path = Path.Combine(_root, "project.fwdata");
            File.WriteAllText(path, "synthetic project marker");
            Project = new ProjectLocator(path, "project");
            Database = MotifDatabase.OpenOwned(Path.Combine(_root, "project.motif.db"), Project,
                MotifSchema.CurrentSchema, new Version(1, 0));
            Token = new BaselineToken("project-id", "sha256:" + new string('1', 64), "projection-v1",
                "2026-09-24T10:00:00Z", "sha256:" + new string('a', 64));
            _tokenJson = JsonSerializer.Serialize(Token, MotifJson.CreateOptions());
            _proposals = new ProposalRepository(Database);
            _jobs = new JobRepository(Database);
            _assessments = new AssessmentRepository(Database);
            RecordBaseline(Token.BundleDigest, Token.CapturedUtc);
        }

        public ProjectLocator Project { get; }
        public MotifDatabase Database { get; }
        public BaselineToken Token { get; }
        public Guid TextId => _textId;

        public void SetDefaultSelection(IReadOnlyList<Guid> textIds, IReadOnlyList<string> addedWords) =>
            new NamedSelectionRepository(Database).SetDefault("Default", textIds, addedWords,
                new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null),
                expectedRevision: null);

        public SavedProposal SaveProposal() => SaveLargeProposal(1);

        public SavedProposal SaveLargeProposal(int operations)
        {
            var id = CanonicalId.Mint("proposal/");
            var json = ProposalCommands.BuildProposalJson(Draft(id, "proposal", operations));
            var digest = IntentDigest.Compute(ProposalJsonParser.Parse(json));
            _proposals.SaveRevision(new ProposalRevisionRecord(id, digest, json, "proposed", null, null, null), TestActors.Person.Identity);
            return new SavedProposal(id, json, digest);
        }

        // A Proposal that needs no Correctness Assessment: it only adds a vernacular writing system.
        public SavedProposal SaveWritingSystemAddProposal()
        {
            var id = CanonicalId.Mint("proposal/");
            var draft = Draft(id, "proposal");
            draft.ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["writingSystems"] = "1.0" };
            draft.Operations[0].Kind = LangProjectVernacularWritingSystemOperationKinds.AddVernacular;
            draft.Operations[0].Target = CanonicalId.FromGuid(Guid.NewGuid()).Value;
            var json = ProposalCommands.BuildProposalJson(draft);
            var digest = IntentDigest.Compute(ProposalJsonParser.Parse(json));
            _proposals.SaveRevision(new ProposalRevisionRecord(id, digest, json, "proposed", null, null, null), TestActors.Person.Identity);
            return new SavedProposal(id, json, digest);
        }

        public BaselineToken RecordBaseline(string bundleDigest, string capturedUtc,
            DateTimeOffset? sourceLastWriteUtc = null, string? semanticDigest = null)
        {
            var token = new BaselineToken("project-id", semanticDigest ?? "sha256:" + new string('1', 64),
                "projection-v1", capturedUtc, bundleDigest);
            var baselineRoot = Path.Combine(_root, "baseline-" + capturedUtc.Replace(':', '-'));
            new BaselineRepository(Database).Record(ProjectWorkspaceKey.Compute(Project),
                new BaselinePublication(baselineRoot, Path.Combine(baselineRoot, "project.fwdata"), token),
                sourceLastWriteUtc ?? DateTimeOffset.Parse("2026-09-24T10:30:00Z"),
                DateTimeOffset.Parse(capturedUtc),
                _includeIndexedText
                    ? new TextWordsProjection([new TextWordsProjectedText(_textId, "Text", [], [])], [])
                    : TestTextWords.Empty,
                _includeSecondWord
                    ? new ProjectSummarySnapshot(2, 4, 2, 0, ["cat", "dog"],
                        [new ProjectTextSummary(_textId, "Text", 2, 4,
                            new Dictionary<string, int>(StringComparer.Ordinal) { ["cat"] = 1, ["dog"] = 3 })])
                    : new ProjectSummarySnapshot(2, 2, 2, 0, ["cat"],
                        [new ProjectTextSummary(_textId, "Text", 1, 1,
                            new Dictionary<string, int>(StringComparer.Ordinal) { ["cat"] = 1 })]));
            return token;
        }

        public string CreateJob(string proposalJson, string createdUtc, string jobId,
            IReadOnlyList<string> assessmentIds, bool allWords = false,
            IReadOnlyList<SIL.Motif.Model.Effects.ExpectedEffect>? effects = null, BaselineToken? baseline = null,
            IReadOnlyList<string>? baselineAssessmentIds = null, DroppedGrammar? droppedGrammar = null,
            bool recordDroppedGrammar = true, string? sample = null, bool? candidateGuessRootsOff = null)
        {
            var job = CreateRunningJob(proposalJson, createdUtc, jobId, ["cat"], allWords, baselineAssessmentIds, sample);
            var dryRun = PublishedDryRun(ProposalJsonParser.Parse(proposalJson), effects);
            job = _jobs.PublishDryRun(job.JobId, dryRun, job.Version);
            var completion = JsonSerializer.Serialize(new
            {
                baselineToken = baseline ?? Token,
                assessmentIds,
                allWords,
                droppedGrammar = recordDroppedGrammar ? droppedGrammar ?? new DroppedGrammar([], 0) : null,
                build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
                candidateGuessRootsOff,
            }, MotifJson.CreateOptions());
            _jobs.Transition(job.JobId, JobStatus.Completed, completion);
            return jobId;
        }

        public string CreateAssessmentFailureJobAfterDryRun(string proposalJson, string createdUtc, string jobId)
        {
            var job = CreateRunningJob(proposalJson, createdUtc, jobId);
            job = _jobs.PublishDryRun(job.JobId, PublishedDryRun(ProposalJsonParser.Parse(proposalJson)), job.Version);
            var result = JsonSerializer.Serialize(new { detail = "Assessment failed after Dry Run publication." },
                MotifJson.CreateOptions());
            _jobs.Transition(job.JobId, JobStatus.CompletedWithAssessmentFailure, job.Version, result);
            return jobId;
        }

        public string CreateDefaultSelectionJob(string proposalJson, string createdUtc, string jobId,
            IReadOnlyList<string> assessmentIds)
        {
            var job = CreateRunningJob(proposalJson, createdUtc, jobId, null);
            var dryRun = PublishedDryRun(ProposalJsonParser.Parse(proposalJson));
            job = _jobs.PublishDryRun(job.JobId, dryRun, job.Version);
            var completion = JsonSerializer.Serialize(new
            {
                baselineToken = Token,
                assessmentIds,
                allWords = false,
                droppedGrammar = new DroppedGrammar([], 0),
                build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
            }, MotifJson.CreateOptions());
            _jobs.Transition(job.JobId, JobStatus.Completed, completion);
            return jobId;
        }

        public JobRecord CreateRunningJob(string proposalJson, string createdUtc, string jobId, bool allWords = false)
            => CreateRunningJob(proposalJson, createdUtc, jobId, ["cat"], allWords);

        public JobRecord CreateRunningJob(string proposalJson, string createdUtc, string jobId,
            IReadOnlyList<string>? words, bool allWords = false, IReadOnlyList<string>? baselineAssessmentIds = null,
            string? sample = null)
            => CreateRunningJobNaming(StoredProposalRevision.Content(Database, proposalJson), createdUtc, jobId,
                words, allWords, baselineAssessmentIds, sample);

        /// <summary>A running Trial whose input names exactly this, which the store may not be able to supply.</summary>
        public JobRecord CreateRunningJobNaming(ProposalRevisionReference? proposal, string createdUtc, string jobId,
            IReadOnlyList<string>? words = null, bool allWords = false,
            IReadOnlyList<string>? baselineAssessmentIds = null, string? sample = null)
        {
            var input = JsonSerializer.Serialize(new
            {
                proposal,
                scope = (string?)null,
                words,
                allWords,
                baselineAssessmentIds,
                sample,
                limits = (TrialLimits?)null,
                build = TrialBuildIdentity.Running(PanGlossExecutable.TryLocate()),
            }, MotifJson.CreateOptions());
            var job = _jobs.Create(jobId, ProjectWorkspaceKey.Compute(Project), TrialJobHandler.TrialKind,
                input, createdUtc);
            return _jobs.Transition(job.JobId, JobStatus.Running);
        }

        public JobRecord CreateTerminalJob(string proposalJson, string createdUtc, string jobId,
            JobStatus terminalStatus, JobFailureCategory failureCategory)
        {
            var job = CreateRunningJob(proposalJson, createdUtc, jobId);
            return _jobs.Transition(job.JobId, terminalStatus, job.Version, failureCategory);
        }

        public string RecordPinnedAssessmentPair(SavedProposal proposal, string assessmentId, string kind)
        {
            var before = "before-" + assessmentId;
            var parser = ParserIdentity.KeyOf(FakeParser.ExecutablePath)!;
            BatchInvocationEvidence Invocation(string id) => new("invocation-" + id, "source", "source-hash", parser,
                "words", "words-hash", "tsv", "tsv-hash", "stderr", "stderr-hash", null, ParserWorkLimit.Default, 1);
            RecordAssessment(proposal, assessmentId, kind, invocation: Invocation(assessmentId));
            RecordProjectAssessment(before, kind, Invocation(before), [new AssessedWord("cat", "analysed", [])]);
            return before;
        }

        public void RecordAssessment(SavedProposal proposal, string assessmentId, string kind,
            string outcome = "analysed", string? projectStanding = null, BatchInvocationEvidence? invocation = null,
            IReadOnlyList<AssessedWord>? words = null)
        {
            _assessments.Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: proposal.Id,
            ProposalIntentDigest: proposal.Digest,
            Assessor: "pangloss",
            Kind: kind,
            ScopeJson: "{}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("Default", ["cat"]), "whitespace", "1"),
            BaselineToken: _tokenJson,
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "fingerprint",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words ?? [new AssessedWord("cat", outcome, []) { ProjectStanding = projectStanding }])
                { Invocation = invocation },
            SavedUtc: "2026-09-24T11:00:00Z"
        ));
        }

        public void RecordWorkAssessment(SavedProposal proposal, string id, bool before, string mismatch)
        {
            var token = before && mismatch == "token"
                ? JsonSerializer.Serialize(new BaselineToken(Token.ProjectIdentity, "sha256:" + new string('2', 64),
                    Token.ProjectionVersion, Token.CapturedUtc, Token.BundleDigest), MotifJson.CreateOptions())
                : before && mismatch == "token-format" ? _tokenJson + " " : _tokenJson;
            var assessor = before && mismatch == "assessor" ? "other" : "pangloss";
            var executable = mismatch == "missing-executable" ? "" : before && mismatch == "executable" ? "other" : "parser";
            var parserWorkLimit = before && mismatch == "parser-work-limit" ? new ParserWorkLimit(100) : new ParserWorkLimit(200);
            var invocation = new BatchInvocationEvidence("invocation-" + id, "source", "source-hash", executable,
                "words", "words-hash", "tsv", "tsv-hash", "stderr", "stderr-hash", null, parserWorkLimit, 1);
            _assessments.Record(new NewAssessmentRecord(id, before ? null : proposal.Id,
                before ? null : proposal.Digest, assessor, AssessmentKinds.Coverage, "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("Default", ["cat"]), "whitespace", "1"),
                token, "outcome", "semantic", "grammar", "model", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("cat", "analysed", [])
                    { ParserWork = before ? 100 : 110 }]) { Invocation = invocation }));
        }

        public void RecordProjectAssessment(string assessmentId, string kind, string outcome)
            => RecordProjectAssessment(assessmentId, kind, new AssessedWord("cat", outcome, []));

        public void RecordProjectAssessment(string assessmentId, string kind, params AssessedWord[] words) =>
            RecordProjectAssessment(assessmentId, kind, null, words);

        internal void RecordProjectAssessment(string assessmentId, string kind, BatchInvocationEvidence? invocation,
            AssessedWord[] words)
        {
            _assessments.Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "pangloss",
            Kind: kind,
            ScopeJson: "{}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(Selection.Create("Default", _includeSecondWord ? ["cat", "dog"] : ["cat"]), "whitespace", "1"),
            BaselineToken: _tokenJson,
            OutcomeDigest: "sha256:outcome",
            SemanticDigest: "sha256:semantic",
            GrammarSourceSha256: "sha256:grammar",
            ModelFingerprint: "fingerprint",
            Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words) { Invocation = invocation },
            SavedUtc: "2026-09-24T10:45:00Z"
        ));
        }

        private static string PublishedDryRun(Proposal proposal,
            IReadOnlyList<SIL.Motif.Model.Effects.ExpectedEffect>? effects = null)
        {
            var digest = IntentDigest.Compute(proposal);
            var effectList = effects ?? [];
            var effectDigest = effects is null ? "sha256:" + new string('2', 64)
                : SIL.Motif.Model.Effects.ExpectedEffectSetDigest.Compute(effectList);
            var anchor = new SIL.Motif.Model.DryRun.BoundDryRunAnchor(
                digest, "sha256:" + new string('3', 64), effectDigest,
                "1.0.0", "11.0.0", "projection-v1", "2026-09-24T11:00:00Z");
            return SIL.Motif.Model.DryRun.PublishedDryRunCodec.WritePublished(
                new SIL.Motif.Model.DryRun.DryRun(digest, "baseline", effectList, effectDigest, anchor));
        }

        public void Dispose()
        {
            Database.Dispose();
            StoreFiles.Quiesce(Path.Combine(_root, "project.motif.db"));
        }
    }

    internal sealed record SavedProposal(CanonicalId Id, string Json, string Digest);
}
