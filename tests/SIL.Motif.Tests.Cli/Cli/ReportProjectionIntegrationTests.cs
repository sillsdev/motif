using SIL.Motif.Host.Assess;
using System;
using System.IO;
using SIL.Motif.Cli.Rendering;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Contract;
using System.Text.Json;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Store;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Tests.Projection;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>
/// Drives the typed command surfaces end to end to verify project data. A single explicit renderer assertion
/// keeps the text and JSON projection aligned.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class ReportProjectionIntegrationTests
{
    private static string Hash(char digit) => "sha256:" + new string(digit, 64);

    private const string ProductVersion = "1.0";

    private readonly SeededProject _seed;
    private readonly string _fwDataPath;

    public ReportProjectionIntegrationTests(PristineProjectFixture pristine)
    {
        _seed = pristine.Seed;
        using var scratch = pristine.NewScratch();
        _fwDataPath = scratch.ProjectId.Path;
    }

    /// <summary>The paired project database Assessments are read from.</summary>
    private string AssessmentDatabasePath() => ProjectDatabaseCatalog.DatabasePathFor(
        new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)));


    [Fact]
    public void OpenOutcomeReportsTheLexicalEntryCount()
    {
        var text = ProposalCommands.Open(new OpenRequest(_fwDataPath, "1.0"));
        var json = ProposalCommands.Open(new OpenRequest(_fwDataPath, "1.0"));

        Assert.True(text.Succeeded);
        Assert.True(json.Succeeded);
        Assert.Equal(2, json.Value!.LexicalEntryCount);
    }

    [Fact]
    public void StoredAssessmentReportStoresNothing()
    {
        var word = CorrectnessFixture.Word("reported", matched: true);
        var assessmentId = CanonicalId.Mint("assessment/").Value;
        var selection = Selection.Create("reported", [word.Word]);
        using (var seedDatabase = MotifDatabase.OpenOwned(AssessmentDatabasePath(),
            new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)),
            MotifSchema.CurrentSchema, new Version(1, 0)))
        {
            new AssessmentRepository(seedDatabase).Record(new NewAssessmentRecord(
            AssessmentId: assessmentId,
            ProposalId: null,
            ProposalIntentDigest: null,
            Assessor: "pangloss",
            Kind: "Correctness",
            ScopeJson: "{}",
            ScopeDigest: "sha256:scope",
            Subject: new AssessmentSubject.Words(selection, "whitespace-and-punctuation", "1"),
            BaselineToken: "{}",
            OutcomeDigest: null,
            SemanticDigest: null,
            GrammarSourceSha256: Hash('a'),
            ModelFingerprint: null,
            Pipeline: null,
            DiagnosticCount: null,
            Material: new AssessmentRecordMaterial.Words([word])
        ));
        }

        var result = ReportCommands.Produce(new ProduceReportRequest(
            _fwDataPath, ProductVersion, assessmentId, "correctness", null, null), TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Message);
        var report = result.Value!;
        Assert.Equal(assessmentId, report.AssessmentId);
        using var database = MotifDatabase.OpenOwned(AssessmentDatabasePath(),
            new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)),
            MotifSchema.CurrentSchema, new Version(1, 0));
        Assert.Null(new ReportRepository(database).GetLatest("correctness"));
    }

    private void SeedApprovedWordform(string form)
    {
        var loader = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader();
        using var cache = loader.LoadScratchCopy(_fwDataPath);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                .Create(TsStringUtils.MakeString(form, cache.DefaultVernWs));
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, Opinions.approves);
        });
        loader.Save(cache);
    }

    [Fact]
    public void FullLoopTypedOutcomesCarryProjectFacts()
    {
        var senseGuid = _seed.FirstSenseId;
        var wsTag = NewLangProjFixture.AnalysisTag;
        var originalGloss = SeededProject.FirstGloss;
        var canonicalId = SIL.Motif.Contract.Ids.CanonicalId.FromGuid(senseGuid);
        var newGloss = originalGloss + " (revised, report projection test)";
        const string draftName = "report-projection-demo";
        const string label = "report-projection-1";

        var created = ProposalCommands.New(new NewDraftRequest(_fwDataPath, ProductVersion, draftName, label), TestActors.Person);
        Assert.True(created.Succeeded);
        var added = ProposalCommands.AddSetGloss(new AddSetGlossRequest(
            _fwDataPath, ProductVersion, draftName, canonicalId.Value, wsTag, newGloss), TestActors.Person);
        Assert.True(added.Succeeded);
        DraftRationale.Author(
            _fwDataPath, draftName, label, "Explain why this lexical gloss should replace the current analysis.");
        var finalize = ProposalCommands.Finalize(new FinalizeRequest(_fwDataPath, ProductVersion, draftName));
        Assert.True(finalize.Succeeded);
        var proposalId = finalize.Value!.ProposalId;

        // list
        var listText = ProposalCommands.List(new ListProposalsRequest(_fwDataPath, ProductVersion));
        var listJson = ProposalCommands.List(new ListProposalsRequest(_fwDataPath, ProductVersion));
        Assert.True(listText.Succeeded);
        Assert.True(listJson.Succeeded);
        Assert.Equal(proposalId, Assert.Single(listJson.Value!.Proposals).ProposalId);

        // show
        var showText = ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person);
        var showJson = ProposalCommands.Show(new ShowProposalRequest(_fwDataPath, ProductVersion, proposalId), TestActors.Person);
        Assert.True(showText.Succeeded);
        Assert.True(showJson.Succeeded);
        Assert.Contains(showJson.Value!.Operations, operation => operation.Target == canonicalId.Value);
        FigureAudit.AssertEveryTextFigureAppearsInJson(
            ProposalCommandRenderer.Render(showText, asJson: false).Output,
            ProposalCommandRenderer.Render(showJson, asJson: true).Output);

        // Dry Run is a job; the helper drains it and returns the typed result.
        var dryRunText = DryRunJobRunner.Run(_fwDataPath, ProductVersion, proposalId);
        var dryRunJson = DryRunJobRunner.Run(_fwDataPath, ProductVersion, proposalId);
        Assert.True(dryRunText.Succeeded);
        Assert.True(dryRunJson.Succeeded);
        var dryRunChange = Assert.Single(Assert.Single(dryRunJson.Value!.Effects).Changes);
        Assert.Equal(originalGloss, dryRunChange.Before);
        Assert.Equal(newGloss, dryRunChange.After);

        // Apply mutates once, so its effect and Receipt are checked against project state.
        var applyJson = ProposalCommands.Apply(
            new ApplyRequest(_fwDataPath, ProductVersion, proposalId, TestActors.Person, Force: true));
        Assert.True(applyJson.Succeeded);
        var appliedChange = Assert.Single(Assert.Single(applyJson.Value!.Effects).Changes);
        Assert.Equal(originalGloss, appliedChange.Before);
        Assert.Equal(newGloss, appliedChange.After);
        Assert.Empty(applyJson.Value.AppliedLogEntry.User);
        Assert.Equal(proposalId, applyJson.Value.ProposalId);

        // log
        var logText = ProposalCommands.Log(new LogRequest(_fwDataPath), TestActors.Person);
        var logJson = ProposalCommands.Log(new LogRequest(_fwDataPath), TestActors.Person);
        Assert.True(logText.Succeeded);
        Assert.True(logJson.Succeeded);
        Assert.Empty(Assert.Single(logJson.Value!.Entries).User);

    }

}
