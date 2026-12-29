using System.Text.Json;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Review;
using SIL.Motif.Host.Assess;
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
}
