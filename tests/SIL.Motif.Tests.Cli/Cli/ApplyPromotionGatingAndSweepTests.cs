using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.Parser;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Review;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Runtime.Review;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host.Assess;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Config;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.LcmUtils;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.Motif.Host.Gdr;
using SIL.LCModel.Infrastructure;
using SIL.LCModel.Core.Text;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// The trap ADR 0020's Trial amendment names, driven through the real <c>apply</c> verb on a real project:
/// applying promotes the Proposal's candidate Assessment to current, and a sweep of the Proposal's own
/// working Assessments must not take the promoted one with it. Also covers regression gating (ADR 0020
/// decision 5), including the default refusal and an explicit forced Apply.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ApplyPromotionGatingAndSweepTests : ApplyPromotionGatingFixtureBase
{
    public ApplyPromotionGatingAndSweepTests(PristineProjectFixture pristine) : base(pristine)
    {
    }

    [Fact]
    public void ApplyWithPurgeOnDefault_PromotesTheCandidate_AndTheProposalsOtherAssessmentsAreGone()
    {
        var proposalId = FinalizeAndTrial("trap-purge-on", "purge-on test gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var (candidateId, coverageId) = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, ("alpha", true));
        var scratchId = RecordAssessment(proposalId, intentDigest, "Coverage", ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(result.Succeeded);

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var assessments = new AssessmentRepository(database);
        // Asserted after the sweep already ran: the promoted candidate and its bound Coverage survive by identity.
        Assert.Equal(candidateId, assessments.GetCurrent()!.AssessmentId);
        Assert.Equal(candidateId, assessments.Get(candidateId).AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => assessments.Get(scratchId));
        var remaining = assessments.ListByProposal(CanonicalId.Parse(proposalId));
        Assert.Equal(new[] { candidateId, coverageId }.OrderBy(id => id, StringComparer.Ordinal),
            remaining.Select(record => record.AssessmentId).OrderBy(id => id, StringComparer.Ordinal));
    }

    // Full 16-case gate matrix runs on SQLite in AutonomousApplyGateMatrixTests.
    [Theory]
    [InlineData("missing-report")]
    [InlineData("loss")]
    [InlineData("failed-latest")]
    public void AutonomousApplyRequiresTheGateTrialsCurrentGreenGate(string scenario)
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("autonomous-gate", "gate protected gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        if (scenario != "missing-report")
        {
            RecordGate(proposalId, "green");
            RecordGate(proposalId, scenario);
        }
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        if (scenario is "old-revision" or "old-baseline" or "missing-report" or "parser-changed" or "parser-missing")
        {
            Assert.False(result.Succeeded);
            Assert.Equal("apply.trial-stale", result.Refusal!.Code);
            result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
                new ApplyAttribution("Review confirmed"), NoTrial: true));
        }
        else if (scenario is "failed-latest" or "cancelled-latest" or "pending-latest")
        {
            Assert.False(result.Succeeded);
            Assert.Equal("apply.trial-missing", result.Refusal!.Code);
            result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
                new ApplyAttribution("Review confirmed"), NoTrial: true));
        }

        Assert.False(result.Succeeded);
        Assert.Equal("apply.trial-gate", result.Refusal!.Code);
        Assert.Contains("Trial", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("--expect-loss", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
        if (scenario is "failed-latest" or "cancelled-latest" or "pending-latest")
        {
            var latest = TrialReviewReads.ReadStored(_fwDataPath, new ReviewReadRequest("project", proposalId, Latest: true));
            Assert.Equal(result.Refusal.Facts["jobId"], Assert.IsType<TrialJobResult>(latest.Value).JobId);
        }
    }

    [Theory]
    [InlineData("another-source")]
    [InlineData("queued-only")]
    public void APersonsApplyIsRefusedEvidenceAnotherBuildsTrialMadeUnlessForced(string recorded)
    {
        var proposalId = FinalizeAndTrial("other-build-evidence", "gate protected gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        if (recorded == "another-source") StampStoredTrialsWithAnotherSource();
        else RemoveTheRunnersBuildFromStoredResults();
        var request = new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person,
            new ApplyAttribution("Review confirmed"), NoTrial: true);

        var refused = PendingChangesWorkflow.Apply(request);

        Assert.Equal("apply.trial-build-differs", refused.Refusal?.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
        var forced = PendingChangesWorkflow.Apply(request with { Force = true });
        Assert.True(forced.Succeeded, forced.Refusal?.Message);
    }

    [Fact]
    public void ApplyProposalRefusesItsGateTrialWhenAnotherBuildMadeIt()
    {
        var proposalId = FinalizeAndTrial("gate-trial-other-build", "gate protected gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        StampStoredTrialsWithAnotherSource();

        var refused = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person));

        Assert.True("apply.trial-build-differs" == refused.Refusal?.Code, refused.Refusal?.Message);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    private void StampStoredTrialsWithAnotherSource() => ChangeStoredResults(
        "UPDATE Jobs SET ResultJson = json_set(ResultJson, '$.build.motifSourceSha', $sha) " +
        "WHERE json_extract(ResultJson, '$.build') IS NOT NULL");

    // The queued input keeps its build, as it does when a runner too old to record one makes the Trial.
    private void RemoveTheRunnersBuildFromStoredResults() => ChangeStoredResults(
        "UPDATE Jobs SET ResultJson = json_remove(ResultJson, '$.build') " +
        "WHERE json_extract(ResultJson, '$.build') IS NOT NULL");

    private void ChangeStoredResults(string sql)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$sha", new string('a', 40));
        Assert.True(command.ExecuteNonQuery() > 0);
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("queued")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("chosen-words")]
    public void ApplyProposalRefusesTheNewestCorpusTrialOfAnotherBuildWhateverRanAfterIt(string later)
    {
        var proposalId = FinalizeAndTrial("proposal-newer-build-" + later, "newer build gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        StoredTrialJob.Record(_fwDataPath, proposalId);
        var corpus = StoredTrialJob.RecordAs(_fwDataPath, proposalId, allWords: true, JobStatus.Completed);
        ChangeStoredResults("UPDATE Jobs SET CreatedUtc = '2090-01-01T00:00:00.0000000Z', UpdatedUtc = '2090-01-01T00:00:00.0000000Z', " +
            "ArchivedUtc = '2090-01-01T00:00:00.0000000Z', " +
            $"ResultJson = json_set(ResultJson, '$.build.motifSourceSha', $sha) WHERE JobId = '{corpus}'");
        if (later != "nothing")
        {
            var after = StoredTrialJob.RecordAs(_fwDataPath, proposalId, allWords: later != "chosen-words", later switch
            {
                "queued" => JobStatus.Queued,
                "failed" => JobStatus.Failed,
                "cancelled" => JobStatus.Cancelled,
                _ => JobStatus.Completed,
            });
            ChangeStoredResults("UPDATE Jobs SET CreatedUtc = '2099-01-01T00:00:00.0000000Z', " +
                $"UpdatedUtc = '2099-01-01T00:00:00.0000000Z', " +
                "ArchivedUtc = CASE WHEN ArchivedUtc IS NULL THEN NULL ELSE '2099-01-01T00:00:00.0000000Z' END " +
                $"WHERE JobId = '{after}' AND $sha IS NOT NULL");
        }

        var refused = PendingChangesWorkflow.Apply(
            new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, NoTrial: true));

        Assert.True("apply.trial-build-differs" == refused.Refusal?.Code, refused.Refusal?.Message);
        Assert.Contains(corpus, refused.Refusal!.Message);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Theory]
    [InlineData("missing", "missing")]
    [InlineData("not-executable", "not executable")]
    public void AutonomousApplyNamesAnUnavailableParserAndTheFix(string kind, string verdict)
    {
        if (kind == "not-executable" && HostPlatform.IsWindows) return;
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("autonomous-gate-" + kind, "gate protected gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "green");
        var unusable = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "unusable-pangloss");
        if (kind == "not-executable")
        {
            File.WriteAllText(unusable, "not a program");
            File.SetUnixFileMode(unusable, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        using var _ = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = unusable });

        var stale = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.Equal("apply.trial-stale", stale.Refusal!.Code);
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed"), NoTrial: true));

        Assert.Equal("apply.trial-gate", result.Refusal!.Code);
        Assert.Contains("parser-unavailable", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(unusable + " (" + verdict + ")", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains(PanGlossExecutable.PathVariable, result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("beside motif", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("no verifiable current identity", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANewerWordListTrialLeavesTheGateVerdictUnchanged()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("word-list-after-gate", "gate protected gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "green");
        var greenJob = GateJobId(proposalId);
        var before = GateCheck(proposalId);

        RecordGate(proposalId, "working-set");

        var after = GateCheck(proposalId);
        Assert.Equal(greenJob, GateJobId(proposalId));
        Assert.Null(before);
        Assert.Null(after);
    }

    [Fact]
    public void AnAffectedTrialThatMeasuredTheDeclaredGateSetsPassesTheAutonomousGate()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("affected-gate", "gate protected gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "affected-green");

        Assert.Null(GateCheck(proposalId));
        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("autonomous", result.Value!.Receipt!.AppliedLogEntry.Mode);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentAppliesAProposalWithAGreenGateAndNoPersonApprovals()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("agent-green-gate", "gate protected gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "green");

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
        Assert.Equal("autonomous", result.Value!.Receipt!.AppliedLogEntry.Mode);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    private string GateJobId(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        return Trials.SelectGateJob(database, ProjectWorkspaceKey.Compute(project), proposalId)!.JobId;
    }

    private Refusal? GateCheck(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        return AutonomousTrialGate.Check(database, project, new ProposalRepository(database).Get(CanonicalId.Parse(proposalId)),
            out _);
    }

    [Fact]
    public void TheReportsDeclaredSetsDigestEqualsTheReceiptsForTheSameTrial()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("declared-parity", "declared parity gloss");
        RecordGate(proposalId, "green");
        var receipt = JsonSerializer.Deserialize<TrialReceipt>(File.ReadAllText(WriteReceipt(proposalId, "parity.receipt.json")),
            MotifJson.CreateOptions())!;
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var key = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
        var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(key, proposalId));
        var report = Assert.IsType<AvailableTrialResult>(read.Value).Report;

        var reported = report.DeclaredGate!.DeclaredSets;
        Assert.Equal(2, Assert.Single(reported.Sets).Count);
        Assert.Equal(receipt.DeclaredSets!.Digest, reported.Digest);
        Assert.Equal(receipt.DeclaredSets!.Sets, reported.Sets);
    }

    [Fact]
    public void LossesDeclaredAfterTheTrialExcuseOnlyTheNamedWords_AndAnUndeclaredLossStillRefuses()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("declared-after", "declared after gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "loss-signed");
        DeclareExpectedLossesAfterTheTrial(proposalId, "alpha");

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.trial-gate", result.Refusal!.Code);
        Assert.Contains("1 measured word(s) lost", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("loss", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyJudgesTheDeclarationMadeLast_EvenWhenAnEarlierReportHasTheSameDigest()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("declared-last", "declared last gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "loss-signed");
        DeclareExpectedLossesAfterTheTrial(proposalId, "alpha", "beta");
        DeclareExpectedLossesAfterTheTrial(proposalId, "alpha");
        // The narrower declaration is the last one made, so it is the one judged, though a wider report exists.
        var narrowed = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.Equal("apply.trial-gate", narrowed.Refusal!.Code);
        // Declaring the wider list again makes its report the newest.
        DeclareExpectedLossesAfterTheTrial(proposalId, "beta", "alpha");
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var key = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
        var read = new TrialReviewCommands(database).Read(new ReviewReadRequest(key, proposalId));
        Assert.Equal(new[] { "alpha", "beta" }, Assert.IsType<AvailableTrialResult>(read.Value).Report.Gate!.ExpectedLosses);
    }

    [Fact]
    public void TheDeclaredSetsEchoCarriesGoldDoubledWordsAndAlwaysHasADigest()
    {
        var losses = new[] { new SIL.Motif.Model.Receipts.WaivedLoss("beta", "start-time", null, [], []) };
        var stored = new SIL.Motif.Model.Receipts.TrialGateWaiver("review-report/1", "sha256:abc", losses,
            ["gamma\tintended"], AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", losses, ["gamma\tintended"]));
        var echo = AutonomousTrialGate.EchoOf(stored)!;
        Assert.Equal(["beta"], echo.ExpectedLosses);
        Assert.Equal(["gamma\tintended"], echo.GoldDoubled);
        Assert.Equal(stored.DeclaredSetsDigest, echo.Digest);
        // A waiver saved before the digest existed gets the same digest recomputed from its own sets.
        var older = AutonomousTrialGate.EchoOf(stored with { DeclaredSetsDigest = null })!;
        Assert.Equal(echo.Digest, older.Digest);
        Assert.NotEqual(AutonomousTrialGate.DeclaredSetsDigest("sha256:abc", losses, []), echo.Digest);
    }

    [Fact]
    public void AutonomousApplyRequiresADeclaredGateAndShowsExactToml()
    {
        var id = FinalizeAndTrial("undeclared", "proposal gloss");
        RecordAssessment(id, GetRecord(id).IntentDigest!, "Correctness", ("alpha", true));
        var stale = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, id, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.Equal("apply.trial-stale", stale.Refusal!.Code);
        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, id, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed"), NoTrial: true));
        Assert.False(refused.Succeeded);
        Assert.Equal("apply.gate-undeclared", refused.Refusal!.Code);
        Assert.Contains("[gate]\nword-sets = [\"gold\"]", refused.Refusal.Message);
        Assert.Contains("[[review-word-set]]", refused.Refusal.Message);
        Assert.Contains("selection = \"Gold words\"", refused.Refusal.Message);
        Assert.Contains("[gate] word-sets key", refused.Refusal.Message);
        Assert.Contains("motif help config show", refused.Refusal.Message);
        var next = SIL.Motif.Cli.CliNext.For(refused.Refusal.Reason, refused.Refusal.Code, refused.Refusal.Message, refused.Refusal.Facts);
        Assert.Contains("word-sets", next);
        Assert.Contains("Gold Selection", next);
        Assert.Contains("motif help config show", next);
        Assert.Contains("Declare an Autonomous Apply gate", next);
        foreach (var code in new[] { "apply.trial-gate", "config.invalid" })
        {
            var other = SIL.Motif.Cli.CliNext.For(FailureReason.Refused, code, "m");
            Assert.Contains("motif help config show", other);
            Assert.Contains("Declare an Autonomous Apply gate", other);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AutonomousApplyRefusesExternalChangesOutsideTheProposalFootprint(bool writingSystem, bool recapture)
    {
        WriteGateConfiguration();
        var id = FinalizeAndTrial("external-state", "proposal gloss");
        RecordAssessment(id, GetRecord(id).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(id, "green");
        if (writingSystem)
        {
            var path = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "WritingSystemStore"), "*.ldml")[0];
            var document = System.Xml.Linq.XDocument.Load(path);
            var special = new System.Xml.Linq.XElement("special",
                new System.Xml.Linq.XElement(System.Xml.Linq.XName.Get("caseAlias", "urn://palaso.org/ldmlExtensions/v2"),
                    new System.Xml.Linq.XAttribute("value", "tr")));
            document.Root!.Add(special);
            document.Save(path);
        }
        else
        {
            var loader = new FwDataProjectLoader();
            using var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!;
            using var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Name.set_String(cache.DefaultAnalWs,
                    TsStringUtils.MakeString("External category", cache.DefaultAnalWs)));
            loader.Save(cache);
        }
        if (recapture)
        {
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var key = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));
            var before = new BaselineRepository(database).GetCurrent(key)!.Token;
            var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath));
            Assert.True(captured.Succeeded, captured.Refusal?.Message);
            var after = new BaselineRepository(database).GetCurrent(key)!.Token;
            Assert.Equal(before.SemanticIdentity, after.SemanticIdentity);
            Assert.NotEqual(before.BundleDigest, after.BundleDigest);
            Assert.True(DryRunJobRunner.Run(_fwDataPath, ProductVersion, id).Succeeded);
        }
        var bytes = File.ReadAllBytes(_fwDataPath);
        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, id, null, TestActors.Agent,
            new ApplyAttribution("Review confirmed")));
        Assert.False(refused.Succeeded);
        Assert.Equal("apply.trial-gate", refused.Refusal!.Code);
        Assert.Equal(bytes, File.ReadAllBytes(_fwDataPath));
        Assert.Equal("proposed", GetRecord(id).Status);
    }

    [Fact]
    public void ApplyKeepsTheCurrentAssessmentAndReleasesTheRestOfTheAppliedTrialEvidence()
    {
        WriteConfiguration(gateOnRegression: false);
        var proposalId = FinalizeAndTrial("trap-purge-off", "purge-off test gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var (candidateId, coverageId) = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, ("alpha", true));
        var scratchId = RecordAssessment(proposalId, intentDigest, "Coverage", ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(result.Succeeded);

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var assessments = new AssessmentRepository(database);
        Assert.Equal(candidateId, assessments.GetCurrent()!.AssessmentId);
        Assert.Equal(candidateId, assessments.Get(candidateId).AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => assessments.Get(scratchId));
        Assert.Equal(new[] { candidateId, coverageId }.OrderBy(id => id, StringComparer.Ordinal),
            assessments.ListByProposal(CanonicalId.Parse(proposalId))
                .Select(record => record.AssessmentId).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void BacklogShowStillSaysHowAnAppliedProposalWasTriedAndWhoAppliedIt()
    {
        using var parser = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath });
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("backlog-after-apply", "backlog after apply gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, "green");
        Assert.True(BacklogCommands.Add(new AddBacklogItemRequest(_fwDataPath, ProductVersion, "Gloss"), TestActors.Person).Succeeded);
        Assert.True(BacklogCommands.Link(new LinkBacklogItemRequest(_fwDataPath, ProductVersion, "BI-1", ResolvedBy: proposalId),
            TestActors.Person).Succeeded);
        var before = Assert.Single(BacklogCommands.Show(new ShowBacklogItemRequest(_fwDataPath, ProductVersion, "BI-1"))
            .Value!.Item.Proposals!).Trial;
        var applied = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        var shown = BacklogCommands.Show(new ShowBacklogItemRequest(_fwDataPath, ProductVersion, "BI-1"));

        var proposal = Assert.Single(shown.Value!.Item.Proposals!);
        Assert.Equal(TrialStandingKind.Current, before?.Kind);
        Assert.Equal(before, proposal.Trial);
        Assert.NotNull(proposal.TrialJobId);
        Assert.NotNull(proposal.TrialCompletedUtc);
        Assert.Equal("green", proposal.TrialGate);
        Assert.True(proposal.TrialFromReceipt);
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        using (var connection = database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT json_extract(ReceiptJson, '$.trial') FROM Receipts WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", proposalId);
            using var stored = System.Text.Json.JsonDocument.Parse((string)command.ExecuteScalar()!);
            Assert.Equal(["JobId", "Standing", "Reason", "Gate", "CompletedUtc"],
                stored.RootElement.EnumerateObject().Select(property => property.Name).ToArray());
        }
        var text = global::SIL.Motif.Cli.Rendering.BacklogRenderer.RenderItem(shown.Value);
        Assert.Contains($"Trial when applied: Current, gate green, finished ", text, StringComparison.Ordinal);
        Assert.Matches(@" applied by (a person|\S.* \(person\)) at \d{4}-\d\d-\d\d \d\d:\d\d UTC", text);
        Assert.DoesNotContain(proposal.AppliedUtc!, text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAutonomousRepeatOfAnAppliedProposalNeedsNoGateTrialAndItsReceiptKeepsTheFirstTrialTime()
    {
        WriteConfiguration(gateOnRegression: false);
        var proposalId = FinalizeAndTrial("repeat-autonomous", "repeat autonomous gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", true));
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person)).Succeeded);

        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Jobs WHERE Kind = 'trial';";
            Assert.Equal(0L, command.ExecuteScalar());
            command.CommandText = "SELECT json_extract(ReceiptJson, '$.firstTrialUtc') FROM Receipts WHERE ProposalId = $id;";
            command.Parameters.AddWithValue("$id", proposalId);
            Assert.False(string.IsNullOrEmpty(command.ExecuteScalar() as string));
        }

        var again = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Repeat after a post-apply step failed")));

        Assert.True(again.Succeeded, again.Refusal?.Message);
    }

    [Fact]
    public void AnAutonomousRepeatOfAnAppliedProposalTheProjectNoLongerHoldsIsRefusedAndWritesNothing()
    {
        WriteConfiguration(gateOnRegression: false);
        var proposalId = FinalizeAndTrial("repeat-reverted", "repeat reverted gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", true));
        var beforeApply = File.ReadAllBytes(_fwDataPath);
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person)).Succeeded);
        File.WriteAllBytes(_fwDataPath, beforeApply);

        var again = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Repeat after a restored backup")));

        Assert.False(again.Succeeded);
        Assert.Equal("apply.applied-not-in-project", again.Refusal!.Code);
        Assert.Equal(beforeApply, File.ReadAllBytes(_fwDataPath));
    }

    [Fact]
    public void RegressionByDefault_Gates_SoAnUnconfiguredProjectIsStillProtected()
    {
        var proposalId = FinalizeAndTrial("regression-default", "regression default gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Equal(FailureReason.Refused, result.Refusal.Reason);
        Assert.Contains("not ready to apply", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void FreshBaselineEvidenceGatesARegressionBeforeAnyAssessmentIsPromoted()
    {
        var proposalId = FinalizeAndTrial("baseline-regression", "baseline regression gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(null, null, "Correctness", ("alpha", true));
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", false));
        Assert.Null(GetCurrentAssessmentId());

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Contains("alpha", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RecapturingUnchangedStateKeepsMeasuredEvidenceReadyToApply()
    {
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath));
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        var proposalId = FinalizeAndTrial("recaptured-evidence", "recaptured evidence gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var projectKey = ProjectWorkspaceKey.Compute(new ProjectLocator(_fwDataPath,
            Path.GetFileNameWithoutExtension(_fwDataPath)));
        var before = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
        var recaptured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath));
        Assert.True(recaptured.Succeeded, recaptured.Refusal?.Message);
        var after = new BaselineRepository(database).GetCurrent(projectKey)!.Token;
        Assert.Equal(before.SemanticIdentity, after.SemanticIdentity);

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(result.Succeeded, result.Refusal?.Message);
    }

    [Fact]
    public void ApplyWithNoAssessmentAtAll_IsRefused_BecauseNothingHasMeasuredWhatItWouldDo()
    {
        var proposalId = FinalizeAndTrial("unmeasured", "unmeasured gloss");

        var refused = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(refused.Succeeded);
        Assert.Equal("apply.not-ready", refused.Refusal!.Code);
        Assert.Contains("no Assessment covers its current content", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);

        Assert.True(ProposalCommands.Apply(new ApplyRequest(
            _fwDataPath, ProductVersion, proposalId, TestActors.Person, Force: true)).Succeeded);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyProposalWithForceAppliesTheBoundDryRunAndSkipsReadiness()
    {
        var proposalId = FinalizeAndTrial("proposal-force", "forced proposal gloss");

        var plain = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person));
        Assert.False(plain.Succeeded);
        Assert.Equal("apply.trial-missing", plain.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);

        var forced = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, Force: true));

        Assert.True(forced.Succeeded, forced.Refusal?.Message);
        Assert.True(forced.Value!.Receipt!.Readiness!.Forced);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyProposalWithNoTrialChecksReadinessOnTheBoundDryRunAndNeedsNoTrial()
    {
        var proposalId = FinalizeAndTrial("proposal-no-trial", "no trial gloss");

        var unassessed = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, NoTrial: true));
        Assert.Equal("apply.not-ready", unassessed.Refusal!.Code);
        Assert.Contains("no Assessment covers its current content", unassessed.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);

        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Person, NoTrial: true));

        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.False(applied.Value!.Receipt!.Readiness!.Forced);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyProposalWithNoTrialIsAllowedInAutonomousModeAndKeepsItsGate()
    {
        WriteGateConfiguration();
        var proposalId = FinalizeAndTrial("proposal-no-trial-autonomous", "no trial autonomous gloss");
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));

        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("agent"), NoTrial: true));

        Assert.Equal("apply.trial-gate", refused.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public async Task NoTrialWithForceIsRefusedBecauseForceAlreadySkipsMore()
    {
        var id = FinalizeAndTrial("no-trial-force", "no trial force gloss");
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "no-trial-force-worker");

        var run = await CliInProcess.RunAsync(root, null, developerCommands: false,
            "apply", "--proposal", id, "--project", _fwDataPath, "--no-trial", "--force", "--json");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Contains("--no-trial", run.Output + run.Error, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(id).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AGuideOnlyProposalAppliesAutonomouslyWithNoTrial(bool addsASource)
    {
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                foreach (var name in new[] { "Heading 3", "Bulleted List" })
                {
                    var style = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
                    cache.LangProject.StylesOC.Add(style);
                    style.Name = name;
                    style.Type = StyleType.kstParagraph;
                }
            });
            loader.Save(cache);
        }
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        var proposalId = FinalizeAndTrial("guide-only", draft =>
        {
            var added = GdrAddCommands.Add(new GdrAddRequest(_fwDataPath, "Stems", Markdown: "### How it works\n\nStems are listed here.", Draft: draft), TestActors.Person);
            Assert.True(added.Succeeded, added.Refusal?.Message);
            if (!addsASource) return;
            var source = GuideSourceCommands.Add(new GuideSourceAddRequest(_fwDataPath, "grammar", "A Grammar of Koro",
                Citation: "Smith 1998", Edition: "2", Draft: draft), TestActors.Person);
            Assert.True(source.Succeeded, source.Refusal?.Message);
        });

        var applied = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Guide section"), NoTrial: false));

        Assert.True(applied.Succeeded, applied.Refusal?.Code + ": " + applied.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyProposalWithForceIsRefusedInAutonomousMode()
    {
        var proposalId = FinalizeAndTrial("proposal-force-autonomous", "autonomous forced gloss");

        var refused = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("agent"), Force: true));

        Assert.Equal("apply.autonomous-force", refused.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void CoverageOnlyAssessmentsKeepApplyGatedAndExplainRequiredCorrectness()
    {
        var proposalId = FinalizeAndTrial("coverage-only", "coverage only gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        RecordAssessment(proposalId, intentDigest, "Coverage", ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.not-ready", result.Refusal!.Code);
        Assert.Contains("Apply requires a Correctness Assessment", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("approved morphology comparisons", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("timing-only evidence cannot satisfy", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("no stems", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain($"trial {proposalId}", result.Refusal.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--force", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyIsRefusedWhenTheAssessmentMeasuredADifferentProjectStateThanTheCurrentOne()
    {
        var proposalId = FinalizeAndTrial("stale", "stale gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        RecordAssessment(proposalId, intentDigest, "Correctness", baselineToken: """{"snapshot":"moved"}""",
            words: ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.not-ready", result.Refusal!.Code);
        Assert.Contains("not been re-run since the project moved", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void RegressionGated_WithoutAnOverride_RefusesAndNamesTheRegression()
    {
        WriteConfiguration(gateOnRegression: true);
        var proposalId = FinalizeAndTrial("regression-gated-refuse", "regression gated refuse gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        var previousId = PromotePrevious(("alpha", true));
        RecordAssessment(proposalId, intentDigest, "Correctness", ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Contains("regression", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("alpha", result.Refusal.Message, StringComparison.Ordinal);
        // Nothing moved: the previous Assessment is still current, and the Proposal was never applied.
        Assert.Equal(previousId, GetCurrentAssessmentId());
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ANewerNotReadyAssessmentDoesNotHideAnOlderReadyOne_AndTheSweepKeepsTheOneRead()
    {
        WriteConfiguration(gateOnRegression: true);
        var proposalId = FinalizeAndTrial("older-ready", "older ready gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var firstSavedUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
        var (olderReadyId, olderCoverageId) = RecordVerifiedAssessmentPairAt(
            proposalId, intentDigest, parserPath, firstSavedUtc, ("alpha", true));
        var newerRegressingId = RecordAssessmentAt(proposalId, intentDigest, "Correctness",
            firstSavedUtc.AddSeconds(1), ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var assessments = new AssessmentRepository(database);
        Assert.Equal(olderReadyId, assessments.GetCurrent()!.AssessmentId);
        Assert.Throws<KeyNotFoundException>(() => assessments.Get(newerRegressingId));
        Assert.Equal(new[] { olderReadyId, olderCoverageId }.OrderBy(id => id, StringComparer.Ordinal),
            assessments.ListByProposal(CanonicalId.Parse(proposalId))
                .Select(record => record.AssessmentId).OrderBy(id => id, StringComparer.Ordinal));
    }

    [Fact]
    public void WhenBothAssessmentsAreReadyTheNewestIsTheOneRead()
    {
        WriteConfiguration(gateOnRegression: true);
        var proposalId = FinalizeAndTrial("both-ready", "both ready gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var firstSavedUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
        RecordVerifiedAssessmentPairAt(proposalId, intentDigest, parserPath, firstSavedUtc, ("alpha", true));
        var (newerId, _) = RecordVerifiedAssessmentPairAt(
            proposalId, intentDigest, parserPath, firstSavedUtc.AddSeconds(1), ("alpha", true));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(newerId, GetCurrentAssessmentId());
    }

    [Fact]
    public void WhenNoAssessmentIsReadyTheRefusalNamesTheNewestInItsFactsAndMessage()
    {
        WriteConfiguration(gateOnRegression: true);
        var proposalId = FinalizeAndTrial("none-ready", "none ready gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        var firstSavedUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
        RecordAssessmentAt(proposalId, intentDigest, "Correctness", firstSavedUtc, ("alpha", false));
        var newestId = RecordAssessmentAt(proposalId, intentDigest, "Correctness",
            firstSavedUtc.AddSeconds(1), ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person));

        Assert.Equal("apply.regression", result.Refusal!.Code);
        Assert.Equal(newestId, result.Refusal.Facts["assessmentId"]);
        Assert.Equal(proposalId, result.Refusal.Facts["proposalId"]);
        Assert.Contains($"Apply read Correctness Assessment {newestId}", result.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("the other 1 Assessment(s) of this revision were checked too and none is ready",
            result.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void RegressionGated_WithForce_AppliesAnyway()
    {
        WriteConfiguration(gateOnRegression: true);
        var proposalId = FinalizeAndTrial("regression-gated-override", "regression gated override gloss");
        var intentDigest = GetRecord(proposalId).IntentDigest!;
        PromotePrevious(("alpha", true));
        using var parserScope = UseFixedDigestParser(out var parserPath);
        var (candidateId, _) = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, ("alpha", false));

        var result = ProposalCommands.Apply(new ApplyRequest(
            _fwDataPath, ProductVersion, proposalId, TestActors.Person, Force: true));

        Assert.True(result.Succeeded);
        Assert.Equal("applied", GetRecord(proposalId).Status);
        Assert.Equal(candidateId, GetCurrentAssessmentId());
    }

    [Fact]
    public async Task ReleasedApplyProposalForceProcessConsumesBoundDryRunAndPersistsItsReceipt()
    {
        const bool force = true;
        var gloss = "human readiness override";
        var id = FinalizeAndTrial("released-plain-apply", gloss);
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "released-plain-apply-worker");
        var arguments = new List<string> { "apply", "--proposal", id, "--project", _fwDataPath, "--json" };
        var plain = await CliInProcess.RunAsync(root, null, developerCommands: false, arguments.ToArray());
        Assert.Equal(2, plain.ExitCode);
        Assert.Empty(plain.Output);
        Assert.Equal("apply.trial-missing", ProjectionJson.Deserialize<FailureEnvelope>(plain.Error)!.Code);
        arguments.Add("--force");

        var applied = await CliInProcess.RunAsync(root, null, developerCommands: false, arguments.ToArray());

        Assert.True(applied.ExitCode == 0, applied.Error + applied.Output);
        Assert.Empty(applied.Error);
        var response = ProjectionJson.Deserialize<ApplyPendingResult>(applied.Output)!;
        Assert.True(response.Ok);
        Assert.True(response.Applied);
        Assert.Equal(id, response.Receipt!.ProposalId);
        Assert.Equal(force, response.Receipt.Readiness!.Forced);
        Assert.Equal("applied", GetRecord(id).Status);
        using var cache = new FwDataProjectLoader().LoadScratchCopy(_fwDataPath);
        Assert.Equal(gloss, cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId)
            .Gloss.get_String(cache.WritingSystemFactory.GetWsFromStr(NewLangProjFixture.AnalysisTag)).Text);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM Receipts WHERE ProposalId = $id;";
        command.Parameters.AddWithValue("$id", id);
        Assert.Equal(1L, command.ExecuteScalar());
    }

    // The rig gate's flag set: --proposal, --project, --force, --json.
    [Fact]
    public async Task TheRigGateFlagSetAppliesTheBoundDryRunWithReadinessSkipped()
    {
        var id = FinalizeAndTrial("rig-gate-flags", "rig gate gloss");
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "rig-gate-worker");

        var applied = await CliInProcess.RunAsync(root, null, developerCommands: false,
            "apply", "--proposal", id, "--project", _fwDataPath, "--force", "--json");

        Assert.Equal(0, applied.ExitCode);
        Assert.Empty(applied.Error);
        var response = ProjectionJson.Deserialize<ApplyPendingResult>(applied.Output)!;
        Assert.True(response.Applied);
        Assert.True(response.Receipt!.Readiness!.Forced);
        Assert.Equal(id, response.Receipt.ProposalId);
        Assert.Equal("applied", GetRecord(id).Status);
    }

    [Fact]
    public async Task ReleasedApplyProposalForceCannotOverrideProjectDrift()
    {
        var id = FinalizeAndTrial("released-drift-apply", "proposal gloss");
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId).Gloss
                    .set_String(cache.WritingSystemFactory.GetWsFromStr(NewLangProjFixture.AnalysisTag),
                        TsStringUtils.MakeString("FieldWorks edit after Dry Run", cache.DefaultAnalWs)));
            loader.Save(cache);
        }
        var bytes = File.ReadAllBytes(_fwDataPath);
        var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "released-drift-worker");

        var refused = await CliInProcess.RunAsync(root, null, developerCommands: false,
            "apply", "--proposal", id, "--project", _fwDataPath, "--force", "--json");

        Assert.NotEqual(0, refused.ExitCode);
        Assert.Empty(refused.Output);
        var failure = ProjectionJson.Deserialize<FailureEnvelope>(refused.Error)!;
        Assert.Equal("apply.precondition-failed", failure.Code);
        Assert.Equal(bytes, File.ReadAllBytes(_fwDataPath));
        Assert.Equal("proposed", GetRecord(id).Status);
    }

    [Theory]
    [InlineData("loss")]
    [InlineData("failed-latest")]
    public void AnAgentApplyOfAMisspellingIsRefusedForThePersonsApprovalWhateverTheTrial(string scenario)
    {
        var wordformGuid = CreateWordform("motifmisspelt");
        WriteGateConfiguration();
        var wordform = CanonicalId.FromGuid(wordformGuid).Value;
        var proposalId = FinalizeAndTrial("autonomous-spelling-gate", draft => Assert.True(
            ProposalCommands.ComposeEditAnalysisDecision(new(_fwDataPath, ProductVersion, draft, JsonSerializer.Serialize(new
            {
                decision = "misspelled", wordform,
                intendedForm = new { form = "motifmisspelled", writingSystem = NewLangProjFixture.VernacularTag },
            })), TestActors.Person).Succeeded));
        RecordAssessment(proposalId, GetRecord(proposalId).IntentDigest!, "Correctness", ("alpha", true));
        RecordGate(proposalId, scenario);

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Agent,
            new ApplyAttribution("Mark the misspelling")));

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ApplyPersonApprovalsNeedPerson, result.Refusal!.Code);
        Assert.Equal(0, SpellingStatusOf(wordformGuid));
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void AnAgentStillCannotApplyThroughTheAgentSurface()
    {
        Assert.Equal(SIL.Motif.Commands.Catalog.AgentClass.HumanOnly,
            SIL.Motif.Commands.Catalog.CommandCatalog.All.Single(command => command.Name == "apply --proposal").Agent);
        Assert.Equal(SIL.Motif.Commands.Catalog.AgentClass.Draft,
            SIL.Motif.Commands.Catalog.CommandCatalog.All.Single(command => command.Name == "compose-edit-analysis-decision").Agent);
    }

    [Fact]
    public void ApplyRefusesProjectDriftAsAPreconditionNotAnUntrustworthyCache()
    {
        var id = FinalizeAndTrial("precondition-drift-apply", "proposal gloss");
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId).Gloss
                    .set_String(cache.WritingSystemFactory.GetWsFromStr(NewLangProjFixture.AnalysisTag),
                        TsStringUtils.MakeString("FieldWorks edit after Dry Run", cache.DefaultAnalWs)));
            loader.Save(cache);
        }

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, id, TestActors.Person, Force: true));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.precondition-failed", result.Refusal!.Code);
        Assert.NotEqual(FailureReason.StoreInconsistent, result.Refusal.Reason);
        Assert.DoesNotContain("no longer trustworthy", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyRefusesATargetDeletedAfterTheDryRunWithItsPreconditionKind()
    {
        var id = FinalizeAndTrial("precondition-target-gone-apply", "proposal gloss");
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(_seed.FirstSenseId).Delete());
            loader.Save(cache);
        }

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, id, TestActors.Person, Force: true));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.precondition-failed", result.Refusal!.Code);
        Assert.Equal("target-gone", result.Refusal.Facts["precondition"]);
        Assert.Equal(CanonicalId.FromGuid(_seed.FirstSenseId).Value, result.Refusal.Facts["target"]);
        Assert.True(result.Refusal.Facts.ContainsKey("operationId"));
        Assert.Equal(id, result.Refusal.Facts["proposalId"]);
    }

    [Fact]
    public void ApplyWithAReceiptThatBindsTheCurrentRevisionAndBaselineSucceeds()
    {
        var proposalId = ReadyProposal("receipt-valid", "receipt valid gloss");
        var receipt = WriteReceipt(proposalId, "receipt.json");

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person,
            Attribution: new ApplyAttribution(ReceiptPath: receipt)));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyTakesTheWaivedLossesFromTheReceiptAndNeedsNoRepeatedExpectation()
    {
        var proposalId = ReadyProposal("receipt-waived", "receipt waived gloss");
        var receipt = WriteReceipt(proposalId, "receipt.json", waivedLosses: ["lostone", "losttwo"]);
        var written = System.Text.Json.JsonSerializer.Deserialize<SIL.Motif.Contract.Review.TrialReceipt>(File.ReadAllText(receipt),
            SIL.Motif.Contract.MotifJson.CreateOptions())!;
        Assert.Equal(["lostone", "losttwo"], written.WaivedLosses);

        var result = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person,
            Attribution: new ApplyAttribution(ReceiptPath: receipt)));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal("applied", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyRefusesAReceiptWhoseWaivedLossesWereRemovedAfterTheGateWroteIt()
    {
        var proposalId = ReadyProposal("receipt-waived-gone", "receipt waived gone gloss");
        var receipt = WriteReceipt(proposalId, "receipt.json", waivedLosses: ["lostone"]);
        File.WriteAllText(receipt, File.ReadAllText(receipt).Replace("\"lostone\"", "", StringComparison.Ordinal));

        var refused = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person,
            Attribution: new ApplyAttribution(ReceiptPath: receipt)));

        Assert.False(refused.Succeeded);
        Assert.Equal("apply.receipt-invalid", refused.Refusal!.Code);
    }

    [Fact]
    public void ApplyRefusesAReceiptWhoseWaivedLossesWereEditedAfterTheGateWroteIt()
    {
        var proposalId = ReadyProposal("receipt-waived-edit", "receipt waived edit gloss");
        var receipt = WriteReceipt(proposalId, "receipt.json", waivedLosses: ["lostone"]);
        File.WriteAllText(receipt, File.ReadAllText(receipt).Replace("lostone", "losttwo", StringComparison.Ordinal));

        var refused = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person,
            Attribution: new ApplyAttribution(ReceiptPath: receipt)));

        Assert.False(refused.Succeeded);
        Assert.Equal("apply.receipt-invalid", refused.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    [Fact]
    public void ApplyWithAReceiptIsRefusedAfterAnotherApplyMovedTheBaseline()
    {
        var first = ReadyProposal("receipt-first", "receipt first gloss");
        var second = ReadyProposal("receipt-second", "receipt second gloss");
        var receipt = WriteReceipt(second, "receipt.json");
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, first, TestActors.Person)).Succeeded);

        var refused = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, second, TestActors.Person,
            Attribution: new ApplyAttribution(ReceiptPath: receipt)));

        Assert.False(refused.Succeeded);
        Assert.Equal("apply.receipt-stale", refused.Refusal!.Code);
        Assert.Equal("proposed", GetRecord(second).Status);
    }

    [Fact]
    public void ApplyWithAReceiptIsRefusedAfterFieldWorksDataChangedSinceTheBaseline()
    {
        var proposalId = ReadyProposal("receipt-edited", "receipt edited gloss");
        var receipt = WriteReceipt(proposalId, "receipt.json");
        var loader = new FwDataProjectLoader();
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        using (var cache = loader.LoadCacheForWrite(_fwDataPath, cacheLease))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                cache.LangProject.PartsOfSpeechOA.PossibilitiesOS[0].Name.set_String(cache.DefaultAnalWs,
                    TsStringUtils.MakeString("External category", cache.DefaultAnalWs)));
            loader.Save(cache);
        }

        var refused = ProposalCommands.Apply(new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person,
            Attribution: new ApplyAttribution(ReceiptPath: receipt)));

        Assert.False(refused.Succeeded);
        Assert.Equal("apply.receipt-stale", refused.Refusal!.Code);
        Assert.Contains("FieldWorks data changed", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("motif baseline capture --project", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal("proposed", GetRecord(proposalId).Status);
    }

    private IDisposable UseFixedDigestParser(out string parserPath)
    {
        var dir = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "verified-parser-" + Guid.NewGuid().ToString("N"));
        parserPath = FakeParser.Copy(dir);
        FakeParser.WriteGrammarDigest(parserPath, new string('b', 64));
        return AmbientEnvironment.Push(new Dictionary<string, string?> { [PanGlossExecutable.PathVariable] = parserPath });
    }

    private (string CorrectnessId, string CoverageId) RecordVerifiedAssessmentPairAt(
        string proposalId, string intentDigest, string parserPath, DateTimeOffset savedUtc,
        params (string Word, bool Analysed)[] words)
    {
        var pair = RecordVerifiedAssessmentPair(proposalId, intentDigest, parserPath, words);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Assessments SET SavedUtc = $savedUtc WHERE AssessmentId IN ($correctness, $coverage);";
        command.Parameters.AddWithValue("$savedUtc",
            savedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$correctness", pair.CorrectnessId);
        command.Parameters.AddWithValue("$coverage", pair.CoverageId);
        command.ExecuteNonQuery();
        return pair;
    }

    private (string CorrectnessId, string CoverageId) RecordVerifiedAssessmentPair(
        string proposalId, string intentDigest, string parserPath, params (string Word, bool Analysed)[] words)
    {
        var wordList = words.Select(w => w.Word).ToArray();
        var selection = Selection.Create("test", wordList);
        var assessedWords = words.Select(w => CorrectnessFixture.Word(w.Word, w.Analysed)).ToArray();
        string expectations;
        using (var cache = new FwDataProjectLoader().LoadCache(_fwDataPath))
            expectations = SIL.Motif.Host.Analysis.ApprovedExpectationsDigest.Compute(
                SIL.Motif.Host.Analysis.ApprovedMorphologyReader.Read(cache,
                    SIL.Motif.Host.Analysis.ApprovedMorphologyReader.FormsOf(wordList)));
        var invocation = new BatchInvocationEvidence(
            InvocationId: "inv-" + Guid.NewGuid().ToString("N"),
            SourcePath: null,
            SourceBytesSha256: GrammarSha,
            ExecutableBytesSha256: BatchInvocationEvidence.DigestFile(parserPath),
            WordsPath: null,
            WordsSha256: "sha256:" + new string('1', 64),
            TsvPath: null,
            TsvSha256: "sha256:" + new string('2', 64),
            StandardErrorPath: null,
            StandardErrorSha256: "sha256:" + new string('3', 64),
            PerWordTimeoutMs: 1000,
            PerWordParserWorkLimit: new SIL.Motif.Contract.Assess.ParserWorkLimit(200_000),
            Threads: 1)
        {
            ExecutableVersion = FakeParser.ReadVersion(parserPath),
            ApprovedExpectationsSha256 = expectations,
            GrammarDigest = "sha256:" + new string('b', 64),
            GrammarDigestSemantics = PanGlossInterfaceVersions.GrammarDigestSemantics,
        };
        var coverageId = CanonicalId.Mint("assessment/").Value;
        var correctnessId = CanonicalId.Mint("assessment/").Value;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
        {
            var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
            var baselineToken = JsonSerializer.Serialize(new BaselineRepository(database)
                .GetCurrent(ProjectWorkspaceKey.Compute(project))!.Token, MotifJson.CreateOptions());
            var repository = new AssessmentRepository(database);
            foreach (var (id, kind) in new[] { (coverageId, "Coverage"), (correctnessId, "Correctness") })
            {
                repository.Record(new NewAssessmentRecord(
                    AssessmentId: id,
                    ProposalId: CanonicalId.Parse(proposalId),
                    ProposalIntentDigest: intentDigest,
                    Assessor: "pangloss",
                    Kind: kind,
                    ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
                    ScopeDigest: "sha256:" + new string('a', 64),
                    Subject: new AssessmentSubject.Words(selection, "none", "1"),
                    BaselineToken: baselineToken,
                    OutcomeDigest: "sha256:" + new string('b', 64),
                    SemanticDigest: "sha256:" + new string('c', 64),
                    GrammarSourceSha256: GrammarSha,
                    ModelFingerprint: "model",
                    Pipeline: "pipeline",
                    DiagnosticCount: 0,
                    Material: new AssessmentRecordMaterial.Words(assessedWords, invocation)
                ));
            }
        }
        StoredTrialJob.Record(_fwDataPath, proposalId, correctnessId);
        return (correctnessId, coverageId);
    }

    private string RecordAssessmentAt(string proposalId, string intentDigest, string kind, DateTimeOffset savedUtc,
        params (string Word, bool Analysed)[] words)
    {
        var assessmentId = RecordAssessment(proposalId, intentDigest, kind, words);
        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Assessments SET SavedUtc = $savedUtc WHERE AssessmentId = $assessmentId;";
        command.Parameters.AddWithValue("$savedUtc",
            savedUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$assessmentId", assessmentId);
        command.ExecuteNonQuery();
        return assessmentId;
    }
}
