using SIL.Motif.Host;
using SIL.Motif.Tests.TestFixtures;
using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Parsimony;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Tests.Commands;

public sealed class ProposalParsimonyStatusTests : IDisposable
{
    private static readonly JsonSerializerOptions Options = MotifJson.CreateOptions();
    private readonly string _root = MachineScope.Scratch(nameof(ProposalParsimonyStatusTests),
        Guid.NewGuid().ToString("N"));
    private readonly string _fwData;
    private readonly string _parser;
    private readonly ProjectLocator _project;
    private readonly string _projectKey;
    private readonly string _proposalId = CanonicalId.Mint("proposal/").Value;
    private int _trialSequence;
    private readonly BaselineToken _token = new("project", "sha256:" + new string('1', 64), "projection-v1",
        "2026-10-05T00:00:00Z", "sha256:" + new string('2', 64));

    public ProposalParsimonyStatusTests()
    {
        Directory.CreateDirectory(_root);
        _fwData = Path.Combine(_root, "project.fwdata");
        File.WriteAllText(_fwData, "project marker");
        _parser = FakeParser.Copy(Path.Combine(_root, "parser-one"));
        _project = new ProjectLocator(Path.GetFullPath(_fwData), "project");
        _projectKey = ProjectWorkspaceKey.Compute(_project);
        using (OpenDatabase()) { }
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private MotifDatabase OpenDatabase() => MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(_project),
        _project, MotifSchema.CurrentSchema, new Version(1, 0));

    private ProposalParsimonyStatus Read(string? parser, string? proposalId = null)
    {
        var read = ProposalParsimonyStatusCommand.Read(
            new ReadProposalParsimonyStatusRequest(_fwData, "1.0", proposalId ?? _proposalId), parser);
        Assert.True(read.Succeeded, read.Refusal?.Message);
        return read.Value!;
    }

    private string ProposalJson(string gloss = "a gloss", string? proposalId = null)
    {
        var operationId = CanonicalId.Mint("operation/").Value;
        var target = CanonicalId.FromGuid(Guid.NewGuid()).Value;
        var quoted = JsonSerializer.Serialize(gloss);
        return $$$"""
            {"contractVersions": {"lexical": "1.0"}, "proposalId": "{{{proposalId ?? _proposalId}}}",
             "operations": [{"operationId": "{{{operationId}}}", "kind": "lexical/lexSense/setGloss",
              "target": "{{{target}}}", "after": {"ws": "en", "text": {{{quoted}}} }}]}
            """;
    }

    private JobRecord CommitTrial(MotifDatabase database, string? proposalJson = null, BaselineToken? token = null,
        TrialParsimony? parsimony = null, string? sample = null)
    {
        var jobs = new JobRepository(database);
        var input = new TrialJobInput(StoredProposalRevision.Content(database, proposalJson ?? ProposalJson()), null, ["word"], false, []) { Sample = sample };
        var created = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(++_trialSequence);
        var trial = jobs.Create(CanonicalId.Mint("job/").Value, _projectKey, TrialJobHandler.TrialKind,
            JobParserPin.Stamp(JsonSerializer.Serialize(input, Options), _parser), JobTimestamp.FormatUtc(created));
        Finish(jobs, trial, JobStatus.Completed, JsonSerializer.Serialize(new
        {
            baselineToken = token ?? _token,
            assessmentIds = Array.Empty<string>(),
            allWords = false,
            parsimony,
        }, Options));
        return jobs.Get(trial.JobId)!;
    }

    private static void Finish(JobRepository jobs, JobRecord job, JobStatus status, string? result,
        JobFailureCategory category = JobFailureCategory.None)
    {
        var claimed = new JobClaims(jobs.Database, null, JobParserPin.KeyOf(job.InputJson)).Claim(job.ProjectKey, "status-test",
            "2026-11-01T00:00:01.0000000Z", TimeSpan.FromMinutes(5));
        Assert.Equal(job.JobId, claimed!.JobId);
        var handle = new ClaimedJob(jobs, claimed);
        handle.Transition(status, category, result);
    }

    private static TrialParsimony Compared(ParsimonyMeasureStatus status = ParsimonyMeasureStatus.Computed)
    {
        TrialParsimonyFinding Finding(string id) => new(id, "sha256:" + id);
        return new TrialParsimony(null, [new TrialParsimonyCheck("P-statement-unused", "statements", "Static", status,
            2, 3, 3, false, null, [Finding("a"), Finding("b")], [Finding("c")], [Finding("e")], [Finding("d")])], []);
    }

