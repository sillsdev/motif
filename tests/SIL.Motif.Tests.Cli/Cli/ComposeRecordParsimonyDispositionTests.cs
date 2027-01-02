using SIL.Motif.Host;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Core.WritingSystems;
using SIL.LCModel.Core.Text;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract;
using SIL.Motif.Contract.HumanJudgments;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Jobs;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Parsimony;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parsimony;
using SIL.Motif.Host.Store;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Model.Effects;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Projection.HumanJudgments;
using SIL.Motif.Runner.AppliedLog;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.Motif.Worker.Jobs;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker;
using Xunit;

namespace SIL.Motif.Tests.Cli;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ComposeRecordParsimonyDispositionTests : IDisposable, IClassFixture<ComposeRecordParsimonyDispositionTests.ProjectFixture>
{
    private const string ProductVersion = "0.1.0";
    private readonly ProjectFixture _fixture;
    private readonly string _projectPath;
    private readonly string _workerRoot;
    private readonly CanonicalId _recordTypeId;
    private readonly string[] _memberGuids;
    private readonly string _entryGuid;
    private readonly string _msaId;
    private readonly RecipeObjectIds _recipeObjects;
    private readonly string _negativeCaseId;

    public sealed class ProjectFixture : IDisposable
    {
        private readonly PristineProjectFixture _pristine = new();
        private readonly string _workRoot = MachineScope.UniqueScratch("motif-record-disposition-work-");
        private readonly string _baseSnapshotRoot = MachineScope.UniqueScratch("motif-record-disposition-base-");
        private readonly string _recipeSnapshotRoot = MachineScope.UniqueScratch("motif-record-disposition-recipe-");
        internal readonly string ProjectPath;
        internal readonly string WorkerRoot;
        internal readonly SIL.Motif.Contract.Baselines.BaselineToken BaseBaselineToken;
        internal readonly SIL.Motif.Contract.Baselines.BaselineToken RecipeBaselineToken;
        internal readonly CanonicalId RecordTypeId;
        internal readonly string[] MemberGuids;
        internal readonly string EntryGuid;
        internal readonly string MsaId;
        internal readonly RecipeObjectIds RecipeObjects;
        internal readonly string NegativeCaseId;

