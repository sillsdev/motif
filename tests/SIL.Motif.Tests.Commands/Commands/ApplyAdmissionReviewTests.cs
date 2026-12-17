using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host;
using SIL.Motif.Worker.Store;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Review readiness runs the Apply admission rules, and an unreadable saved project only drops the rules that need it.</summary>
public sealed class ApplyAdmissionReviewTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "apply-admission-review-" + Guid.NewGuid().ToString("N"));

    private static string TriedProposal(TrialsTests.ProjectFixture fixture, Guid[] cited)
    {
        var id = CanonicalId.Mint("proposal/");
        using var after = JsonDocument.Parse(JsonSerializer.Serialize(new { ws = "en", text = "gloss" }));
        var draft = new DraftDocument
        {
            ProposalId = id.Value,
            ContractVersions = new Dictionary<string, string>(StringComparer.Ordinal) { ["lexical"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = CanonicalId.Mint("operation/").Value,
                    Kind = "lexical/lexSense/setGloss",
                    Target = CanonicalId.Mint("lexSense/").Value,
                    After = after.RootElement.EnumerateObject()
                        .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal),
                    Provenance = [.. OperationGuideRefs.Replace([], new OperationGuideRefs(OperationGuideRefs.Agent, [.. cited]))],
                },
            ],
        };
        var json = ProposalCommands.BuildProposalJson(draft);
        var digest = IntentDigest.Compute(ProposalJsonParser.Parse(json));
        new ProposalRepository(fixture.Database).SaveRevision(new ProposalRevisionRecord(id, digest, json, "proposed", null, null, null));
        var proposal = new TrialsTests.SavedProposal(id, json, digest);
        var before = fixture.RecordPinnedAssessmentPair(proposal, "first", SIL.Motif.Contract.Responses.AssessmentKinds.Coverage);
        fixture.CreateJob(json, "2026-09-24T11:00:00Z", "first-job", ["first"], baselineAssessmentIds: [before]);
        return id.Value;
    }

    // The agent-only rule shows in the public read.
    [Fact]
    public void AnAgentsReviewIsNotReadyForAChangeItsApplyWouldRefuse()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposalId = TriedProposal(fixture, []);

        using var agent = TestActors.EnterAutonomousCli();
        var review = ProposalReview.Read(fixture.Database, fixture.Project, proposalId, TestActors.Ambient, FakeParser.ExecutablePath).Value!;

        Assert.NotNull(review.Readiness);
        Assert.False(review.Readiness!.IsReady);
        Assert.Contains(review.Readiness.Reasons, reason => reason.Contains("without citing a Grammar Guide section", StringComparison.Ordinal));
    }

    // A saving project leaves no readable copy; the review still returns.
    [Fact]
    public void AReviewWhileTheSavedProjectCannotBeReadStillReturnsWithANotice()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposalId = TriedProposal(fixture, [Guid.NewGuid()]);
        File.WriteAllBytes(fixture.Project.FullFwDataPath, File.ReadAllBytes(fixture.Project.FullFwDataPath)[..4]);

        var outcome = ProposalReview.Read(fixture.Database, fixture.Project, proposalId, TestActors.Ambient, FakeParser.ExecutablePath);

        Assert.True(outcome.Succeeded, outcome.Refusal?.Code + ": " + outcome.Refusal?.Message);
        Assert.NotNull(outcome.Value!.SavedProjectNotice);
        Assert.False(outcome.Value.Readiness!.IsReady);
        Assert.Contains(outcome.Value.Readiness.Reasons, reason => reason.Contains("Review again in a moment", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
