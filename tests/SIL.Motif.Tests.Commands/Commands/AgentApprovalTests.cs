using System.Text;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Scripture;
using SIL.Motif.Tests.QueryScale;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's compose call never stages the default user's evaluation or a Source occurrence approval, whichever verb makes it.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group0)]
public sealed class AgentApprovalTests : SourceApprovalTestBase,
    IClassFixture<SourceApprovalTestBase.WorldTemplate>,
    IClassFixture<AgentApprovalTests.SharedAgentApprovalFixture>
{
    private readonly PristineProjectFixture _pristine;
    private readonly SharedAgentApprovalFixture _shared;

    public AgentApprovalTests(
        PristineProjectFixture pristine,
        SourceApprovalTestBase.WorldTemplate template,
        SharedAgentApprovalFixture shared) : base(pristine, template)
    {
        _pristine = pristine;
        _shared = shared;
    }
    public sealed class SharedAgentApprovalFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-agent-approval-shared-");
        private readonly string _workDir;
        private readonly string _baseSnapshotDir;
        private readonly string _approvedSnapshotDir;
        private World? _meta;
        private bool _built;

        public SharedAgentApprovalFixture()
        {
            _workDir = Path.Combine(_root, "work");
            _baseSnapshotDir = Path.Combine(_root, "base-snapshot");
            _approvedSnapshotDir = Path.Combine(_root, "approved-snapshot");
        }

        internal World RestoreBase(PristineProjectFixture pristine) =>
            Restore(pristine, _baseSnapshotDir);

        internal World RestoreApproved(PristineProjectFixture pristine) =>
            Restore(pristine, _approvedSnapshotDir);

        private World Restore(PristineProjectFixture pristine, string snapshotDir)
        {
            EnsureSnapshots(pristine);
            RestoreDirectory(snapshotDir, _workDir);
            var key = ProjectWorkspaceKey.Compute(new ProjectLocator(
                _meta!.Path, Path.GetFileNameWithoutExtension(_meta.Path)));
            ScriptureLocalStore.ForInstallation().SetSourcePath(key, "WEB", _meta.Folder);
            return _meta;
        }

        private void EnsureSnapshots(PristineProjectFixture pristine)
        {
            if (_built) return;
            try
            {
                var world = BuildBaseWorld(pristine, _workDir);
                SnapshotDirectoryAtomic(_workDir, world.Path, _baseSnapshotDir);

                Stage(world, "MAT 1:1#2", world.LampA);
                Applied(world.Path);
                SnapshotDirectoryAtomic(_workDir, world.Path, _approvedSnapshotDir);

                _meta = world;
                _built = true;
            }
            catch
            {
                TryDeleteDirectory(_approvedSnapshotDir);
                TryDeleteDirectory(_baseSnapshotDir);
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                _meta = null;
                _built = false;
                throw;
            }
        }

        private static World BuildBaseWorld(PristineProjectFixture pristine, string dir)
        {
            QuiesceAllDatabases(dir);
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(dir);
            CanonicalId lampA = default, lampB = default, keeps = default, lampWordform = default;
            string copiedSource;
            using (var cache = pristine.NewScratch())
            {
                var ws = cache.DefaultVernWs;
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                    .GetObject(pristine.Seed.FirstEntryId);
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    IWfiAnalysis Analysis(string text, bool withBundle)
                    {
                        var wordform = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                            .Create(TsStringUtils.MakeString(text, ws));
                        if (text == "lamp") lampWordform = CanonicalId.FromGuid(wordform.Guid);
                        var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                        wordform.AnalysesOC.Add(analysis);
                        if (withBundle)
                        {
                            var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
                            analysis.MorphBundlesOS.Add(bundle);
                            bundle.MorphRA = entry.LexemeFormOA;
                            bundle.MsaRA = entry.MorphoSyntaxAnalysesOC.First();
                        }
                        return analysis;
                    }
                    lampA = CanonicalId.FromGuid(Analysis("lamp", true).Guid);
                    var lamp = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
                        .AllInstances().First(w => w.Guid == lampWordform.ToGuid());
                    var b = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
                    lamp.AnalysesOC.Add(b);
                    lampB = CanonicalId.FromGuid(b.Guid);
                    keeps = CanonicalId.FromGuid(Analysis("keeps", false).Guid);
                });
                SeededGdrs.Seed(cache);
                new FwDataProjectLoader().SavePrivate(cache);
                copiedSource = Path.GetDirectoryName(cache.ProjectId.Path)!;
            }
            PristineProjectFixture.CopyFieldWorksProjectFiles(copiedSource, dir);
            var path = Path.Combine(dir, NewLangProjFixture.ProjectName + ".fwdata");
            Capture(path);
            var folder = Path.Combine(dir, "paratext");
            WriteParatextFiles(folder);
            var added = ProposalCommands.StageSourceAdd(
                new SourceAddRequest(path, "WEB", "Test", "English", "MAT", Folder: folder), TestActors.Person);
            Assert.True(added.Succeeded, added.Refusal?.Message);
            Applied(path);
            return new(path, folder, lampA, lampB, keeps, lampWordform,
                new Dictionary<string, CanonicalId>(StringComparer.Ordinal));
        }

        private static void WriteParatextFiles(string folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "Settings.xml"), """
                <ScriptureText>
                  <StyleSheet>usfm.sty</StyleSheet>
                  <Language>Invented</Language>
                  <BiblicalTermsListSetting>Major::BiblicalTerms.xml</BiblicalTermsListSetting>
                  <Encoding>65001</Encoding>
                  <Name>TINY</Name>
                  <Guid>00000000000000000000000000000000000000ab</Guid>
                  <FullName>Tiny invented test project</FullName>
                  <FileNameBookNameForm>41MAT</FileNameBookNameForm>
                  <FileNamePrePart />
                  <FileNamePostPart>.SFM</FileNamePostPart>
                  <Versification>4</Versification>
                </ScriptureText>
                """, new UTF8Encoding(false));
            var usfm = new StringBuilder("\\id MAT Invented\n\\h MAT\n");
            for (var chapter = 1; chapter <= 3; chapter++)
            {
                usfm.Append($"\\c {chapter}\n\\p\n");
                for (var verse = 1; verse <= 2; verse++)
                    usfm.Append($"\\v {verse} The lamp MAT {chapter} keeps watch over verse {verse}.\n");
            }
            File.WriteAllText(Path.Combine(folder, "41MAT.SFM"), usfm.ToString(), new UTF8Encoding(false));
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            QuiesceAllDatabases(sourceDir);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
                Directory.Delete(stagingDir, recursive: true);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                    Directory.Delete(targetDir, recursive: true);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            QuiesceAllDatabases(workDir);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            StoreFiles.DeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(Path.Combine(destDir, Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(destDir, Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void QuiesceAllDatabases(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var pattern in new[] { "*.motif.db", "motif.db" })
                foreach (var databasePath in Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
                }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }
    }

    private World BaseWorld() => _shared.RestoreBase(_pristine);
    private World ApprovedWorld() => _shared.RestoreApproved(_pristine);

    private const string OccurrenceVerb = "compose-set-occurrence-approval";
    private const string DecisionVerb = "compose-edit-analysis-decision";
    private static int _drafts;

    private static string Version => MotifProductVersion.CurrentText;

    private static string Occurrence(World world) => JsonSerializer.Serialize(new
    {
        source = "WEB", anchor = "MAT 1:1#2", action = "Approve", analysis = world.LampA.Value,
    });

    private static string StoredAnalysis(World world) => JsonSerializer.Serialize(new { decision = "approve", analysis = world.LampA.Value });

    private static CommandOutcome<object> Erase<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    private static CommandOutcome<object> Run(string route, World world, string verb, string intent, bool autonomous, Actor actor)
    {
        var draft = "approval-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Approvals"), actor).Succeeded);
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(intent))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(world.Path, Version, draft,
                        [new ComposeStepRequest(verb, document.RootElement.Clone())], null, autonomous), actor));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(world.Path, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + verb + "\",\"intent\":" + intent + "}]}", null, false, autonomous), actor));
            default:
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, draft, verb, intent, null, autonomous), actor));
        }
    }

    [Theory]
    [InlineData("compose", OccurrenceVerb)]
    [InlineData("batch", OccurrenceVerb)]
    [InlineData("intent", OccurrenceVerb)]
    [InlineData("compose", DecisionVerb)]
    [InlineData("batch", DecisionVerb)]
    [InlineData("intent", DecisionVerb)]
    public void AnAutonomousCallRefusesAnApprovalOnEveryRouteWhateverVerbMakesIt(string route, string verb)
    {
        var world = BaseWorld();

        var result = Run(route, world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: true, TestActors.Agent);

        Assert.False(result.Succeeded);
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal!.Code);
    }

    [Theory]
    [InlineData(OccurrenceVerb)]
    [InlineData(DecisionVerb)]
    public void ACallThatCameInOverMcpIsAnAgentsEvenWhenTheRequestSaysPerson(string verb)
    {
        var world = BaseWorld();

        var result = Run("batch", world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: false, TestActors.Mcp);

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
    }

    [Theory]
    [InlineData(OccurrenceVerb)]
    [InlineData(DecisionVerb)]
    public void APersonStillStagesTheApproval(string verb)
    {
        var world = BaseWorld();

        var result = Run("intent", world, verb, verb == OccurrenceVerb ? Occurrence(world) : StoredAnalysis(world), autonomous: false, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
    }

    // Guide verbs pass no agent argument, so only the caller identity turns the check on.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStepStagedWithNoAgentArgumentIsCheckedWhenTheCallerCameInOverMcp(bool overMcp)
    {
        var world = BaseWorld();
        var draft = "guide-route-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Guide route"),
            overMcp ? TestActors.McpAs("lane/agent/session") : TestActors.Person).Succeeded);
        var approval = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.WfiAnalysisOperationKinds.AddRefEvaluations, target: world.LampA,
            after: JsonSerializer.SerializeToElement(new { }));
        var step = new ProposalCommands.ComposeStep(null, "guide-route", (_, _) => (JsonSerializer.SerializeToElement(new { }), [approval]));

        var result = ProjectStoreCommand.Run(world.Path, Version, (database, project) =>
        {
            var staged = ProposalCommands.ComposeStepsIntoDraft(database, project, draft, [step],
                overMcp ? TestActors.McpAs("lane/agent/session") : TestActors.Person);
            return staged.Succeeded ? CommandOutcome<object>.Success(staged.Value!) : CommandOutcome<object>.Refused(staged.Refusal!);
        });

        if (overMcp) Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
        else Assert.NotEqual(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
    }

    [Fact]
    public void TheTypedDecisionVerbRefusesAutonomousAndAgentCalls()
    {
        var world = BaseWorld();
        var draft = "typed-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, draft, "Typed"), TestActors.Person).Succeeded);

        var autonomous = ProposalCommands.ComposeEditAnalysisDecision(
            new(world.Path, Version, draft, StoredAnalysis(world), Autonomous: true), TestActors.Person);
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, autonomous.Refusal?.Code);

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
            ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world)), TestActors.Agent).Refusal?.Code);
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
            ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world)), TestActors.McpAs("lane/agent/session")).Refusal?.Code);
        Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, draft, StoredAnalysis(world)), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ImportingAForgedApprovalsRowStagesNothingForItWhoeverImports()
    {
        var world = ApprovedWorld();
        var folder = Path.Combine(world.Folder, "items");
        var exported = SIL.Motif.Commands.Records.RecordExportCommand.Run(new(world.Path, folder, Kind: "lists/item", All: true), TestActors.Person);
        Assert.True(exported.Succeeded, exported.Refusal?.Message);
        var source = Directory.GetFiles(folder).Single(path => File.ReadAllText(path).Contains("custom-CmPossibility-MotifApprovals"));
        var single = Path.Combine(world.Folder, "source.fw.md");
        var text = File.ReadAllText(source);
        var edited = text.Replace(world.LampA.ToGuid().ToString("D"), world.LampB.ToGuid().ToString("D"))
            .Replace("    en: \"Test\"\n", "    en: \"Test renamed\"\n");
        Assert.NotEqual(text, edited);
        File.WriteAllText(single, edited);

        using var guide = GuideCitation.Enter(["GDR-1"]);
        foreach (var who in new[] { "person", "autonomous", "mcp" })
        {
            var imported = SIL.Motif.Commands.Records.RecordImportCommand.Run(
                new RecordImportRequest(world.Path, single, DraftName: who + "-draft", Autonomous: who == "autonomous"),
                who == "mcp" ? TestActors.McpAs("lane/agent/session") : TestActors.Person);

            Assert.True(imported.Succeeded, who + ": " + imported.Refusal?.Code + ": " + imported.Refusal?.Message);
            var kinds = JsonSerializer.Serialize(imported.Value!.OperationsByKind);
            var refusals = JsonSerializer.Serialize(imported.Value.RefusalsByCode);
            Assert.False(kinds.Contains("customField/setString", StringComparison.Ordinal), who + ": " + kinds);
            Assert.True(refusals.Contains("record-import.change-refused", StringComparison.Ordinal), who + ": " + refusals);
            Assert.True(kinds.Contains("setName", StringComparison.Ordinal), who + ": " + kinds);
        }
    }

    [Fact]
    public void AnAgentsComposedWriteToTheApprovalsFieldOrAnApprovalOperationIsRefusedByEffect()
    {
        var write = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field = "MotifApprovals", ws = "en", text = "forged" }));
        var other = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field = "Other", ws = "en", text = "fine" }));

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([write])?.Code);
        Assert.Null(ProposalCommands.AgentApprovalRefusal([other]));
    }

    private static string Misspelled(World world) => JsonSerializer.Serialize(new
    {
        decision = "misspelled", wordform = world.LampWordform.Value,
        intendedForm = new { form = "lampe", writingSystem = "en" }, note = "typo",
    });

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnAutonomousCallCannotMarkAWordformMisspelledOnAnyRoute(string route)
    {
        var world = BaseWorld();

        var result = Run(route, world, DecisionVerb, Misspelled(world), autonomous: true, TestActors.Agent);

        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, result.Refusal?.Code);
    }

    [Fact]
    public void ACallThatCameInOverMcpCannotMarkAWordformMisspelled()
    {
        var world = BaseWorld();

        var result = Run("batch", world, DecisionVerb, Misspelled(world), autonomous: false, TestActors.Mcp);

        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, result.Refusal?.Code);
    }

    [Fact]
    public void APersonStillMarksAWordformMisspelled()
    {
        var world = BaseWorld();

        var result = Run("intent", world, DecisionVerb, Misspelled(world), autonomous: false, TestActors.Person);

        Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
    }

    [Theory]
    [InlineData(SIL.Motif.Runner.Operations.WfiWordformSpellingStatusOperationKinds.SetSpellingStatus)]
    [InlineData(SIL.Motif.Runner.Operations.WfiWordformSpellingStatusOperationKinds.ClearSpellingStatus)]
    public void AnAgentsSpellingStatusOperationIsRefusedByKindWithItsOwnCode(string kind)
    {
        var operation = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), kind,
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { value = 2 }));

        var refusal = ProposalCommands.AgentApprovalRefusal([operation]);

        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, refusal?.Code);
        Assert.Contains("wordform dispose", refusal!.Message);
    }

    [Fact]
    public void AnAgentsAssistantAnswerMisspelledStaysAllowed()
    {
        // An Answer records the assistant's Agent Approval in the Motif store; it writes no spelling status.
        var answer = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Contract.Model.AnswerOperations.RecordKind, target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { word = "lamp", decision = "misspelled", by = "assistant" }));

        Assert.Null(ProposalCommands.AgentApprovalRefusal([answer]));
    }

    [Fact]
    public void AnAgentCannotDuplicateAPersonsApprovalIntoItsOwnProposal()
    {
        var world = BaseWorld();
        var created = ProposalCommands.New(new(world.Path, Version, "person-p", "Person"), TestActors.Person);
        Assert.True(created.Succeeded);
        Assert.True(ProposalTexts.SetRationale(new SetRationaleRequest(world.Path, Version, created.Value!.ProposalId, "A person approves lamp.")).Succeeded);
        Assert.True(ProposalCommands.ComposeEditAnalysisDecision(new(world.Path, Version, "person-p", StoredAnalysis(world)), TestActors.Person).Succeeded);
        var finalized = DraftRationale.Finalize(new FinalizeRequest(world.Path, Version, "person-p"));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var id = finalized.Value!.ProposalId;

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly,
            ProposalCommands.Reopen(new ReopenRequest(world.Path, Version, "agent-reopen", id), TestActors.Agent).Refusal?.Code);
    }

    [Fact]
    public void AnAgentCannotCopyAPersonsAnswerButMayCopyItsOwn()
    {
        static SIL.Motif.Contract.Model.OperationEnvelope Answer(string by) => new(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Contract.Model.AnswerOperations.RecordKind, target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { word = "lamp", decision = "approve", by }));
        var forgedField = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field = "MotifApprovals", ws = "en", text = "forged" }));

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([Answer("person")])?.Code);
        Assert.Null(ProposalCommands.AgentApprovalRefusal([Answer("assistant")]));
        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([forgedField])?.Code);
    }

    [Theory]
    [InlineData("MotifApprovals")]
    [InlineData("motifapprovals")]
    [InlineData("MOTIFAPPROVALS")]
    [InlineData("Custom-MotifApprovals")]
    public void TheApprovalsFieldNameIsMatchedWithoutCase(string field)
    {
        var write = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "customField/setString",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            after: JsonSerializer.SerializeToElement(new { field, ws = "en", text = "forged" }));

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([write])?.Code);
    }

    [Fact]
    public void AnAgentCannotClearAPersonsOccurrenceApproval()
    {
        var clear = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(),
            SIL.Motif.Runner.Operations.ScriptureApprovalOperationKinds.Clear, target: SIL.Motif.Contract.Ids.CanonicalId.Mint());

        Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, ProposalCommands.AgentApprovalRefusal([clear])?.Code);
    }

    [Fact]
    public void AnApprovalsSubItemIsRecognisedByOperationKindNotByItsDescription()
    {
        // A rename of any item is not an approval write, whatever the item's Description says.
        var rename = new SIL.Motif.Contract.Model.OperationEnvelope(SIL.Motif.Contract.Ids.CanonicalId.Mint(), "lists/item/setName",
            target: SIL.Motif.Contract.Ids.CanonicalId.Mint(), after: JsonSerializer.SerializeToElement(new { ws = "en", text = "x" }));

        Assert.Null(ProposalCommands.AgentApprovalRefusal([rename]));
    }

    [Theory]
    [InlineData("compose", true)]
    [InlineData("batch", true)]
    [InlineData("intent", true)]
    [InlineData("intent", false)]
    public void AnAgentsClearOfAnOccurrenceApprovalIsRefusedOnEveryRouteAndAPersonsIsNot(string route, bool autonomous)
    {
        var world = ApprovedWorld();
        var clear = JsonSerializer.Serialize(new { source = "WEB", anchor = "MAT 1:1#2", action = "Clear" });

        var result = Run(route, world, OccurrenceVerb, clear, autonomous, autonomous ? TestActors.Agent : TestActors.Person);

        if (autonomous) Assert.Equal(RefusalCodes.ComposeApprovePersonOnly, result.Refusal?.Code);
        else Assert.True(result.Succeeded, result.Refusal?.Code + ": " + result.Refusal?.Message);
    }
}
