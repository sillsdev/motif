using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Assess;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Cli;

/// <summary>Pins which refusal each Apply door gives first when a Proposal trips more than one admission rule.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class ApplyAdmissionOrderTests : ApplyAdmissionScenarios
{
    public ApplyAdmissionOrderTests(PristineProjectFixture pristine) : base(pristine)
    {
    }

    [Fact]
    public void PendingChangesAreRefusedBeforeAPersonsApprovalAtTheApplyCore()
    {
        var proposalId = ProposalWithApprovalBesidePendingChanges("order-core");

        using var database = ProjectMotifDatabase.Open(_fwDataPath);
        var project = new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath));
        var result = ProposalCommands.BuildApplyProjection(database, project, proposalId, TestActors.Mcp, lease: null, attribution: new ApplyAttribution("Apply"));

        Assert.Equal(RefusalCodes.ApplyPendingChanges, result.Refusal?.Code);
    }

    [Fact]
    public void PendingChangesAreRefusedBeforeAPersonsApprovalAtApplyAllPending()
    {
        var proposalId = ProposalWithApprovalBesidePendingChanges("order-workflow");

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Mcp, new ApplyAttribution("Apply"), NoTrial: true));

        Assert.Equal(RefusalCodes.ApplyPendingChanges, result.Refusal?.Code);
    }

    private static string CodeOf(string rule) => rule switch
    {
        "pending-changes" => RefusalCodes.ApplyPendingChanges,
        "person-approvals" => RefusalCodes.ApplyPersonApprovalsNeedPerson,
        "uncited" => RefusalCodes.ApplyAgentChangesUncited,
        "text-delete-person" => RefusalCodes.ApplyTextDeleteNeedsPerson,
        "text-selected" => RefusalCodes.TextDeleteInSelection,
        "missing-guide" => RefusalCodes.ApplyGuideSectionMissing,
        _ => throw new ArgumentOutOfRangeException(nameof(rule)),
    };

    [Theory]
    [InlineData("pending-changes")]
    [InlineData("person-approvals")]
    [InlineData("uncited")]
    [InlineData("text-delete-person")]
    [InlineData("text-selected")]
    [InlineData("missing-guide")]
    public void EachRuleRefusesAtBothDoorsWithTheSameCodeAndMessage(string rule)
    {
        var proposalId = ProposalFor(rule, "both-doors-" + rule);

        Refusal? core;
        using (var database = ProjectMotifDatabase.Open(_fwDataPath))
            core = ProposalCommands.BuildApplyProjection(database,
                new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)), proposalId, TestActors.Mcp, lease: null, attribution: new ApplyAttribution("Apply")).Refusal;
        // With a Trial required, a door that skipped its rules would refuse for the missing Trial first.
        var workflow = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Mcp, new ApplyAttribution("Apply"))).Refusal;

        Assert.Equal(CodeOf(rule), core?.Code);
        Assert.Equal(core?.Code, workflow?.Code);
        Assert.Equal(core?.Message, workflow?.Message);
    }

    [Fact]
    public void AnAgentDoesNotApplyTheDeletionOfATextThatHoldsNothingOfAPersons()
    {
        Guid bare;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        {
            using var cache = new FwDataProjectLoader().LoadCacheForWrite(_fwDataPath, cacheLease);
            bare = SeededProject.SeedExtraText(cache, "Bare Text", "mobilesandy");
            new FwDataProjectLoader().Save(cache);
        }
        var proposalId = ProposalDeletingText(bare);

        var result = PendingChangesWorkflow.Apply(new ApplyProposalRequest(_fwDataPath, proposalId, null, TestActors.Mcp, new ApplyAttribution("Apply")));

        Assert.Equal(RefusalCodes.ApplyTextDeleteNeedsPerson, result.Refusal?.Code);
    }

    [Fact]
    public void AnAgentPassesAdmissionForACleanMotifOwnedCorpusTextAndIsRefusedWhenJudgedOrInternal()
    {
        Guid cleanId = Guid.Empty, notedId = Guid.Empty, approvedId = Guid.Empty, internalId = Guid.Empty;
        using (var cacheLease = ProjectApplyLease.TryAcquire(_fwDataPath)!)
        {
            using var cache = new FwDataProjectLoader().LoadCacheForWrite(_fwDataPath, cacheLease);
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var lists = cache.ServiceLocator.GetInstance<SIL.LCModel.ICmPossibilityListFactory>();
                var possibilities = cache.ServiceLocator.GetInstance<SIL.LCModel.ICmPossibilityFactory>();
                cache.LangProject.GenreListOA ??= lists.Create();
                var corpusGenre = possibilities.Create(SIL.Motif.Runner.Operations.MotifCorpusGenre.Id, cache.LangProject.GenreListOA);
                var internalGenre = possibilities.Create(SIL.Motif.Runner.Operations.MotifGenre.Id, cache.LangProject.GenreListOA);

                SIL.LCModel.IText Add(string title, string form, SIL.LCModel.ICmPossibility genre, bool approve = false, bool note = false)
                {
                    var text = cache.ServiceLocator.GetInstance<SIL.LCModel.ITextFactory>().Create();
                    text.Name.set_String(cache.DefaultAnalWs, title);
                    text.GenresRC.Add(genre);
                    var contents = cache.ServiceLocator.GetInstance<SIL.LCModel.IStTextFactory>().Create();
                    text.ContentsOA = contents;
                    var para = cache.ServiceLocator.GetInstance<SIL.LCModel.IStTxtParaFactory>().Create();
                    contents.ParagraphsOS.Add(para);
                    para.Contents = SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, cache.DefaultVernWs);
                    var seg = para.SegmentsOS.Count > 0 ? para.SegmentsOS[0]
                        : cache.ServiceLocator.GetInstance<SIL.LCModel.ISegmentFactory>().Create(para, 0, cache, Guid.NewGuid());
                    var wf = cache.ServiceLocator.GetInstance<SIL.LCModel.IWfiWordformFactory>()
                        .Create(SIL.LCModel.Core.Text.TsStringUtils.MakeString(form, cache.DefaultVernWs));
                    if (approve)
                    {
                        var analysis = cache.ServiceLocator.GetInstance<SIL.LCModel.IWfiAnalysisFactory>().Create();
                        wf.AnalysesOC.Add(analysis);
                        cache.LangProject.DefaultUserAgent.SetEvaluation(analysis, SIL.LCModel.Opinions.approves);
                    }
                    seg.AnalysesRS.Add(wf);
                    if (note) seg.NotesOS.Add(cache.ServiceLocator.GetInstance<SIL.LCModel.INoteFactory>().Create());
                    return text;
                }

                cleanId = Add("Clean Motif Corpus", "zzagentclean", corpusGenre).Guid;
                notedId = Add("Noted Motif Corpus", "zzagentnoted", corpusGenre, note: true).Guid;
                approvedId = Add("Approved Motif Corpus", "zzagentapproved", corpusGenre, approve: true).Guid;
                internalId = Add("Internal Motif Text", "zzagentinternal", internalGenre).Guid;
            });
            new FwDataProjectLoader().Save(cache);
        }

        Refusal? Check(Guid textId)
        {
            var proposalId = ProposalDeletingText(textId);
            using var database = ProjectMotifDatabase.Open(_fwDataPath);
            var repo = new ProposalRepository(database);
            var envelope = ProposalJsonParser.Parse(repo.Get(CanonicalId.Parse(proposalId)).ProposalJson!);
            return ApplyAdmission.Check(new ApplyAdmissionContext(database,
                new ProjectLocator(_fwDataPath, Path.GetFileNameWithoutExtension(_fwDataPath)),
                CanonicalId.Parse(proposalId), () => envelope.Operations, TestActors.Mcp), ApplyAdmissionPhase.Content);
        }

        Assert.Null(Check(cleanId));
        Assert.Equal(RefusalCodes.ApplyTextDeleteNeedsPerson, Check(notedId)?.Code);
        Assert.Equal(RefusalCodes.ApplyTextDeleteNeedsPerson, Check(approvedId)?.Code);
        Assert.Equal(RefusalCodes.TextDeleteMotifWritten, Check(internalId)?.Code);
    }

    [Fact]
    public async Task APlainDryRunSaysOnlyAPersonMayApplyTheDeletionAndWhatGoes()
    {
        var proposalId = ProposalDeletingTheSeededText();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        var root = Directory.CreateTempSubdirectory("motif-plain-dry-run-").FullName;
        var runner = IsolatedRunner.Options(root);

        foreach (var format in new string[][] { [], ["--json"] })
        {
            var run = await CliInProcess.RunDrainingAsync(CliProcess.Start(runner,
                ["dry-run", "--project", _fwDataPath, proposalId, .. format]));

            Assert.True(run.ExitCode == 0, run.Error + Environment.NewLine + run.Output);
            Assert.Contains("dry-run.text-delete: only a person may Apply", run.Output, StringComparison.Ordinal);
            Assert.Contains("With it go 1 approved word choice.", run.Output, StringComparison.Ordinal);
        }
        IsolatedRunner.WaitUntilExited(root);
        Directory.Delete(root, recursive: true);
    }

    private void SaveDefault(string name, params Guid[] texts)
    {
        var saved = SelectionCommands.SetDefault(new SetDefaultSelectionRequest(_fwDataPath, name, texts, ["alpha"],
            new SelectionParsingLimits(ParserWorkLimit.Default, SelectionTimeLimitMode.Estimated, null)));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
    }

    private Refusal DryRunRefusalOfTheSeededTextsDeletion()
    {
        var proposalId = ProposalDeletingTheSeededText();
        Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath)).Succeeded);
        var dryRun = DryRunJobRunner.Run(_fwDataPath, ProductVersion, proposalId);
        Assert.False(dryRun.Succeeded);
        Assert.Equal(RefusalCodes.TextDeleteInSelection, dryRun.Refusal!.Code);
        return dryRun.Refusal;
    }

    [Fact]
    public void TheDryRunRefusesATextTheParsimonySelectionHoldsAndNamesItsCommand()
    {
        var saved = SelectionCommands.SetParsimony(new SetParsimonySelectionRequest(_fwDataPath, "tidy", [_text.TextId]));
        Assert.True(saved.Succeeded, saved.Refusal?.Message);

        Assert.Contains("selection set-parsimony", DryRunRefusalOfTheSeededTextsDeletion().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDryRunRefusesATextAnEarlierNamedSelectionStillHolds()
    {
        SaveDefault("earlier", _text.TextId);
        SaveDefault("current");

        Assert.Contains("'earlier'", DryRunRefusalOfTheSeededTextsDeletion().Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryRuleTheModuleRunsIsEitherInTheDoorTheoryOrNamedHereAsCoveredElsewhere()
    {
        string[] throughBothDoors = ["pending-changes", "person-approvals", "text-selected", "text-delete-person", "uncited", "missing-guide"];
        // Each needs a project, a Trial that this fixture does not build; its own test class applies it.
        string[] coveredByTheirOwnTests = ["retire-approved", "answers-held-by-trial", "autonomous-trial-green"];
        Assert.Equal(ApplyAdmission.RuleNames.Order(StringComparer.Ordinal),
            throughBothDoors.Concat(coveredByTheirOwnTests).Order(StringComparer.Ordinal));
    }
}