    [Fact]
    public void WithoutAParserParsimonyIsNotSetUpAndTheTextGroupSaysWhyItWillNotRun()
    {
        // No parser named means the shared resolver; a configured parser that does not exist leaves it none.
        using var none = SIL.Motif.Contract.Settings.AmbientEnvironment.Push(new Dictionary<string, string?>
            { [SIL.Motif.Host.Parser.PanGlossExecutable.PathVariable] = "/no/such/pangloss" });
        var status = Read(parser: null);

        Assert.Equal(ProposalParsimonyState.NotSetUp, status.State);
        Assert.Equal(ProposalParsimonyStatusCommand.ParserMissingCode, status.StateReason!.Code);
        Assert.True(status.Advisory);
        Assert.Equal([ParsimonyMeasureGroup.Grammar, ParsimonyMeasureGroup.Text], status.Groups.Select(g => g.Group));
        Assert.Equal(ProposalParsimonyGroupState.NotSetUp, status.Groups[1].State);
        Assert.Equal(ParsimonyCommands.TextGroupSkippedNote, status.Groups[1].Note);
    }

    [Fact]
    public void WithNoFinishedTrialItIsNotYetRunAndSaysNoTrialHasFinished()
    {
        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyState.NotYetRun, status.State);
        Assert.Equal("status-no-trial", status.StateReason!.Code);
        Assert.Null(status.TrialJobId);
    }

    [Fact]
    public void AWorkingSetTrialIsNotYetRunAndSaysParsimonyIsNotBuiltFromItsWords()
    {
        using (var database = OpenDatabase()) _ = CommitTrial(database, sample: TrialSampleKind.WorkingSet);

        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyState.NotYetRun, status.State);
        Assert.Equal("status-working-set-trial", status.StateReason!.Code);
    }

    [Fact]
    public void ATrialThatStoredNoComparisonIsNotYetRunAndTheQueryQueuesNothing()
    {
        string trialId;
        using (var database = OpenDatabase()) trialId = CommitTrial(database).JobId;

        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyState.NotYetRun, status.State);
        Assert.Equal("status-not-compared", status.StateReason!.Code);
        Assert.Equal(trialId, status.TrialJobId);
        using var after = OpenDatabase();
        Assert.Empty(new JobRepository(after).ListByProjectAndKind(_projectKey,
            ParsimonyCandidateEvidenceBuilder.JobKind));
    }

    [Fact]
    public void ATrialWhoseCheckDidNotRunIsNotAvailableWithItsReason()
    {
        using (var database = OpenDatabase())
            _ = CommitTrial(database, parsimony: new TrialParsimony("not checked: too many entries.", [], []));

        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyState.NotYetRun, status.State);
        Assert.Equal("status-not-available", status.StateReason!.Code);
        Assert.Contains("too many entries", status.StateReason.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ACompletedTrialReadsItsComparisonWithPerMeasureCountsAndNoScore()
    {
        using (var database = OpenDatabase()) _ = CommitTrial(database, parsimony: Compared());

        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyState.Ready, status.State);
        Assert.Equal("status-freshness-partial", status.StateReason!.Code);
        Assert.Null(status.Job);
        var grammar = status.Groups[0];
        Assert.Equal(ProposalParsimonyGroupState.Ready, grammar.State);
        var change = Assert.Single(grammar.Changes);
        Assert.Equal((2, 1, 1, 1), (change.NewFindings, change.ResolvedFindings, change.UnchangedFindings,
            change.EvidenceChangedFindings));
    }

    [Fact]
    public void AGroupWhoseMeasuresAllCouldNotJudgeAbstains()
    {
        using (var database = OpenDatabase())
            _ = CommitTrial(database, parsimony: Compared(ParsimonyMeasureStatus.NotAvailable));

        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyGroupState.Abstained, status.Groups[0].State);
    }

    [Fact]
    public void AReplacedParserMakesTheComparisonStaleForThatReasonAlone()
    {
        using (var database = OpenDatabase()) _ = CommitTrial(database, parsimony: Compared());
        var replacement = FakeParser.Copy(Path.Combine(_root, "parser-two"));
        using (var append = new FileStream(replacement, FileMode.Append)) append.WriteByte(2);

        var status = Read(replacement);

        Assert.Equal(ProposalParsimonyState.Stale, status.State);
        Assert.Equal([ProposalParsimonyStaleReason.ParserChanged], status.Stale!.Reasons);
        Assert.NotEqual(status.Stale.ReportKey, status.Stale.CurrentKey);
    }

    [Fact]
    public void TogglingRefuseListedStemGuessesMakesTheComparisonStale()
    {
        using (var database = OpenDatabase()) _ = CommitTrial(database, parsimony: Compared());
        File.WriteAllText(Path.ChangeExtension(_fwData, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");

        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyState.Stale, status.State);
        Assert.Equal([ProposalParsimonyStaleReason.ParserChanged], status.Stale!.Reasons);
        Assert.Contains("refuse-listed-stem-guesses", status.StateReason!.Text);
    }

    [Fact]
    public void ACandidateTurningGuessRootsOffKeepsParsimonyReadyOnlyWhenRecorded()
    {
        File.WriteAllText(Path.ChangeExtension(_fwData, ".motif.toml"), "[parser]\nrefuse-listed-stem-guesses = true\n");
        var raw = SIL.Motif.Host.PanGloss.ParserIdentity.KeyOf(_parser)!;
        var hashed = SIL.Motif.Host.PanGloss.ListedStemGuesses.ParserKey(raw, true);

        ProposalParsimonyStatus Run(bool recordGuessRootsOff)
        {
            var proposalId = CanonicalId.Mint("proposal/").Value;
            using var database = OpenDatabase();
            var jobs = new JobRepository(database);
            var assessments = new AssessmentRepository(database);
            var proposalJson = ProposalJson(proposalId: proposalId);
            var revision = StoredProposalRevision.Content(database, proposalJson);
            new ProposalRepository(database).SaveRevision(new ProposalRevisionRecord(
                CanonicalId.Parse(proposalId), revision.IntentDigest, proposalJson, "proposed", null, null, null),
                TestActors.Person.Identity);
            var input = new TrialJobInput(revision, null, ["word"], false, [],
                BaselineAssessmentIds: ["before-" + proposalId]);
            var subject = new SIL.Motif.Host.Assess.AssessmentSubject.Words(
                SIL.Motif.Host.Corpus.Selection.Create("Default", ["word"]), "whitespace", "1");
            var tokenJson = JsonSerializer.Serialize(_token, Options);
            SIL.Motif.Host.PanGloss.BatchInvocationEvidence Inv(string id, string digest) =>
                new("inv-" + id, "src", "src-h", digest, "w", "w-h", "t", "t-h", "e", "e-h", null, ParserWorkLimit.Default, 1);
            assessments.Record(new NewAssessmentRecord(
                "before-" + proposalId, null, null, "pangloss", AssessmentKinds.Coverage, "{}", "sha256:scope",
                subject, tokenJson, "sha256:outcome", "sha256:semantic", "sha256:grammar", "fp", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])])
                    { Invocation = Inv("before-" + proposalId, hashed) }, "2026-10-05T00:00:00Z"));
            assessments.Record(new NewAssessmentRecord(
                "after-" + proposalId, CanonicalId.Parse(proposalId), revision.IntentDigest, "pangloss",
                AssessmentKinds.Coverage, "{}", "sha256:scope", subject, tokenJson, "sha256:outcome",
                "sha256:semantic", "sha256:grammar", "fp", "pipeline", 0,
                new AssessmentRecordMaterial.Words([new AssessedWord("word", "analysed", [])])
                    { Invocation = Inv("after-" + proposalId, raw) }, "2026-10-05T00:00:00Z"));
            var created = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(++_trialSequence);
            var trial = jobs.Create(CanonicalId.Mint("job/").Value, _projectKey, TrialJobHandler.TrialKind,
                JobParserPin.Stamp(JsonSerializer.Serialize(input, Options), _parser), JobTimestamp.FormatUtc(created));
            Finish(jobs, trial, JobStatus.Completed, JsonSerializer.Serialize(new
            {
                baselineToken = _token,
                assessmentIds = new[] { "after-" + proposalId },
                allWords = false,
                parsimony = Compared(),
                candidateGuessRootsOff = recordGuessRootsOff ? (bool?)true : null,
            }, Options));
            return Read(_parser, proposalId);
        }

        Assert.Equal(ProposalParsimonyState.Ready, Run(recordGuessRootsOff: true).State);
        var unrecorded = Run(recordGuessRootsOff: false);
        Assert.Equal(ProposalParsimonyState.Stale, unrecorded.State);
        Assert.Equal([ProposalParsimonyStaleReason.ParserChanged], unrecorded.Stale!.Reasons);
    }

    [Fact]
    public void ASavedParsimonySelectionMovesTheTextGroupFromNotSetUpToNotYetRun()
    {
        using (var database = OpenDatabase())
            new NamedSelectionRepository(database).SetParsimony("evidence", [], ["kitabu"],
                new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null), null);

        var status = Read(_parser);

        Assert.Equal(ProposalParsimonyGroupState.NotYetRun, status.Groups[1].State);
    }

    [Fact]
    public void ABadProposalIdIsRefused()
    {
        var read = ProposalParsimonyStatusCommand.Read(new ReadProposalParsimonyStatusRequest(_fwData, "1.0", "nope"),
            _parser);

        Assert.False(read.Succeeded);
    }
}
