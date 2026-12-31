using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Generator;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class PhonologicalRuleOrderConformanceTests(
    PhonologicalRuleOrderConformanceTests.RejectTemplate rejectTemplate)
    : IClassFixture<PhonologicalRuleOrderConformanceTests.RejectTemplate>
{
    private const string Version = "1.0";
    private const string DraftName = "research-rule-order";
    private const string CreateRuleKind = "grammar/phPhonData/createPhonRules";
    private const string PhonologicalRuleVerb = "compose-author-phonological-rule";

    public sealed class RejectTemplate : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-rule-order-reject-");
        private readonly string _pristineDir;
        private readonly string _boundWorkDir;
        private readonly string _boundSnapshotDir;
        private readonly string _boundaryWorkDir;
        private readonly string _fwDataName;
        private readonly Dictionary<string, (string SnapshotDir, Guid StrayGuid)> _boundarySnapshots =
            new(StringComparer.Ordinal);
        private bool _boundDirty;

        internal string Path { get; }
        internal string FixtureRoot { get; }
        internal IReadOnlyDictionary<string, string> Ids { get; }
        internal string[] SourceIntents { get; }
        internal byte[] ProjectHash { get; }
        internal string DraftJson { get; }

        public RejectTemplate(PristineProjectFixture pristine)
        {
            Directory.CreateDirectory(_root);
            _pristineDir = System.IO.Path.Combine(_root, "pristine");
            _boundWorkDir = System.IO.Path.Combine(_root, "bound-work");
            _boundSnapshotDir = System.IO.Path.Combine(_root, "bound-snapshot");
            _boundaryWorkDir = System.IO.Path.Combine(_root, "boundary-work");

            var copyPath = pristine.CopyProjectFile();
            _fwDataName = System.IO.Path.GetFileName(copyPath);
            CopyDirectory(System.IO.Path.GetDirectoryName(copyPath)!, _pristineDir);
            CopyDirectory(_pristineDir, _boundWorkDir);

            Path = System.IO.Path.Combine(_boundWorkDir, _fwDataName);
            Assert.True(ProposalCommands.New(new(Path, Version, DraftName, "Reject invalid rule labels"), TestActors.Person).Succeeded);
            FixtureRoot = System.IO.Path.Combine(RepoPaths.FindRepoRoot(), "tests", "conformance", "phonological-rule-order");
            Ids = BindSyntheticInventory(Path, FixtureRoot);
            SourceIntents = File.ReadAllLines(System.IO.Path.Combine(FixtureRoot, "intents.jsonl"));
            ProjectHash = SHA256.HashData(File.ReadAllBytes(Path));
            DraftJson = JsonSerializer.Serialize(LoadDraft(Path, DraftName));
            SnapshotDirectoryAtomic(_boundWorkDir, Path, _boundSnapshotDir);
            using var live = new FwDataProjectLoader().LoadScratchCopy(Path);
            Assert.Empty(live.LangProject.PhonologicalDataOA.PhonRulesOS);
        }

        internal string GetCleanRejectPath()
        {
            if (_boundDirty)
            {
                RestoreDirectory(_boundSnapshotDir, _boundWorkDir, Path);
                _boundDirty = false;
            }
            return Path;
        }

        internal string RestoreBound()
        {
            RestoreDirectory(_boundSnapshotDir, _boundWorkDir, Path);
            _boundDirty = true;
            return Path;
        }

        internal (string Path, Guid StrayGuid) RestoreBoundary(
            string representation, bool includeReserved, bool includeStray)
        {
            var token = representation == "#" ? "word" : "morph";
            var key = $"{token}-{(includeReserved ? 1 : 0)}-{(includeStray ? 1 : 0)}";
            var workPath = System.IO.Path.Combine(_boundaryWorkDir, _fwDataName);
            if (!_boundarySnapshots.TryGetValue(key, out var snapshot))
            {
                var snapshotDir = System.IO.Path.Combine(_root, "boundary-snap-" + key);
                var strayGuid = Guid.NewGuid();
                RestoreDirectory(_pristineDir, _boundaryWorkDir, workPath);
                var loader = new FwDataProjectLoader();
                var reservedGuid = representation == "#"
                    ? LangProjectTags.kguidPhRuleWordBdry
                    : LangProjectTags.kguidPhRuleMorphBdry;
                using (var liveLease = ProjectApplyLease.TryAcquire(workPath)!)
                using (var live = loader.LoadCacheForWrite(workPath, liveLease))
                {
                    if (includeReserved) AddStoredBoundaryMarker(live, reservedGuid, representation);
                    if (includeStray) AddStoredBoundaryMarker(live, strayGuid, representation);
                    loader.Save(live);
                }
                SnapshotDirectoryAtomic(_boundaryWorkDir, fwDataPath: null, snapshotDir);
                snapshot = (snapshotDir, strayGuid);
                _boundarySnapshots[key] = snapshot;
                return (workPath, strayGuid);
            }
            RestoreDirectory(snapshot.SnapshotDir, _boundaryWorkDir, workPath);
            return (workPath, snapshot.StrayGuid);
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = System.IO.Path.GetFullPath(fwDataPath);
            var project = new ProjectLocator(full, System.IO.Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string? fwDataPath, string targetDir)
        {
            if (fwDataPath is not null)
            {
                var storePath = StorePathFor(fwDataPath);
                TryQuiesce(storePath);
                if (File.Exists(storePath))
                    MotifDatabase.CheckpointHeldExclusively(storePath);
            }
            QuiesceDatabasesUnder(sourceDir);
            var stagingDir = targetDir + ".staging";
            if (Directory.Exists(stagingDir))
            {
                QuiesceDatabasesUnder(stagingDir);
                Directory.Delete(stagingDir, recursive: true);
            }
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                if (Directory.Exists(targetDir))
                {
                    QuiesceDatabasesUnder(targetDir);
                    Directory.Delete(targetDir, recursive: true);
                }
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectoryWithQuiesce(stagingDir);
                throw;
            }
        }

        private static void RestoreDirectory(string snapshotDir, string workDir, string workFwDataPath)
        {
            var storePath = StorePathFor(workFwDataPath);
            TryQuiesce(storePath);
            if (Directory.Exists(workDir))
            {
                QuiesceDatabasesUnder(workDir);
                Directory.Delete(workDir, recursive: true);
            }
            TryDeleteOrphanSidecars(storePath);
            CopyDirectory(snapshotDir, workDir);
        }

        private static void CopyDirectory(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (var directory in Directory.GetDirectories(sourceDir, "*", SearchOption.AllDirectories))
                Directory.CreateDirectory(System.IO.Path.Combine(destDir,
                    System.IO.Path.GetRelativePath(sourceDir, directory)));
            foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".fwdata.lock", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = System.IO.Path.Combine(destDir,
                    System.IO.Path.GetRelativePath(sourceDir, file));
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(destination)!);
                File.Copy(file, destination, overwrite: true);
            }
        }

        private static void QuiesceDatabasesUnder(string directory)
        {
            if (!Directory.Exists(directory)) return;
            try
            {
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

        private static void TryDeleteDirectoryWithQuiesce(string path)
        {
            if (!Directory.Exists(path)) return;
            QuiesceDatabasesUnder(path);
            try { Directory.Delete(path, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            TryDeleteDirectoryWithQuiesce(_boundWorkDir);
            TryDeleteDirectoryWithQuiesce(_boundaryWorkDir);
            TryDeleteDirectoryWithQuiesce(_root);
        }
    }

    [Fact]
    public void BatchLabelsResolveRulePlacementAndDeclareDependencies()
    {
        var path = rejectTemplate.RestoreBound();
        const string sequentialDraftName = "research-rule-order-sequential";
        Assert.True(ProposalCommands.New(new(path, Version, sequentialDraftName, "Stage the same sound rules singly"), TestActors.Person).Succeeded);
        var fixtureRoot = rejectTemplate.FixtureRoot;
        var researchIds = rejectTemplate.Ids;
        var sequentialIds = BindSyntheticInventory(path, fixtureRoot, sequentialDraftName);
        var sourceIntents = rejectTemplate.SourceIntents;
        Assert.Equal(6, sourceIntents.Length);

        var entries = new JsonArray();
        for (var index = 0; index < sourceIntents.Length; index++)
        {
            var intent = JsonNode.Parse(ReplaceIds(sourceIntents[index], researchIds))!.AsObject();
            if (index == 0) intent["name"] = "R1 literal @r1 name";
            if (index > 0)
                intent["placement"] = new JsonObject { ["after"] = $"@r{index}" };
            entries.Add(new JsonObject
            {
                ["verb"] = "compose-author-phonological-rule",
                ["as"] = $"r{index + 1}",
                ["intent"] = intent,
            });
        }
        var json = new JsonObject { ["intents"] = entries }.ToJsonString();

        var batch = ProposalCommands.ComposeBatch(new(path, Version, DraftName, json), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var ruleCreates = batch.Value!.Intents.Select(result => Assert.Single(result.Operations,
            operation => operation.Kind == CreateRuleKind)).ToArray();
        Assert.Equal(6, ruleCreates.Length);
        var draft = ReadDraft(path);
        var storedRules = draft.Operations.Where(operation => operation.Kind == CreateRuleKind).ToArray();
        Assert.Equal(ruleCreates.Select(operation => operation.OperationId),
            storedRules.Select(operation => operation.OperationId));
        for (var index = 1; index < ruleCreates.Length; index++)
            Assert.Contains(storedRules[index].DependsOn,
                dependency => dependency == ruleCreates[index - 1].OperationId);

        var ruleProvenance = draft.ComposerProvenance.Where(provenance =>
            provenance.GetProperty("composer").GetString() == "AuthorPhonologicalRule").ToArray();
        Assert.Equal(6, ruleProvenance.Length);
        Assert.All(ruleProvenance, provenance => Assert.False(provenance.GetProperty("input").TryGetProperty("as", out _)));
        for (var index = 1; index < ruleProvenance.Length; index++)
            Assert.Equal(ruleCreates[index - 1].EntityId,
                ruleProvenance[index].GetProperty("input").GetProperty("placement").GetProperty("after").GetString());

        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var reversed = new Proposal(proposal.ContractVersions, proposal.ProposalId, proposal.Requires,
            proposal.Operations.Reverse().ToArray(), proposal.Extensions);
        using var dryRunScratch = DryRunScratch.Adopt(
            new FwDataProjectLoader().LoadScratchCopy(path), "labeled research-shaped rule order");
        var dryRun = ProposalDryRunner.Run(dryRunScratch, reversed);
        Assert.NotEmpty(dryRun.ExpectedEffects);
        Assert.Equal(ruleCreates.Select(operation => CanonicalId.Parse(operation.EntityId!).ToGuid()),
            dryRunScratch.PeekCache().LangProject.PhonologicalDataOA.PhonRulesOS.Select(rule => rule.Guid));
        Assert.Equal("R1 literal @r1 name", ruleProvenance[0].GetProperty("input").GetProperty("name").GetString());

        var sequentialRuleIds = new List<string>();
        foreach (var (sourceIntent, index) in sourceIntents.Select((intent, index) => (intent, index)))
        {
            var intent = JsonNode.Parse(ReplaceIds(sourceIntent, sequentialIds))!.AsObject();
            if (index == 0) intent["name"] = "R1 literal @r1 name";
            if (index > 0)
                intent["placement"] = new JsonObject { ["after"] = sequentialRuleIds[^1] };
            var composed = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, sequentialDraftName,
                "compose-author-phonological-rule", intent.ToJsonString()), TestActors.Person);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
            sequentialRuleIds.Add(Assert.Single(composed.Value!.Operations,
                operation => operation.Kind == CreateRuleKind).EntityId!);
        }
        Assert.Equal(Normalized(path, sequentialDraftName), Normalized(path, DraftName));
    }

    [Fact]
    public void TwentyOneCharacterLabelsResolveAndPrefixedDraftAnchorsKeepTheirDependencies()
    {
        var path = rejectTemplate.RestoreBound();
        var ids = rejectTemplate.Ids;
        var sourceIntents = rejectTemplate.SourceIntents;
        const string label = "abcdefghijklmnopqrstu";
        Assert.Equal(21, label.Length);

        var labeled = ProposalCommands.ComposeBatch(new(path, Version, DraftName, BatchJson(
            RuleBatchEntry(sourceIntents[0], ids, label),
            RuleBatchEntry(sourceIntents[1], ids, null, "@" + label))), TestActors.Person);

        Assert.True(labeled.Succeeded, labeled.Refusal?.Message);
        var firstTwoCreates = labeled.Value!.Intents.Select(result => Assert.Single(result.Operations,
            operation => operation.Kind == CreateRuleKind)).ToArray();
        var prefixedId = CanonicalId.FromGuid(CanonicalId.Parse(firstTwoCreates[1].EntityId!).ToGuid(),
            "@canonical/");
        var appended = ProposalCommands.ComposeBatch(new(path, Version, DraftName,
            BatchJson(RuleBatchEntry(sourceIntents[2], ids, null, prefixedId.Value))), TestActors.Person);

        Assert.True(appended.Succeeded, appended.Refusal?.Message);
        var thirdCreate = Assert.Single(appended.Value!.Intents[0].Operations,
            operation => operation.Kind == CreateRuleKind);
        var draft = ReadDraft(path);
        var storedThird = Assert.Single(draft.Operations,
            operation => operation.OperationId == thirdCreate.OperationId);
        Assert.Equal(prefixedId.Value, storedThird.Placement?.After);
        Assert.Contains(storedThird.DependsOn,
            dependency => dependency == firstTwoCreates[1].OperationId);
        using var thirdSourceIntent = JsonDocument.Parse(sourceIntents[2]);
        var thirdRuleName = thirdSourceIntent.RootElement.GetProperty("name").GetString();
        var thirdProvenance = Assert.Single(draft.ComposerProvenance, provenance =>
            provenance.GetProperty("composer").GetString() == "AuthorPhonologicalRule" &&
            provenance.GetProperty("input").GetProperty("name").GetString() == thirdRuleName);
        Assert.Equal(prefixedId.Value,
            thirdProvenance.GetProperty("input").GetProperty("placement").GetProperty("after").GetString());

        var allCreates = firstTwoCreates.Append(thirdCreate).ToArray();
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var reversed = new Proposal(proposal.ContractVersions, proposal.ProposalId, proposal.Requires,
            proposal.Operations.Reverse().ToArray(), proposal.Extensions);
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path),
            "prefixed Draft rule anchor replay");
        _ = ProposalDryRunner.Run(scratch, reversed);
        Assert.Equal(allCreates.Select(operation => CanonicalId.Parse(operation.EntityId!).ToGuid()),
            scratch.PeekCache().LangProject.PhonologicalDataOA.PhonRulesOS.Select(rule => rule.Guid));
    }

    [Theory]
    [InlineData("unknown", 1, "Placement after label '@missing' is not declared in this batch")]
    [InlineData("forward", 0, "Placement after label '@r2' is a forward reference")]
    [InlineData("duplicate", 1, "label 'r1' is already declared")]
    [InlineData("empty", 0, "'as' must be a label")]
    [InlineData("malformed", 0, "'as' must be a label")]
    [InlineData("long-label", 0, "'as' must be a label")]
    [InlineData("nonstring-as", 0, "'as' must be a label")]
    [InlineData("duplicate-as", 0, "an entry repeats a property")]
    [InlineData("case-sensitive", 1, "Placement after label '@R1' is not declared")]
    [InlineData("malformed-placement", 1, "label '@bad!' is malformed")]
    [InlineData("duplicate-placement", 1, "duplicate property 'after'")]
    [InlineData("duplicate-placement-object", 1, "duplicate property 'placement'")]
    [InlineData("phoneme-alias", 1, "is not a PhPhoneme")]
    [InlineData("missing-placement", 1, "requires declared placement")]
    public void BatchLabelsRejectInvalidShapesAndReferencesWithoutChangingTheDraftOrProject(
        string scenario, int failingIndex, string expectedMessage)
    {
        var path = rejectTemplate.GetCleanRejectPath();
        var ids = rejectTemplate.Ids;
        var intents = rejectTemplate.SourceIntents;
        var first = RuleBatchEntry(intents[0], ids, "r1");
        var second = RuleBatchEntry(intents[1], ids, "r2");
        string json;
        string failingVerb = PhonologicalRuleVerb;
        switch (scenario)
        {
            case "unknown":
                json = BatchJson(first, RuleBatchEntry(intents[1], ids, null, "@missing"));
                break;
            case "forward":
                json = BatchJson(RuleBatchEntry(intents[0], ids, "r1", "@r2"), second);
                break;
            case "duplicate":
                json = BatchJson(first, RuleBatchEntry(intents[1], ids, "r1"));
                break;
            case "empty":
                json = BatchJson(RuleBatchEntry(intents[0], ids, ""));
                break;
            case "malformed":
                json = BatchJson(RuleBatchEntry(intents[0], ids, "r1!"));
                break;
            case "long-label":
                json = BatchJson(RuleBatchEntry(intents[0], ids, "abcdefghijklmnopqrstuv"));
                break;
            case "nonstring-as":
                var nonstringIntent = ReplaceIds(intents[0], ids);
                json = "{\"intents\":[{\"verb\":\"" + PhonologicalRuleVerb +
                       "\",\"as\":1,\"intent\":" + nonstringIntent + "}]}" ;
                break;
            case "duplicate-as":
                var duplicateAsIntent = ReplaceIds(intents[0], ids);
                json = "{\"intents\":[{\"verb\":\"" + PhonologicalRuleVerb +
                       "\",\"as\":\"r1\",\"as\":\"r1\",\"intent\":" + duplicateAsIntent + "}]}" ;
                break;
            case "case-sensitive":
                json = BatchJson(first, RuleBatchEntry(intents[1], ids, null, "@R1"));
                break;
            case "malformed-placement":
                json = BatchJson(first, RuleBatchEntry(intents[1], ids, null, "@bad!"));
                break;
            case "duplicate-placement":
                var rawIntent = ReplaceIds(intents[1], ids);
                var end = rawIntent.LastIndexOf('}');
                rawIntent = rawIntent[..end] + ",\"placement\":{\"after\":\"@r1\",\"after\":\"@r1\"}" +
                            rawIntent[end..];
                json = "{\"intents\":[" + first.ToJsonString() +
                       ",{\"verb\":\"compose-author-phonological-rule\",\"as\":\"r2\",\"intent\":" +
                       rawIntent + "}]}";
                break;
            case "duplicate-placement-object":
                var duplicatePlacementIntent = ReplaceIds(intents[1], ids);
                var placementInsertAt = duplicatePlacementIntent.LastIndexOf('}');
                duplicatePlacementIntent = duplicatePlacementIntent[..placementInsertAt] +
                    ",\"placement\":{\"after\":\"@r1\"},\"placement\":{\"after\":\"@r1\"}" +
                    duplicatePlacementIntent[placementInsertAt..];
                json = "{\"intents\":[" + first.ToJsonString() +
                       ",{\"verb\":\"" + PhonologicalRuleVerb +
                       "\",\"as\":\"r2\",\"intent\":" + duplicatePlacementIntent + "}]}" ;
                break;
            case "phoneme-alias":
                var phonemeAliasIntent = JsonNode.Parse(ReplaceIds(intents[1], ids))!.AsObject();
                phonemeAliasIntent["input"]![0]!["phoneme"] = "@r1";
                phonemeAliasIntent["placement"] = new JsonObject { ["after"] = "@r1" };
                json = BatchJson(first, new JsonObject
                {
                    ["verb"] = PhonologicalRuleVerb,
                    ["as"] = "r2",
                    ["intent"] = phonemeAliasIntent,
                });
                break;
            case "missing-placement":
                json = BatchJson(first, RuleBatchEntry(intents[1], ids, null));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
        var refused = ProposalCommands.ComposeBatch(new(path, Version, DraftName, json), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal("draft.invalid", refused.Refusal!.Code);
        Assert.Contains(expectedMessage, refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"Intent {failingIndex} ({failingVerb})", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(failingIndex.ToString(), refused.Refusal.Facts["intentIndex"]);
        Assert.Equal(failingVerb, refused.Refusal.Facts["verb"]);
        Assert.Equal(rejectTemplate.DraftJson, JsonSerializer.Serialize(ReadDraft(path)));
        Assert.Equal(rejectTemplate.ProjectHash, SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Fact]
    public void LabelsAreLocalToOneBatchAndCanBeReusedInAnother()
    {
        var path = rejectTemplate.RestoreBound();
        var ids = rejectTemplate.Ids;
        var intents = rejectTemplate.SourceIntents;

        var first = ProposalCommands.ComposeBatch(new(path, Version, DraftName,
            BatchJson(RuleBatchEntry(intents[0], ids, "r1"))), TestActors.Person);
        Assert.True(first.Succeeded, first.Refusal?.Message);
        var firstRule = Assert.Single(first.Value!.Intents[0].Operations,
            operation => operation.Kind == CreateRuleKind);
        var second = ProposalCommands.ComposeBatch(new(path, Version, DraftName,
            BatchJson(RuleBatchEntry(intents[1], ids, "r1", firstRule.EntityId))), TestActors.Person);
        Assert.True(second.Succeeded, second.Refusal?.Message);
        Assert.Single(second.Value!.Intents[0].Operations, operation => operation.Kind == CreateRuleKind);
        var beforeCrossFileReference = ReadDraft(path);

        var crossFile = ProposalCommands.ComposeBatch(new(path, Version, DraftName,
            BatchJson(RuleBatchEntry(intents[2], ids, "r3", "@r1"))), TestActors.Person);

        Assert.False(crossFile.Succeeded);
        Assert.Equal("draft.invalid", crossFile.Refusal!.Code);
        Assert.Contains("Intent 0 (compose-author-phonological-rule)", crossFile.Refusal.Message);
        Assert.Contains("not declared in this batch", crossFile.Refusal.Message);
        Assert.Equal("0", crossFile.Refusal.Facts["intentIndex"]);
        Assert.Equal(PhonologicalRuleVerb, crossFile.Refusal.Facts["verb"]);
        Assert.Equal(beforeCrossFileReference.Operations.Select(operation => operation.OperationId),
            ReadDraft(path).Operations.Select(operation => operation.OperationId));
        using var live = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.Empty(live.LangProject.PhonologicalDataOA.PhonRulesOS);
    }

    [Fact]
    public void InteriorRulePlacementUsesBothLabelsAndRemovalFollowsItsDeclaredDependencies()
    {
        var path = rejectTemplate.RestoreBound();
        var ids = rejectTemplate.Ids;
        var intents = rejectTemplate.SourceIntents;
        var batch = ProposalCommands.ComposeBatch(new(path, Version, DraftName, BatchJson(
            RuleBatchEntry(intents[0], ids, "left"),
            RuleBatchEntry(intents[1], ids, "right", "@left"),
            RuleBatchEntry(intents[2], ids, "middle", "@left", "@right"),
            RuleBatchEntry(intents[3], ids, "tail", "@middle", "@right"))), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var ruleCreates = batch.Value!.Intents.SelectMany(result => result.Operations)
            .Where(operation => operation.Kind == CreateRuleKind).ToArray();
        Assert.Equal(4, ruleCreates.Length);
        var draft = ReadDraft(path);
        var storedRules = draft.Operations.Where(operation => operation.Kind == CreateRuleKind).ToArray();
        Assert.Contains(storedRules[2].DependsOn, dependency => dependency == ruleCreates[0].OperationId);
        Assert.Contains(storedRules[2].DependsOn, dependency => dependency == ruleCreates[1].OperationId);
        Assert.Contains(storedRules[3].DependsOn, dependency => dependency == ruleCreates[2].OperationId);

        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var reversed = new Proposal(proposal.ContractVersions, proposal.ProposalId, proposal.Requires,
            proposal.Operations.Reverse().ToArray(), proposal.Extensions);
        using (var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path),
                   "interior labeled rule placement"))
        {
            _ = ProposalDryRunner.Run(scratch, reversed);
            Assert.Equal([0, 2, 3, 1], scratch.PeekCache().LangProject.PhonologicalDataOA.PhonRulesOS
                .Select(rule => Array.IndexOf(ruleCreates.Select(operation =>
                    CanonicalId.Parse(operation.EntityId!).ToGuid()).ToArray(), rule.Guid)));
        }

        var removed = ProposalCommands.RemoveOperations(new(path, Version, DraftName,
            [ruleCreates[2].OperationId], Force: true), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Contains(ruleCreates[2].OperationId, removed.Value!.RemovedOperationIds);
        Assert.Contains(ruleCreates[3].OperationId,
            removed.Value.ForcedDependents.Select(operation => operation.OperationId));
        using var afterRemoval = DryRunScratch.Adopt(
            new FwDataProjectLoader().LoadScratchCopy(path), "remaining labeled rules after removal");
        var retainedProposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(ReadDraft(path)));
        var retainedReversed = new Proposal(retainedProposal.ContractVersions, retainedProposal.ProposalId,
            retainedProposal.Requires, retainedProposal.Operations.Reverse().ToArray(), retainedProposal.Extensions);
        _ = ProposalDryRunner.Run(afterRemoval, retainedReversed);
        Assert.Equal([0, 1], afterRemoval.PeekCache().LangProject.PhonologicalDataOA.PhonRulesOS
            .Select(rule => Array.IndexOf(ruleCreates.Select(operation =>
                CanonicalId.Parse(operation.EntityId!).ToGuid()).ToArray(), rule.Guid)));
    }

    [Fact]
    public void LiteralAtTextAndCitationsAreNotPlacementLabels()
    {
        var path = rejectTemplate.RestoreBound();
        var ids = rejectTemplate.Ids;
        var intents = rejectTemplate.SourceIntents;
        var first = RuleBatchEntry(intents[0], ids, "r1");
        first["intent"]!["name"] = "Rule named @r1";
        first["citation"] = new JsonObject { ["source"] = "Grammar @r1", ["locator"] = "@r1" };
        var batch = ProposalCommands.ComposeBatch(new(path, Version, DraftName,
            BatchJson(first, RuleBatchEntry(intents[1], ids, null, "@r1"))), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var draft = ReadDraft(path);
        var firstRuleProvenance = Assert.Single(draft.ComposerProvenance, provenance =>
            provenance.GetProperty("composer").GetString() == "AuthorPhonologicalRule" &&
            provenance.GetProperty("input").GetProperty("name").GetString() == "Rule named @r1");
        Assert.Equal("Rule named @r1",
            firstRuleProvenance.GetProperty("input").GetProperty("name").GetString());
        var firstRuleId = Assert.Single(batch.Value!.Intents[0].Operations,
            operation => operation.Kind == CreateRuleKind).OperationId;
        var created = draft.Operations.Single(operation => operation.OperationId == firstRuleId);
        var citation = OperationCitation.FromProvenance(created.Provenance);
        Assert.Equal(("Grammar @r1", "@r1"), (citation!.Source, citation.Locator));
    }

    [Fact]
    public void CanonicalWrongTypeStaleNonadjacentAndMissingAnchorsRemainRefused()
    {
        var path = rejectTemplate.RestoreBound();
        var ids = rejectTemplate.Ids;
        var intents = rejectTemplate.SourceIntents;
        var initial = ProposalCommands.ComposeBatch(new(path, Version, DraftName, BatchJson(
            RuleBatchEntry(intents[0], ids, "r1"),
            RuleBatchEntry(intents[1], ids, "r2", "@r1"),
            RuleBatchEntry(intents[2], ids, "r3", "@r2"))), TestActors.Person);
        Assert.True(initial.Succeeded, initial.Refusal?.Message);
        var rules = initial.Value!.Intents.SelectMany(result => result.Operations)
            .Where(operation => operation.Kind == CreateRuleKind).ToArray();

        AssertCanonicalPlacementRefused(path, ids["AaE28rpEzrUmGYqFyaKXnQ"], null, intents[3], ids);
        AssertCanonicalPlacementRefused(path, CanonicalId.Mint().Value, null, intents[3], ids);
        AssertCanonicalPlacementRefused(path, rules[0].EntityId!, rules[2].EntityId!, intents[3], ids);
        var beforeMissing = ReadDraft(path);
        var missing = ProposalCommands.ComposeBatch(new(path, Version, DraftName,
            BatchJson(RuleBatchEntry(intents[3], ids, null))), TestActors.Person);
        AssertBatchRefusedAt(missing, 0, PhonologicalRuleVerb, "requires declared placement");
        Assert.Equal(beforeMissing.Operations.Select(operation => operation.OperationId),
            ReadDraft(path).Operations.Select(operation => operation.OperationId));
    }

    [Fact]
    public void SavedLiveRulePlacementRejectsStaleWrongTypeNonadjacentAndRemovedAnchorsAtomically()
    {
        var path = rejectTemplate.RestoreBound();
        const string seedDraft = DraftName;
        var ids = rejectTemplate.Ids;
        var sourceIntents = rejectTemplate.SourceIntents;
        var seedBatch = ProposalCommands.ComposeBatch(new(path, Version, seedDraft, BatchJson(
            RuleBatchEntry(sourceIntents[0], ids, "r1"),
            RuleBatchEntry(sourceIntents[1], ids, "r2", "@r1"),
            RuleBatchEntry(sourceIntents[2], ids, "r3", "@r2"))), TestActors.Person);
        Assert.True(seedBatch.Succeeded, seedBatch.Refusal?.Message);
        var seedComment = DraftRationale.Write(path, Version, seedDraft,
            "Save the three rules for live placement checks.");
        Assert.True(seedComment.Succeeded, seedComment.Refusal?.Message);
        var finalized = DraftRationale.Finalize(new(path, Version, seedDraft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var dryRun = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId);
        Assert.True(dryRun.Succeeded, dryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(path, Version, finalized.Value.ProposalId, TestActors.Person,
            Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        var ruleCreates = seedBatch.Value!.Intents.Select(result => Assert.Single(result.Operations,
            operation => operation.Kind == CreateRuleKind)).ToArray();
        var ruleIds = ruleCreates.Select(operation => operation.EntityId!).ToArray();
        using (var saved = new FwDataProjectLoader().LoadScratchCopy(path))
            Assert.Equal(ruleIds.Select(id => CanonicalId.Parse(id).ToGuid()),
                saved.LangProject.PhonologicalDataOA.PhonRulesOS.Select(rule => rule.Guid));

        const string liveDraft = "saved-live-rule-anchor-refusals";
        Assert.True(ProposalCommands.New(new(path, Version, liveDraft, "Check saved rule anchors"), TestActors.Person).Succeeded);
        JsonObject IntentWithPlacement(string after, string? before = null)
        {
            var intent = JsonNode.Parse(ReplaceIds(sourceIntents[3], ids))!.AsObject();
            var placement = new JsonObject { ["after"] = after };
            if (before is not null) placement["before"] = before;
            intent["placement"] = placement;
            return intent;
        }

        AssertLiveRuleCompositionRefusedWithoutChanges(path, liveDraft,
            IntentWithPlacement(CanonicalId.Mint().Value).ToJsonString(),
            "anchors are stale or are not adjacent");
        AssertLiveRuleCompositionRefusedWithoutChanges(path, liveDraft,
            IntentWithPlacement(ids["AaE28rpEzrUmGYqFyaKXnQ"]).ToJsonString(),
            "anchors are stale or are not adjacent");
        AssertLiveRuleCompositionRefusedWithoutChanges(path, liveDraft,
            IntentWithPlacement(ruleIds[0], ruleIds[2]).ToJsonString(),
            "anchors are stale or are not adjacent");

        var previouslyValid = IntentWithPlacement(ruleIds[1], ruleIds[2]);
        var composed = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, liveDraft,
            "compose-author-phonological-rule", previouslyValid.ToJsonString()), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.Single(composed.Value!.Operations, operation => operation.Kind == CreateRuleKind);
        using (var liveLease = ProjectApplyLease.TryAcquire(path)!)
        using (var live = new FwDataProjectLoader().LoadCacheForWrite(path, liveLease))
        {
            var removedAnchor = live.LangProject.PhonologicalDataOA.PhonRulesOS.Single(rule =>
                rule.Guid == CanonicalId.Parse(ruleIds[1]).ToGuid());
            NonUndoableUnitOfWorkHelper.Do(live.ActionHandlerAccessor,
                () => live.LangProject.PhonologicalDataOA.PhonRulesOS.Remove(removedAnchor));
            new FwDataProjectLoader().Save(live);
        }
        using (var reopened = new FwDataProjectLoader().LoadScratchCopy(path))
            Assert.Equal(new[] { CanonicalId.Parse(ruleIds[0]).ToGuid(), CanonicalId.Parse(ruleIds[2]).ToGuid() },
                reopened.LangProject.PhonologicalDataOA.PhonRulesOS.Select(rule => rule.Guid));
        AssertLiveRuleCompositionRefusedWithoutChanges(path, liveDraft,
            previouslyValid.ToJsonString(), "placement neighbours are missing or no longer adjacent; recompute a Dry Run.");
    }

    [Theory]
    [InlineData("#", false, false)]
    [InlineData("+", false, false)]
    [InlineData("#", true, true)]
    [InlineData("+", true, true)]
    public void LiveRuleCompositionRejectsMisidentifiedBoundaryCodesWithoutChanges(
        string representation, bool includeReserved, bool explicitMarker)
    {
        var (path, strayGuid) = rejectTemplate.RestoreBoundary(representation, includeReserved, includeStray: true);
        var reservedGuid = representation == "#"
            ? LangProjectTags.kguidPhRuleWordBdry
            : LangProjectTags.kguidPhRuleMorphBdry;

        var liveDraft = "misidentified-boundary-refusal";
        Assert.True(ProposalCommands.New(new(path, Version, liveDraft, "Reject conflicting boundary codes"), TestActors.Person).Succeeded);
        var boundaryItem = explicitMarker
            ? new JsonObject
            {
                ["boundaryMarker"] = CanonicalId.FromGuid(strayGuid, "test-prefix/").Value,
            }
            : new JsonObject { ["boundary"] = representation == "#" ? "word" : "morpheme" };
        var intent = new JsonObject
        {
            ["name"] = "Boundary code conflict",
            ["direction"] = "simultaneous",
            ["input"] = new JsonArray(),
            ["output"] = new JsonArray(),
            ["left"] = new JsonArray(boundaryItem),
            ["right"] = new JsonArray(new JsonObject { ["boundary"] = "word" }),
        }.ToJsonString();

        var refusal = AssertLiveRuleCompositionRefusedWithoutChanges(path, liveDraft, intent,
            CanonicalId.FromGuid(strayGuid).Value);

        Assert.Contains(CanonicalId.FromGuid(reservedGuid).Value, refusal, StringComparison.Ordinal);
        Assert.Contains(representation == "#" ? "word boundary" : "morpheme boundary", refusal,
            StringComparison.Ordinal);
        Assert.Contains("compose-merge-boundary-markers",
            refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("#", "word")]
    [InlineData("+", "morpheme")]
    public void LiveRuleCompositionIgnoresASpareDuplicateBoundaryWhenTheStandardMarkerHoldsTheCode(
        string representation, string boundary)
    {
        var (path, strayGuid) = rejectTemplate.RestoreBoundary(representation, includeReserved: true, includeStray: true);
        var reservedGuid = representation == "#"
            ? LangProjectTags.kguidPhRuleWordBdry
            : LangProjectTags.kguidPhRuleMorphBdry;

        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Compose beside a spare duplicate"), TestActors.Person).Succeeded);
        var intent = new JsonObject
        {
            ["name"] = "Boundary beside a spare duplicate",
            ["direction"] = "simultaneous",
            ["input"] = new JsonArray(),
            ["output"] = new JsonArray(),
            ["left"] = new JsonArray(new JsonObject { ["boundary"] = boundary }),
            ["right"] = new JsonArray(new JsonObject { ["boundary"] = boundary == "word" ? "morpheme" : "word" }),
        }.ToJsonString();

        var composed = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, DraftName, "compose-author-phonological-rule", intent), TestActors.Person);

        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        var references = ReadDraft(path).Operations.Select(operation => operation.After)
            .Where(after => after is not null && after.TryGetValue("ref", out _))
            .Select(after => after!["ref"].GetString()).ToArray();
        Assert.Contains(CanonicalId.FromGuid(reservedGuid).Value, references);
        Assert.DoesNotContain(CanonicalId.FromGuid(strayGuid).Value, references);
    }

    [Fact]
    public void LiveRuleCompositionAcceptsPrefixedExactBoundaryIdentity()
    {
        var (path, _) = rejectTemplate.RestoreBoundary("#", includeReserved: true, includeStray: false);

        Assert.True(ProposalCommands.New(new(path, Version, DraftName, "Keep prefixed boundary identity"), TestActors.Person).Succeeded);
        var prefixedMarker = CanonicalId.FromGuid(LangProjectTags.kguidPhRuleWordBdry, "fieldworks/");
        var intent = new JsonObject
        {
            ["name"] = "Prefixed word boundary",
            ["direction"] = "simultaneous",
            ["input"] = new JsonArray(),
            ["output"] = new JsonArray(),
            ["left"] = new JsonArray(new JsonObject { ["boundaryMarker"] = prefixedMarker.Value }),
            ["right"] = new JsonArray(new JsonObject { ["boundary"] = "word" }),
        }.ToJsonString();

        var composed = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, DraftName, "compose-author-phonological-rule", intent), TestActors.Person);

        Assert.True(composed.Succeeded, composed.Refusal?.Message);
        Assert.Contains(ReadDraft(path).Operations, operation => operation.After is { } after &&
            after.TryGetValue("ref", out var reference) && reference.GetString() == prefixedMarker.Value);
    }

    [Fact]
    public void R1ThroughR6CanBeComposedInOneDraftAndAppliedInDeclaredOrder()
    {
        var path = rejectTemplate.RestoreBound();
        var researchIds = rejectTemplate.Ids;
        var sourceIntents = rejectTemplate.SourceIntents;
        Assert.Equal(6, sourceIntents.Length);

        var ruleCreates = new List<(string EntityId, string OperationId)>();
        foreach (var (sourceIntent, index) in sourceIntents.Select((intent, index) => (intent, index)))
        {
            var boundIntent = ReplaceIds(sourceIntent, researchIds);
            var intent = JsonNode.Parse(boundIntent)!.AsObject();
            if (index == 1)
            {
                var before = ReadDraft(path).Operations.Count;
                var missingPlacement = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version,
                    DraftName, "compose-author-phonological-rule", intent.ToJsonString()), TestActors.Person);
                Assert.False(missingPlacement.Succeeded);
                Assert.Contains("nonempty rule sequence requires declared placement",
                    missingPlacement.Refusal!.Message, StringComparison.Ordinal);
                Assert.Equal(before, ReadDraft(path).Operations.Count);
            }

            if (index > 0)
                intent["placement"] = new JsonObject { ["after"] = ruleCreates[^1].EntityId };

            var composed = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version,
                DraftName, "compose-author-phonological-rule", intent.ToJsonString()), TestActors.Person);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
            var create = Assert.Single(composed.Value!.Operations,
                operation => operation.Kind == CreateRuleKind);
            Assert.NotNull(create.EntityId);
            ruleCreates.Add((create.EntityId!, create.OperationId));
        }

        Assert.Equal(6, ruleCreates.Count);
        var comment = DraftRationale.Write(path, Version, DraftName,
            "Stage these six rules with their declared sequence.");
        Assert.True(comment.Succeeded, comment.Refusal?.Message);
        using (var source = new FwDataProjectLoader().LoadScratchCopy(path))
        {
            Assert.Empty(source.LangProject.PhonologicalDataOA.PhonemeSetsOS);
            Assert.Empty(source.LangProject.PhonologicalDataOA.PhonRulesOS);
        }

        var finalized = DraftRationale.Finalize(new(path, Version, DraftName));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var read = ProjectStoreCommand.Run<Proposal>(path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!)));
        Assert.True(read.Succeeded, read.Refusal?.Message);
        var proposal = read.Value!;
        var creates = proposal.Operations.Where(operation => operation.Kind == CreateRuleKind).ToArray();
        Assert.Equal(ruleCreates.Select(rule => rule.EntityId), creates.Select(operation => operation.EntityId!.Value.Value));
        for (var index = 1; index < ruleCreates.Count; index++)
            Assert.Contains(creates[index].DependsOn,
                dependency => dependency.OperationId.Value == ruleCreates[index - 1].OperationId);

        var reversed = new Proposal(proposal.ContractVersions, proposal.ProposalId, proposal.Requires,
            proposal.Operations.Reverse().ToArray(), proposal.Extensions);
        using (var dryRunScratch = DryRunScratch.Adopt(
                   new FwDataProjectLoader().LoadScratchCopy(path), "research-shaped rule order"))
        {
            var dryRun = ProposalDryRunner.Run(dryRunScratch, reversed);
            Assert.NotEmpty(dryRun.ExpectedEffects);
            Assert.Equal(ruleCreates.Select(rule => CanonicalId.Parse(rule.EntityId).ToGuid()),
                dryRunScratch.PeekCache().LangProject.PhonologicalDataOA.PhonRulesOS.Select(rule => rule.Guid));
        }

        var storedDryRun = DryRunJobRunner.Run(path, Version, finalized.Value!.ProposalId);
        Assert.True(storedDryRun.Succeeded, storedDryRun.Refusal?.Message);
        var applied = ProposalCommands.Apply(new ApplyRequest(path, Version, finalized.Value.ProposalId, TestActors.Person, Force: true));
        Assert.True(applied.Succeeded, applied.Refusal?.Message);
        Assert.Equal(finalized.Value.ProposalId, applied.Value!.ProposalId);
        Assert.NotEmpty(applied.Value.Effects);

        using var saved = new FwDataProjectLoader().LoadScratchCopy(path);
        Assert.Equal(ruleCreates.Select(rule => CanonicalId.Parse(rule.EntityId).ToGuid()),
            saved.LangProject.PhonologicalDataOA.PhonRulesOS.Select(rule => rule.Guid));
    }

    private static Dictionary<string, string> BindSyntheticInventory(string path, string fixtureRoot,
        string draftName = DraftName)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixtureRoot, "bindings.json")));
        var bindings = document.RootElement.EnumerateObject().ToArray();
        var entries = new JsonArray();
        var keys = new List<(string SourceId, string KindSuffix)>();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var nextLabel = 0;

        foreach (var binding in bindings.Where(binding =>
                     binding.Value.GetProperty("kind").GetString() == "phoneme"))
        {
            var sourceId = binding.Name;
            var definition = binding.Value;
            var label = $"p{++nextLabel}";
            labels[sourceId] = "@" + label + ":phonemes";
            entries.Add(new JsonObject
            {
                ["verb"] = "compose-author-phoneme",
                ["as"] = label,
                ["intent"] = new JsonObject
                {
                    ["name"] = definition.GetProperty("name").GetString(),
                    ["representations"] = new JsonArray(definition.GetProperty("representations").EnumerateArray()
                        .Select(value => (JsonNode?)value.GetString()).ToArray()),
                },
            });
            keys.Add((sourceId, "/createPhonemes"));
        }

        foreach (var binding in bindings.Where(binding =>
                     binding.Value.GetProperty("kind").GetString() == "naturalClass"))
        {
            var sourceId = binding.Name;
            var definition = binding.Value;
            var members = new JsonArray(definition.GetProperty("members").EnumerateArray()
                .Select(member => (JsonNode?)labels[member.GetString()!]).ToArray());
            entries.Add(new JsonObject
            {
                ["verb"] = "compose-author-natural-class",
                ["intent"] = new JsonObject
                {
                    ["name"] = definition.GetProperty("name").GetString(),
                    ["abbreviation"] = definition.GetProperty("abbreviation").GetString(),
                    ["members"] = members,
                },
            });
            keys.Add((sourceId, "/createNaturalClasses"));
        }

        var result = ProposalCommands.ComposeBatch(new(path, Version, draftName,
            new JsonObject { ["intents"] = entries }.ToJsonString()), TestActors.Person);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        Assert.Equal(keys.Count, result.Value!.Intents.Count);
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < keys.Count; i++)
        {
            ids.Add(keys[i].SourceId, Assert.Single(result.Value.Intents[i].Operations,
                operation => operation.Kind.EndsWith(keys[i].KindSuffix, StringComparison.Ordinal)).EntityId!);
        }
        return ids;
    }

    private static string ReplaceIds(string intent, IReadOnlyDictionary<string, string> ids)
    {
        foreach (var (sourceId, entityId) in ids)
            intent = intent.Replace(sourceId, entityId, StringComparison.Ordinal);
        return intent;
    }

    private static JsonObject RuleBatchEntry(string sourceIntent, IReadOnlyDictionary<string, string> ids,
        string? label, string? after = null, string? before = null)
    {
        var intent = JsonNode.Parse(ReplaceIds(sourceIntent, ids))!.AsObject();
        if (after is not null || before is not null)
        {
            var placement = new JsonObject();
            if (after is not null) placement["after"] = after;
            if (before is not null) placement["before"] = before;
            intent["placement"] = placement;
        }
        var entry = new JsonObject
        {
            ["verb"] = PhonologicalRuleVerb,
            ["intent"] = intent,
        };
        if (label is not null) entry["as"] = label;
        return entry;
    }

    private static string BatchJson(params JsonObject[] entries) =>
        new JsonObject { ["intents"] = new JsonArray(entries.Select(entry => (JsonNode?)entry).ToArray()) }
            .ToJsonString();

    private void AssertCanonicalPlacementRefused(string path, string after, string? before,
        string sourceIntent, IReadOnlyDictionary<string, string> ids)
    {
        var beforeDraft = ReadDraft(path);
        var beforeProject = SHA256.HashData(File.ReadAllBytes(path));
        var refused = ProposalCommands.ComposeBatch(new(path, Version, DraftName,
            BatchJson(RuleBatchEntry(sourceIntent, ids, null, after, before))), TestActors.Person);
        AssertBatchRefusedAt(refused, 0, PhonologicalRuleVerb, "anchors are stale or are not adjacent");
        Assert.Equal(beforeDraft.Operations.Select(operation => operation.OperationId),
            ReadDraft(path).Operations.Select(operation => operation.OperationId));
        Assert.Equal(beforeProject, SHA256.HashData(File.ReadAllBytes(path)));
    }

    private static void AddStoredBoundaryMarker(LcmCache cache, Guid guid, string representation)
    {
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var data = cache.LangProject.PhonologicalDataOA;
            var set = data.PhonemeSetsOS.FirstOrDefault();
            if (set is null)
            {
                set = cache.ServiceLocator.GetInstance<IPhPhonemeSetFactory>().Create();
                data.PhonemeSetsOS.Add(set);
            }

            var marker = cache.ServiceLocator.GetInstance<IPhBdryMarkerFactory>().Create(guid);
            set.BoundaryMarkersOC.Add(marker);
            marker.Name.set_String(cache.DefaultVernWs, representation);
            var code = cache.ServiceLocator.GetInstance<IPhCodeFactory>().Create();
            marker.CodesOS.Add(code);
            code.Representation.set_String(cache.DefaultVernWs, representation);
        });
    }

    private string AssertLiveRuleCompositionRefusedWithoutChanges(string path, string draftName,
        string intentJson, string expectedMessage)
    {
        var beforeDraft = JsonSerializer.Serialize(ReadDraft(path, draftName));
        var beforeProject = SHA256.HashData(File.ReadAllBytes(path));
        var refused = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draftName, "compose-author-phonological-rule", intentJson), TestActors.Person);
        Assert.False(refused.Succeeded);
        Assert.Equal("draft.invalid", refused.Refusal!.Code);
        Assert.Contains(expectedMessage, refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(beforeDraft, JsonSerializer.Serialize(ReadDraft(path, draftName)));
        Assert.Equal(beforeProject, SHA256.HashData(File.ReadAllBytes(path)));
        return refused.Refusal.Message;
    }

    private static void AssertBatchRefusedAt(CommandOutcome<ComposedBatchResponse> outcome, int index,
        string verb, string expectedMessage)
    {
        Assert.False(outcome.Succeeded);
        Assert.Equal("draft.invalid", outcome.Refusal!.Code);
        Assert.Contains(expectedMessage, outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains($"Intent {index} ({verb})", outcome.Refusal.Message, StringComparison.Ordinal);
        Assert.Equal(index.ToString(), outcome.Refusal.Facts["intentIndex"]);
        Assert.Equal(verb, outcome.Refusal.Facts["verb"]);
    }

    private static DraftDocument ReadDraft(string path, string draftName = DraftName) => LoadDraft(path, draftName);

    private static DraftDocument LoadDraft(string path, string draftName)
    {
        var loaded = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<DraftDocument>.Success(ProposalCommands.DeserializeDraft(
                new ProposalRepository(database).GetDraft(draftName).ProposalJson!)));
        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        return loaded.Value!;
    }

    private string Normalized(string path, string draftName)
    {
        var draft = ReadDraft(path, draftName);
        var json = JsonSerializer.Serialize(new { draft.Operations, ComposerProvenance = ReplayProvenance.Without(draft.ComposerProvenance) });
        var ids = draft.Operations.SelectMany(operation => new[] { operation.OperationId, operation.EntityId })
            .OfType<string>().Distinct().Select((id, index) => (id, token: $"#{index}"));
        foreach (var (id, token) in ids) json = json.Replace(id, token, StringComparison.Ordinal);
        return json;
    }
}
