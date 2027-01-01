using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Contract.Settings;
using SIL.Motif.Contract.Assess;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>A Trial records one Correctness Assessment per writing system, and Apply needs every one of them ready.</summary>
public sealed class TwoWritingSystemReadinessTests : IDisposable
{
    // Apply needs a readable PanGloss version, and a platform may have no pinned parser.
    private readonly IDisposable? _parser = FakeParser.WhenNonePinned();
    private readonly string _root = MachineScope.Scratch("SIL.Motif.TwoWritingSystemReadinessTests",
        Guid.NewGuid().ToString("N"));
    private readonly TrialsTests.ProjectFixture _fixture;
    private TrialsTests.SavedProposal _proposal;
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
        _parser?.Dispose();
    }

    private static AssessedWord Row(string word, bool matched) => CorrectnessFixture.Word(word, matched);

    private string Record(TrialsTests.SavedProposal? proposal, params AssessedWord[] words) =>
        Record(proposal, RegressionChecker.RequiredKind, null, words);

    private string Record(TrialsTests.SavedProposal? proposal, string kind, BatchInvocationEvidence? invocation,
        AssessedWord[] words)
    {
        var id = CanonicalId.Mint("assessment/").Value;
        new AssessmentRepository(_fixture.Database).Record(new NewAssessmentRecord(
            AssessmentId: id, ProposalId: proposal?.Id, ProposalIntentDigest: proposal?.Digest, Assessor: "pangloss",
            Kind: kind,
            ScopeJson: """{"perWordLimitMs":1000,"perWordParserWorkLimit":{"steps":200000,"isUnbounded":false}}""",
            ScopeDigest: "sha256:" + new string('a', 64),
            Subject: new AssessmentSubject.Words(Selection.Create("test", words.Select(word => word.Word)), "none", "1"),
            BaselineToken: JsonSerializer.Serialize(_token, MotifJson.CreateOptions()),
            OutcomeDigest: "sha256:" + new string('b', 64), SemanticDigest: "sha256:" + new string('c', 64),
            GrammarSourceSha256: "sha256:" + new string('d', 64), ModelFingerprint: "model", Pipeline: "pipeline",
            DiagnosticCount: 0,
            Material: new AssessmentRecordMaterial.Words(words) { Invocation = invocation }));
        return id;
    }

    private void PromoteCurrent() => new AssessmentRepository(_fixture.Database).PromoteToCurrent(
        Record(null, Row("cat", true), Row("gato", true)));

    // One before parse of more words than any writing system's own, as a Trial reuses a larger stored run.
    private string Before(params string[] words) => Before([.. words.Select(word => Row(word, true))]);

    private string Before(params AssessedWord[] rows)
    {
        var invocation = new BatchInvocationEvidence("before-invocation-" + Guid.NewGuid().ToString("N"), "source",
            "sha256:source", "sha256:parser", "words", "sha256:words", "tsv", "sha256:tsv", "stderr", "sha256:stderr",
            1000, 200000, 1);
        Record(null, RegressionChecker.RequiredKind, invocation, rows);
        return Record(null, AssessmentKinds.Coverage, invocation, rows);
    }

    private IReadOnlyList<ExpectedEffect>? _effects;

    // The Coverage Assessment a writing system's Correctness Assessment was measured beside.
    private readonly Dictionary<string, string> _coverage = new(StringComparer.Ordinal);

    // Stores one completed Trial that measured each partition in its own writing system.
    private void Trial(string jobId, string createdUtc, string? before,
        params (string WritingSystem, string AssessmentId)[] partitions)
    {
        string[] Measured(string id) => _coverage.TryGetValue(id, out var coverage) ? [id, coverage] : [id];
        var ids = partitions.SelectMany(partition => Measured(partition.AssessmentId)).ToArray();
        _fixture.CreateJob(_proposal.Json, createdUtc, jobId, ids, effects: _effects,
            baselineAssessmentIds: before is null ? null : [before]);
        using var connection = _fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText =
            "UPDATE Jobs SET ResultJson=json_set(ResultJson, '$.reviewAfter', json($after)) WHERE JobId=$id";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$after", JsonSerializer.Serialize(
            partitions.Select(partition => new ReviewAfterPartition(partition.WritingSystem, [],
                Measured(partition.AssessmentId))), MotifJson.CreateOptions()));
        command.ExecuteNonQuery();
    }

    private ReadinessProjection Readiness()
    {
        var job = Trials.SelectJob(_fixture.Database, ProjectWorkspaceKey.Compute(_fixture.Project), _proposal.Id.Value);
        var dryRun = SIL.Motif.Model.DryRun.PublishedDryRunCodec.ReadPublished(
            new SIL.Motif.Worker.Jobs.JobRepository(_fixture.Database).Get(job!.JobId)!.DryRunJson!);
        new ProposalRepository(_fixture.Database).SetAnchor(_proposal.Id, SIL.Motif.Model.DryRun.PublishedDryRunCodec.WriteAnchor(dryRun.Anchor));
        return ProposalReview.Read(_fixture.Database, _fixture.Project, _proposal.Id.Value, TestActors.Person)
            .Value!.Readiness!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARegressionInEitherWritingSystemStopsApply(bool firstIsTheBadOne)
    {
        var english = Record(_proposal, Row("cat", !firstIsTheBadOne));
        var spanish = Record(_proposal, Row("gato", firstIsTheBadOne));
        Trial("trial", "2026-09-24T11:00:00Z", Before("cat", "gato", "dog"), ("en", english), ("es", spanish));

        var readiness = Readiness();

        Assert.False(readiness.IsReady);
        var reason = Assert.Single(readiness.Reasons);
        Assert.StartsWith($"in writing system {(firstIsTheBadOne ? "en" : "es")}, it would be a regression", reason,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ASpellingSharedByTwoWritingSystemsIsHeldToItsOwnBeforeRun()
    {
        var english = Record(_proposal, Row("cat", false));
        var spanish = Record(_proposal, Row("cat", false));
        var earlier = new[] { Before(Row("cat", false)), Before(Row("cat", true)) };
        Trial("trial", "2026-09-24T11:00:00Z", earlier[0], ("en", english), ("es", spanish));
        BeforeRunsByWritingSystem("trial", ("en", earlier[0]), ("es", earlier[1]));

        var reason = Assert.Single(Readiness().Reasons);

        Assert.StartsWith("in writing system es, it would be a regression", reason, StringComparison.Ordinal);
    }

    private void BeforeRunsByWritingSystem(string jobId, params (string WritingSystem, string AssessmentId)[] runs)
    {
        using var connection = _fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE JobPayloads SET InputJson=json_set(InputJson, '$.baselineAssessmentIds', json($all), " +
            "'$.reviewBaselines', json($runs)) WHERE JobId=$id";
        command.Parameters.AddWithValue("$id", jobId);
        command.Parameters.AddWithValue("$all", JsonSerializer.Serialize(runs.Select(run => run.AssessmentId)));
        command.Parameters.AddWithValue("$runs", JsonSerializer.Serialize(
            runs.Select(run => new ReviewBaselinePartition(run.WritingSystem, [], [run.AssessmentId])),
            MotifJson.CreateOptions()));
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASharedSpellingIsComparedFromTheWritingSystemWhereItFaredWorst(bool firstIsTheBadOne)
    {
        AssessmentRecord Coverage(bool parsed) => new AssessmentRepository(_fixture.Database).Get(Record(_proposal,
            AssessmentKinds.Coverage, null, [Row("cat", parsed)]));

        var (before, after) = WritingSystemEvidence.Worst(
            [(Coverage(true), Coverage(!firstIsTheBadOne)), (Coverage(true), Coverage(firstIsTheBadOne))]);

        Assert.Equal("analysed", Assert.Single(before!.Words!).Outcome);
        Assert.Equal("no-analysis", Assert.Single(after.Words!).Outcome);
    }

    [Fact]
    public void ARunThatNewlyRecordsRepeatsDoesNotHideALossInAnotherWritingSystem()
    {
        AssessmentRecord Coverage(params ParseAnalysis[] analyses) => new AssessmentRepository(_fixture.Database).Get(Record(
            _proposal, AssessmentKinds.Coverage, null, [new AssessedWord("cat", "analysed", [])
            {
                Morphology = new ParseWordEvidence("pangloss.parse-analysis", 0, "cat", 0, false, false, false, analyses, []),
            }]));
        static ParseAnalysis Analysis(string msa, bool recorded)
        {
            var morph = new ParseMorph("form", msa, null, null);
            return new ParseAnalysis([morph]) { Occurrences = recorded ? [[morph]] : null };
        }

        var (before, _) = WritingSystemEvidence.Worst(
        [
            (Coverage(Analysis("one", false)), Coverage(Analysis("one", true))),
            (Coverage(Analysis("two", false), Analysis("three", false)), Coverage(Analysis("two", true))),
        ]);

        Assert.Equal(2, Assert.Single(before!.Words!).Morphology!.Analyses.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StandingsCountTheLossInEitherWritingSystem(bool firstIsTheBadOne)
    {
        var english = Record(_proposal, Row("cat", !firstIsTheBadOne));
        var spanish = Record(_proposal, Row("gato", firstIsTheBadOne));
        _coverage[english] = Record(_proposal, AssessmentKinds.Coverage, null, [Row("cat", !firstIsTheBadOne)]);
        _coverage[spanish] = Record(_proposal, AssessmentKinds.Coverage, null, [Row("gato", firstIsTheBadOne)]);
        Trial("trial", "2026-09-24T11:00:00Z", Before("cat", "gato"), ("en", english), ("es", spanish));

        var card = Assert.Single(SIL.Motif.Commands.Catalog.ProposalStandingsCommand.Read(_fixture.Database,
            _fixture.Project, includeSetAside: false, FakeParser.ExecutablePath).Value!.Proposals);

        Assert.Equal(1, card.Trial!.LostApproved);
        Assert.Equal([firstIsTheBadOne ? "cat" : "gato"], card.Trial.LostApprovedWords.Select(item => item.Word));
    }

    [Fact]
    public void ASpellingOfTwoWritingSystemsIsOneTouchedWord()
    {
        Trial("trial", "2026-09-24T11:00:00Z", Before("cat", "gato"),
            ("en", Record(_proposal, Row("cat", true))), ("es", Record(_proposal, Row("cat", false))));
        var trial = Trials.LatestFor(_fixture.Database, _fixture.Project, _proposal.Id.Value,
            FakeParser.ExecutablePath)!;

        var numbers = SIL.Motif.Commands.Catalog.ReviewNumbersCommand.SummarizeWritingSystems(_fixture.Database, trial,
            trial.WritingSystems!, null);

        Assert.Equal(1, numbers.TouchedWordCount);
        Assert.Equal(0, numbers.TouchedWordsCovered);
    }

    [Fact]
    public void ATrialWithEveryWritingSystemReadyIsReady()
    {
        Trial("trial", "2026-09-24T11:00:00Z", Before("cat", "gato", "dog"),
            ("en", Record(_proposal, Row("cat", true))), ("es", Record(_proposal, Row("gato", true))));

        Assert.Empty(Readiness().Reasons);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ATrialWithNoUsableBeforeRunIsNotReady(bool severalWritingSystems)
    {
        PromoteCurrent();
        var gone = "assessment/" + CanonicalId.Mint().Value;
        var english = ("en", Record(_proposal, Row("cat", true)));
        if (severalWritingSystems)
            Trial("trial", "2026-09-24T11:00:00Z", null, english, ("es", Record(_proposal, Row("gato", true))));
        else
            Trial("trial", "2026-09-24T11:00:00Z", gone, english);

        var readiness = Readiness();

        if (severalWritingSystems)
            Assert.Contains("in writing systems en and es, it has no before measurement", Assert.Single(readiness.Reasons),
                StringComparison.Ordinal);
        else
            Assert.Empty(readiness.Reasons);
    }

    [Fact]
    public void AProposalThatNeedsNoCorrectnessAssessmentNeedsNoBeforeRun()
    {
        using var parser = AmbientEnvironment.Push(new Dictionary<string, string?>
        {
            [PanGlossExecutable.PathVariable] = FakeParser.ExecutablePath,
        });
        PromoteCurrent();
        _proposal = _fixture.SaveWritingSystemAddProposal();
        var target = ProposalJsonParser.Parse(_proposal.Json).Operations[0].Target!.Value;
        _effects = [new ExpectedEffect(target, SnapshotFields.LangProjectWritingSystemVernacular,
            new Dictionary<string, string>(), new Dictionary<string, string> { ["ta-Latn"] = "current@1" })];
        var parserKey = ParserIdentity.KeyOf(FakeParser.ExecutablePath)!;
        string Pinned(TrialsTests.SavedProposal? proposal, string word) => Record(proposal, RegressionChecker.RequiredKind,
            new BatchInvocationEvidence("invocation-" + word, "source", "source-hash", parserKey, "words", "words-hash",
                "tsv", "tsv-hash", "stderr", "stderr-hash", null, ParserWorkLimit.Default, 1), [Row(word, true)]);
        // Verified parser runs make the Trial current, so its Dry Run can exempt; its before run measures no word here.
        Trial("trial", "2026-09-24T11:00:00Z", Pinned(null, "dog"),
            ("en", Pinned(_proposal, "cat")), ("es", Pinned(_proposal, "gato")));

        var readiness = Readiness();

        Assert.False(readiness.CorrectnessAssessmentRequired, string.Join(" | ", readiness.Reasons));
        Assert.Empty(readiness.Reasons);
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

    private ProposalApplyRunner.CandidateChoice Choose(IReadOnlyList<ProposalApplyRunner.CandidateTrial> trials,
        params string[] changed) => ProposalCommands.ChooseCandidate(trials,
        new AssessmentRepository(_fixture.Database).Get,
        (candidate, demanded) => SIL.Motif.Host.Assess.Readiness.Evaluate(
            candidate!.ToCorrectness(), null, null, "", false, demanded), changed);

    [Fact]
    public void AnOlderReadyTrialOfAnotherWordListStillCounts()
    {
        PromoteCurrent();
        _fixture.CreateJob(_proposal.Json, "2026-09-24T10:00:00Z", "older", [Record(_proposal, Row("dog", true))]);
        Trial("newer", "2026-09-24T11:00:00Z", Before("cat", "gato"), ("en", Record(_proposal, Row("cat", true))),
            ("es", Record(_proposal, Row("gato", false))));

        Assert.Empty(Readiness().Reasons);
    }

    [Fact]
    public void AChangedWordOfOneWritingSystemIsNotDemandedOfTheOther()
    {
        var english = Record(_proposal, Row("cat", true));
        var spanish = Record(_proposal, Row("gato", true));
        ProposalApplyRunner.CandidateTrial[] trials =
        [
            new([new(spanish, "es"), new(english, "en")], SeveralWritingSystems: true),
        ];

        Assert.Empty(Choose(trials, "gato").Decision.Reasons);
        Assert.Equal("its Assessment did not measure changed word(s): perro",
            Assert.Single(Choose(trials, "gato", "perro").Decision.Reasons));
    }
}
