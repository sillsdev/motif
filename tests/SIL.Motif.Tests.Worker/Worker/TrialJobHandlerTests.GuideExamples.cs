using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Assess;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Scheduling;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Worker;

public sealed partial class TrialJobHandlerTests
{
    [Fact]
    public void ATrialJudgesTheGuideExamplesByTheCandidateParseAndSaysWhichTheChangeBroke()
    {
        const string broken = "zzguidebroken";
        const string gained = "zzguidegained";
        const string neverParsed = "zzguideneverparsed";
        const string stopped = "zzguidestopped";
        const string notInTheTrial = "zzguideelsewhere";
        string[] words = [broken, gained, neverParsed, stopped];
        var parserPath = FakeParser.Copy(Path.Combine(_root, "guide-parser"));
        FakeParser.BehaveBesideExecutable(parserPath, new
        {
            words = new[]
            {
                new { word = gained, outcome = "complete" },
                new { word = stopped, outcome = "timed-out" },
            },
        });
        var earlier = RecordBeforeSide("guide-before", words,
            outcome: word => word is broken or stopped ? "analysed" : "no-analysis");
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "guide examples");
        SaveCommittedProposal(proposalId, proposalJson);
        var inputs = new FrozenReviewInputs(ProjectWorkspaceKey.Compute(_project), proposalId.Value, "scope", "evidence",
            null, [], [], words.Select(word => new ReviewPlannedCase(word, word, word, null, null, [], [])).ToArray());
        var reference = ReviewInputArtifacts.Store(_database, new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token });
        using var invoker = new PanGlossInvoker(parserPath,
            new MachinePanGlossQueue(["Local\\MotifTrialGuide-" + Guid.NewGuid().ToString("N")]));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(
            new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "guide-worker"))), invoker);
        var handler = BuildHandler(lanes, assessor,
            seedScratch: cache => SeededGdrs.SeedExamples(cache, [.. words, notInTheTrial]));

        var finished = RunAndFinish(handler, CreateTrialJob(proposalJson, words, reviewInputs: reference,
            baselineAssessmentIds: [earlier]));

        Assert.Equal(JobStatus.Completed, finished.Status);
        var check = JsonDocument.Parse(finished.ResultJson!).RootElement.GetProperty("reviewGdrSync")
            .Deserialize<GdrCheckResponse>(MotifJson.CreateOptions())!;
        var examples = check.Findings.Where(finding => finding.Code.StartsWith("guide.example-", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal([broken], Assert.Single(examples, finding => finding.Code == GdrSyncCodes.ExampleStopsParsing).Subjects);
        var before = Assert.Single(examples, finding => finding.Code == GdrSyncCodes.ExampleNotParsing);
        Assert.Equal([neverParsed], before.Subjects);
        Assert.Contains("did not parse before it either", before.Message, StringComparison.Ordinal);
        var unmeasured = Assert.Single(examples, finding => finding.Code == GdrSyncCodes.ExampleUnverified);
        Assert.Equal([stopped, notInTheTrial], unmeasured.Subjects);
        Assert.Contains("not measured", unmeasured.Message, StringComparison.Ordinal);
        Assert.Equal(3, examples.Length);
    }

    [Fact]
    public void ARefreshJudgesAnewAGuideCheckThatWasJudgedByTheBaseline()
    {
        const string broken = "zzguidebroken";
        var fwDataPath = Path.Combine(_publishedRoot, NewLangProjFixture.ProjectName + ".fwdata");
        using (var lease = ProjectApplyLease.TryAcquire(fwDataPath)!)
        using (var cache = new FwDataProjectLoader().LoadCacheForWrite(fwDataPath, lease))
        {
            SeededGdrs.SeedExamples(cache, broken);
            new FwDataProjectLoader().Save(cache);
        }
        var parserPath = FakeParser.Copy(Path.Combine(_root, "guide-refresh-parser"));
        var earlier = RecordBeforeSide("guide-refresh-before", [broken], outcome: _ => "analysed");
        var proposalId = CanonicalId.Mint("proposal/");
        var proposalJson = BuildSetGlossProposalJson(proposalId, _seed.FirstSenseId, "guide refresh");
        SaveCommittedProposal(proposalId, proposalJson);
        var inputs = new FrozenReviewInputs(ProjectWorkspaceKey.Compute(_project), proposalId.Value, "scope", "evidence",
            null, [], [], [new ReviewPlannedCase(broken, broken, broken, null, null, [], [])]);
        var reference = ReviewInputArtifacts.Store(_database,
            new(inputs, new Dictionary<string, byte[]>()) { Baseline = _token, BaselineFile = fwDataPath });
        using var invoker = new PanGlossInvoker(parserPath,
            new MachinePanGlossQueue(["Local\\MotifTrialGuide-" + Guid.NewGuid().ToString("N")]));
        using var lanes = new ProjectLaneRegistry(_ => _token);
        var assessor = new PanGlossAssessor(
            new AssessmentRunStore(WorkspaceOwnership.Bootstrap(Path.Combine(_root, "guide-refresh-worker"))), invoker);
        var finished = RunAndFinish(BuildHandler(lanes, assessor),
            CreateTrialJob(proposalJson, [broken], reviewInputs: reference, baselineAssessmentIds: [earlier]));
        Assert.Equal(JobStatus.Completed, finished.Status);
        // An older report's check: judged by the Baseline, so it saw nothing wrong.
        var byBaseline = new GdrCheckResponse(true, true, [], [], new GdrSyncCounts(1, 1, 0, 1, 1, [earlier]));
        using (var connection = _database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE Jobs SET ResultJson = json_set(ResultJson, '$.reviewGdrSync', json($check)) " +
                "WHERE JobId = $job;";
            command.Parameters.AddWithValue("$check", JsonSerializer.Serialize(byBaseline, MotifJson.CreateOptions()));
            command.Parameters.AddWithValue("$job", finished.JobId);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        var check = TrialReviewEvidence.BuildFromStore(_database, finished.JobId)!.GdrSync!;

        Assert.Equal([broken],
            Assert.Single(check.Findings, finding => finding.Code == GdrSyncCodes.ExampleStopsParsing).Subjects);
    }
}
