using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A Trial records one Correctness Assessment per writing system, and Apply needs every one of them ready.</summary>
public sealed class TwoWritingSystemReadinessTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.TwoWritingSystemReadinessTests",
        Guid.NewGuid().ToString("N"));
    private readonly TrialsTests.ProjectFixture _fixture;
    private readonly TrialsTests.SavedProposal _proposal;
    private readonly BaselineToken _token;

    public TwoWritingSystemReadinessTests()
    {
        Directory.CreateDirectory(_root);
        _fixture = new TrialsTests.ProjectFixture(_root);
        _proposal = _fixture.SaveProposal();
        _token = new BaselineRepository(_fixture.Database)
            .GetCurrent(ProjectWorkspaceKey.Compute(_fixture.Project))!.Token;
    }

    public void Dispose()
    {
        _fixture.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static AssessedWord Row(string word, bool matched) => CorrectnessFixture.Word(word, matched);

    private string Record(TrialsTests.SavedProposal? proposal, params AssessedWord[] words)
    {
        var id = CanonicalId.Mint("assessment/").Value;
        new AssessmentRepository(_fixture.Database).Record(new NewAssessmentRecord(
            AssessmentId: id, ProposalId: proposal?.Id, ProposalIntentDigest: proposal?.Digest, Assessor: "pangloss",
            Kind: RegressionChecker.RequiredKind,
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:" + new string('a', 64),
            Subject: new AssessmentSubject.Words(Selection.Create("test", words.Select(word => word.Word)), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(_token, MotifJson.CreateOptions()),
            OutcomeDigest: "sha256:" + new string('b', 64), SemanticDigest: "sha256:" + new string('c', 64),
            GrammarSourceSha256: "sha256:" + new string('d', 64), ModelFingerprint: "model", Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words)));
        return id;
    }

    private void PromoteCurrent() => new AssessmentRepository(_fixture.Database).PromoteToCurrent(
        Record(null, Row("cat", true), Row("gato", true)));

    // Stores one completed Trial that measured each partition in its own writing system.
    private void Trial(string jobId, string createdUtc, params (string WritingSystem, string AssessmentId)[] partitions)
    {
        var ids = partitions.Select(partition => partition.AssessmentId).ToArray();
        _fixture.CreateJob(_proposal.Json, createdUtc, jobId, ids);
        using var connection = _fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE Jobs SET ResultJson=json_set(ResultJson, '$.reviewAfter', json($after)) WHERE JobId=$id";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$after", JsonSerializer.Serialize(
            partitions.Select(partition => new ReviewAfterPartition(partition.WritingSystem, [],
                [partition.AssessmentId])), MotifJson.CreateOptions()));
        command.ExecuteNonQuery();
    }

    private ReadinessProjection Readiness()
    {
        var job = Trials.SelectJob(_fixture.Database, ProjectWorkspaceKey.Compute(_fixture.Project), _proposal.Id.Value);
        var dryRun = JobCommands.ParsePublishedDryRun(
            new SIL.Motif.Worker.Jobs.JobRepository(_fixture.Database).Get(job!.JobId)!.DryRunJson!);
        new ProposalRepository(_fixture.Database).SetAnchor(_proposal.Id, JsonSerializer.Serialize(dryRun.Anchor));
        return ProposalReview.Read(_fixture.Database, _fixture.Project, _proposal.Id.Value, TestActors.Person)
            .Value!.Readiness!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARegressionInEitherWritingSystemStopsApply(bool firstIsTheBadOne)
    {
        PromoteCurrent();
        var english = Record(_proposal, Row("cat", !firstIsTheBadOne));
        var spanish = Record(_proposal, Row("gato", firstIsTheBadOne));
        Trial("trial", "2026-09-24T11:00:00Z", ("en", english), ("es", spanish));

        var readiness = Readiness();

        Assert.False(readiness.IsReady);
        var reason = Assert.Single(readiness.Reasons);
        Assert.StartsWith($"in writing system {(firstIsTheBadOne ? "en" : "es")}, it would be a regression", reason,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ATrialWithEveryWritingSystemReadyIsReady()
    {
        PromoteCurrent();
        Trial("trial", "2026-09-24T11:00:00Z", ("en", Record(_proposal, Row("cat", true))),
            ("es", Record(_proposal, Row("gato", true))));

        Assert.Empty(Readiness().Reasons);
    }

    [Fact]
    public void ATrialWithAnAssessmentNoLongerStoredIsNotReady()
    {
        var english = Record(_proposal, Row("cat", true));
        var gone = CanonicalId.Mint("assessment/").Value;
        var trials = ProposalCommands.GroupByTrial([english],
            [new Trials.RecordedTrial([english, gone], [new ReviewAfterPartition("en", [], [english]),
                new ReviewAfterPartition("es", [], [gone])])],
            new HashSet<string>(StringComparer.Ordinal) { english });

        var choice = Choose(trials);

        Assert.Contains("no longer stored", Assert.Single(choice.Decision.Reasons), StringComparison.Ordinal);
    }

    private ProposalCommands.CandidateChoice Choose(IReadOnlyList<ProposalCommands.CandidateTrial> trials,
        params string[] changed) => ProposalCommands.ChooseCandidate(trials,
        new AssessmentRepository(_fixture.Database).Get,
        (candidate, demanded) => SIL.Motif.Host.Assess.Readiness.Evaluate(
            candidate!.ToCorrectness(), null, null, "", false, demanded), changed);

    [Fact]
    public void AnOlderReadyTrialOfAnotherWordListStillCounts()
    {
        PromoteCurrent();
        _fixture.CreateJob(_proposal.Json, "2026-09-24T10:00:00Z", "older", [Record(_proposal, Row("dog", true))]);
        Trial("newer", "2026-09-24T11:00:00Z", ("en", Record(_proposal, Row("cat", true))),
            ("es", Record(_proposal, Row("gato", false))));

        Assert.Empty(Readiness().Reasons);
    }

    [Fact]
    public void AChangedWordOfOneWritingSystemIsNotDemandedOfTheOther()
    {
        var english = Record(_proposal, Row("cat", true));
        var spanish = Record(_proposal, Row("gato", true));
        ProposalCommands.CandidateTrial[] trials =
        [
            new([new(spanish, "es"), new(english, "en")], SeveralWritingSystems: true),
        ];

        Assert.Empty(Choose(trials, "gato").Decision.Reasons);
        Assert.Equal("its Assessment did not measure changed word(s): perro",
            Assert.Single(Choose(trials, "gato", "perro").Decision.Reasons));
    }
}
