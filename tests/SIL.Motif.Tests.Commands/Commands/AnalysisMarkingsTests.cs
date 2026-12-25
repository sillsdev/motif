using System.Text.Json;
using System.Text.Json.Nodes;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host.Analysis;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Corpus;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Parser;
using SIL.Motif.Host.Store;
using SIL.Motif.Host;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class AnalysisMarkingsTests(
    PristineProjectFixture pristine,
    AnalysisMarkingsTests.SharedAnalysisFixture shared)
    : IClassFixture<AnalysisMarkingsTests.SharedAnalysisFixture>
{
    public sealed class SharedAnalysisFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-analysis-markings-shared-");
        private readonly List<string> _workDirs = [];
        private SnapshotTemplate? _base;
        private SnapshotTemplate? _singleAnalysis;

        internal Scenario RestoreBase(PristineProjectFixture pristine)
        {
            _base ??= BuildSnapshot(pristine, "base", "base-word", (_, _, _, _) => (Guid.Empty, Guid.Empty));
            return Restore(_base);
        }

        internal (Scenario Scenario, Guid AnalysisId) RestoreSingleAnalysis(PristineProjectFixture pristine)
        {
            _singleAnalysis ??= BuildSnapshot(pristine, "single-analysis", "single-word",
                (cache, wordformId, _, _) => (AddBareAnalysis(cache, wordformId), Guid.Empty));
            var scenario = Restore(_singleAnalysis);
            return (scenario, _singleAnalysis.AnalysisId);
        }

        internal (Scenario Scenario, Guid AnalysisId) BuildBundledAnalysis(PristineProjectFixture pristine)
        {
            var built = BuildInWorkDir(pristine, "bundled-work", "remove-changed-reading",
                (cache, wordformId, _, msaId) =>
                {
                    var analysis = AddBundledAnalysis(cache, wordformId, pristine.Seed.FirstLexemeFormId, msaId);
                    return (analysis.Guid, Guid.Empty);
                });
            return (built.Scenario, built.AnalysisId);
        }

        internal (Scenario Scenario, Guid AnalysisId, Guid TextId) BuildBulkAnalysis(PristineProjectFixture pristine)
        {
            var built = BuildInWorkDir(pristine, "bulk-work", "remove-bulk",
                (cache, wordformId, word, msaId) =>
                {
                    var analysis = AddBundledAnalysis(cache, wordformId, pristine.Seed.FirstLexemeFormId, msaId);
                    var text = cache.ServiceLocator.GetInstance<ITextFactory>().Create();
                    text.ContentsOA = cache.ServiceLocator.GetInstance<IStTextFactory>().Create();
                    var paragraph = cache.ServiceLocator.GetInstance<IStTxtParaFactory>().Create();
                    text.ContentsOA.ParagraphsOS.Add(paragraph);
                    paragraph.Contents = TsStringUtils.MakeString(word, cache.DefaultVernWs);
                    paragraph.SegmentsOS[0].AnalysesRS.Add(analysis);
                    return (analysis.Guid, text.Guid);
                });
            return (built.Scenario, built.AnalysisId, built.TextId);
        }

        internal (Scenario Scenario, string[] AnalysisIds) BuildGroupAnalysis(PristineProjectFixture pristine)
        {
            var analysisIds = new List<string>();
            var built = BuildInWorkDir(pristine, "group-work", "stamp-group",
                (cache, wordformId, _, _) =>
                {
                    for (var i = 0; i < 2; i++)
                        analysisIds.Add(CanonicalId.FromGuid(AddBareAnalysis(cache, wordformId)).Value);
                    return (Guid.Empty, Guid.Empty);
                });
            return (built.Scenario, analysisIds.ToArray());
        }

        private static Guid AddBareAnalysis(LcmCache cache, Guid wordformId)
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            return analysis.Guid;
        }

        private static IWfiAnalysis AddBundledAnalysis(LcmCache cache, Guid wordformId, Guid formId, Guid msaId)
        {
            var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>().GetObject(wordformId);
            var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisFactory>().Create();
            wordform.AnalysesOC.Add(analysis);
            var bundle = cache.ServiceLocator.GetInstance<IWfiMorphBundleFactory>().Create();
            analysis.MorphBundlesOS.Add(bundle);
            bundle.MorphRA = cache.ServiceLocator.GetInstance<IMoFormRepository>().GetObject(formId);
            bundle.MsaRA = cache.ServiceLocator.GetInstance<IMoMorphSynAnalysisRepository>().GetObject(msaId);
            return analysis;
        }

        private SnapshotTemplate BuildSnapshot(
            PristineProjectFixture pristine,
            string name,
            string word,
            Func<LcmCache, Guid, string, Guid, (Guid AnalysisId, Guid TextId)> seed)
        {
            var workDir = Path.Combine(_root, name + "-work");
            var snapshotDir = Path.Combine(_root, name + "-snapshot");
            _workDirs.Add(workDir);
            try
            {
                var built = BuildInWorkDir(pristine, name + "-work", word, seed);
                SnapshotDirectoryAtomic(workDir, built.Scenario.Path, snapshotDir);
                return new SnapshotTemplate(workDir, snapshotDir, built.Scenario, built.AnalysisId);
            }
            catch
            {
                QuiesceAndTryDeleteWorkDir(workDir);
                TryDeleteDirectory(snapshotDir);
                throw;
            }
        }

        private BuiltScenario BuildInWorkDir(
            PristineProjectFixture pristine,
            string workName,
            string word,
            Func<LcmCache, Guid, string, Guid, (Guid AnalysisId, Guid TextId)> seed)
        {
            var workDir = Path.Combine(_root, workName);
            if (!_workDirs.Contains(workDir)) _workDirs.Add(workDir);
            QuiesceAndTryDeleteWorkDir(workDir);

            string copiedPath;
            Guid wordformId = Guid.Empty;
            Guid msaId = Guid.Empty;
            Guid analysisId = Guid.Empty;
            Guid textId = Guid.Empty;
            using (var cache = pristine.NewScratch())
            {
                var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>()
                    .GetObject(pristine.Seed.FirstEntryId);
                msaId = entry.MorphoSyntaxAnalysesOC.First().Guid;
                NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                {
                    wordformId = cache.ServiceLocator.GetInstance<IWfiWordformFactory>()
                        .Create(TsStringUtils.MakeString(word, cache.DefaultVernWs)).Guid;
                    (analysisId, textId) = seed(cache, wordformId, word, msaId);
                });
                copiedPath = cache.ProjectId.Path;
                new FwDataProjectLoader().SavePrivate(cache);
            }

            var copiedDir = Path.GetDirectoryName(copiedPath)!;
            CopyDirectory(copiedDir, workDir);
            var path = Path.Combine(workDir, Path.GetFileName(copiedPath));
            var baselineRoot = Path.Combine(workDir, "baselines");
            Directory.CreateDirectory(baselineRoot);
            Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), baselineRoot).Succeeded);
            var token = CurrentBaseline(path).Baseline.Token;
            var scenario = new Scenario(path, word, CanonicalId.FromGuid(wordformId).Value,
                pristine.Seed.FirstLexemeFormId.ToString("D"), msaId.ToString("D"), token);
            return new BuiltScenario(scenario, analysisId, textId);
        }

        private static Scenario Restore(SnapshotTemplate template)
        {
            var path = RestoreDirectory(template.SnapshotDir, template.WorkDir);
            return template.Scenario with { Path = path };
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = StorePathFor(fwDataPath);
            StoreFiles.Quiesce(storePath);
            if (File.Exists(storePath))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            TryDeleteDirectory(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                TryDeleteDirectory(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir)
        {
            var fwDataName = Path.GetFileName(Directory.GetFiles(snapshotDir, "*.fwdata").Single());
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = StorePathFor(workFwDataPath);
            TryQuiesce(workStorePath);
            if (Directory.Exists(workDir))
            {
                QuiesceAllDatabases(workDir);
                Directory.Delete(workDir, recursive: true);
            }
            TryDeleteOrphanSidecars(workStorePath);
            CopyDirectory(snapshotDir, workDir);
            return workFwDataPath;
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

        private static void QuiesceAllDatabases(string directory)
        {
            try
            {
                foreach (var fwData in Directory.EnumerateFiles(directory, "*.fwdata", SearchOption.AllDirectories))
                    TryQuiesce(StorePathFor(fwData));
                foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                    TryQuiesce(db);
                foreach (var db in Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories))
                    TryQuiesce(db);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryQuiesce(string storePath)
        {
            try { StoreFiles.Quiesce(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void TryDeleteOrphanSidecars(string storePath)
        {
            try { StoreFiles.DeleteOrphanSidecars(storePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void QuiesceAndTryDeleteWorkDir(string workDir)
        {
            if (!Directory.Exists(workDir)) return;
            QuiesceAllDatabases(workDir);
            TryDeleteDirectory(workDir);
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            foreach (var workDir in _workDirs)
                QuiesceAndTryDeleteWorkDir(workDir);
            QuiesceAndTryDeleteWorkDir(_root);
        }

        private sealed record BuiltScenario(Scenario Scenario, Guid AnalysisId, Guid TextId);
        private sealed record SnapshotTemplate(string WorkDir, string SnapshotDir, Scenario Scenario, Guid AnalysisId);
    }

    [Fact]
    public void PendingChangeSnapshotCanDriveRedoThroughThePutCommand()
    {
        var scenario = shared.RestoreBase(pristine);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var intent = new ChangeIntent("redo-spelling", "incorrect-spelling", scenario.WordformId,
            scenario.Word);

        var staged = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            initial.Revision, intent), TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var reloaded = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion));
        Assert.True(reloaded.Succeeded, reloaded.Refusal?.Message);
        var recordedIntent = Assert.Single(reloaded.Value!.Changes).StagingIntent;
        Assert.Equal(intent, recordedIntent);
        var removed = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            reloaded.Value.Revision, intent.ChangeId), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var redone = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            removed.Value!.Revision, recordedIntent!), TestActors.Person);

        Assert.True(redone.Succeeded, redone.Refusal?.Message);
        var restored = Assert.Single(redone.Value!.Changes);
        Assert.Equal(intent.ChangeId, restored.ChangeId);
        Assert.Equal(intent.Kind, restored.Kind);
        Assert.Equal(intent.WordformId, restored.WordformId);
        Assert.Equal(intent.Word, restored.Word);
    }

    [Fact]
    public void DeleteAnalysisProposal_RoundTripsThroughSerializationAndContractParsing()
    {
        var proposalId = CanonicalId.Mint().Value;
        var operationId = CanonicalId.Mint().Value;
        var target = CanonicalId.Mint().Value;
        var draft = new DraftDocument
        {
            ProposalId = proposalId,
            ContractVersions = new Dictionary<string, string> { ["analysis"] = "1.0" },
            Operations =
            [
                new DraftOperation
                {
                    OperationId = operationId,
                    Kind = "analysis/wfiAnalysis/delete",
                    Target = target,
                },
            ],
        };

        var firstRead = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var parsedOperation = Assert.Single(firstRead.Operations);
        var roundTrip = ProposalCommands.BuildProposalJson(new DraftDocument
        {
            ProposalId = firstRead.ProposalId.Value,
            ContractVersions = new Dictionary<string, string>(firstRead.ContractVersions),
            Requires = firstRead.Requires.Select(item => item.Value).ToList(),
            Operations = firstRead.Operations.Select(operation => new DraftOperation
            {
                OperationId = operation.OperationId.Value,
                Kind = operation.Kind,
                Target = operation.Target?.Value,
                After = operation.After is { } after
                    ? after.EnumerateObject().ToDictionary(property => property.Name,
                        property => property.Value.Clone(), StringComparer.Ordinal)
                    : new Dictionary<string, JsonElement>(StringComparer.Ordinal),
            }).ToList(),
        });
        var secondRead = ProposalJsonParser.Parse(roundTrip);
        var deletion = Assert.Single(secondRead.Operations);

        Assert.Equal("analysis/wfiAnalysis/delete", deletion.Kind);
        Assert.Equal(operationId, deletion.OperationId.Value);
        Assert.Equal(target, deletion.Target!.Value.Value);
        Assert.Equal(JsonValueKind.Object, deletion.After!.Value.ValueKind);
        Assert.Empty(deletion.After.Value.EnumerateObject());
    }

    [Fact]
    public void RemoveAnalysisNoLongerFitsAfterItsReadingChanges()
    {
        var (scenario, analysisId) = shared.BuildBundledAnalysis(pristine);
        AssertStoredAnalysisInCurrentBaseline(scenario, analysisId);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var staged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, CanonicalId.Mint().Value, scenario.WordformId, scenario.Word,
            CanonicalId.FromGuid(analysisId).Value), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var stagedChange = Assert.Single(staged.Value!.Changes);
        Assert.Equal(ChangeFitStatus.Fits, Assert.Single(staged.Value.FitSummary).Status);

        using (var cache = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var analysis = cache.ServiceLocator.GetInstance<IWfiAnalysisRepository>().GetObject(analysisId);
                analysis.MorphBundlesOS[0].MorphRA = cache.ServiceLocator.GetInstance<IMoFormRepository>()
                    .GetObject(pristine.Seed.SecondLexemeFormId);
            });
            new FwDataProjectLoader().Save(cache);
        }
        File.SetLastWriteTimeUtc(scenario.Path, File.GetLastWriteTimeUtc(scenario.Path).AddMinutes(1));

        var changed = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion));

        Assert.True(changed.Succeeded, changed.Refusal?.Message);
        Assert.Equal(ChangeFitStatus.NoLongerFits, Assert.Single(changed.Value!.FitSummary).Status);
        Assert.Contains("changed its reading", Assert.Single(changed.Value.FitSummary).Reasons[0],
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(stagedChange.ChangeId, Assert.Single(changed.Value.Changes).ChangeId);
    }

    [Fact]
    public void RemoveAnalysisDeduplicatesSelectionAndCollectsEveryAnalysisUsedByAText()
    {
        var (scenario, analysisId, textId) = shared.BuildBulkAnalysis(pristine);
        AssertStoredAnalysisInCurrentBaseline(scenario, analysisId);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var duplicateIds = new[] { CanonicalId.FromGuid(analysisId).Value, CanonicalId.FromGuid(analysisId).Value };

        var selected = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, AnalysisIds: duplicateIds), TestActors.Person);

        Assert.True(selected.Succeeded, selected.Refusal?.Message);
        Assert.Single(selected.Value!.Changes);
        Assert.Single(selected.Value.FitSummary);
        var undone = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            selected.Value.Revision, selected.Value.Changes[0].ChangeId), TestActors.Person);
        Assert.True(undone.Succeeded, undone.Refusal?.Message);

        var textRemoval = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            undone.Value!.Revision, TextId: textId), TestActors.Person);

        Assert.True(textRemoval.Succeeded, textRemoval.Refusal?.Message);
        Assert.Single(textRemoval.Value!.Changes);
        Assert.Single(textRemoval.Value.FitSummary);
    }

    private static readonly Actor McpActor = TestActors.McpAs("lane/agent/session");

    // The stagedByAgent stamp of every provenance entry that carries a change id, keyed by that id.
    private static Dictionary<string, bool?> Stamps(string path)
    {
        using var database = OpenDatabase(path);
        var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        return stored["composerProvenance"]!.AsArray().Where(entry => entry!["changeId"] is not null)
            .ToDictionary(entry => entry!["changeId"]!.GetValue<string>(),
                entry => entry!["stagedByAgent"]?.GetValue<bool>());
    }

    private static Dictionary<string, (string? StagedBy, bool? StagedByAgent)> Authorship(string path)
    {
        using var database = OpenDatabase(path);
        var stored = JsonNode.Parse(new ProposalRepository(database).GetDraft(PendingChanges.DraftName).ProposalJson!)!;
        return stored["composerProvenance"]!.AsArray().Where(entry => entry!["changeId"] is not null)
            .ToDictionary(entry => entry!["changeId"]!.GetValue<string>(),
                entry => (entry!["stagedBy"]?.GetValue<string>(), entry["stagedByAgent"]?.GetValue<bool>()));
    }

    private static CommandOutcome<PendingChangesSnapshot> RemoveAs(string path, string changeId, Actor actor)
    {
        var revision = PendingChanges.Load(new PendingChangesRequest(path, ProductVersion)).Value!.Revision;
        return PendingChanges.Remove(new RemovePendingChangeRequest(path, ProductVersion, revision, changeId), actor);
    }

    [Fact]
    public void APersonsPutIsStampedAsPersonAndAnMcpCallerIsRefusedItsRemoval()
    {
        var scenario = shared.RestoreBase(pristine);
        var revision = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Revision;
        var changeId = CanonicalId.Mint().Value;
        var staged = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion, revision,
            new ChangeIntent(changeId, "incorrect-spelling", scenario.WordformId, scenario.Word)), TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        Assert.False(Stamps(scenario.Path)[changeId]);
        var refused = RemoveAs(scenario.Path, changeId, McpActor);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(changeId, refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.Contains("Ask the person to remove it.", refused.Refusal.Message);
        Assert.DoesNotContain("--autonomous", refused.Refusal.Message);
        Assert.Single(PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Changes);
    }

    [Fact]
    public void AnMcpCallerRemovesItsOwnPutAnalysisRemoval()
    {
        var (scenario, analysisId) = shared.RestoreSingleAnalysis(pristine);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;
        var changeId = CanonicalId.Mint().Value;
        var staged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, changeId, scenario.WordformId, scenario.Word, CanonicalId.FromGuid(analysisId).Value), McpActor);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);

        Assert.True(Stamps(scenario.Path)[changeId]);
        var removed = RemoveAs(scenario.Path, changeId, McpActor);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Empty(removed.Value!.Changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RemoveAnalysisBySelectionStampsWhoStagedIt(bool byAgent)
    {
        var (scenario, analysisId) = shared.RestoreSingleAnalysis(pristine);
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;

        var staged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, AnalysisIds: [CanonicalId.FromGuid(analysisId).Value]), byAgent ? McpActor : TestActors.Person);

        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        var change = Assert.Single(staged.Value!.Changes);
        Assert.Equal(byAgent, Stamps(scenario.Path)[change.ChangeId]);
    }

    [Fact]
    public void AnMcpCallerIsRefusedAGroupWithAPersonsMemberAndNothingIsRemoved()
    {
        var (scenario, analysisIds) = shared.BuildGroupAnalysis(pristine);
        var groupId = CanonicalId.Mint().Value;
        foreach (var analysisId in analysisIds)
        {
            var revision = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Revision;
            var staged = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion, revision,
                new ChangeIntent(CanonicalId.Mint().Value, AnalysisChangeKinds.RemoveAnalysis, scenario.WordformId,
                    scenario.Word, StoredAnalysisId: analysisId) { GroupId = groupId }), McpActor);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
        }
        var changes = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Changes;
        Assert.Equal(2, changes.Count);
        Assert.All(changes, change => Assert.Equal(groupId, change.GroupId));
        Assert.All(Stamps(scenario.Path).Values, stamp => Assert.True(stamp));

        var personsChange = changes[0].ChangeId;
        using (var database = OpenDatabase(scenario.Path))
        {
            var repository = new ProposalRepository(database);
            var stored = JsonNode.Parse(repository.GetDraft(PendingChanges.DraftName).ProposalJson!)!;
            foreach (var entry in stored["composerProvenance"]!.AsArray())
                if (entry!["changeId"]?.GetValue<string>() == personsChange)
                    entry.AsObject()["stagedByAgent"] = false;
            repository.SaveDraft(PendingChanges.DraftName, stored.ToJsonString());
        }

        var refused = RemoveAs(scenario.Path, groupId, McpActor);

        Assert.Equal(RefusalCodes.AgentHumanOnly, refused.Refusal?.Code);
        Assert.Equal(personsChange, refused.Refusal!.Facts[RefusalFactNames.PersonChangeIds]);
        Assert.Equal(2, PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!.Changes.Count);
        var byPerson = RemoveAs(scenario.Path, groupId, TestActors.Person);
        Assert.True(byPerson.Succeeded, byPerson.Refusal?.Message);
        Assert.Empty(byPerson.Value!.Changes);
    }

    [Fact]
    public void ExplicitActorControlsAuthorshipAcrossPendingChangeOperations()
    {
        var (scenario, analysisId) = shared.RestoreSingleAnalysis(pristine);
        var explicitAgent = TestActors.McpAs("explicit-agent");
        var explicitPerson = TestActors.PersonAs("explicit-person");
        var initial = PendingChanges.Load(new PendingChangesRequest(scenario.Path, ProductVersion)).Value!;

        var agentSpellingRefused = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            initial.Revision, new ChangeIntent("agent-spelling", "incorrect-spelling", scenario.WordformId, scenario.Word)),
            explicitAgent);
        Assert.Equal(RefusalCodes.ComposeSpellingPersonOnly, agentSpellingRefused.Refusal?.Code);

        var agentRemovalId = CanonicalId.Mint().Value;
        var agentStaged = PendingChanges.RemoveAnalysis(new RemoveAnalysisRequest(scenario.Path, ProductVersion,
            initial.Revision, agentRemovalId, scenario.WordformId, scenario.Word, CanonicalId.FromGuid(analysisId).Value),
            explicitAgent);
        Assert.True(agentStaged.Succeeded, agentStaged.Refusal?.Message);
        Assert.Equal((explicitAgent.Identity, true), Authorship(scenario.Path)[agentRemovalId]);

        var personSpellingId = CanonicalId.Mint().Value;
        var personStaged = PendingChanges.Put(new PutPendingChangeRequest(scenario.Path, ProductVersion,
            agentStaged.Value!.Revision, new ChangeIntent(personSpellingId, "incorrect-spelling", scenario.WordformId, scenario.Word)),
            explicitPerson);
        Assert.True(personStaged.Succeeded, personStaged.Refusal?.Message);
        Assert.Equal((explicitPerson.Identity, false), Authorship(scenario.Path)[personSpellingId]);

        // Bulk --all-agent-staged as explicit person keeps person changes.
        var bulkByPerson = PendingChanges.Remove(new RemovePendingChangeRequest(scenario.Path, ProductVersion,
            personStaged.Value!.Revision, AllAgentStaged: true), explicitPerson);
        Assert.True(bulkByPerson.Succeeded, bulkByPerson.Refusal?.Message);
        Assert.DoesNotContain(bulkByPerson.Value!.Changes, change => change.ChangeId == agentRemovalId);
        Assert.Contains(bulkByPerson.Value.Changes, change => change.ChangeId == personSpellingId);

        var refusedPersonRemove = RemoveAs(scenario.Path, personSpellingId, explicitAgent);
        Assert.Equal(RefusalCodes.AgentHumanOnly, refusedPersonRemove.Refusal?.Code);

        var allowedPersonRemove = RemoveAs(scenario.Path, personSpellingId, explicitPerson);
        Assert.True(allowedPersonRemove.Succeeded, allowedPersonRemove.Refusal?.Message);
    }

    private static void AssertStoredAnalysisInCurrentBaseline(Scenario scenario, Guid analysisId)
    {
        using (var source = new FwDataProjectLoader().LoadPrivateCache(scenario.Path))
        {
            var sourceWordform = source.ServiceLocator.GetInstance<IWfiWordformRepository>()
                .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
            Assert.True(sourceWordform.AnalysesOC.Any(item => item.Guid == analysisId),
                $"Source analyses: {string.Join(",", sourceWordform.AnalysesOC.Select(item => item.Guid))}; " +
                $"expected {analysisId}.");
        }
        using var database = OpenDatabase(scenario.Path);
        var fullPath = Path.GetFullPath(scenario.Path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        var baseline = new BaselineRepository(database).GetCurrent(ProjectWorkspaceKey.Compute(project))!;
        using var cache = new FwDataProjectLoader().LoadPrivateCache(baseline.FwDataPath);
        var wordform = cache.ServiceLocator.GetInstance<IWfiWordformRepository>()
            .GetObject(CanonicalId.Parse(scenario.WordformId).ToGuid());
        Assert.True(wordform.AnalysesOC.Any(item => item.Guid == analysisId),
            $"Baseline analyses: {string.Join(",", wordform.AnalysesOC.Select(item => item.Guid))}; " +
            $"expected {analysisId}.");
        Assert.Equal(analysisId, CanonicalId.Parse(CanonicalId.FromGuid(analysisId).Value).ToGuid());
    }

    private static CurrentBaselineTextWords CurrentBaseline(string path)
    {
        using var database = OpenDatabase(path);
        var fullPath = Path.GetFullPath(path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        return new BaselineRepository(database).GetCurrentTextWords(
            ProjectWorkspaceKey.Compute(project), []) ?? throw new InvalidOperationException("No current Baseline.");
    }

    private static MotifDatabase OpenDatabase(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var project = new ProjectLocator(fullPath, Path.GetFileNameWithoutExtension(fullPath));
        return MotifDatabase.OpenOwned(ProjectDatabaseCatalog.DatabasePathFor(project), project,
            MotifSchema.CurrentSchema, new Version(1, 0));
    }

    private static string ProductVersion => MotifProductVersion.CurrentText;

    internal sealed record Scenario(string Path, string Word, string WordformId, string FormId, string MsaId,
        BaselineToken BaselineToken);
}
