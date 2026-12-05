using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Assess;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Commands.SelectionReading;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Host.Texts;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using System.Text.Json;
using Xunit;

namespace SIL.Motif.Tests.Commands;

public sealed class EvidenceSetReadsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SIL.Motif.EvidenceSetReadsTests",
        Guid.NewGuid().ToString("N"));

    public EvidenceSetReadsTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void OverviewForATrialReadsTheTrialsAssessment()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.ParseTime, "no-analysis");
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime, "analysed");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);
        Assert.True(set.Succeeded, set.Refusal?.Message);

        var today = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath));
        var withProposal = OverviewCommand.Overview(fixture.Database, fixture.Project, set.Value!);

        Assert.True(today.Succeeded, today.Refusal?.Message);
        Assert.True(withProposal.Succeeded, withProposal.Refusal?.Message);
        Assert.NotEqual(today.Value!.TextCoverage, withProposal.Value!.TextCoverage);
    }

    [Fact]
    public void ProjectAssessmentMappingMatchesTheResolvedEvidenceSet()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        fixture.SetDefaultSelection([], ["cat"]);
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.ParseTime, "analysed");

        var snapshot = CurrentEvidenceQuery.ReadCurrentEvidence(fixture.Database, fixture.Project,
            includeWordContext: false).Value!;
        var mapped = EvidenceSet.FromProjectAssessment(snapshot.Assessment!);

        var expected = snapshot.Set!;
        Assert.Equal(expected.Baseline, mapped.Baseline);
        Assert.Equal(expected.RootAssessmentId, mapped.RootAssessmentId);
        Assert.Equal(expected.ReplacementAssessmentIds, mapped.ReplacementAssessmentIds);
        Assert.Equal(expected.MeasurementIds.OrderBy(pair => pair.Key), mapped.MeasurementIds.OrderBy(pair => pair.Key));
        Assert.Equal(expected.GrammarCheckId, mapped.GrammarCheckId);
        Assert.Equal(expected.MeasuredWords, mapped.MeasuredWords);
        Assert.Equal(expected.Origin, mapped.Origin);
    }

    [Fact]
    public void OverviewForATouchedWordTrialCarriesTodaysUnmeasuredValues()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        var proposal = fixture.SaveProposal();
        fixture.SetDefaultSelection([fixture.TextId], []);
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.ParseTime,
            ParsedWord("cat", 1), ParsedWord("dog", 3));
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime, "no-analysis");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"], allWords: false);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);
        Assert.True(set.Succeeded, set.Refusal?.Message);

        var today = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath));
        var withProposal = OverviewCommand.Overview(fixture.Database, fixture.Project, set.Value!);

        Assert.True(today.Succeeded, today.Refusal?.Message);
        Assert.True(withProposal.Succeeded, withProposal.Refusal?.Message);
        Assert.Equal((2, 4, 4, 100d),
            (today.Value!.TextCoverage.ParsedWords, today.Value.TextCoverage.TotalOccurrences,
                today.Value.TextCoverage.ParsedOccurrences, today.Value.TextCoverage.OccurrenceCoveragePercent));
        Assert.Equal((1, 4, 3, 75d),
            (withProposal.Value!.TextCoverage.ParsedWords, withProposal.Value.TextCoverage.TotalOccurrences,
                withProposal.Value.TextCoverage.ParsedOccurrences,
                withProposal.Value.TextCoverage.OccurrenceCoveragePercent));
    }

    [Fact]
    public void OverviewForAWorkingSetTrialSaysItMeasuredOnlyTheListedWordsAndAnOrdinaryTrialSaysNothing()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        var proposal = fixture.SaveProposal();
        fixture.SetDefaultSelection([fixture.TextId], []);
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.ParseTime,
            ParsedWord("cat", 1), ParsedWord("dog", 3));
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime, "no-analysis");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "full", ["trial-root"], allWords: false);
        var ordinary = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath, proposal.Id.Value));
        Assert.True(ordinary.Succeeded, ordinary.Refusal?.Message);
        Assert.Null(ordinary.Value!.TrialScope);

        fixture.CreateJob(proposal.Json, "2026-09-24T12:00:00Z", "ws", ["trial-root"], allWords: false,
            sample: TrialSampleKind.WorkingSet);
        var working = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath, proposal.Id.Value));

        Assert.True(working.Succeeded, working.Refusal?.Message);
        Assert.StartsWith("working set", working.Value!.TrialScope, StringComparison.Ordinal);
    }

    [Fact]
    public void OverviewForATrialListsTheWordsTheTrialLeavesUnparsedAndLeftOutCountsOnlyFromItsOwnBaseline()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        var proposal = fixture.SaveProposal();
        fixture.SetDefaultSelection([fixture.TextId], []);
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.ParseTime,
            ParsedWord("cat", 1), ParsedWord("dog", 3));
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime, "no-analysis");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"], allWords: false);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);
        Assert.True(set.Succeeded, set.Refusal?.Message);

        var sameBaseline = OverviewCommand.Overview(fixture.Database, fixture.Project, set.Value!).Value!;
        var today = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath)).Value!;
        fixture.RecordBaseline("sha256:" + new string('b', 64), "2026-09-24T11:30:00Z",
            semanticDigest: "sha256:" + new string('2', 64));
        var otherBaseline = OverviewCommand.Overview(fixture.Database, fixture.Project, set.Value!).Value!;

        Assert.Equal(0, today.LookFirst.UnparsedWords!.Words);
        Assert.Equal(["cat"], sameBaseline.LookFirst.UnparsedWords!.Top.Select(word => word.Word));
        Assert.Equal((0, 0), (sameBaseline.TextCoverage.DigitOnlyOccurrences, sameBaseline.TextCoverage.OtherWritingSystemOccurrences));
        Assert.Equal(["cat"], otherBaseline.LookFirst.UnparsedWords!.Top.Select(word => word.Word));
        Assert.Equal(today.TextCoverage.ParsedWords - 1, sameBaseline.TextCoverage.ParsedWords);
        Assert.Equal(sameBaseline.TextCoverage.ParsedWords,
            sameBaseline.FrequencyBands!.Bands.Sum(band => band.ParsedWords));
        Assert.Equal((2, 2), (today.Ambiguity!.ParsedWords, today.Ambiguity.CountedWords));
        Assert.Equal((1, 1), (sameBaseline.Ambiguity!.ParsedWords, sameBaseline.Ambiguity.CountedWords));
        Assert.Null(otherBaseline.TextCoverage.DigitOnlyOccurrences);
        Assert.Null(otherBaseline.TextCoverage.OtherWritingSystemOccurrences);
    }

    [Fact]
    public void OverviewWithUnknownProposalRefusesTrialNone()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();

        var result = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath, proposal.Id.Value));

        Assert.False(result.Succeeded);
        Assert.Equal("trial.none", result.Refusal?.Code);
        Assert.Contains("Run: " + TrialAdvice.Command(fixture.Project.FullFwDataPath, proposal.Id.Value), result.Refusal!.Message);
    }

    [Fact]
    public void TimingWithUnknownProposalNamesTheTrialCommand()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();

        var result = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, ProposalId: proposal.Id.Value));

        Assert.Equal("trial.none", result.Refusal?.Code);
        Assert.Contains("Run: " + TrialAdvice.Command(fixture.Project.FullFwDataPath, proposal.Id.Value), result.Refusal!.Message);
    }

    [Fact]
    public void TrialAdviceFillsTheCallAndQuotesAPathWithSpaces()
    {
        Assert.Equal("motif trial --project \"C:\\My Projects\\Koro.fwdata\" p-1 --wait",
            TrialAdvice.Command("C:\\My Projects\\Koro.fwdata", "p-1"));
        Assert.Equal("No Trial is recorded for this Proposal. Run: motif trial --project <fwdata> p-1 --wait", TrialAdvice.None(null, "p-1"));
    }

    [Fact]
    public void StoredGrammarCheckForATrialReadsTheTrialsCheck()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        var grammar = new GrammarCheckResponse([], HasBaseline: true);
        new TrialGrammarCheckRepository(fixture.Database).Save(fixture.Token, proposal.Id, proposal.Digest,
            "sha256:selection", grammar);

        var trialCheck = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(
            fixture.Project.FullFwDataPath, proposal.Id.Value));
        var currentCheck = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(fixture.Project.FullFwDataPath));

        Assert.True(trialCheck.Succeeded, trialCheck.Refusal?.Message);
        Assert.True(trialCheck.Value!.Check!.HasBaseline);
        Assert.Empty(trialCheck.Value.Check.Findings);
        Assert.True(currentCheck.Succeeded, currentCheck.Refusal?.Message);
        Assert.Null(currentCheck.Value!.Check);
    }

    [Fact]
    public void StoredTrialGrammarCheckKeepsMeasuredProvenanceAfterTheCurrentBaselineChanges()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        var measuredSourceSave = DateTimeOffset.Parse("2026-09-24T10:30:00Z");
        new TrialGrammarCheckRepository(fixture.Database).Save(fixture.Token, proposal.Id, proposal.Digest,
            "sha256:selection", new GrammarCheckResponse([], HasBaseline: true), measuredSourceSave);
        var request = new GrammarCheckRequest(fixture.Project.FullFwDataPath, proposal.Id.Value);
        var before = StoredGrammarCheckQuery.Query(request);
        Assert.True(before.Succeeded, before.Refusal?.Message);
        var beforeProvenance = before.Value!.Provenance;
        Assert.NotNull(beforeProvenance);
        Assert.Equal(fixture.Token, beforeProvenance.BaselineToken);
        Assert.Equal("sha256:selection", beforeProvenance.SelectionSha256);
        Assert.Null(beforeProvenance.ParserStamp);
        Assert.Equal(measuredSourceSave, beforeProvenance.SourceLastWriteUtc);
        Assert.Equal(proposal.Id.Value, beforeProvenance.Trial!.ProposalId);
        Assert.Equal(proposal.Digest, beforeProvenance.Trial.IntentDigest);

        fixture.RecordBaseline("sha256:" + new string('b', 64), "2026-09-24T11:30:00Z",
            DateTimeOffset.Parse("2026-09-24T12:30:00Z"));

        var after = StoredGrammarCheckQuery.Query(request);
        Assert.True(after.Succeeded, after.Refusal?.Message);
        Assert.Equal(beforeProvenance, after.Value!.Provenance);
    }

    [Fact]
    public void StoredGrammarCheckForAnIncompleteTrialReturnsWithoutWordAttribution()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateRunningJob(proposal.Json, "2026-09-24T11:00:00Z", "running");
        new TrialGrammarCheckRepository(fixture.Database).Save(fixture.Token, proposal.Id, proposal.Digest,
            "sha256:selection", new GrammarCheckResponse([], HasBaseline: true));

        var result = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(
            fixture.Project.FullFwDataPath, proposal.Id.Value));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.True(result.Value!.Check!.HasBaseline);
        Assert.All(result.Value.Check.Findings, finding => Assert.Null(finding.YourWords));
    }

    [Fact]
    public void StoredGrammarCheckRefusesWhenATrialAssessmentIsMissing()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var tokenJson = System.Text.Json.JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions());
        new TrialGrammarCheckRepository(fixture.Database).Save(fixture.Token, proposal.Id, proposal.Digest,
            "sha256:selection", new GrammarCheckResponse([], HasBaseline: true));
        var set = new EvidenceSet(fixture.Token, "missing-root", [],
            new Dictionary<string, string>(StringComparer.Ordinal), tokenJson, [],
            new EvidenceOrigin(EvidenceOriginKind.Trial, proposal.Id.Value, proposal.Digest, "job/trial"));

        var result = StoredGrammarCheckQuery.Query(fixture.Database, fixture.Project, set);

        Assert.False(result.Succeeded);
        Assert.Equal("assessment.expired", result.Refusal?.Code);
    }

    [Fact]
    public async Task ATrialSessionReusesTheSourceBaselinesTextIndex()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeIndexedText: true);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);
        Assert.True(set.Succeeded, set.Refusal?.Message);

        var before = TextIndexRowCount(fixture);
        var opened = await SelectionReader.OpenAsync(new OpenSelectionReaderRequest(
            fixture.Project.FullFwDataPath, [fixture.TextId], []) { ShownAssessment = set.Value });

        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        await using var reader = opened.Value!;
        Assert.Equal(1, reader.Diagnostics.IndexRowsDeserialized);
        Assert.Equal(before, TextIndexRowCount(fixture));
    }

    private static long TextIndexRowCount(TrialsTests.ProjectFixture fixture)
    {
        using var connection = fixture.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM BaselineTextReadIndex";
        return (long)command.ExecuteScalar()!;
    }

    private static AssessedWord ParsedWord(string word, int occurrences) =>
        new(word, "analysed", [])
        {
            Morphology = new ParseWordEvidence("v1", 0, "word", 1, false, false, false,
                [new ParseAnalysis([new ParseMorph("form", "v", null, null)])], []),
            ProjectStanding = ProjectStanding.Candidate,
            ReadingGrades = [ReadingGrade.Candidate],
            OccurrenceCount = occurrences,
        };

    [Fact]
    public async Task SelectionReaderOpensOverATrialSetWithTheSourceBaselineToken()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        var jobId = fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);
        Assert.True(set.Succeeded, set.Refusal?.Message);

        var opened = await SelectionReader.OpenAsync(new OpenSelectionReaderRequest(
            fixture.Project.FullFwDataPath, [], []) { ShownAssessment = set.Value });

        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        await using var reader = opened.Value!;
        Assert.Equal(fixture.Token, reader.Context.Baseline);
        Assert.Equal("trial", reader.Context.Evidence!.Origin);
        Assert.Equal(jobId, set.Value!.Origin.JobId);
    }

    [Fact]
    public async Task TrialSelectionWarningsIgnoreLaterProjectParserRefusals()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial).Value!;

        var before = await SelectionReader.OpenAsync(new OpenSelectionReaderRequest(
            fixture.Project.FullFwDataPath, [], []) { ShownAssessment = set });
        Assert.True(before.Succeeded, before.Refusal?.Message);
        await using var beforeReader = before.Value!;
        var identities = beforeReader.Context.Evidence!.WarningIdentities;

        new ParserRefusalRepository(fixture.Database).Save(fixture.Token, new Refusal(
            "assess.parser-unavailable", FailureReason.Refused, "The project parser is unavailable."));

        var after = await SelectionReader.OpenAsync(new OpenSelectionReaderRequest(
            fixture.Project.FullFwDataPath, [], []) { ShownAssessment = set });
        Assert.True(after.Succeeded, after.Refusal?.Message);
        await using var afterReader = after.Value!;
        Assert.Equal(identities, afterReader.Context.Evidence!.WarningIdentities);
    }

    [Fact]
    public async Task TrialSelectionReaderResolvesItsCorrectnessCompanionFromTheEvidenceSet()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.RecordAssessment(proposal, "trial-correctness", AssessmentKinds.Correctness);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/with-correctness",
            ["trial-root", "trial-correctness"]);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial).Value!;

        var opened = await SelectionReader.OpenAsync(new OpenSelectionReaderRequest(
            fixture.Project.FullFwDataPath, [], []) { ShownAssessment = set });

        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        await using var reader = opened.Value!;
        Assert.Equal("trial-correctness", Assert.Single(reader.Context.Evidence!.MeasurementAssessmentIds));
    }

    [Fact]
    public async Task SelectionReaderRejectsATrialRootWithAChangedIntentDigest()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/wrong-digest", ["trial-root"]);
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project,
            Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!).Value!;

        await AssertTrialEvidenceRefused(fixture, set with
        {
            Origin = set.Origin with { IntentDigest = "sha256:" + new string('f', 64) },
        });
    }

    [Fact]
    public async Task SelectionReaderRejectsATrialRootNamedByAnotherProposal()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/wrong-proposal", ["trial-root"]);
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project,
            Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!).Value!;

        await AssertTrialEvidenceRefused(fixture, set with
        {
            Origin = set.Origin with { ProposalId = CanonicalId.Mint("proposal/").Value },
        });
    }

    [Fact]
    public async Task SelectionReaderRejectsACompanionFromAnotherTrial()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        var otherProposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.RecordAssessment(otherProposal, "other-correctness", AssessmentKinds.Correctness);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/wrong-companion", ["trial-root"]);
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project,
            Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!).Value!;

        await AssertTrialEvidenceRefused(fixture, set with
        {
            MeasurementIds = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [AssessmentKinds.Correctness] = "other-correctness",
            },
        });
    }

    [Fact]
    public async Task SelectionReaderRejectsAProjectRootLabeledAsTrialEvidence()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.ParseTime, "analysed");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/project-root", []);
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project,
            Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!).Value!;

        await AssertTrialEvidenceRefused(fixture, set with { RootAssessmentId = "project-root" });
    }

    [Fact]
    public void ProposalWarningsReadSucceedsWhenNoTrialCheckExists()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/no-check", ["trial-root"]);

        var result = StoredGrammarCheckQuery.Query(new GrammarCheckRequest(
            fixture.Project.FullFwDataPath, proposal.Id.Value));

        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Null(result.Value!.Check);
    }

    [Fact]
    public void TrialInspectUsesItsNamedRootAndWorksWithoutObjectTiming()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        var jobId = "trial/inspect-" + Guid.NewGuid().ToString("N");
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", jobId, ["trial-root"]);
        var scratch = TrialScratchPath.ForJob(jobId);
        Directory.CreateDirectory(scratch);
        File.WriteAllText(Path.Combine(scratch, "trial.fwdata"), "unreadable navigation is allowed");

        try
        {
            var subject = new InspectorSubject(InspectorSubjectKind.Warning) { WarningCode = "missing" };
            var result = InspectQuery.Query(new InspectRequest(fixture.Project.FullFwDataPath,
                subject, proposal.Id.Value));

            Assert.True(result.Succeeded, result.Refusal?.Message);
            Assert.Equal("trial-root", result.Value!.AssessmentId);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Fact]
    public void ProposalTimingUsesTrialRootAndRejectsProjectAssessmentsAndOverrides()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordProjectAssessment("project-root", AssessmentKinds.ParseTime, "analysed");
        fixture.RecordProjectAssessment("project-object-timing", AssessmentKinds.ObjectTiming, "analysed");
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial/timing", ["trial-root"]);

        var timing = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath,
            ProposalId: proposal.Id.Value));
        var wrongRoot = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath,
            AssessmentId: "project-root", ProposalId: proposal.Id.Value));
        var wrongOverride = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath,
            ProposalId: proposal.Id.Value, OverrideAssessmentIds: ["project-root"]));
        var statsWrong = StatsCommand.Stats(new StatsRequest(fixture.Project.FullFwDataPath,
            "project-object-timing", StatsOutputKind.JsonRows, [], proposal.Id.Value), parserPath: null);
        var statsMissing = StatsCommand.Stats(new StatsRequest(fixture.Project.FullFwDataPath,
            null, StatsOutputKind.JsonRows, [], proposal.Id.Value), parserPath: null);

        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        Assert.Equal("trial-root", timing.Value!.AssessmentId);
        Assert.Equal("timing.wrong-assessment", wrongRoot.Refusal?.Code);
        Assert.Equal("timing.invalid-override", wrongOverride.Refusal?.Code);
        Assert.Equal("stats.wrong-assessment", statsWrong.Refusal?.Code);
        Assert.Equal("stats.no-assessment", statsMissing.Refusal?.Code);
    }

    [Fact]
    public void PartialTimingUsesExactWholeRunTotalsAndDoesNotGuessFilteredTotals()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        var words = new[]
        {
            new AssessedWord("cat", "analysed", []) { ElapsedMs = 10 },
            new AssessedWord("dog", "analysed", []) { ElapsedMs = 20 },
        };
        var detail = new AssessmentObjectTiming("morph_rule", "rule", "authored", "analysis", "Rule", "dog", 2, null, 2_000_000);
        var evidence = new AssessmentTimingEvidence(
            [new PanGlossObjectTimingAggregate("morph_rule", "rule", "authored", "analysis", "Rule", 2, 5, 3, 5_000_000, 3_000_000)
                { WordsTouchedAcrossDirections = 2, WordsTouchedForKind = 2 }], 1, false, 2)
        { AttributedNs = 5_000_000, UnattributedNs = 25_000_000, OverrunNs = 0 };
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(
            "partial-timing", null, null, "pangloss", AssessmentKinds.ParseTime, "{}", "scope",
            new AssessmentSubject.Words(Selection.Create("Default", ["cat", "dog"]), "whitespace", "1"),
            JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "outcome", "semantic", "grammar", "model", "pipeline", 0,
            new AssessmentRecordMaterial.Words(words, null, null, [detail]) { TimingEvidence = evidence }));

        var all = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, AssessmentId: "partial-timing"));
        var filtered = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath,
            AssessmentId: "partial-timing", ExplicitWords: ["cat"]));

        Assert.True(all.Succeeded, all.Refusal?.Message);
        Assert.True(all.Value!.ObjectTimingAggregatesAvailable);
        Assert.False(all.Value.ObjectTimingDetail!.IsComplete);
        Assert.Equal(5, Assert.Single(all.Value.Aggregates).SelfMs);
        Assert.True(filtered.Succeeded, filtered.Refusal?.Message);
        Assert.False(filtered.Value!.ObjectTimingAggregatesAvailable);
        Assert.Empty(filtered.Value.Aggregates);
        Assert.Equal(10, filtered.Value.Attribution.WordTimeMs);
    }

    [Fact]
    public void ARunThatSkippedPerObjectTimingReportsTheStoredSkippedRows()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        var words = new[] { new AssessedWord("cat", "analysed", []) { ElapsedMs = 10 } };
        var evidence = new AssessmentTimingEvidence([], 0, false, 0)
        { StatisticsUnavailable = true, SkippedEstimatedRows = 1_234_567, SkippedRowBudget = 250_000 };
        new AssessmentRepository(fixture.Database).Record(new NewAssessmentRecord(
            "skipped-timing", null, null, "pangloss", AssessmentKinds.ParseTime, "{}", "scope",
            new AssessmentSubject.Words(Selection.Create("Default", ["cat"]), "whitespace", "1"),
            JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "outcome", "semantic", "grammar", "model", "pipeline", 0,
            new AssessmentRecordMaterial.Words(words, null, null, []) { TimingEvidence = evidence }));

        var timing = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, AssessmentId: "skipped-timing"));

        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        Assert.False(timing.Value!.ObjectTimingAggregatesAvailable);
        Assert.Equal(1_234_567, timing.Value.ObjectTimingDetail!.SkippedEstimatedRows);
        Assert.Equal(250_000, timing.Value.ObjectTimingDetail.SkippedRowBudget);
    }

    [Fact]
    public void APartialRunKeepsWorkSharesByObjectAndARunStoredBeforeSaysTheyWereNotKept()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        fixture.SetDefaultSelection([], ["cat", "dog"]);
        var words = new[]
        {
            new AssessedWord("cat", "analysed", []) { ElapsedMs = 10, ParserWork = 70 },
            new AssessedWord("dog", "analysed", []) { ElapsedMs = 20, ParserWork = 30 },
        };
        var detail = new AssessmentObjectTiming("morph_rule", "rule", "authored", "analysis", "Rule", "dog", 2, null, 2_000_000)
            { ParserWork = 30 };
        PanGlossObjectTimingAggregate Total(string kind, string key, string direction, long? work) =>
            new(kind, key, kind == "unattributed" ? "synthetic" : "authored", direction, "Rule", 2, 5, 3, 5_000_000, 3_000_000)
                { WordsTouchedAcrossDirections = 2, WordsTouchedForKind = 2, ParserWork = work };
        void Record(string id, long? rule, long? other) => new AssessmentRepository(fixture.Database).Record(
            new NewAssessmentRecord(id, null, null, "pangloss", AssessmentKinds.ParseTime, "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("Default", ["cat", "dog"]), "whitespace", "1"),
                JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "outcome", "semantic", "grammar", "model",
                "pipeline", 0,
                new AssessmentRecordMaterial.Words(words, null, null, [detail])
                {
                    TimingEvidence = new AssessmentTimingEvidence(
                        [Total("morph_rule", "rule", "analysis", rule), Total("unattributed", "unattributed", "unattributed", other)],
                        1, false, 2) { AttributedNs = 5_000_000, UnattributedNs = 25_000_000, OverrunNs = 0 },
                }));
        Record("kept-work", 80, 20);

        var overview = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath));
        Record("old-work", null, null);

        var kept = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, AssessmentId: "kept-work"));
        var old = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, AssessmentId: "old-work"));
        var filtered = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath,
            AssessmentId: "kept-work", ExplicitWords: ["cat"]));

        Assert.False(kept.Value!.ObjectTimingDetail!.IsComplete);
        Assert.Equal(100, kept.Value.ParserWorkAggregates.Sum(row => row.ParserWork));
        Assert.Equal(80, Assert.Single(kept.Value.ParserWorkAggregates, row => !row.IsUnattributed).ParserWork);
        Assert.Equal(100, kept.Value.Work.TotalParserWork);
        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.Equal(100, overview.Value!.Timing.ParserWorkAggregates.Sum(row => row.ParserWork));
        Assert.Contains(overview.Value.Timing.ParserWorkAggregates, row => row.Kind == "morph_rule" && row.ParserWork == 80);
        Assert.Empty(old.Value!.ParserWorkAggregates);
        Assert.Equal(100, old.Value.Work.TotalParserWork);
        Assert.Empty(filtered.Value!.ParserWorkAggregates);
    }

    [Theory]
    [InlineData("available", null)]
    [InlineData("retried", "retried-words")]
    [InlineData("noword", "word-without-work")]
    [InlineData("nowork", "object-without-work-or-identity")]
    [InlineData("noidentity", "object-without-work-or-identity")]
    [InlineData("nounattributed", "no-unattributed-row")]
    [InlineData("sums", "sums-do-not-match")]
    [InlineData("subset", "not-whole-run")]
    [InlineData("nostats", "statistics-unavailable")]
    public void ATruncatedRunSaysWhetherWorkByObjectIsAvailableAndWhyNot(string variant, string? reason)
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        fixture.SetDefaultSelection([], ["cat", "dog"]);
        var words = new[]
        {
            new AssessedWord("cat", "analysed", []) { ElapsedMs = 10, ParserWork = 70 },
            new AssessedWord("dog", "analysed", []) { ElapsedMs = variant == "noword" ? 20 : 20, ParserWork = variant == "noword" ? null : 30 },
        };
        var detail = new AssessmentObjectTiming("morph_rule", "rule", "authored", "analysis", "Rule", "dog", 2, null, 2_000_000)
            { ParserWork = 30 };
        PanGlossObjectTimingAggregate Total(string kind, string key, string quality, long? work) =>
            new(kind, key, quality, kind == "unattributed" ? "unattributed" : "analysis", "Rule", 2, 5, 3, 5_000_000, 3_000_000)
                { WordsTouchedAcrossDirections = 2, WordsTouchedForKind = 2, ParserWork = work };
        var rows = new List<PanGlossObjectTimingAggregate>
        {
            Total("morph_rule", variant == "noidentity" ? "" : "rule", variant == "noidentity" ? "bogus" : "authored",
                variant == "nowork" ? null : 80),
        };
        if (variant != "nounattributed") rows.Add(Total("unattributed", "unattributed", "synthetic", variant == "sums" ? 5 : 20));
        new AssessmentRepository(fixture.Database).Record(
            new NewAssessmentRecord("work-" + variant, null, null, "pangloss", AssessmentKinds.ParseTime, "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("Default", ["cat", "dog"]), "whitespace", "1"),
                JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "outcome", "semantic", "grammar", "model",
                "pipeline", 0,
                new AssessmentRecordMaterial.Words(words, null, null, [detail])
                {
                    TimingEvidence = new AssessmentTimingEvidence(rows, 1, false, 2)
                    {
                        AttributedNs = 5_000_000, UnattributedNs = 25_000_000, OverrunNs = 0,
                        HasRetriedWords = variant == "retried", StatisticsUnavailable = variant == "nostats",
                    },
                }));

        var timing = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, AssessmentId: "work-" + variant,
            ExplicitWords: variant == "subset" ? ["cat"] : null));

        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        Assert.Equal(reason, timing.Value!.ParserWorkByObjectAbsentReason);
        var json = TimingPresentation.Timing(timing.Value);
        Assert.Equal(reason is null, json["parserWorkByObjectAvailable"]!.GetValue<bool>());
        Assert.Equal(reason, json["parserWorkByObjectAbsentReason"]?.GetValue<string>());
        Assert.Null(json["parserWorkAggregates"]);
        if (reason is null) Assert.Equal(100, timing.Value.ParserWorkAggregates.Sum(row => row.ParserWork));
    }

    [Fact]
    public void ATruncatedRunKeepsWorkByObjectWhenASkippedWordCarriesWork()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        fixture.SetDefaultSelection([], ["cat", "dog"]);
        var words = new[]
        {
            new AssessedWord("cat", "analysed", []) { ElapsedMs = 10, ParserWork = 70 },
            new AssessedWord("dog", "analysed", []) { ElapsedMs = 20, ParserWork = 30 },
            new AssessedWord("1904", "skipped", []) { ParserWork = 4 },
        };
        var detail = new AssessmentObjectTiming("morph_rule", "rule", "authored", "analysis", "Rule", "dog", 2, null, 2_000_000)
            { ParserWork = 30 };
        PanGlossObjectTimingAggregate Total(string kind, string key, string quality, long work) =>
            new(kind, key, quality, kind == "unattributed" ? "unattributed" : "analysis", "Rule", 2, 5, 3, 5_000_000, 3_000_000)
                { WordsTouchedAcrossDirections = 2, WordsTouchedForKind = 2, ParserWork = work };
        new AssessmentRepository(fixture.Database).Record(
            new NewAssessmentRecord("skipped-work", null, null, "pangloss", AssessmentKinds.ParseTime, "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("Default", ["cat", "dog"]), "whitespace", "1"),
                JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "outcome", "semantic", "grammar", "model",
                "pipeline", 0,
                new AssessmentRecordMaterial.Words(words, null, null, [detail])
                {
                    TimingEvidence = new AssessmentTimingEvidence(
                        [Total("morph_rule", "rule", "authored", 80), Total("unattributed", "unattributed", "synthetic", 24)],
                        1, false, 2) { AttributedNs = 5_000_000, UnattributedNs = 25_000_000, OverrunNs = 0 },
                }));

        var timing = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, AssessmentId: "skipped-work",
            ExplicitWords: ["cat", "dog", "1904"]));

        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        Assert.Null(timing.Value!.ParserWorkByObjectAbsentReason);
        Assert.Equal(104, timing.Value.ParserWorkAggregates.Sum(row => row.ParserWork));
    }

    [Fact]
    public void OverviewAndTimingAgreeOnWorkSharesOfAGrammarLocalObject()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root, includeSecondWord: true);
        fixture.SetDefaultSelection([], ["cat", "dog"]);
        var words = new[]
        {
            new AssessedWord("cat", "analysed", []) { ElapsedMs = 10, ParserWork = 70 },
            new AssessedWord("dog", "analysed", []) { ElapsedMs = 20, ParserWork = 30 },
        };
        var detail = new AssessmentObjectTiming("template", "0", "grammar-local", "analysis", "Template", "dog", 2, null, 2_000_000)
            { ParserWork = 30 };
        PanGlossObjectTimingAggregate Total(string kind, string key, string direction, string quality, long work) =>
            new(kind, key, quality, direction, "Template", 2, 5, 3, 5_000_000, 3_000_000)
                { WordsTouchedAcrossDirections = 2, WordsTouchedForKind = 2, ParserWork = work };
        var digest = new string('a', 64);
        var invocation = new BatchInvocationEvidence("local-run", "grammar.xml", digest, digest, "words.txt", digest,
            "results.tsv", digest, "stderr.txt", digest, 1000, new ParserWorkLimit(100), 1, false);
        new AssessmentRepository(fixture.Database).Record(
            new NewAssessmentRecord("local-work", null, null, "pangloss", AssessmentKinds.ParseTime, "{}", "scope",
                new AssessmentSubject.Words(Selection.Create("Default", ["cat", "dog"]), "whitespace", "1"),
                JsonSerializer.Serialize(fixture.Token, MotifJson.CreateOptions()), "outcome", "semantic", "grammar", "model",
                "pipeline", 0,
                new AssessmentRecordMaterial.Words(words, null, null, [detail], invocation)
                {
                    TimingEvidence = new AssessmentTimingEvidence(
                        [Total("template", "0", "analysis", "grammar-local", 80),
                            Total("unattributed", "unattributed", "unattributed", "synthetic", 20)],
                        1, false, 2) { AttributedNs = 5_000_000, UnattributedNs = 25_000_000, OverrunNs = 0 },
                }));

        var overview = OverviewCommand.Overview(new OverviewRequest(fixture.Project.FullFwDataPath));
        var timing = TimingCommand.Timing(new TimingRequest(fixture.Project.FullFwDataPath, AssessmentId: "local-work"));

        Assert.True(overview.Succeeded, overview.Refusal?.Message);
        Assert.True(timing.Succeeded, timing.Refusal?.Message);
        var fromOverview = overview.Value!.Timing.ParserWorkAggregates;
        Assert.Equal(100, fromOverview.Sum(row => row.ParserWork));
        var local = Assert.Single(fromOverview, row => !row.IsUnattributed);
        Assert.Equal(80, local.ParserWork);
        Assert.Equal("invocation:local-run", local.Scope);
        Assert.Equal(timing.Value!.ParserWorkAggregates, fromOverview);
    }

    private static async Task AssertTrialEvidenceRefused(TrialsTests.ProjectFixture fixture, EvidenceSet set)
    {
        var result = await SelectionReader.OpenAsync(new OpenSelectionReaderRequest(
            fixture.Project.FullFwDataPath, [], []) { ShownAssessment = set });

        Assert.False(result.Succeeded);
        Assert.Equal("texts.evidence-changed", result.Refusal?.Code);
    }

    [Fact]
    public async Task ATrialRootIsNeverTheCurrentEvidence()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.RecordAssessment(proposal, "trial-root", AssessmentKinds.ParseTime);
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", ["trial-root"]);
        var trial = Trials.LatestFor(fixture.Database, fixture.Project, proposal.Id.Value)!;
        var set = EvidenceSets.ForTrial(fixture.Database, fixture.Project, trial);
        Assert.True(set.Succeeded, set.Refusal?.Message);
        var opened = await SelectionReader.OpenAsync(new OpenSelectionReaderRequest(
            fixture.Project.FullFwDataPath, [], []) { ShownAssessment = set.Value });
        Assert.True(opened.Succeeded, opened.Refusal?.Message);
        await using var reader = opened.Value!;

        using var connection = fixture.Database.OpenConnection();
        using var transaction = connection.BeginTransaction(deferred: true);
        var isCurrent = ExpectedContextRepository.IsCurrentContext(fixture.Database, connection, transaction,
            ProjectWorkspaceKey.Compute(fixture.Project), reader.Context.ExpectedWriteContext());

        Assert.False(isCurrent);
    }

    [Fact]
    public void TraceForATrialWithoutScratchOnAProjectWithoutABaselineRefusesForWantOfABaseline()
    {
        using var fixture = new TrialsTests.ProjectFixture(_root);
        var proposal = fixture.SaveProposal();
        fixture.CreateJob(proposal.Json, "2026-09-24T11:00:00Z", "trial", []);

        var result = WordTraceQuery.Query(
            new WordTraceRequest(fixture.Project.FullFwDataPath, "cat", proposal.Id.Value), parserPath: null);

        Assert.False(result.Succeeded);
        Assert.Equal("wordtrace.no-baseline", result.Refusal?.Code);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