        public ProjectFixture()
        {
            var pristine = _pristine;
            var sourceProjectPath = pristine.CopyProjectFile();
            WorkerRoot = Path.Combine(_workRoot, "worker");
            var projectDir = Path.Combine(_workRoot, "project");
            CopyDirectory(Path.GetDirectoryName(sourceProjectPath)!, projectDir);
            ProjectPath = Path.Combine(projectDir, Path.GetFileName(sourceProjectPath));
            using (var cacheLease = ProjectApplyLease.TryAcquire(ProjectPath)!)
            using (var cache = new FwDataProjectLoader().LoadCacheForWrite(ProjectPath, cacheLease))
            {
                ICmPossibility recordType = null!;
                IMoStemAllomorph duplicate = null!;
                IMoInflAffMsa recipeMsa = null!;
                IMoInflAffMsa secondRecipeMsa = null!;
                IMoInflAffMsa thirdRecipeMsa = null!;
                IMoInflAffMsa fourthRecipeMsa = null!;
                IMoInflAffixSlot recipeSlot = null!;
                IMoInflAffixSlot secondRecipeSlot = null!;
                IMoInflAffixTemplate recipeTemplate = null!;
                IPhNCSegments recipeNaturalClass = null!;
                IMoMorphAdhocProhib[] recipeProhibitions = [];
                string[] alternationMembers = [];
                IWfiWordform caseWordform = null!;
                string[] memberGuids = [];
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    var notebook = cache.LangProject.ResearchNotebookOA;
                    var recordTypes = notebook.RecTypesOA ?? cache.ServiceLocator
                        .GetInstance<ICmPossibilityListFactory>().Create();
                    notebook.RecTypesOA = recordTypes;
                    recordType = cache.ServiceLocator.GetInstance<ICmPossibilityFactory>().Create();
                    recordTypes.PossibilitiesOS.Add(recordType);
                    recordType.Name.set_String(cache.DefaultAnalWs,
                        TsStringUtils.MakeString("Motif human judgment", cache.DefaultAnalWs));

                    var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                        .GetObject(pristine.Seed.FirstEntryId);
                    var original = Assert.IsAssignableFrom<IMoStemAllomorph>(entry.LexemeFormOA);
                    duplicate = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
                    entry.AlternateFormsOS.Add(duplicate);
                    duplicate.Form.set_String(cache.DefaultVernWs, "another-form");
                    memberGuids = [original.Guid.ToString("D"), duplicate.Guid.ToString("D")];

                    var firstEntry = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                        .GetObject(pristine.Seed.FirstEntryId);
                    var secondEntry = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                        .GetObject(pristine.Seed.SecondEntryId);
                    var category = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>()
                        .GetObject(pristine.Seed.PartOfSpeechId);
                    recipeMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create(
                        firstEntry, SandboxGenericMSA.Create(MsaType.kInfl, category));
                    secondRecipeMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create(
                        secondEntry, SandboxGenericMSA.Create(MsaType.kInfl, category));
                    thirdRecipeMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create(
                        firstEntry, SandboxGenericMSA.Create(MsaType.kInfl, category));
                    fourthRecipeMsa = cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create(
                        secondEntry, SandboxGenericMSA.Create(MsaType.kInfl, category));
                    recipeSlot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
                    category.AffixSlotsOC.Add(recipeSlot);
                    recipeSlot.Name.set_String(cache.DefaultAnalWs, "Recipe position");
                    secondRecipeSlot = cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
                    category.AffixSlotsOC.Add(secondRecipeSlot);
                    secondRecipeSlot.Name.set_String(cache.DefaultAnalWs, "Following position");
                    recipeMsa.SlotsRC.Add(recipeSlot);
                    thirdRecipeMsa.SlotsRC.Add(recipeSlot);
                    secondRecipeMsa.SlotsRC.Add(secondRecipeSlot);
                    fourthRecipeMsa.SlotsRC.Add(secondRecipeSlot);
                    recipeTemplate = cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
                    category.AffixTemplatesOS.Add(recipeTemplate);
                    recipeTemplate.Name.set_String(cache.DefaultAnalWs, "Recipe order");
                    recipeTemplate.SuffixSlotsRS.Add(recipeSlot);
                    recipeTemplate.SuffixSlotsRS.Add(secondRecipeSlot);

                    recipeNaturalClass = cache.ServiceLocator.GetInstance<IPhNCSegmentsFactory>().Create();
                    cache.LangProject.PhonologicalDataOA.NaturalClassesOS.Add(recipeNaturalClass);
                    recipeNaturalClass.Name.set_String(cache.DefaultAnalWs, "Recipe segment class");

                    recipeProhibitions = [
                        CreateMorphemeProhibition(cache, recipeMsa, secondRecipeMsa),
                        CreateMorphemeProhibition(cache, thirdRecipeMsa, fourthRecipeMsa),
                    ];
                    alternationMembers = CreateAlternationFamily(cache, category);
                    caseWordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>().Create(
                        TsStringUtils.MakeString("pka", cache.DefaultVernWs));
                });
                RecordTypeId = CanonicalId.FromGuid(recordType.Guid);
                MemberGuids = memberGuids;
                EntryGuid = pristine.Seed.FirstEntryId.ToString("D");
                MsaId = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                    .GetObject(pristine.Seed.FirstEntryId).MorphoSyntaxAnalysesOC.First().Guid).Value;
                var caseId = Guid.NewGuid();
                NegativeCaseId = CanonicalId.FromGuid(caseId).Value;
                RecipeObjects = new RecipeObjectIds(
                    CanonicalId.FromGuid(recipeMsa.Guid).Value,
                    CanonicalId.FromGuid(recipeSlot.Guid).Value,
                    CanonicalId.FromGuid(recipeTemplate.Guid).Value,
                    CanonicalId.FromGuid(recipeNaturalClass.Guid).Value,
                    CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                        .GetObject(pristine.Seed.FirstEntryId).LexemeFormOA!.Guid).Value,
                    CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                        .GetObject(pristine.Seed.SecondEntryId).LexemeFormOA!.Guid).Value,
                    CanonicalId.FromGuid(caseWordform.Guid).Value,
                    recipeProhibitions.Select(item => CanonicalId.FromGuid(item.Guid).Value).ToArray(),
                    alternationMembers);
                new FwDataProjectLoader().Save(cache);
            }

            var initialization = ProjectInitializationCommand.Initialize(
                new ProjectInitializationRequest(ProjectPath, ProjectInitializationCommand.ConfirmationPhrase), WorkerRoot);
            Assert.True(initialization.Succeeded, initialization.Refusal?.Message);
            var baseBaseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(ProjectPath), WorkerRoot);
            Assert.True(baseBaseline.Succeeded, baseBaseline.Refusal?.Message);
            BaseBaselineToken = baseBaseline.Value!.Token;
            CopyDirectory(_workRoot, _baseSnapshotRoot);

            using (var cacheLease = ProjectApplyLease.TryAcquire(ProjectPath)!)
            using (var cache = new FwDataProjectLoader().LoadCacheForWrite(ProjectPath, cacheLease))
            {
                var recordId = Guid.NewGuid();
                var field = NotebookJudgmentFixture.InitializeReservedField(cache);
                var negative = new HumanJudgment(CanonicalId.FromGuid(cache.LangProject.Guid).Value,
                    CanonicalId.FromGuid(recordId).Value, CanonicalId.FromGuid(recordId).Value, [],
                    new ReviewedNegativeJudgment(NegativeCaseId,
                        cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs), "tkap", "standard dialect",
                        new SurfaceNegativeTarget()), "The reviewed slot swap is impossible.",
                    new JudgmentActor(JudgmentActorKind.Human));
                NotebookJudgmentFixture.AddRecord(cache, recordId, field,
                    HumanJudgmentCodec.Format(negative));
                new FwDataProjectLoader().Save(cache);
            }
            var recipeBaseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(ProjectPath), WorkerRoot);
            Assert.True(recipeBaseline.Succeeded, recipeBaseline.Refusal?.Message);
            RecipeBaselineToken = recipeBaseline.Value!.Token;
            CopyDirectory(_workRoot, _recipeSnapshotRoot);
        }

        internal void RestoreBase() => RestoreFrom(_baseSnapshotRoot);

        internal void RestoreRecipe() => RestoreFrom(_recipeSnapshotRoot);

        private void RestoreFrom(string snapshotRoot)
        {
            if (Directory.Exists(_workRoot)) Directory.Delete(_workRoot, recursive: true);
            CopyDirectory(snapshotRoot, _workRoot);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
                File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
        }

        public void Dispose()
        {
            foreach (var path in new[] { _workRoot, _baseSnapshotRoot, _recipeSnapshotRoot })
            {
                try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            _pristine.Dispose();
        }
    }

    public ComposeRecordParsimonyDispositionTests(ProjectFixture fixture)
    {
        _fixture = fixture;
        _workerRoot = fixture.WorkerRoot;
        _projectPath = fixture.ProjectPath;
        _recordTypeId = fixture.RecordTypeId;
        _memberGuids = fixture.MemberGuids;
        _entryGuid = fixture.EntryGuid;
        _msaId = fixture.MsaId;
        _recipeObjects = fixture.RecipeObjects;
        _negativeCaseId = fixture.NegativeCaseId;
    }

    [Theory]
    [InlineData("fix")]
    [InlineData("keep")]
    [InlineData("ask")]
    [InlineData("defer")]
    public async Task AFindingDispositionRunsDryAndSurvivesSaveAndReopen(string disposition)
    {
        _fixture.RestoreBase();
        var reportId = SaveReport(_fixture.BaseBaselineToken);

        var draft = "disposition-" + disposition;
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, draft,
            "Record a disposition for one frozen finding"), TestActors.Person).Succeeded);
        var arguments = new List<string>
        {
            "parsimony", "dispose", "--project", _projectPath, "--report", reportId,
            "--finding", "P-allo-duplicate-form:exact-finding", "--disposition", disposition,
            "--record-type", _recordTypeId.Value, "--draft", draft,
            "--reason", "This choice is intentional.",
        };
        if (disposition == "ask") arguments.AddRange(["--question", "Should these forms remain listed?"]);
        arguments.Add("--json");
        var start = CliProcess.CreateStartInfo(
            _workerRoot, null, developerCommands: false, [.. arguments]);
        var cli = disposition == "fix"
            ? await CliInProcess.RunAsync(start)
            : CliInProcess.Run(start, [.. arguments]);

        Assert.True(cli.ExitCode == 0, cli.Error + Environment.NewLine + cli.Output);
        var composed = ProjectionJson.Deserialize<ComposedOperationsResponse>(cli.Output);
        Assert.NotNull(composed);
        Assert.Equal(7 + 2 * HumanJudgmentCodec.ReasonParagraphs("This choice is intentional.").Count, composed.Operations.Count);
        Assert.All(composed.Operations, operation => Assert.False(string.IsNullOrWhiteSpace(operation.Kind)));
        Assert.True(DraftRationale.Write(_projectPath, ProductVersion, draft,
            "Record the exact Parsimony finding and retain its evidence with the applied Notebook decision.").Succeeded);

        var finalized = DraftRationale.Finalize(new FinalizeRequest(_projectPath, ProductVersion, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposal = ProjectStoreCommand.Run<Proposal>(_projectPath, ProductVersion, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!))).Value!;

        using var live = new FwDataProjectLoader().LoadPrivateCache(_projectPath);
        Assert.Empty(HumanJudgmentReader.Read(live).Judgments);

        var dryRun = ScratchDryRun.Of(live, proposal);
        Assert.Contains(dryRun.ExpectedEffects, effect =>
            effect.Field == SnapshotFields.RnGenericRecMotifHumanJudgment &&
            effect.Before.Count == 0 && effect.After.ContainsKey("text"));
        Assert.Empty(HumanJudgmentReader.Read(live).Judgments);

        var receipt = ProposalApplier.Apply(live, proposal, dryRun.Anchor, "reviewer", "", ApplyModes.Person);
        Assert.False(receipt.AlreadyApplied);
        var judgment = Assert.Single(HumanJudgmentReader.Read(live).Judgments).Judgment;
        Assert.Equal(JudgmentActorKind.Human, judgment.Actor!.Kind);
        Assert.StartsWith(Actor.CliPrefix, judgment.Actor.Id, StringComparison.Ordinal);
        Assert.Equal("This choice is intentional.", judgment.Reason);
        var stored = Assert.Single(HumanJudgmentReader.Read(live).Judgments);
        Assert.Empty(stored.Warnings);
        Assert.Matches("^MJ-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$", stored.VisibleId);
        Assert.EndsWith($"({stored.VisibleId})", stored.RecordTitle);
        Assert.Equal(HumanJudgmentCodec.VisibleId(judgment.JudgmentId), stored.VisibleId);
        var body = Assert.IsType<DispositionJudgment>(judgment.Body);
        Assert.Equal(ParseDisposition(disposition), body.Disposition);
        Assert.Equal("sha256:" + new string('a', 64), body.EvidenceDigest);
        Assert.Equal("allomorph-duplicate-form/v1", body.EvidenceContract);
        Assert.Equal(reportId, judgment.Source!.ReportId);
        Assert.Equal("Repeated allomorph forms", body.MeasureCaption);
        Assert.Contains("motifa", body.SubjectCaption, StringComparison.Ordinal);
        Assert.Contains("another-form", body.SubjectCaption, StringComparison.Ordinal);
        var subject = Assert.IsType<GroupJudgmentSubject>(body.Subject);
        Assert.Equal("P-allo-duplicate-form", subject.MeasureId);
        Assert.Equal(2, subject.Members.Count);
        Assert.All(subject.Members, member => Assert.Equal("MoStemAllomorph", member.Class));
        if (disposition == "ask") Assert.Equal("Should these forms remain listed?", body.Question);
        else Assert.Null(body.Question);

        new FwDataProjectLoader().Save(live);
        live.Dispose();
        using var reopened = new FwDataProjectLoader().LoadPrivateCache(_projectPath);
        var reopenedJudgment = Assert.Single(HumanJudgmentReader.Read(reopened).Judgments).Judgment;
        Assert.Equal(HumanJudgmentCodec.LogicalDigest(judgment), HumanJudgmentCodec.LogicalDigest(reopenedJudgment));
        Assert.Equal(ParseDisposition(disposition), Assert.IsType<DispositionJudgment>(reopenedJudgment.Body).Disposition);
    }

    [Theory]
    [InlineData("keep")]
    [InlineData("ask")]
    [InlineData("defer")]
    public void EveryFirstWaveRecipeDispositionUsesItsExactFindingWithoutEditingGrammar(string disposition)
    {
        _fixture.RestoreRecipe();
        var recipes = RecipeRouteDefinitions
            .Where(item => disposition != "keep" || !item.KeepAlreadyCovered).ToArray();
        var draft = "recipe-disposition-" + disposition;
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, draft,
            "Record a recipe disposition against its exact finding"), TestActors.Person).Succeeded);
        var reports = SaveRecipeReports(_fixture.RecipeBaselineToken, recipes);
        foreach (var recipe in recipes)
        {
            var report = reports[recipe.MeasureId];
            var reason = recipe.ReasonFor(disposition);
            var arguments = new List<string>
            {
                "parsimony", "dispose", "--project", _projectPath, "--report", report.ReportId,
                "--finding", report.Finding.FindingId, "--disposition", disposition,
                "--record-type", _recordTypeId.Value, "--draft", draft, "--reason", reason,
            };
            if (disposition == "ask") arguments.AddRange(["--question", recipe.Question]);
            arguments.Add("--json");
            var start = CliProcess.CreateStartInfo(_workerRoot, null, developerCommands: false, [.. arguments]);
            var cli = CliInProcess.Run(start, [.. arguments]);

            ForMeasure(recipe.MeasureId, () =>
            {
                Assert.True(cli.ExitCode == 0, cli.Error + Environment.NewLine + cli.Output);
                var composed = ProjectionJson.Deserialize<ComposedOperationsResponse>(cli.Output);
                Assert.NotNull(composed);
                Assert.Equal(7 + 2 * HumanJudgmentCodec.ReasonParagraphs(reason).Count, composed.Operations.Count);
            });
        }

        Assert.True(DraftRationale.Write(_projectPath, ProductVersion, draft,
            "Retain the exact recipe finding and its evidence in the Notebook judgment.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_projectPath, ProductVersion, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var proposal = ProjectStoreCommand.Run<Proposal>(_projectPath, ProductVersion, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!))).Value!;

        using (var live = new FwDataProjectLoader().LoadPrivateCache(_projectPath))
        {
            var existingJudgments = HumanJudgmentReader.Read(live).Judgments;
            Assert.Contains(existingJudgments, item => item.Judgment.Body is ReviewedNegativeJudgment negative &&
                negative.CaseId == _negativeCaseId);
            Assert.DoesNotContain(existingJudgments, item => item.Judgment.Body is DispositionJudgment);
            var dryRun = ScratchDryRun.Of(live, proposal);
            Assert.Equal(recipes.SelectMany(recipe =>
            {
                var reasonLines = HumanJudgmentCodec.ReasonParagraphs(recipe.ReasonFor(disposition)).Count;
                return new[]
                {
                    SnapshotFields.RnResearchNbkRecords,
                    SnapshotFields.RnGenericRecType,
                    SnapshotFields.RnGenericRecTitle,
                    SnapshotFields.RnGenericRecDescription,
                    SnapshotFields.StTextParagraphs,
                    SnapshotFields.StTxtParaContents,
                    SnapshotFields.RnGenericRecMotifHumanJudgment,
                }.Concat(Enumerable.Repeat(SnapshotFields.StTextParagraphs, reasonLines))
                    .Concat(Enumerable.Repeat(SnapshotFields.StTxtParaContents, reasonLines));
            }).Order(StringComparer.Ordinal),
                dryRun.ExpectedEffects.Select(item => item.Field).Order(StringComparer.Ordinal));
            var effects = dryRun.ExpectedEffects
                .Where(item => item.Field == SnapshotFields.RnGenericRecMotifHumanJudgment).ToArray();
            Assert.Equal(recipes.Length, effects.Length);
            Assert.All(effects, effect => Assert.Empty(effect.Before));
            Assert.All(effects, effect => Assert.Contains("text", effect.After.Keys));
            var receipt = ProposalApplier.Apply(live, proposal, dryRun.Anchor, "reviewer", "", ApplyModes.Person);
            Assert.False(receipt.AlreadyApplied);
            var saved = HumanJudgmentReader.Read(live).Judgments;
            foreach (var recipe in recipes)
                ForMeasure(recipe.MeasureId, () =>
                {
                    var judgment = DispositionFor(saved, recipe.MeasureId);
                    var body = Assert.IsType<DispositionJudgment>(judgment.Body);
                    var report = reports[recipe.MeasureId];
                    Assert.Equal(ParseDisposition(disposition), body.Disposition);
                    Assert.Equal("sha256:" + report.Finding.EvidenceDigest, body.EvidenceDigest);
                    Assert.Equal(MeasureCatalog.Find(recipe.MeasureId)!.QueryId, body.EvidenceContract);
                    Assert.Equal(disposition == "ask" ? recipe.Question : null, body.Question);
                    Assert.Equal(recipe.ReasonFor(disposition), judgment.Reason);
                    Assert.Equal(report.ReportId, judgment.Source!.ReportId);
                    AssertRecipeSubject(body.Subject, report.Finding);
                });
            new FwDataProjectLoader().Save(live);
        }

        var refreshed = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_projectPath), _workerRoot);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var refreshedReports = SaveRecipeReports(refreshed.Value!.Token, recipes);
        using var reopened = new FwDataProjectLoader().LoadPrivateCache(_projectPath);
        var reopenedJudgments = HumanJudgmentReader.Read(reopened);
        var lineage = JudgmentLineageResolver.Resolve(reopenedJudgments);
        foreach (var recipe in recipes)
            ForMeasure(recipe.MeasureId, () =>
            {
                var refreshedReport = refreshedReports[recipe.MeasureId];
                var persisted = DispositionFor(reopenedJudgments.Judgments, recipe.MeasureId);
                var projection = SIL.Motif.Host.Parsimony.ParsimonyDispositionQuery.Project(
                    refreshedReport.BundleId, refreshedReport.ReportId, refreshed.Value.Token.BundleDigest,
                    [refreshedReport.Finding], lineage);
                var row = Assert.Single(projection.Findings);
                Assert.Equal(disposition == "ask" ? "active" : "suppressed", row.State);
                Assert.Equal(persisted.Reason, row.Reason);
                if (disposition != "keep") return;

                var changed = refreshedReport.Finding with { EvidenceDigest = new string('e', 64) };
                var resurfaced = SIL.Motif.Host.Parsimony.ParsimonyDispositionQuery.Project(
                    refreshedReport.BundleId, refreshedReport.ReportId, refreshed.Value.Token.BundleDigest,
                    [changed], lineage);
                var resurfacedFinding = Assert.Single(resurfaced.Findings);
                Assert.Equal("resurfaced", resurfacedFinding.State);
                Assert.Equal(recipe.KeepReason, resurfacedFinding.Reason);
                Assert.Equal(1, resurfaced.ResurfacedCount);
            });
    }

    private static HumanJudgment DispositionFor(
        IEnumerable<StoredHumanJudgment> judgments, string measureId) =>
        Assert.Single(judgments, item =>
            item.Judgment.Body is DispositionJudgment body && body.MeasureId == measureId).Judgment;

    private static void ForMeasure(string measureId, Action assertions)
    {
        try { assertions(); }
        catch (Exception exception)
        {
            throw new Xunit.Sdk.XunitException($"{measureId}: {exception.Message}");
        }
    }

    [Fact]
    public void FindingValidationAndNotebookRecordTypesShareBaseState()
    {
        _fixture.RestoreBase();

        // NotebookRecordTypesListReadableNamesAndPortableIds
        var recordTypes = ParsimonyCommands.ListNotebookRecordTypes(
            new ListNotebookRecordTypesRequest(_projectPath, ProductVersion));
        Assert.True(recordTypes.Succeeded, recordTypes.Refusal?.Message);
        var recordType = Assert.Single(recordTypes.Value!.RecordTypes, item => item.Name == "Motif human judgment");
        Assert.Equal(_recordTypeId.Value, recordType.Id);
        Assert.Equal("Motif human judgment", recordType.Name);

        // AFindingAbsentFromTheStoredReportIsRefused
        var baseReportId = SaveReport(_fixture.BaseBaselineToken);
        var missing = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            _projectPath, ProductVersion, baseReportId, "P-allo-duplicate-form:other", "keep",
            _recordTypeId.Value, "missing-finding"), TestActors.Person);
        Assert.False(missing.Succeeded);
        Assert.Equal("parsimony.finding-not-in-report", missing.Refusal!.Code);

        // DisposeRefusesAFindingIdThatMatchesTwoFindings
        var duplicateReportId = SaveReport(_fixture.BaseBaselineToken, findingCopies: 2);
        var ambiguous = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            _projectPath, ProductVersion, duplicateReportId, "P-allo-duplicate-form:exact-finding", "keep",
            _recordTypeId.Value, "ambiguous-finding"), TestActors.Person);
        Assert.False(ambiguous.Succeeded);
        Assert.Equal("parsimony.finding-ambiguous", ambiguous.Refusal!.Code);
        Assert.Equal(FailureReason.Refused, ambiguous.Refusal.Reason);

        // AReportFromAnotherBaselineIsRefused
        var token = _fixture.BaseBaselineToken;
        var otherBaseline = new SIL.Motif.Contract.Baselines.BaselineToken(token.ProjectIdentity,
            "sha256:" + new string('e', 64), token.ProjectionVersion, token.CapturedUtc, token.BundleDigest,
            token.CapturedHostSessionId, token.CapturedEditGeneration);
        var otherReportId = SaveReport(otherBaseline);
        var wrongBaseline = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            _projectPath, ProductVersion, otherReportId, "P-allo-duplicate-form:exact-finding", "keep",
            _recordTypeId.Value, "wrong-baseline"), TestActors.Person);
        Assert.False(wrongBaseline.Succeeded);
        Assert.Equal("parsimony.report-baseline-mismatch", wrongBaseline.Refusal!.Code);

        // AFindingCutFromTheAnswerCanStillBeDisposed
        var cutReportId = SaveReport(_fixture.BaseBaselineToken, findingCopies: 200, distinctIds: true);
        const string cut = "P-allo-duplicate-form:exact-finding-200";
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, "cut-finding",
            "Rule a cut finding"), TestActors.Person).Succeeded);
        var cutResult = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            _projectPath, ProductVersion, cutReportId, cut, "keep", _recordTypeId.Value,
            "cut-finding", "Intentional."), TestActors.Person);
        Assert.True(cutResult.Succeeded, cutResult.Refusal?.Message);
    }

    [Fact]
    public void StagedDispositionRefusesDuplicatesAcrossReportsAndStagesChangedDecisions()
    {
        _fixture.RestoreBase();
        var earlierReportId = StageReportAndDraft("staged-earlier");
        Assert.True(ParsimonyCommands.RecordDisposition(DispositionRequest(earlierReportId, "staged-earlier", "keep"), TestActors.Person).Succeeded);

        // AnIdenticalDecisionAlreadyStagedIsRefused
        var duplicate = ParsimonyCommands.RecordDisposition(DispositionRequest(earlierReportId, "staged-earlier", "keep"), TestActors.Person);
        Assert.False(duplicate.Succeeded);
        Assert.Equal("parsimony.decision-already-staged", duplicate.Refusal!.Code);
        Assert.Equal(FailureReason.Refused, duplicate.Refusal.Reason);

        // AnIdenticalDecisionFromALaterReportIsAlreadyStaged
        var refreshed = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_projectPath), _workerRoot);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var laterReportId = SaveReport(refreshed.Value!.Token);
        Assert.NotEqual(earlierReportId, laterReportId);
        var laterDuplicate = ParsimonyCommands.RecordDisposition(DispositionRequest(laterReportId, "staged-earlier", "keep"), TestActors.Person);
        Assert.False(laterDuplicate.Succeeded);
        Assert.Equal("parsimony.decision-already-staged", laterDuplicate.Refusal!.Code);

        // AChangedDecisionIsStagedAsANewDecision
        var changed = ParsimonyCommands.RecordDisposition(DispositionRequest(earlierReportId, "staged-earlier", "fix"), TestActors.Person);
        Assert.True(changed.Succeeded, changed.Refusal?.Message);
        Assert.Equal(7 + 2 * HumanJudgmentCodec.ReasonParagraphs("This choice is intentional.").Count, changed.Value!.Operations.Count);
        Assert.Null(changed.Value.Outcome);
    }

    [Fact]
    public void AppliedDispositionIsAlreadyRecordedAcrossReportsAndRejectsStaleChanges()
    {
        _fixture.RestoreBase();
        var earlierReportId = StageReportAndDraft("applied-first");
        Assert.True(ParsimonyCommands.RecordDisposition(DispositionRequest(earlierReportId, "applied-first", "keep"), TestActors.Person).Succeeded);
        Assert.True(DraftRationale.Write(_projectPath, ProductVersion, "applied-first",
            "Record the exact Parsimony finding.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_projectPath, ProductVersion, "applied-first"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        Assert.True(DryRunJobRunner.Run(_projectPath, ProductVersion, finalized.Value!.ProposalId).Succeeded);
        var applied = ProposalCommands.Apply(new ApplyRequest(_projectPath, ProductVersion,
            finalized.Value.ProposalId, TestActors.Person));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);

        // AnIdenticalDecisionAlreadyAppliedReturnsAlreadyRecorded
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, "applied-again",
            "Record the same decision again"), TestActors.Person).Succeeded);
        var alreadyRecorded = ParsimonyCommands.RecordDisposition(DispositionRequest(earlierReportId, "applied-again", "keep"), TestActors.Person);
        Assert.True(alreadyRecorded.Succeeded, alreadyRecorded.Refusal?.Message);
        Assert.Equal("already-recorded", alreadyRecorded.Value!.Outcome);
        Assert.Empty(alreadyRecorded.Value.Operations);
        Assert.Equal(0, alreadyRecorded.Value.OperationCount);
        using (var json = JsonDocument.Parse(ProjectionJson.Serialize(alreadyRecorded.Value)))
            Assert.Equal("already-recorded", json.RootElement.GetProperty("outcome").GetString());

        // AChangedDecisionFromAReportMeasuredBeforeAnApplyIsRefusedAsStale
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, "stale-change",
            "Change the decision from the old Report"), TestActors.Person).Succeeded);
        var staleChange = ParsimonyCommands.RecordDisposition(DispositionRequest(earlierReportId, "stale-change", "fix"), TestActors.Person);
        Assert.False(staleChange.Succeeded);
        Assert.Equal("parsimony.report-baseline-mismatch", staleChange.Refusal!.Code);

        // AnIdenticalDecisionFromALaterReportIsAlreadyRecorded
        var refreshed = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_projectPath), _workerRoot);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var laterReportId = SaveReport(refreshed.Value!.Token);
        Assert.NotEqual(earlierReportId, laterReportId);
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, "later-report",
            "Record the same decision from a later Report"), TestActors.Person).Succeeded);
        var laterRecorded = ParsimonyCommands.RecordDisposition(DispositionRequest(laterReportId, "later-report", "keep"), TestActors.Person);
        Assert.True(laterRecorded.Succeeded, laterRecorded.Refusal?.Message);
        Assert.Equal("already-recorded", laterRecorded.Value!.Outcome);
        Assert.Empty(laterRecorded.Value.Operations);
    }

    [Fact]
    public void CliEnforcesAgentRulingRulesAndKeepsPersonRulingsProtected()
    {
        _fixture.RestoreBase();
        var reportId = StageReportAndDraft("agent-ruling-cli");

        // An agent (CLI --autonomous) records an Agent Ruling with its real author identity.
        var agentDispose = CliInProcess.Run(
            CliProcess.CreateStartInfo(_workerRoot, null, developerCommands: false,
                "parsimony", "dispose", "--autonomous", "--project", _projectPath, "--report", reportId,
                "--finding", "P-allo-duplicate-form:exact-finding", "--disposition", "keep",
                "--record-type", _recordTypeId.Value, "--draft", "agent-ruling-cli",
                "--reason", "Agent sets aside.", "--json"),
            "parsimony", "dispose", "--autonomous", "--project", _projectPath, "--report", reportId,
            "--finding", "P-allo-duplicate-form:exact-finding", "--disposition", "keep",
            "--record-type", _recordTypeId.Value, "--draft", "agent-ruling-cli",
            "--reason", "Agent sets aside.", "--json");
        Assert.True(agentDispose.ExitCode == 0, agentDispose.Error + Environment.NewLine + agentDispose.Output);

        // Apply the Agent Ruling and verify the real author identity survived into the Notebook.
        Assert.True(DraftRationale.Write(_projectPath, ProductVersion, "agent-ruling-cli",
            "Apply Agent Ruling.").Succeeded);
        var agentFinal = DraftRationale.Finalize(new FinalizeRequest(_projectPath, ProductVersion, "agent-ruling-cli"));
        Assert.True(agentFinal.Succeeded, agentFinal.Refusal?.Message);
        Assert.True(DryRunJobRunner.Run(_projectPath, ProductVersion, agentFinal.Value!.ProposalId).Succeeded);
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_projectPath, ProductVersion,
            agentFinal.Value.ProposalId, TestActors.Person)).Succeeded);
        using (var live = new FwDataProjectLoader().LoadPrivateCache(_projectPath))
        {
            var agentJudgment = Assert.Single(HumanJudgmentReader.Read(live).Judgments).Judgment;
            Assert.Equal(JudgmentActorKind.Agent, agentJudgment.Actor!.Kind);
            Assert.StartsWith(Actor.CliPrefix, agentJudgment.Actor.Id, StringComparison.Ordinal);
        }

        // A person can still record a Ruling on the same finding, and the person's Ruling wins.
        var refreshed = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_projectPath), _workerRoot);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);
        var afterAgentReport = SaveReport(refreshed.Value!.Token);
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, "person-ruling-cli",
            "Person overrides Agent Ruling"), TestActors.Person).Succeeded);
        var personDispose = ParsimonyCommands.RecordDisposition(
            DispositionRequest(afterAgentReport, "person-ruling-cli", "defer"), TestActors.Person);
        Assert.True(personDispose.Succeeded, personDispose.Refusal?.Message);
        Assert.True(DraftRationale.Write(_projectPath, ProductVersion, "person-ruling-cli",
            "Apply person Ruling.").Succeeded);
        var personFinal = DraftRationale.Finalize(new FinalizeRequest(_projectPath, ProductVersion, "person-ruling-cli"));
        Assert.True(personFinal.Succeeded, personFinal.Refusal?.Message);
        Assert.True(DryRunJobRunner.Run(_projectPath, ProductVersion, personFinal.Value!.ProposalId).Succeeded);
        Assert.True(ProposalCommands.Apply(new ApplyRequest(_projectPath, ProductVersion,
            personFinal.Value.ProposalId, TestActors.Person)).Succeeded);

        // Verify the stored person Ruling, and that Agent dispose/revise/retract all refuse over CLI --autonomous.
        var secondBaseline = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_projectPath), _workerRoot);
        Assert.True(secondBaseline.Succeeded, secondBaseline.Refusal?.Message);
        var afterPersonReport = SaveReport(secondBaseline.Value!.Token);
        HumanJudgment personStored;
        JudgmentPredecessor personHead;
        using (var live = new FwDataProjectLoader().LoadPrivateCache(_projectPath))
        {
            var snapshot = HumanJudgmentReader.Read(live);
            var lineage = JudgmentLineageResolver.Resolve(snapshot);
            var personRow = Assert.Single(lineage.Revisions,
                r => r.Judgment.Actor?.Kind == JudgmentActorKind.Human && r.Judgment.Body is DispositionJudgment);
            personStored = personRow.Judgment;
            personHead = new JudgmentPredecessor(personRow.RevisionId, personRow.ContentDigest);
            var finding = new ParsimonyFinding("P-allo-duplicate-form:exact-finding", "P-allo-duplicate-form",
                ParsimonyAxis.Parsimony, ParsimonyTier.Static,
                new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group,
                    $"entry/{_entryGuid}/duplicate-forms/another-form",
                    GroupKind: ParsimonyGroupKind.AllomorphDuplicateForms),
                _entryGuid, new ParsimonyMeasureNumber(1, 2, "allomorphs"),
                new ParsimonyMeasureThreshold(ParsimonyThresholdOperator.RankedOnly, null, "1"),
                new string('a', 64),
                [new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.Allomorph, _memberGuids[0]),
                 new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.Allomorph, _memberGuids[1])],
                "guide:parsimony/recipes/p-allo-duplicate-form", [], ParsimonyVerification.NotRun);
            var projection = ParsimonyDispositionQuery.Project("b", afterPersonReport,
                secondBaseline.Value.Token.BundleDigest, [finding], lineage);
            Assert.Equal("suppressed", Assert.Single(projection.Findings).State);
            Assert.Equal(1, projection.SuppressedCount);
            Assert.Equal(0, projection.AgentSuppressedCount);
            Assert.Equal("defer", Assert.Single(projection.Findings).Disposition);
        }

        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, "agent-refused-cli",
            "Agent attempts to touch person Ruling"), TestActors.Agent).Succeeded);
        var disposeRefused = ParsimonyCommands.RecordDisposition(
            DispositionRequest(afterPersonReport, "agent-refused-cli", "fix"), TestActors.Agent);
        Assert.False(disposeRefused.Succeeded);
        Assert.Equal(ParsimonyRefusalCodes.PersonRulingProtected, disposeRefused.Refusal!.Code);

        var headsJson = JsonSerializer.Serialize(new[] { new { revisionId = personHead.RevisionId, contentDigest = personHead.ContentDigest } });
        var reviseRefused = CliInProcess.Run(
            CliProcess.CreateStartInfo(_workerRoot, null, developerCommands: false,
                "parsimony", "revise", personStored.RevisionId, "--autonomous", "--project", _projectPath,
                "--draft", "agent-refused-cli", "--expected-heads", headsJson,
                "--disposition", "fix", "--json"),
            "parsimony", "revise", personStored.RevisionId, "--autonomous", "--project", _projectPath,
            "--draft", "agent-refused-cli", "--expected-heads", headsJson,
            "--disposition", "fix", "--json");
        Assert.NotEqual(0, reviseRefused.ExitCode);
        Assert.Contains(ParsimonyRefusalCodes.PersonRulingProtected, reviseRefused.Output + reviseRefused.Error,
            StringComparison.Ordinal);

        var retractRefused = CliInProcess.Run(
            CliProcess.CreateStartInfo(_workerRoot, null, developerCommands: false,
                "parsimony", "retract", personStored.RevisionId, "--autonomous", "--project", _projectPath,
                "--draft", "agent-refused-cli", "--expected-heads", headsJson, "--json"),
            "parsimony", "retract", personStored.RevisionId, "--autonomous", "--project", _projectPath,
            "--draft", "agent-refused-cli", "--expected-heads", headsJson, "--json");
        Assert.NotEqual(0, retractRefused.ExitCode);
        Assert.Contains(ParsimonyRefusalCodes.PersonRulingProtected, retractRefused.Output + retractRefused.Error,
            StringComparison.Ordinal);
    }

    private string StageReportAndDraft(string draft)
    {
        var reportId = SaveReport(_fixture.BaseBaselineToken);
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, draft,
            "Record a Parsimony decision"), TestActors.Person).Succeeded);
        return reportId;
    }

    private RecordParsimonyDispositionFromFindingRequest DispositionRequest(string reportId, string draft,
        string disposition) => new(_projectPath, ProductVersion, reportId, "P-allo-duplicate-form:exact-finding",
            disposition, _recordTypeId.Value, draft, "This choice is intentional.");

    [Fact]
    public void FailureAfterEachDispositionWriteRollsBackTheWholeNotebookRevision()
    {
        static Guid[] RecordGuids(LcmCache cache) =>
            cache.LangProject.ResearchNotebookOA!.RecordsOC.Select(record => record.Guid).OrderBy(guid => guid).ToArray();

        _fixture.RestoreBase();
        var proposal = CreateFinalizedDispositionProposal("rollback-all");
        SIL.Motif.Model.DryRun.BoundDryRunAnchor anchor;
        Guid[] recordsBefore;
        using (var dryRunCache = new FwDataProjectLoader().LoadPrivateCache(_projectPath))
        {
            anchor = ScratchDryRun.Of(dryRunCache, proposal).Anchor;
            // The one record is the issue that finalize filed.
            recordsBefore = RecordGuids(dryRunCache);
            Assert.Single(recordsBefore);
        }

        for (var failAfter = 1; failAfter <= 7; failAfter++)
        {
            ForMeasure($"failAfter={failAfter}", () =>
            {
                using var cache = new FwDataProjectLoader().LoadPrivateCache(_projectPath);
                // Opening a fresh cache also confirms the previous iteration wrote nothing to disk.
                Assert.Equal(recordsBefore, RecordGuids(cache));
                Assert.Empty(HumanJudgmentReader.Read(cache).Judgments);
                Assert.Empty(ProjectAppliedLog.ReadAll(cache));

                var appliedOperations = 0;
                var failure = Assert.Throws<InvalidOperationException>(() => ProposalApplier.Apply(
                    cache, proposal, anchor, "reviewer", "", ApplyModes.Person,
                    afterOperation: (index, _) =>
                    {
                        appliedOperations = index;
                        if (index == failAfter) throw new InvalidOperationException("injected operation failure");
                    }));

                Assert.Equal("injected operation failure", failure.Message);
                Assert.Equal(failAfter, appliedOperations);
                Assert.Equal(recordsBefore, RecordGuids(cache));
                Assert.Empty(HumanJudgmentReader.Read(cache).Judgments);
                Assert.Empty(ProjectAppliedLog.ReadAll(cache));
            });
        }

        ForMeasure("failAfter=7 reopen", () =>
        {
            using var reopened = new FwDataProjectLoader().LoadPrivateCache(_projectPath);
            Assert.Equal(recordsBefore, RecordGuids(reopened));
            Assert.Empty(HumanJudgmentReader.Read(reopened).Judgments);
            Assert.Empty(ProjectAppliedLog.ReadAll(reopened));
        });
    }

    [Fact]
    public void ApplyRefusesWhenTheReservedJudgmentFieldSchemaChangesAfterDryRun()
    {
        _fixture.RestoreBase();
        var proposal = CreateFinalizedDispositionProposal("schema-drift");
        SIL.Motif.Model.DryRun.BoundDryRunAnchor anchor;
        using (var cache = new FwDataProjectLoader().LoadPrivateCache(_projectPath))
            anchor = ScratchDryRun.Of(cache, proposal).Anchor;
        using (var database = ProjectMotifDatabase.Open(_projectPath))
            new ProposalRepository(database).SetAnchor(proposal.ProposalId, JsonSerializer.Serialize(anchor));

        new FieldWorksSimulator(_projectPath).SaveEdit(cache =>
        {
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                metadata.AddCustomField("LexEntry", "MotifJudgmentData", CellarPropertyType.String, 0,
                    "Drifted duplicate", WritingSystemServices.kwsAnal, Guid.Empty));
        });

        var result = ProposalCommands.Apply(new ApplyRequest(_projectPath, ProductVersion,
            proposal.ProposalId.Value, TestActors.Person, Force: true));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.drift", result.Refusal!.Code);
        Assert.Contains("reserved judgment field", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PreflightRefusesWhenTheJudgmentFieldWasRenamedOrDeleted()
    {
        _fixture.RestoreBase();
        var proposal = CreateFinalizedDispositionProposal("preflight-drift");

        // PreflightRefusesWhenTheJudgmentFieldWasRenamed
        EditReservedJudgmentField("MotifJudgmentData", "MotifJudgmentDataRenamed");
        AssertPreflightRefusesDrift(proposal);

        // PreflightRefusesWhenTheJudgmentFieldWasDeleted
        EditReservedJudgmentField("MotifJudgmentDataRenamed", replacementName: null);
        AssertPreflightRefusesDrift(proposal);
    }

    private void AssertPreflightRefusesDrift(Proposal proposal)
    {
        var bytesBefore = File.ReadAllBytes(_projectPath);

        var result = ProposalCommands.Preflight(new PreflightRequest(_projectPath, ProductVersion,
            proposal.ProposalId.Value));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.drift", result.Refusal!.Code);
        Assert.Contains("reserved judgment field", result.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(bytesBefore, File.ReadAllBytes(_projectPath));
    }

    private void EditReservedJudgmentField(string currentName, string? replacementName)
    {
        new FieldWorksSimulator(_projectPath).SaveEdit(cache =>
        {
            var metadata = (IFwMetaDataCacheManaged)cache.MetaDataCacheAccessor;
            var field = metadata.GetFieldIds().Single(flid =>
                string.Equals(metadata.GetFieldName(flid), currentName, StringComparison.Ordinal));
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                metadata.DeleteCustomField(field);
                if (replacementName is not null)
                    metadata.AddCustomField("RnGenericRec", replacementName, CellarPropertyType.String, 0,
                        "Renamed judgment", WritingSystemServices.kwsAnal, Guid.Empty);
            });
        });
    }

    [Fact]
    public async Task JudgmentOnlyExemptionAndDryRunGuardsWorkOnOneBoundDryRun()
    {
        _fixture.RestoreBase();
        var proposal = CreateFinalizedDispositionProposal("judgment-readiness");

        // MissingDryRunDoesNotReceiveJudgmentExemption
        var missingDryRun = ProposalCommands.Apply(new ApplyRequest(
            _projectPath, ProductVersion, proposal.ProposalId.Value, TestActors.Person));
        Assert.False(missingDryRun.Succeeded);
        Assert.Equal("apply.dry-run-missing", missingDryRun.Refusal!.Code);

        var baselineBeforeDryRun = CurrentBaselineToken();
        var dryRun = DryRunJobRunner.Run(_projectPath, ProductVersion, proposal.ProposalId.Value);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var job = Assert.Single(ReadDryRunJobs(proposal.ProposalId.Value));
        var dryRunInput = DryRunJobInput.Parse(job.InputJson);
        using (var database = ProjectMotifDatabase.Open(_projectPath))
            Assert.Equal(ReadFinalizedProposalJson(proposal.ProposalId),
                dryRunInput.Load(database).Proposal.ProposalJson);
        Assert.Equal(ReadFinalizedIntentDigest(proposal.ProposalId), dryRunInput.Proposal.IntentDigest);
        Assert.Equal(SIL.Motif.Contract.Canonicalization.IntentDigest.Compute(proposal),
            dryRunInput.Proposal.IntentDigest);
        Assert.NotNull(dryRunInput.SourceBaseline);
        Assert.True(baselineBeforeDryRun.HasSameSemanticIdentity(dryRunInput.SourceBaseline.Token));
        Assert.True(baselineBeforeDryRun.HasSameSemanticIdentity(CurrentBaselineToken()));
        var completion = DryRunJobCompletion.Parse(job.ResultJson!);
        Assert.Equal(dryRunInput.SourceBaseline, completion.SourceBaseline);
        Assert.True(baselineBeforeDryRun.HasSameSemanticIdentity(completion.BaselineToken));
        Assert.Contains(completion.Freshness, new[] { "current", "currentness-not-checked" });
        var publishedDryRun = PublishedDryRunCodec.ReadPublished(job.DryRunJson!);
        var boundAnchor = ReadFinalizedAnchor(proposal.ProposalId);
        Assert.Equal(boundAnchor, publishedDryRun.Anchor);
        Assert.Equal(boundAnchor.IntentDigest, publishedDryRun.IntentDigest);
        Assert.Equal(ReadFinalizedIntentDigest(proposal.ProposalId), boundAnchor.IntentDigest);
        Assert.Equal(boundAnchor.EffectDigest, publishedDryRun.EffectDigest);
        Assert.Equal(ExpectedEffectSetDigest.Compute(publishedDryRun.ExpectedEffects), publishedDryRun.EffectDigest);
        Assert.Equal(OperationParseImpact.JudgmentExemptionReason,
            OperationParseImpact.ExemptionReasonFor(proposal, publishedDryRun.ExpectedEffects));

        // UnexpectedGrammarEffectInBoundDryRunDisablesJudgmentExemption
        var originalDryRunJson = job.DryRunJson!;
        var originalResultJson = job.ResultJson!;
        var originalAnchorJson = PublishedDryRunCodec.WriteAnchor(boundAnchor);
        var injectedEffect = new ExpectedEffect(CanonicalId.Parse(_entryGuid), "grammar/moStemMsa/msFeatures",
            new Dictionary<string, string>(), new Dictionary<string, string> { ["ref"] = _msaId });
        var effects = publishedDryRun.ExpectedEffects.Append(injectedEffect).ToArray();
        var effectDigest = ExpectedEffectSetDigest.Compute(effects);
        var updatedAnchor = publishedDryRun.Anchor with { EffectDigest = effectDigest };
        var updatedDryRunJson = PublishedDryRunCodec.WritePublished(
            publishedDryRun with { ExpectedEffects = effects, EffectDigest = effectDigest, Anchor = updatedAnchor });
        UpdateDryRunPayload(job.JobId, updatedDryRunJson, proposal.ProposalId,
            PublishedDryRunCodec.WriteAnchor(updatedAnchor));
        var unexpectedGrammar = ProposalCommands.Apply(new ApplyRequest(
            _projectPath, ProductVersion, proposal.ProposalId.Value, TestActors.Person));
        Assert.False(unexpectedGrammar.Succeeded);
        Assert.Equal("apply.not-ready", unexpectedGrammar.Refusal!.Code);
        Assert.Contains("Apply requires a Correctness Assessment", unexpectedGrammar.Refusal.Message, StringComparison.Ordinal);
        UpdateDryRunPayload(job.JobId, originalDryRunJson, proposal.ProposalId, originalAnchorJson);

        // ChangedDryRunSourceBindingDoesNotReceiveJudgmentExemption
        var tamperedCompletion = JsonNode.Parse(originalResultJson)!;
        tamperedCompletion["sourceBaseline"]!["SourceSha256"] = "sha256:" + new string('0', 64);
        UpdateJobResultJson(job.JobId, tamperedCompletion.ToJsonString());
        var changedSource = ProposalCommands.Apply(new ApplyRequest(
            _projectPath, ProductVersion, proposal.ProposalId.Value, TestActors.Person));
        Assert.False(changedSource.Succeeded);
        Assert.Equal("apply.not-ready", changedSource.Refusal!.Code);
        Assert.Contains("Apply requires a Correctness Assessment", changedSource.Refusal.Message, StringComparison.Ordinal);
        UpdateJobResultJson(job.JobId, originalResultJson);

        // ApplyThroughCliRefusesWhileFieldWorksHoldsTheProject
        using (new FieldWorksSimulator(_projectPath).Hold())
        {
            var cli = await CliInProcess.RunAsync(CliProcess.CreateStartInfo(
                _workerRoot, null, developerCommands: true,
                "apply", "--proposal", proposal.ProposalId.Value, "--project", _projectPath, "--force", "--json"));
            Assert.NotEqual(0, cli.ExitCode);
            Assert.Contains("\"project.in-use\"", cli.Output + cli.Error, StringComparison.Ordinal);
        }

        // JudgmentOnlyProposalAppliesWithoutCorrectnessAssessmentAndExplainsReadiness
        var result = ProposalCommands.Apply(new ApplyRequest(
            _projectPath, ProductVersion, proposal.ProposalId.Value, TestActors.Person));
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var readiness = Assert.IsType<ReadinessProjection>(result.Value!.Readiness);
        Assert.False(readiness.CorrectnessAssessmentRequired);
        Assert.Contains("Dry Run", readiness.CorrectnessAssessmentExemptionReason, StringComparison.Ordinal);
        Assert.Contains("Notebook", readiness.CorrectnessAssessmentExemptionReason, StringComparison.Ordinal);
        Assert.Contains("Correctness Assessment not required", result.Value.ResultNote, StringComparison.Ordinal);
        Assert.Contains("Correctness Assessment not required", SIL.Motif.Projection.Rendering.ProjectionTextRenderer.Render(result.Value), StringComparison.Ordinal);
    }

    private void UpdateDryRunPayload(string jobId, string dryRunJson, CanonicalId proposalId, string anchorJson)
    {
        using var database = ProjectMotifDatabase.Open(_projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE JobPayloads SET DryRunJson = $json WHERE JobId = $job;";
        command.Parameters.AddWithValue("$json", dryRunJson);
        command.Parameters.AddWithValue("$job", jobId);
        Assert.Equal(1, command.ExecuteNonQuery());
        new ProposalRepository(database).SetAnchor(proposalId, anchorJson);
    }

    private void UpdateJobResultJson(string jobId, string resultJson)
    {
        using var database = ProjectMotifDatabase.Open(_projectPath);
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Jobs SET ResultJson = $json WHERE JobId = $job;";
        command.Parameters.AddWithValue("$json", resultJson);
        command.Parameters.AddWithValue("$job", jobId);
        Assert.Equal(1, command.ExecuteNonQuery());
    }

    [Fact]
    public void JudgmentAndGrammarProposalStillRequiresCorrectnessAssessment()
    {
        _fixture.RestoreBase();
        var proposal = CreateFinalizedDispositionProposal("mixed-judgment-grammar", includeGrammar: true);
        var dryRun = DryRunJobRunner.Run(_projectPath, ProductVersion, proposal.ProposalId.Value);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        Assert.Contains(dryRun.Value!.Effects, effect => effect.Field.StartsWith("grammar/", StringComparison.Ordinal));

        var result = ProposalCommands.Apply(new ApplyRequest(
            _projectPath, ProductVersion, proposal.ProposalId.Value, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.not-ready", result.Refusal!.Code);
        Assert.Contains("Apply requires a Correctness Assessment", result.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void JudgmentProposalWithStaleDryRunRequiresCorrectnessAssessment()
    {
        _fixture.RestoreBase();
        var proposal = CreateFinalizedDispositionProposal("stale-judgment-dry-run");
        var dryRun = DryRunJobRunner.Run(_projectPath, ProductVersion, proposal.ProposalId.Value);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        new FieldWorksSimulator(_projectPath).SaveEdit(cache =>
        {
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                .GetObject(Guid.Parse(_entryGuid));
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                entry.CitationForm.set_String(cache.DefaultAnalWs,
                    TsStringUtils.MakeString("changed after dry run", cache.DefaultAnalWs)));
        });
        var refreshed = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_projectPath), _workerRoot);
        Assert.True(refreshed.Succeeded, refreshed.Refusal?.Message);

        var result = ProposalCommands.Apply(new ApplyRequest(
            _projectPath, ProductVersion, proposal.ProposalId.Value, TestActors.Person));

        Assert.False(result.Succeeded);
        Assert.Equal("apply.not-ready", result.Refusal!.Code);
        Assert.Contains("Apply requires a Correctness Assessment", result.Refusal.Message, StringComparison.Ordinal);
    }

    private Proposal CreateFinalizedDispositionProposal(string draft, bool includeGrammar = false)
    {
        var reportId = SaveReport(_fixture.BaseBaselineToken);
        Assert.True(ProposalCommands.New(new NewDraftRequest(_projectPath, ProductVersion, draft,
            "Record one exact Parsimony finding"), TestActors.Person).Succeeded);
        var composed = ParsimonyCommands.RecordDisposition(new RecordParsimonyDispositionFromFindingRequest(
            _projectPath, ProductVersion, reportId, "P-allo-duplicate-form:exact-finding", "keep",
            _recordTypeId.Value, draft, "This choice is intentional."), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        if (includeGrammar)
        {
            var grammar = ProposalCommands.ComposeIntent(new ComposeIntentRequest(
                _projectPath, ProductVersion, draft, "compose-author-feature-structure", JsonSerializer.Serialize(new { msa = _msaId })), TestActors.Person);
            Assert.True(grammar.Succeeded, grammar.Refusal?.Message);
        }
        Assert.True(DraftRationale.Write(_projectPath, ProductVersion, draft,
            "Retain the exact finding evidence with the Notebook decision.").Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(_projectPath, ProductVersion, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var parsed = ProjectStoreCommand.Run<Proposal>(_projectPath, ProductVersion, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!)));
        Assert.True(parsed.Succeeded, parsed.Refusal?.Message);
        return parsed.Value!;
    }

    private IReadOnlyList<JobRecord> ReadDryRunJobs(string proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_projectPath);
        var full = Path.GetFullPath(_projectPath);
        var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
        var jobs = new JobRepository(database).ListByProjectAndKind(
            ProjectWorkspaceKey.Compute(project), JobCommands.DryRunKind);
        return jobs.Where(job => job.InputJson.Contains(proposalId, StringComparison.Ordinal) &&
            job.DryRunJson is not null).ToArray();
    }

    private SIL.Motif.Contract.Baselines.BaselineToken CurrentBaselineToken()
    {
        using var database = ProjectMotifDatabase.Open(_projectPath);
        var full = Path.GetFullPath(_projectPath);
        var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
        return new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!.Token;
    }

    private string ReadFinalizedProposalJson(CanonicalId proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_projectPath);
        var (record, _) = new ProposalRepository(database).GetFinalized(proposalId);
        return record.ProposalJson!;
    }

    private string ReadFinalizedIntentDigest(CanonicalId proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_projectPath);
        var (record, _) = new ProposalRepository(database).GetFinalized(proposalId);
        return record.IntentDigest!;
    }

    private SIL.Motif.Model.DryRun.BoundDryRunAnchor ReadFinalizedAnchor(CanonicalId proposalId)
    {
        using var database = ProjectMotifDatabase.Open(_projectPath);
        var (record, _) = new ProposalRepository(database).GetFinalized(proposalId);
        return ProposalRecordMapping.ToManifest(record).Anchor!;
    }

    private Dictionary<string, RecipeReport> SaveRecipeReports(
        SIL.Motif.Contract.Baselines.BaselineToken baseline, IReadOnlyList<RecipeRoute> recipes)
    {
        const string bundleId = "bundle/recipe-disposition-test";
        var webJson = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var entries = new List<(RecipeRoute Recipe, RecipeReport Report, string Json)>(recipes.Count);
        foreach (var recipe in recipes)
        {
            var measure = MeasureCatalog.Find(recipe.MeasureId)!;
            var (attachment, groupKey, findingId, references) = recipe.MeasureId switch
            {
                "P-adhoc-duplicate" => Authored(ParsimonyAuthoredObjectKind.AdhocProhibition,
                    _recipeObjects.AdhocProhibitionIds[0], ParsimonyEvidenceKinds.AdhocProhibition),
                "R-word-negative-accepted" => WordCase(_negativeCaseId,
                    "reviewed-negative/" + _negativeCaseId, recipe.MeasureId + ":" + _negativeCaseId + ":revision",
                    "negative/" + _negativeCaseId),
                "R-word-disapproved-produced" => WordCase(_recipeObjects.CaseWordformId,
                    "wordform/" + _recipeObjects.CaseWordformId,
                    recipe.MeasureId + ":" + _recipeObjects.CaseWordformId + ":disapproved-signature",
                    "disapproved/" + _recipeObjects.CaseWordformId),
                "B-affix-unslotted" => Authored(ParsimonyAuthoredObjectKind.InflectionalMsa,
                    _recipeObjects.InflectionalMsaId, ParsimonyEvidenceKinds.Affix),
                "R-tmpl-precedence" => Authored(ParsimonyAuthoredObjectKind.AffixTemplate,
                    _recipeObjects.TemplateId, ParsimonyEvidenceKinds.Template),
                "R-slot-blocking" => Authored(ParsimonyAuthoredObjectKind.AffixSlot,
                    _recipeObjects.SlotId, ParsimonyEvidenceKinds.Slot),
                "R-allo-unconditioned" => Authored(ParsimonyAuthoredObjectKind.Allomorph,
                    _recipeObjects.FirstAllomorphId, ParsimonyEvidenceKinds.Allomorph),
                "R-env-broad" => Authored(ParsimonyAuthoredObjectKind.Allomorph,
                    _recipeObjects.FirstAllomorphId, ParsimonyEvidenceKinds.Allomorph),
                "R-nc-excess" => Authored(ParsimonyAuthoredObjectKind.NaturalClass,
                    _recipeObjects.NaturalClassId, ParsimonyEvidenceKinds.NaturalClass),
                "P-allo-alternation-family" => AlternationFamily(),
                "B-adhoc-is-slot-order" => AdhocSlotOrder(),
                "B-affix-null-vs-optional" => Authored(ParsimonyAuthoredObjectKind.InflectionalMsa,
                    _recipeObjects.InflectionalMsaId, ParsimonyEvidenceKinds.Affix),
                _ => throw new ArgumentOutOfRangeException(nameof(recipes), recipe.MeasureId,
                    "The recipe fixture has no registered finding shape."),
            };
            var finding = new ParsimonyFinding(findingId, measure.Id, measure.Axis, measure.Tier, attachment,
                groupKey, new ParsimonyMeasureNumber(1, 2, measure.Unit), measure.Threshold!,
                new string('a', 64), references, measure.RecipeLink,
                ["The finding carries the recipe-specific evidence references and its stated limitation."],
                ParsimonyVerification.NotRun);
            var reportId = CanonicalId.Mint("report/").Value;
            var inputs = new ParsimonyReportInputs(bundleId, baseline, "baseline", null,
                "sha256:" + new string('b', 64), new ParsimonyArtifactDigest(6, new string('c', 64)),
                new ParsimonyArtifactDigest(1, new string('d', 64)), null, null, []);
            var response = new ParsimonyReportResponse(reportId, inputs, [finding],
                "A recipe finding with its current evidence.")
            {
                Notes = [],
                JoinQuality = new ParsimonyJoinQuality("project-approved", true, 0, 0, 0, 0, 0, 0, 0,
                    null, null, null, null, null),
            };
            entries.Add((recipe, new RecipeReport(reportId, bundleId, finding),
                JsonSerializer.Serialize(response, webJson)));

            (ParsimonyFindingAttachment Attachment, string? GroupKey, string FindingId,
                IReadOnlyList<ParsimonyEvidenceObject> References) Authored(
                ParsimonyAuthoredObjectKind kind, string identity, string evidenceKind)
            {
                var evidence = new ParsimonyEvidenceObject(evidenceKind, identity);
                return (new ParsimonyFindingAttachment(ParsimonyAttachmentKind.AuthoredObject, identity,
                    AuthoredObjectKind: kind), null, recipe.MeasureId + ":" + identity, [evidence]);
            }

            (ParsimonyFindingAttachment Attachment, string? GroupKey, string FindingId,
                IReadOnlyList<ParsimonyEvidenceObject> References) WordCase(
                string identity, string caseGroup, string finding, string caseKey) =>
                (new ParsimonyFindingAttachment(ParsimonyAttachmentKind.WordCase, identity), caseGroup, finding,
                    [new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.ParserCase, CaseKey: caseKey)]);

            (ParsimonyFindingAttachment Attachment, string? GroupKey, string FindingId,
                IReadOnlyList<ParsimonyEvidenceObject> References) AlternationFamily()
            {
                const string key = "change/n-m/context/bilabial/stem";
                var references = _recipeObjects.AlternationMemberIds.Select(identity =>
                    new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.Allomorph, identity)).ToArray();
                return (new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group, key,
                        GroupKind: ParsimonyGroupKind.AlternationFamily), key,
                    recipe.MeasureId + ":family/n-m/context/bilabial", references);
            }

            (ParsimonyFindingAttachment Attachment, string? GroupKey, string FindingId,
                IReadOnlyList<ParsimonyEvidenceObject> References) AdhocSlotOrder()
            {
                const string key = "category/suffix/A-before-B";
                var references = _recipeObjects.AdhocProhibitionIds.Select(identity =>
                        new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.AdhocProhibition, identity))
                    .Append(new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.Template, _recipeObjects.TemplateId))
                    .Append(new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.ApprovedMorphSequence,
                        _recipeObjects.InflectionalMsaId))
                    .ToArray();
                return (new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group,
                        "adhoc-slot-order/" + key, GroupKind: ParsimonyGroupKind.AdhocSlotOrder), key,
                    recipe.MeasureId + ":theme/suffix/A-before-B", references);
            }
        }

        var saved = ProjectStoreCommand.Run(_projectPath, ProductVersion, (database, _) =>
        {
            var repository = new ReportRepository(database);
            foreach (var (_, report, json) in entries)
                repository.Save(new ReportRecord(report.ReportId, null, null, json, null, "parsimony",
                    "A recipe finding with its current evidence."));
            return CommandOutcome<Dictionary<string, RecipeReport>>.Success(
                entries.ToDictionary(item => item.Recipe.MeasureId, item => item.Report, StringComparer.Ordinal));
        });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        return saved.Value!;
    }

    private static void AssertRecipeSubject(HumanJudgmentSubject subject, ParsimonyFinding finding)
    {
        if (finding.AttachesTo.Kind == ParsimonyAttachmentKind.WordCase)
        {
            var exactFinding = Assert.IsType<ParsimonyFindingJudgmentSubject>(subject);
            Assert.Equal(finding.MeasureId, exactFinding.MeasureId);
            Assert.Equal(finding.FindingId, exactFinding.FindingId);
            return;
        }

        if (finding.AttachesTo.Kind == ParsimonyAttachmentKind.Group)
        {
            var group = Assert.IsType<GroupJudgmentSubject>(subject);
            var expectedRole = finding.AttachesTo.GroupKind switch
            {
                ParsimonyGroupKind.AlternationFamily => JudgmentGroupRole.AlternationFamily,
                ParsimonyGroupKind.AdhocSlotOrder => JudgmentGroupRole.AdhocSlotOrder,
                _ => throw new ArgumentOutOfRangeException(nameof(finding)),
            };
            Assert.Equal(expectedRole, group.Role);
            var evidenceKind = finding.AttachesTo.GroupKind == ParsimonyGroupKind.AlternationFamily
                ? ParsimonyEvidenceKinds.Allomorph : ParsimonyEvidenceKinds.AdhocProhibition;
            var expectedMembers = finding.EvidenceObjects.Where(item => item.Kind == evidenceKind)
                .Select(item => PortableId(item.ObjectGuid!))
                .Order(StringComparer.Ordinal);
            Assert.Equal(expectedMembers, group.Members.Select(member => member.Id).Order(StringComparer.Ordinal));
            return;
        }

        var item = Assert.IsType<ObjectJudgmentSubject>(subject).Object;
        Assert.Equal(finding.AttachesTo.Identity, item.Id);
        Assert.Equal(finding.AttachesTo.AuthoredObjectKind switch
        {
            ParsimonyAuthoredObjectKind.AdhocProhibition => "MoMorphAdhocProhib",
            ParsimonyAuthoredObjectKind.InflectionalMsa => "MoInflAffMsa",
            ParsimonyAuthoredObjectKind.AffixTemplate => "MoInflAffixTemplate",
            ParsimonyAuthoredObjectKind.AffixSlot => "MoInflAffixSlot",
            ParsimonyAuthoredObjectKind.Allomorph => "MoStemAllomorph",
            ParsimonyAuthoredObjectKind.NaturalClass => "PhNCSegments",
            _ => throw new ArgumentOutOfRangeException(nameof(finding)),
        }, item.Class);
    }

    private static string PortableId(string identity) => Guid.TryParse(identity, out var guid)
        ? CanonicalId.FromGuid(guid).Value
        : CanonicalId.Parse(identity).Value;

    private static IMoMorphAdhocProhib CreateMorphemeProhibition(
        LcmCache cache, IMoMorphSynAnalysis first, IMoMorphSynAnalysis other)
    {
        var prohibition = cache.ServiceLocator.GetInstance<IMoMorphAdhocProhibFactory>().Create();
        cache.LangProject.MorphologicalDataOA.AdhocCoProhibitionsOC.Add(prohibition);
        prohibition.FirstMorphemeRA = first;
        prohibition.Adjacency = 1;
        prohibition.RestOfMorphsRS.Add(other);
        return prohibition;
    }

    private static string[] CreateAlternationFamily(LcmCache cache, IPartOfSpeech category)
    {
        var stemType = cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>()
            .GetObject(MoMorphTypeTags.kguidMorphStem);
        var first = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(stemType,
            TsStringUtils.MakeString("tan", cache.DefaultVernWs), "first alternation",
            SandboxGenericMSA.Create(MsaType.kStem, category));
        var second = cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create(stemType,
            TsStringUtils.MakeString("kan", cache.DefaultVernWs), "second alternation",
            SandboxGenericMSA.Create(MsaType.kStem, category));
        AddStemAlternate(cache, first, stemType, "tam");
        AddStemAlternate(cache, second, stemType, "kam");
        return [first.LexemeFormOA!.Guid.ToString("D"), first.AlternateFormsOS.Single().Guid.ToString("D"),
            second.LexemeFormOA!.Guid.ToString("D"), second.AlternateFormsOS.Single().Guid.ToString("D")];
    }

    private static void AddStemAlternate(LcmCache cache, ILexEntry entry, IMoMorphType stemType, string form)
    {
        var alternate = cache.ServiceLocator.GetInstance<IMoStemAllomorphFactory>().Create();
        entry.AlternateFormsOS.Add(alternate);
        alternate.MorphTypeRA = stemType;
        alternate.Form.set_String(cache.DefaultVernWs, form);
    }

    private sealed record RecipeReport(string ReportId, string BundleId, ParsimonyFinding Finding);

    internal sealed record RecipeObjectIds(
        string InflectionalMsaId,
        string SlotId,
        string TemplateId,
        string NaturalClassId,
        string FirstAllomorphId,
        string SecondAllomorphId,
        string CaseWordformId,
        string[] AdhocProhibitionIds,
        string[] AlternationMemberIds);

    private sealed record RecipeRoute(
        string MeasureId,
        string Question,
        string KeepReason,
        string DeferReason,
        bool KeepAlreadyCovered)
    {
        public string ReasonFor(string disposition) => disposition switch
        {
            "keep" => KeepReason,
            "ask" => $"The question on {MeasureId} is pending; no grammar change is proposed.",
            "defer" => DeferReason,
            _ => throw new ArgumentOutOfRangeException(nameof(disposition)),
        };
    }

    private static readonly RecipeRoute[] RecipeRouteDefinitions =
    [
        new("P-adhoc-duplicate",
            "Which wording should remain for these two rules, and do their descriptions carry different linguistic explanations?",
            "Both prohibitions retain distinct linguistic explanations that are not yet captured in grouped facts.",
            "Defer until the full ordered targets and grouped rationale for both prohibitions are available.", false),
        new("R-word-negative-accepted",
            "The reviewed form tkap parses with the reversed A/B order. Is it impossible in this category, or valid in another use?",
            "The reversed order is valid in a distinct use; revise the negative judgment separately and leave the grammar unchanged.",
            "Defer until the reviewed-negative revision, matching positive order, and complete parser case can be compared.", false),
        new("R-word-disapproved-produced",
            "The Disapproved morphology on pka has a competing Approved reading. Does the rejected reading have a distinct grammatical condition?",
            "The Disapproved label concerns sense rather than this morphology, so both readings remain available.",
            "Defer until the exact Disapproved signature and its wordform attribution are complete.", false),
        new("B-affix-unslotted",
            "A precedes B in the cited examples. Is that order required, and does A share a position with another affix?",
            "The affix intentionally remains outside this template while its position is only partially ordered.",
            "Defer until the root, category, and additional Approved sequence evidence support a position choice.", false),
        new("R-tmpl-precedence",
            "The cited Approved sequence has B before A while this template requires A before B. Should the template reverse, or do these forms use a separate template?",
            "Both slot orders are Approved; keep the current order while the alternative template scope is unresolved.",
            "Defer until every applicable template embedding and the exact Approved sequence attribution are complete.", false),
        new("R-slot-blocking",
            "The cited Approved forms leave a required slot empty. May it be omitted by every listed user, or only in this paradigm?",
            "The required slot carries a meaningful marker, so its obligation remains in place.",
            "Defer until the one-slot parser comparison and all shared slot users are available.", false),
        new("R-allo-unconditioned",
            "Should the cited unconditioned variant be the final fallback after its conditioned siblings, or be limited to specific contexts?",
            "The unconditioned variant is the confirmed final fallback outside the conditioned contexts.",
            "Defer until effective allomorph order and the competing sibling conditions are available.", true),
        new("R-env-broad",
            "The cited environment licenses an extra context absent from these Texts. Is the contrasting form possible: valid, invalid, or unknown?",
            "The held-out form confirms that the broader environment remains productive.",
            "Defer until the context universe, compiled order, and unique alignment are available.", true),
        new("R-nc-excess",
            "Should this process also apply to the cited extra segments, or only to the observed subset? Please provide independent contrasts.",
            "The additional class members remain productive in held-out forms.",
            "Defer until class membership and the exact usage site can be attributed completely.", true),
        new("P-allo-alternation-family",
            "The two cited morphemes have n/m alternants. Does this pattern extend to held-out bilabial contexts, and where should it be ordered relative to rule R?",
            "The listed alternants are lexical patterns; a shared sound rule is not confirmed.",
            "Defer until the context and rule order are known beyond the exact comparison and every replacement identity can be mapped.", false),
        new("B-adhoc-is-slot-order",
            "These rules forbid reversed A/B order. Does A always precede B when another affix intervenes, or is only immediate adjacency forbidden?",
            "These rules express immediate adjacency, which a broader precedence rule would overstate.",
            "Defer until grouped ad hoc provenance, including rule members and rationale, is complete.", false),
        new("B-affix-null-vs-optional",
            "Does the cited zero affix contribute a feature or distinct reading, or only permit an already optional slot to be empty?",
            "The zero affix contributes a distinct reading and remains in the grammar.",
            "Defer until the compiler confirms that the authored zero marker is loaded as a final morphology output.", false),
    ];

    private string SaveReport(SIL.Motif.Contract.Baselines.BaselineToken baseline, int findingCopies = 1,
        bool distinctIds = false)
    {
        var measure = MeasureCatalog.Find("P-allo-duplicate-form")!;
        var bundleId = "bundle/disposition-test";
        var groupKey = "entry/" + _entryGuid;
        var inputs = new ParsimonyReportInputs(bundleId, baseline, "baseline", null, "sha256:" + new string('b', 64),
            new ParsimonyArtifactDigest(6, new string('c', 64)),
            new ParsimonyArtifactDigest(1, new string('d', 64)), null, null, []);
        var finding = new ParsimonyFinding("P-allo-duplicate-form:exact-finding", measure.Id,
            measure.Axis, measure.Tier,
            new ParsimonyFindingAttachment(ParsimonyAttachmentKind.Group,
                groupKey + "/duplicate-forms/exact", GroupKind: ParsimonyGroupKind.AllomorphDuplicateForms),
            groupKey, new ParsimonyMeasureNumber(1, 2, measure.Unit), measure.Threshold!,
            new string('a', 64),
            _memberGuids.Select(guid => new ParsimonyEvidenceObject(ParsimonyEvidenceKinds.Allomorph, guid)).ToArray(),
            measure.RecipeLink, [], ParsimonyVerification.NotRun);
        var reportId = CanonicalId.Mint("report/").Value;
        var response = new ParsimonyReportResponse(reportId, inputs,
            Enumerable.Range(1, findingCopies).Select(number => distinctIds
                ? finding with { FindingId = finding.FindingId + "-" + number }
                : finding).ToArray(), "Two duplicate forms.")
        {
            Notes = [],
            JoinQuality = new ParsimonyJoinQuality("project-approved", true, 0, 0, 0, 0, 0, 0, 0,
                null, null, null, null, null),
        };
        var saved = ProjectStoreCommand.Run(_projectPath, ProductVersion, (database, _) =>
        {
            new ReportRepository(database).Save(new ReportRecord(reportId, null, null,
                JsonSerializer.Serialize(response, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                null, "parsimony", response.Text));
            return CommandOutcome<ParsimonyReportResponse>.Success(response);
        });
        Assert.True(saved.Succeeded, saved.Refusal?.Message);
        return reportId;
    }

    private static ParsimonyDispositionKind ParseDisposition(string value) => value switch
    {
        "fix" => ParsimonyDispositionKind.Fix,
        "keep" => ParsimonyDispositionKind.Keep,
        "ask" => ParsimonyDispositionKind.Ask,
        "defer" => ParsimonyDispositionKind.Defer,
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    public void Dispose() { }
}
