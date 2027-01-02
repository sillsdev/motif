using System.Text.Json;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group3)]
public sealed class ComposeBatchTests(
    PristineProjectFixture pristine,
    ComposeBatchTests.SharedComposeBatchFixture shared,
    ITestOutputHelper output)
    : IClassFixture<ComposeBatchTests.SharedComposeBatchFixture>
{
    private const string Version = "0.1.0";
    private const string BaseDraft = "base";

    public sealed class SharedComposeBatchFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-compose-batch-shared-");
        private readonly string _workDir;
        private readonly string _pristineSnapshotDir;
        private readonly string _startedSnapshotDir;
        private string? _fwDataName;
        private string? _basePhonemeId;
        private bool _pristineReady;
        private bool _startedReady;

        public SharedComposeBatchFixture()
        {
            Directory.CreateDirectory(_root);
            _workDir = Path.Combine(_root, "work");
            _pristineSnapshotDir = Path.Combine(_root, "pristine-snapshot");
            _startedSnapshotDir = Path.Combine(_root, "started-snapshot");
        }

        internal string RestorePristine(PristineProjectFixture pristine)
        {
            EnsurePristineSnapshot(pristine);
            return RestoreDirectory(_pristineSnapshotDir, _workDir, _fwDataName!);
        }

        internal (string Path, string Phoneme) RestoreStarted(PristineProjectFixture pristine)
        {
            EnsurePristineSnapshot(pristine);
            if (!_startedReady)
            {
                try
                {
                    var workPath = RestoreDirectory(_pristineSnapshotDir, _workDir, _fwDataName!);
                    _basePhonemeId = StartDraft(workPath, BaseDraft);
                    SnapshotDirectoryAtomic(_workDir, _startedSnapshotDir);
                    _startedReady = true;
                }
                catch
                {
                    QuiesceAndTryDelete(_workDir);
                    TryDeleteDirectory(_startedSnapshotDir);
                    throw;
                }
            }
            var path = RestoreDirectory(_startedSnapshotDir, _workDir, _fwDataName!);
            return (path, _basePhonemeId!);
        }

        private void EnsurePristineSnapshot(PristineProjectFixture pristine)
        {
            if (_pristineReady) return;
            var copiedFwData = pristine.CopyProjectFile();
            _fwDataName = Path.GetFileName(copiedFwData);
            SnapshotDirectoryAtomic(Path.GetDirectoryName(copiedFwData)!, _pristineSnapshotDir);
            _pristineReady = true;
        }

        private static string StorePathFor(string fwDataPath)
        {
            var full = Path.GetFullPath(fwDataPath);
            var project = new SIL.Motif.Contract.Projects.ProjectLocator(full, Path.GetFileNameWithoutExtension(full));
            return ProjectDatabaseCatalog.DatabasePathFor(project);
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string targetDir)
        {
            QuiesceAllDatabases(sourceDir);
            foreach (var storePath in EnumerateDatabases(sourceDir, includePlainMotifDb: false))
                MotifDatabase.CheckpointHeldExclusively(storePath);
            var stagingDir = targetDir + ".staging";
            QuiesceAndDelete(stagingDir);
            try
            {
                CopyDirectory(sourceDir, stagingDir);
                QuiesceAndDelete(targetDir);
                Directory.Move(stagingDir, targetDir);
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private static string RestoreDirectory(string snapshotDir, string workDir, string fwDataName)
        {
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var dbPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { StorePathFor(workFwDataPath) };
            if (Directory.Exists(workDir))
            {
                foreach (var db in EnumerateDatabases(workDir, includePlainMotifDb: true))
                    dbPaths.Add(db);
                QuiesceAllDatabases(workDir);
                Directory.Delete(workDir, recursive: true);
            }
            foreach (var db in dbPaths)
                TryDeleteOrphanSidecars(db);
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

        private static IEnumerable<string> EnumerateDatabases(string directory, bool includePlainMotifDb)
        {
            if (!Directory.Exists(directory)) yield break;
            foreach (var db in Directory.EnumerateFiles(directory, "*.motif.db", SearchOption.AllDirectories))
                yield return db;
            if (!includePlainMotifDb) yield break;
            foreach (var db in Directory.EnumerateFiles(directory, "motif.db", SearchOption.AllDirectories))
                yield return db;
        }

        private static void QuiesceAllDatabases(string directory)
        {
            try
            {
                foreach (var fwData in Directory.EnumerateFiles(directory, "*.fwdata", SearchOption.AllDirectories))
                    TryQuiesce(StorePathFor(fwData));
                foreach (var db in EnumerateDatabases(directory, includePlainMotifDb: true))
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

        private static void QuiesceAndDelete(string directory)
        {
            if (!Directory.Exists(directory)) return;
            QuiesceAllDatabases(directory);
            Directory.Delete(directory, recursive: true);
        }

        private static void QuiesceAndTryDelete(string directory)
        {
            if (!Directory.Exists(directory)) return;
            QuiesceAllDatabases(directory);
            TryDeleteDirectory(directory);
        }

        private static void TryDeleteDirectory(string directory)
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            QuiesceAndTryDelete(_workDir);
            TryDeleteDirectory(_pristineSnapshotDir);
            TryDeleteDirectory(_startedSnapshotDir);
            TryDeleteDirectory(_root);
        }
    }

    [Fact]
    public void ABatchLeavesTheDraftExactlyAsOneCallPerIntentWould()
    {
        var path = shared.RestorePristine(pristine);
        var sequentialPhoneme = StartDraft(path, "one-at-a-time");
        var batchPhoneme = StartDraft(path, "batched");

        foreach (var (verb, intent) in Intents(sequentialPhoneme))
        {
            var single = RunSingle(path, "one-at-a-time", verb, intent);
            Assert.True(single.Succeeded, single.Refusal?.Message);
            AssertCreatedObjectsMatch(single.Value!);
        }
        var batch = ProposalCommands.ComposeBatch(new(path, Version, "batched", BatchJson(Intents(batchPhoneme))), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);

        Assert.Equal(Normalized(path, "one-at-a-time"), Normalized(path, "batched"));
        Assert.Equal(5, batch.Value!.Intents.Count);
        Assert.Equal(["compose-author-phoneme", "compose-author-natural-class", "compose-author-environment",
            "compose-author-phoneme", "compose-author-phonological-rule"], batch.Value.Intents.Select(intent => intent.Verb));
        Assert.All(batch.Value.Intents, AssertCreatedObjectsMatch);
        Assert.Equal(ReadDraft(path, "batched").Operations.Count, batch.Value.OperationCount);
    }

    [Fact]
    public void ALaterIntentSeesAnEarlierOneAndAFailureAddsNothing()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson(
        [
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
            ("compose-author-natural-class", new { name = "again", abbreviation = "V", members = new[] { phoneme } }),
        ])), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal("draft.invalid", refused.Refusal!.Code);
        Assert.Contains("Intent 1 (compose-author-natural-class)", refused.Refusal.Message);
        Assert.Contains("already exists", refused.Refusal.Message);
        var after = ReadDraft(path, BaseDraft);
        Assert.Equal(before.Operations.Select(operation => operation.OperationId),
            after.Operations.Select(operation => operation.OperationId));
        Assert.Equal(before.ComposerProvenance.Count, after.ComposerProvenance.Count);
    }

    [Fact]
    public void ARefusedSingleEntryBatchNamesItsIndexAndVerb()
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson(
            [("compose-author-phoneme", new { name = "again", representations = new[] { "a" } })])), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains("Intent 0 (compose-author-phoneme)", refused.Refusal!.Message);
        Assert.Equal("0", refused.Refusal.Facts["intentIndex"]);
        Assert.Equal("compose-author-phoneme", refused.Refusal.Facts["verb"]);
        Assert.Equal(before.Operations.Select(operation => operation.OperationId),
            ReadDraft(path, BaseDraft).Operations.Select(operation => operation.OperationId));
    }

    [Fact]
    public void ManyIntentsUnderOneOwnerChainTheirOrderInsteadOfDependingOnEveryEarlierOne()
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var intents = Enumerable.Range(0, 25).Select(index => ("compose-author-phoneme",
            (object)new { name = $"p{index}", representations = new[] { $"x{index}" } })).ToArray();

        var batch = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson(intents)), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.All(batch.Value!.Intents, AssertCreatedObjectsMatch);
        var operations = ReadDraft(path, BaseDraft).Operations;
        var byId = operations.ToDictionary(operation => operation.OperationId);
        var creates = operations.Where(operation => operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(26, creates.Length);
        Assert.All(operations, operation => Assert.True(operation.DependsOn.Count <= 4, operation.Kind));
        for (var index = 1; index < creates.Length; index++)
            Assert.Contains(creates[index - 1].OperationId, Ancestors(byId, creates[index].OperationId));
    }

    private static HashSet<string> Ancestors(IReadOnlyDictionary<string, DraftOperation> byId, string operationId)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>(byId[operationId].DependsOn);
        while (pending.Count > 0)
            if (pending.Pop() is var next && found.Add(next))
                foreach (var parent in byId[next].DependsOn) pending.Push(parent);
        return found;
    }

    [Fact]
    public void ChainedDependenciesKeepCreatorsAndTheFullRemovalClosureAfterReorderedDryRun()
    {
        var (path, firstPhoneme) = shared.RestoreStarted(pristine);
        var intents = Enumerable.Range(0, 8).Select(index => ("compose-author-phoneme",
            (object)new { name = $"p{index}", representations = new[] { $"x{index}" } })).ToArray();
        var batch = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson(intents)), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var independent = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, BaseDraft,
            "compose-author-natural-class", JsonSerializer.Serialize(new { name = "first", abbreviation = "F", members = new[] { firstPhoneme } })), TestActors.Person);
        Assert.True(independent.Succeeded, independent.Refusal?.Message);
        var before = ReadDraft(path, BaseDraft);
        var creators = before.Operations.Where(operation => operation.EntityId is not null)
            .ToDictionary(operation => operation.EntityId!, operation => operation.OperationId);
        foreach (var operation in before.Operations.Where(operation =>
                     operation.Target is { } target && creators.ContainsKey(target)))
            Assert.Contains(creators[operation.Target!], operation.DependsOn);
        ReplayReversed(path, before);

        var pivot = batch.Value!.Intents[3].Operations.Single(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).OperationId;
        var expectedRemoved = batch.Value.Intents.Skip(3).SelectMany(intent => intent.Operations)
            .Select(operation => operation.OperationId).ToHashSet(StringComparer.Ordinal);
        var refused = ProposalCommands.RemoveOperations(new(path, Version, BaseDraft, [pivot], Force: false), TestActors.Person);
        Assert.Equal("operation.invalid-dependency", refused.Refusal?.Code);
        Assert.Contains(batch.Value.Intents[^1].Operations[0].OperationId, refused.Refusal!.Message);
        Assert.Equal(before.Operations.Select(operation => operation.OperationId),
            ReadDraft(path, BaseDraft).Operations.Select(operation => operation.OperationId));

        var removed = ProposalCommands.RemoveOperations(new(path, Version, BaseDraft, [pivot], Force: true), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        Assert.Equal(expectedRemoved.Order(StringComparer.Ordinal), removed.Value!.RemovedOperationIds
            .Concat(removed.Value.ForcedDependents.Select(operation => operation.OperationId)).Order(StringComparer.Ordinal));
        var after = ReadDraft(path, BaseDraft);
        Assert.Equal(before.Operations.Where(operation => !expectedRemoved.Contains(operation.OperationId))
            .Select(operation => operation.OperationId), after.Operations.Select(operation => operation.OperationId));
        Assert.All(independent.Value!.Operations, operation =>
            Assert.Contains(after.Operations, retained => retained.OperationId == operation.OperationId));
        ReplayReversed(path, after);
    }

    private static void ReplayReversed(string path, DraftDocument draft)
    {
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        var reversed = new Proposal(proposal.ContractVersions, proposal.ProposalId, proposal.Requires,
            proposal.Operations.Reverse().ToArray(), proposal.Extensions);
        using var scratch = DryRunScratch.Adopt(
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(path), "reordered batch dependencies");
        Assert.NotEmpty(ProposalDryRunner.Run(scratch, reversed).ExpectedEffects);
        var expectedPhonemes = proposal.Operations.Where(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal))
            .Select(operation => operation.EntityId!.Value.ToGuid()).Order().ToArray();
        Assert.Equal(expectedPhonemes, scratch.PeekCache().LangProject.PhonologicalDataOA.PhonemeSetsOS
            .SelectMany(set => set.PhonemesOC).Select(phoneme => phoneme.Guid).Order());
    }

    [Theory]
    [InlineData("""{"intents":[]}""", "at least one intent")]
    [InlineData("""{"intents":[{"verb":"add-set-gloss","intent":{}}]}""", "not a verb a batch can run")]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"note":"x"}]}""", "each entry has 'verb'")]
    [InlineData("""{"intents":[],"draft":"x"}""", "one property, 'intents'")]
    [InlineData("""[{"verb":"compose-author-phoneme","intent":{}}]""", "one property, 'intents'")]
    [InlineData("""{"intents":[],"intents":[{"verb":"compose-author-phoneme","intent":{"name":"a","representations":["a"]}}]}""", "one property, 'intents'")]
    public void ABatchFileIsClosed(string json, string expected)
    {
        var path = shared.RestorePristine(pristine);
        Assert.True(ProposalCommands.New(new(path, Version, "closed", "Closed batch shape"), TestActors.Person).Succeeded);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "closed", json), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains(expected, refused.Refusal!.Message);
        Assert.Contains("discarded", refused.Refusal.Message);
        Assert.True(ProposalCommands.New(new(path, Version, "closed", "Closed batch shape"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ABatchIntentCarriesItsSiblingCitationToEveryLoweredOperation()
    {
        var path = shared.RestorePristine(pristine);
        var seed = pristine.Seed;
        var intent = new
        {
            entry = CanonicalId.FromGuid(seed.FirstEntryId).Value,
            morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
            ws = "fr",
            text = "zzCitedForm",
            sense = CanonicalId.FromGuid(seed.FirstSenseId).Value,
            glossWs = "en",
            glossText = "a cited gloss",
        };
        var json = JsonSerializer.Serialize(new
        {
            intents = new[]
            {
                new
                {
                    verb = "compose-author-lexeme-form",
                    intent,
                    citation = new { source = "Grammar 2026", locator = "§ 3" },
                },
            },
        });
        Assert.True(ProposalCommands.New(new(path, Version, "cited-batch", "Cited batch"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, "cited-batch", json), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var cited = ReadDraft(path, "cited-batch").Operations
            .Select(operation => OperationCitation.FromProvenance(operation.Provenance))
            .OfType<OperationCitation>().ToArray();
        Assert.Equal(2, cited.Length);
        Assert.All(cited, citation => Assert.Equal(("Grammar 2026", "§ 3"),
            (citation.Source, citation.Locator)));
    }

    [Theory]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"citation":{"source":"Grammar","type":"citation"}}]}""", "only 'source' and 'locator'")]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"citation":{"source":" "}}]}""", "non-empty 'source'")]
    [InlineData("""{"intents":[{"verb":"compose-author-phoneme","intent":{},"citation":{"source":"Grammar"},"citation":{"source":"Other"}}]}""", "repeats a property")]
    public void ABatchRejectsMalformedCitationShapes(string json, string expected)
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, json), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains(expected, refused.Refusal!.Message);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
    }

    [Fact]
    public void ABatchAcceptsA300CharacterLocatorAndRefusesA301CharacterOneNamingTheIntentAndTheLength()
    {
        var (path, _) = shared.RestoreStarted(pristine);
        string Batch(int length) => System.Text.Json.JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new { verb = "compose-author-phoneme", intent = new { name = "a", representations = new[] { "a" } } },
                new
                {
                    verb = "compose-author-phoneme", intent = new { name = "b", representations = new[] { "b" } },
                    citation = new { source = "Grammar 2026", locator = new string('l', length) },
                },
            },
        });

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Batch(301)), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("Intent 1 (compose-author-phoneme)", refused.Refusal!.Message);
        Assert.Contains("'locator' must be at most 300 characters", refused.Refusal.Message);
        Assert.Contains("301", refused.Refusal.Message.Replace("at most 300", ""));
        Assert.True(ProposalCommands.New(new(path, Version, "locator-limit-ok", "Batch limit"), TestActors.Person).Succeeded);
        var accepted = ProposalCommands.ComposeBatch(new(path, Version, "locator-limit-ok", Batch(300)), TestActors.Person);
        Assert.True(accepted.Succeeded, accepted.Refusal?.Message);
    }

    [Fact]
    public void NamedCreatedValuesBindPhonemesAndRulesInOneDraft()
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var result = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, """
            {"intents":[
              {"verb":"compose-author-phonological-feature","as":"identity","intent":
                {"name":"identity","values":[{"name":"letter"},{"name":"slash"},{"name":"accent"}]}},
              {"verb":"compose-add-phonological-feature-value","as":"extra","intent":
                {"feature":"@identity","name":"parenthesis"}},
              {"verb":"compose-author-phoneme","as":"slash","intent":
                {"name":"slash","representations":["/"],"features":[{"feature":"@identity","value":"@identity:values:slash"}]}},
              {"verb":"compose-author-phoneme","as":"letter","intent":
                {"name":"letter c","representations":["c","C"],"features":[{"feature":"lookup:phonological-feature:identity","value":"lookup:phonological-feature-value:identity|letter"}]}},
              {"verb":"compose-author-phoneme","intent":
                {"name":"parenthesis","representations":["("],"features":[{"feature":"@identity","value":"@extra"}]}},
              {"verb":"compose-author-natural-class","intent":
                {"name":"literal slash","abbreviation":"SLASH","features":[{"feature":"@identity","value":"@identity:values:slash"}]}},
              {"verb":"compose-author-phonological-rule","intent":
                {"name":"slash becomes c","direction":"left-to-right","input":[{"phoneme":"@slash"}],"output":[{"phoneme":"@letter"}],"left":[],"right":[]}}
            ]}
            """), TestActors.Person);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var draft = ReadDraft(path, BaseDraft);
        var proposal = ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(draft));
        ProposalOperationSlotValidator.Validate(proposal);
        using var scratch = DryRunScratch.Adopt(new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(path),
            "Named value read-back");
        ProposalDryRunner.Run(scratch, proposal);
        var staged = scratch.PeekCache();
        var feature = Assert.IsAssignableFrom<IFsClosedFeature>(Assert.Single(staged.LangProject.PhFeatureSystemOA.FeaturesOC));
        Assert.Equal(4, feature.ValuesOC.Count);
        var phonemes = staged.LangProject.PhonologicalDataOA.PhonemeSetsOS[0].PhonemesOC;
        foreach (var (representation, expectedValue) in new[] { ("/", "slash"), ("c", "letter"), ("(", "parenthesis") })
        {
            var phoneme = Assert.Single(phonemes, item => item.CodesOS.Any(code =>
                code.Representation.get_String(staged.DefaultVernWs).Text == representation));
            var spec = Assert.IsAssignableFrom<IFsClosedValue>(Assert.Single(phoneme.FeaturesOA.FeatureSpecsOC));
            Assert.Equal(feature.Guid, spec.FeatureRA.Guid);
            Assert.Equal(expectedValue, spec.ValueRA.Name.get_String(staged.DefaultAnalWs).Text);
        }
        Assert.DoesNotContain("@identity", JsonSerializer.Serialize(ReplayProvenance.Without(draft.ComposerProvenance)));
        Assert.DoesNotContain("lookup:", JsonSerializer.Serialize(ReplayProvenance.Without(draft.ComposerProvenance)));
    }

    [Theory]
    [InlineData("@identity:values", "ambiguous")]
    [InlineData("@identity:values:missing", "matches nothing")]
    [InlineData("lookup:phonological-feature-value:identity|missing", "matches nothing")]
    public void AnUnresolvedFeatureValueRefusesTheWholeBatch(string reference, string reason)
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;
        var result = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, $$$"""
            {"intents":[
              {"verb":"compose-author-phonological-feature","as":"identity","intent":
                {"name":"identity","values":[{"name":"one"},{"name":"two"}]}},
              {"verb":"compose-author-phoneme","intent":{"name":"c","representations":["c"],
                "features":[{"feature":"@identity","value":"{{{reference}}}"}]}}
            ]}
            """), TestActors.Person);
        Assert.False(result.Succeeded);
        Assert.Contains(reason, result.Refusal!.Message);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
    }

    private const string LabelledPhoneme =
        "{'verb': 'compose-author-phoneme', 'as': 'ph', 'intent': {'name': 'o', 'representations': ['o']}}";

    private static string Members(string reference, string name = "x") =>
        "{'verb': 'compose-author-natural-class', 'intent': {'name': '" + name + "', 'abbreviation': '" + name +
        "', 'members': ['" + reference + "']}}";

    [Fact]
    public void ALaterIntentNamesWhatAnEarlierOneCreatedByItsLabel()
    {
        var (path, _) = shared.RestoreStarted(pristine);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, (
            "{'intents': [" + LabelledPhoneme + "," + Members("@ph", "back") + "," + Members("@ph:phonemes", "back2") + "]}")
            .Replace('\'', '"')), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var phoneme = batch.Value!.Intents[0].CreatedObjects.Single(created => created.Kind.EndsWith("/createPhonemes")).Id;
        var draft = ReadDraft(path, BaseDraft);
        Assert.Equal(2, draft.Operations.Count(operation => operation.Kind.EndsWith("/createNaturalClasses")));
        var provenance = JsonSerializer.Serialize(ReplayProvenance.Without(draft.ComposerProvenance));
        Assert.DoesNotContain("@ph", provenance);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(provenance, phoneme).Count);
    }

    [Theory]
    [InlineData("later", "Intent 0", "forward reference")]
    [InlineData("msa", "Intent 1", "matches nothing")]
    [InlineData("duplicate", "Intent 1", "already declared")]
    public void ALabelThatCannotBeResolvedIsRefusedByNameAndNothingIsAdded(string case_, string intent, string reason)
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;
        var entries = case_ switch
        {
            "later" => Members("@ph") + "," + LabelledPhoneme,
            "duplicate" => LabelledPhoneme + "," + LabelledPhoneme.Replace("'o'", "'u'"),
            _ => LabelledPhoneme + "," + Members("@ph:" + case_),
        };

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft,
            ("{'intents': [" + entries + "]}").Replace('\'', '"')), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains(intent, refused.Refusal!.Message);
        Assert.Contains(reason, refused.Refusal.Message);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
    }

    [Fact]
    public void LiteralRepresentationsAndNamesDoNotBecomeReferences()
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var result = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, """
            {"intents":[
              {"verb":"compose-author-phoneme","as":"ph","intent":{"name":"o","representations":["o"]}},
              {"verb":"compose-author-phoneme","intent":{"name":"@ph","representations":["@ph","lookup:phoneme:a"]}}
            ]}
            """), TestActors.Person);
        Assert.True(result.Succeeded, result.Refusal?.Message);
        var recorded = ReadDraft(path, BaseDraft).ComposerProvenance.Last().GetProperty("input");
        Assert.Equal("@ph", recorded.GetProperty("name").GetString());
        Assert.Equal(new[] { "@ph", "lookup:phoneme:a" },
            recorded.GetProperty("representations").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact]
    public void ATextThatNamesNoDeclaredLabelIsLeftAsAuthored()
    {
        var (path, _) = shared.RestoreStarted(pristine);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson(
            [("compose-author-phoneme", new { name = "@home", representations = new[] { "o" } })])), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
    }

    [Fact]
    public void PlainTextEqualToADeclaredLabelIsNeverReplacedButTheAtFormIs()
    {
        var (path, _) = shared.RestoreStarted(pristine);

        var batch = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, (
            "{'intents': [" + LabelledPhoneme + "," +
            "{'verb': 'compose-author-phoneme', 'intent': {'name': 'ph', 'representations': ['p']}}," +
            Members("@ph", "ph") + "]}").Replace('\'', '"')), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        var provenance = JsonSerializer.Serialize(ReplayProvenance.Without(ReadDraft(path, BaseDraft).ComposerProvenance));
        JsonAssert.HasMember(provenance, "name", "ph");
        Assert.DoesNotContain("@ph", provenance);
    }

    [Fact]
    public void EveryComposingVerbOutsideParsimonyCanRunInABatch()
    {
        var composing = CommandCatalog.All
            .Where(command => command.ResponseType == typeof(ComposedOperationsResponse))
            .Select(command => command.Name)
            .Where(name => !name.StartsWith("parsimony ", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal);

        Assert.Equal(composing, ProposalCommands.DraftComposers.Keys.Order(StringComparer.Ordinal));
    }

    private static string RuleEntry(string phoneme, string name, string? entryExtra = null, string? placement = null) =>
        "{\"verb\": \"compose-author-phonological-rule\"," + (entryExtra is null ? "" : entryExtra + ",") +
        "\"intent\": {\"name\": \"" + name + "\", \"direction\": \"simultaneous\"," +
        "\"input\": [{\"phoneme\": \"" + phoneme + "\"}], \"output\": [{\"phoneme\": \"" + phoneme + "\"}]," +
        "\"left\": [{\"phoneme\": \"" + phoneme + "\"}], \"right\": [{\"phoneme\": \"" + phoneme + "\"}]" +
        (placement is null ? "" : ", \"placement\": " + placement) + "}}";

    private static string Raw(params string[] entries) => "{\"intents\": [" + string.Join(",", entries) + "]}";

    private const string LongAlias = "\"as\": \"aliasthatistoolongforthelimit\"";

    [Fact]
    public void AnAliasOverTheLimitIsRefusedBeforeAnyIntentRuns()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            "{\"verb\": \"compose-author-phoneme\", \"intent\": {\"name\": \"o\", \"representations\": [\"o\"]}}",
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains("Intent 1", refused.Refusal!.Message);
        Assert.Contains("'as'", refused.Refusal.Message);
        Assert.Contains("21", refused.Refusal.Message);
        Assert.Equal("as", refused.Refusal.Facts["field"]);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
        _ = phoneme;
    }

    [Fact]
    public void AMissingRulePlacementIsRefusedAtItsIndexBeforeAnyIntentRuns()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            RuleEntry(phoneme, "first"), RuleEntry(phoneme, "second"))), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        Assert.Contains("Intent 1 (compose-author-phonological-rule)", refused.Refusal!.Message);
        Assert.Contains("requires declared placement", refused.Refusal.Message);
        Assert.Equal("placement", refused.Refusal.Facts["field"]);
        Assert.Equal("1", refused.Refusal.Facts["intentIndex"]);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
    }

    [Fact]
    public void ARulePlacedAfterALabelAnEarlierIntentInTheBatchCreatesPassesPreflightAndApplies()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var batch = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            RuleEntry(phoneme, "first", "\"as\": \"firstrule\""),
            RuleEntry(phoneme, "second", null, "{\"after\": \"@firstrule\"}"))), TestActors.Person);

        Assert.True(batch.Succeeded, batch.Refusal?.Message);
        Assert.True(ReadDraft(path, BaseDraft).Operations.Count > before);
        Assert.Equal(ReadDraft(path, BaseDraft).Operations.Count, batch.Value!.OperationCount);
    }

    [Fact]
    public void ABatchReportsEveryStaticProblemAtOnce()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}",
            RuleEntry(phoneme, "first"),
            RuleEntry(phoneme, "second"),
            RuleEntry(phoneme, "third", null, "{\"after\": \"@later\"}"),
            RuleEntry(phoneme, "fourth", "\"as\": \"later\"", "{\"after\": \"@bad label\"}"))), TestActors.Person);

        Assert.Equal("draft.invalid", refused.Refusal?.Code);
        var message = refused.Refusal!.Message;
        Assert.Contains("Intent 0 (compose-author-phoneme)", message);
        Assert.Contains("Intent 2 (compose-author-phonological-rule): a nonempty rule sequence requires declared placement", message);
        Assert.Contains("Intent 3 (compose-author-phonological-rule): Placement after label '@later' is a forward reference", message);
        Assert.DoesNotContain("Intent 4", message);
        Assert.Contains("the first 3", message);
        var items = JsonDocument.Parse(refused.Refusal.Facts["items"]).RootElement;
        Assert.Equal([0, 2, 3, 4], items.EnumerateArray().Select(item => item.GetProperty("index").GetInt32()));
        Assert.Contains("malformed", items[3].GetProperty("reason").GetString());
        Assert.Equal("4", refused.Refusal.Facts["itemCount"]);
        Assert.Equal("4", refused.Refusal.Facts["problemCount"]);
        Assert.Equal("0,2,3,4", refused.Refusal.Facts["problemIntents"]);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
    }

    private static string FiveWithTwoBad(string phoneme) => BatchJson(
    [
        ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "again", abbreviation = "V", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "front", abbreviation = "F", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "front too", abbreviation = "F", members = new[] { phoneme } }),
        ("compose-author-natural-class", new { name = "back", abbreviation = "B", members = new[] { phoneme } }),
    ]);

    [Fact]
    public void TwoBadItemsOutOfFiveAreBothListedAndNothingIsStaged()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, FiveWithTwoBad(phoneme)), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal("draft.invalid", refused.Refusal!.Code);
        Assert.Contains("2 intents were refused", refused.Refusal.Message);
        Assert.Contains("Intent 1 (compose-author-natural-class)", refused.Refusal.Message);
        Assert.Contains("Intent 3 (compose-author-natural-class)", refused.Refusal.Message);
        var items = JsonDocument.Parse(refused.Refusal.Facts["items"]).RootElement.EnumerateArray().ToArray();
        Assert.Equal([1, 3], items.Select(item => item.GetProperty("index").GetInt32()));
        Assert.All(items, item =>
        {
            Assert.Equal("compose-author-natural-class", item.GetProperty("composer").GetString());
            Assert.Equal("draft.invalid", item.GetProperty("code").GetString());
            Assert.Contains("already exists", item.GetProperty("reason").GetString());
        });
        Assert.False(items[0].TryGetProperty("afterFailedItem", out _));
        Assert.True(items[1].GetProperty("afterFailedItem").GetBoolean());
        Assert.Equal("2", refused.Refusal.Facts["itemCount"]);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
    }

    [Fact]
    public void ValidateComposesEveryItemAndStagesNothing()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var bad = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, FiveWithTwoBad(phoneme), null, true), TestActors.Person);
        Assert.False(bad.Succeeded);
        Assert.Equal([1, 3], JsonDocument.Parse(bad.Refusal!.Facts["items"]).RootElement.EnumerateArray()
            .Select(item => item.GetProperty("index").GetInt32()));
        Assert.Contains("validate only", bad.Refusal.Message);

        var good = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson(
        [
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
            ("compose-author-natural-class", new { name = "front", abbreviation = "F", members = new[] { phoneme } }),
        ]), null, true), TestActors.Person);
        Assert.True(good.Succeeded, good.Refusal?.Message);
        Assert.True(good.Value!.Validated);
        Assert.Equal(2, good.Value.Intents.Count);
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);

        var real = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson(
        [
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
        ])), TestActors.Person);
        Assert.True(real.Succeeded, real.Refusal?.Message);
        Assert.Null(real.Value!.Validated);
    }

    [Fact]
    public void TheItemsListIsCappedAtOneThousandAndCountsTheRest()
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var entry = "{\"verb\": \"not-a-verb\", \"intent\": {}}";

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(Enumerable.Repeat(entry, 1002).ToArray())), TestActors.Person);

        Assert.False(refused.Succeeded);
        var items = JsonDocument.Parse(refused.Refusal!.Facts["items"]).RootElement;
        Assert.Equal(1000, items.GetArrayLength());
        Assert.Equal("1002", refused.Refusal.Facts["itemCount"]);
        Assert.Equal("2", refused.Refusal.Facts["itemsOmitted"]);
        Assert.Contains("1002 problems found", refused.Refusal.Message);
        Assert.Contains("the first 3", refused.Refusal.Message);
        Assert.DoesNotContain("Intent 3 (not-a-verb)", refused.Refusal.Message);
    }

    [Fact]
    public void TheItemsListIsCappedOnTheComposerPathToo()
    {
        var (path, phoneme) = shared.RestoreStarted(pristine);
        var intents = new List<(string Verb, object Intent)>
        {
            ("compose-author-natural-class", new { name = "vowels", abbreviation = "V", members = new[] { phoneme } }),
        };
        for (var index = 0; index < 1002; index++)
            intents.Add(("compose-author-natural-class", new { name = "again", abbreviation = "V", members = new[] { phoneme } }));

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, BatchJson([.. intents])), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Equal(1000, JsonDocument.Parse(refused.Refusal!.Facts["items"]).RootElement.GetArrayLength());
        Assert.Equal("1002", refused.Refusal.Facts["itemCount"]);
        Assert.Equal("2", refused.Refusal.Facts["itemsOmitted"]);
        Assert.Contains("the first 3", refused.Refusal.Message);
    }

    [Fact]
    public void ARefusedItemBesideAnEditOfADraftCreatedClassLeavesTheEditAndLaterItemsUnaffected()
    {
        var (path, _) = shared.RestoreStarted(pristine);
        var created = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            "{\"verb\": \"compose-author-phoneme\", \"as\": \"pa\", \"intent\": {\"name\": \"qa\", \"representations\": [\"qa\"]}}",
            "{\"verb\": \"compose-author-phoneme\", \"as\": \"pb\", \"intent\": {\"name\": \"qb\", \"representations\": [\"qb\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"as\": \"nc\", \"intent\": {\"name\": \"qs\", \"abbreviation\": \"QS\", \"members\": [\"@pa\", \"@pb\"]}}")), TestActors.Person);
        Assert.True(created.Succeeded, created.Refusal?.Message);
        var classId = created.Value!.Intents[2].CreatedObjects.First(item => item.Kind.Contains("NaturalClass", StringComparison.OrdinalIgnoreCase)).Id;
        var aId = created.Value.Intents[0].CreatedObjects.First().Id;
        var bId = created.Value.Intents[1].CreatedObjects.First().Id;
        var before = ReadDraft(path, BaseDraft).Operations.Count;

        var batch = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            "{\"verb\": \"compose-edit-natural-class\", \"intent\": {\"target\": \"" + classId + "\", \"expectedMembers\": [\"" + aId + "\", \"" + bId + "\"], \"members\": [\"" + aId + "\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"intent\": {\"name\": \"dup\", \"abbreviation\": \"QS\", \"members\": [\"" + aId + "\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"intent\": {\"name\": \"fine\", \"abbreviation\": \"FN\", \"members\": [\"" + aId + "\"]}}")), TestActors.Person);

        Assert.False(batch.Succeeded);
        Assert.Equal([1], JsonDocument.Parse(batch.Refusal!.Facts["items"]).RootElement.EnumerateArray()
            .Select(item => item.GetProperty("index").GetInt32()));
        Assert.Equal(before, ReadDraft(path, BaseDraft).Operations.Count);
        var validated = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            "{\"verb\": \"compose-edit-natural-class\", \"intent\": {\"target\": \"" + classId + "\", \"expectedMembers\": [\"" + aId + "\", \"" + bId + "\"], \"members\": [\"" + aId + "\"]}}",
            "{\"verb\": \"compose-author-natural-class\", \"intent\": {\"name\": \"fine\", \"abbreviation\": \"FN\", \"members\": [\"" + aId + "\"]}}"), null, true), TestActors.Person);
        Assert.True(validated.Succeeded, validated.Refusal?.Message);
    }

    [Fact]
    public void AFailedBatchLeavesNoEmptyDraftBehindAndTheNextNewDraftSucceeds()
    {
        var path = shared.RestorePristine(pristine);
        Assert.True(ProposalCommands.New(new(path, Version, "gone", "Failed batch"), TestActors.Person).Succeeded);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "gone", Raw(
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.Contains("discarded", refused.Refusal!.Message);
        var again = ProposalCommands.New(new(path, Version, "gone", "Second try"), TestActors.Person);
        Assert.True(again.Succeeded, again.Refusal?.Message);
    }

    [Fact]
    public void AFailedBatchKeepsADraftThatAlreadyHoldsWork()
    {
        var (path, _) = shared.RestoreStarted(pristine);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, BaseDraft, Raw(
            "{\"verb\": \"compose-author-phoneme\"," + LongAlias + ", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.False(refused.Succeeded);
        Assert.DoesNotContain("discarded", refused.Refusal!.Message);
        Assert.NotEmpty(ReadDraft(path, BaseDraft).Operations);
    }

    [Fact]
    public void AnEmptyDraftNameIsRefusedAsNotFound()
    {
        var path = shared.RestorePristine(pristine);

        var refused = ProposalCommands.ComposeBatch(new(path, Version, "", Raw(
            "{\"verb\": \"compose-author-phoneme\", \"intent\": {\"name\": \"u\", \"representations\": [\"u\"]}}")), TestActors.Person);

        Assert.False(refused.Succeeded);
    }

    private static string StartDraft(string path, string draft)
    {
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Batch comparison"), TestActors.Person).Succeeded);
        var phoneme = ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft,
            "compose-author-phoneme", JsonSerializer.Serialize(new { name = "a", representations = new[] { "a" } })), TestActors.Person);
        Assert.True(phoneme.Succeeded, phoneme.Refusal?.Message);
        return phoneme.Value!.Operations.Single(operation =>
            operation.Kind.EndsWith("/createPhonemes", StringComparison.Ordinal)).EntityId!;
    }

    private static (string Verb, object Intent)[] Intents(string phoneme) =>
    [
        ("compose-author-phoneme", new { name = "i", representations = new[] { "i" } }),
        ("compose-author-natural-class", new { name = "front", abbreviation = "F", members = new[] { phoneme } }),
        ("compose-author-environment", new
        {
            name = "after a", left = new[] { new { phoneme } }, right = Array.Empty<object>(),
        }),
        ("compose-author-phoneme", new { name = "u", representations = new[] { "u" } }),
        ("compose-author-phonological-rule", new
        {
            name = "round a",
            direction = "simultaneous",
            input = new[] { new { phoneme } },
            output = new[] { new { phoneme } },
            left = new[] { new { phoneme } },
            right = new[] { new { phoneme } },
        }),
    ];

    private static string BatchJson((string Verb, object Intent)[] intents) =>
        JsonSerializer.Serialize(new { intents = intents.Select(item => new { verb = item.Verb, intent = item.Intent }) });

    private static CommandOutcome<ComposedOperationsResponse> RunSingle(string path, string draft, string verb,
        object intent)
    {
        var json = JsonSerializer.Serialize(intent);
        return verb switch
        {
            "compose-author-phoneme" => ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-phoneme", json), TestActors.Person),
            "compose-author-natural-class" => ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-natural-class", json), TestActors.Person),
            "compose-author-environment" => ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-environment", json), TestActors.Person),
            "compose-author-phonological-rule" => ProposalCommands.ComposeIntent(new ComposeIntentRequest(path, Version, draft, "compose-author-phonological-rule", json), TestActors.Person),
            _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, null),
        };
    }

    private static DraftDocument ReadDraft(string path, string draft)
    {
        var loaded = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<DraftDocument>.Success(ProposalCommands.DeserializeDraft(
                new ProposalRepository(database).GetDraft(draft).ProposalJson!)));
        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        return loaded.Value!;
    }

    private static void AssertCreatedObjectsMatch(ComposedOperationsResponse response)
    {
        var expected = response.Operations.Where(operation => operation.EntityId is not null)
            .Select(operation => new CreatedObject(operation.EntityId!, operation.Kind)).ToArray();
        Assert.Equal(expected, response.CreatedObjects);
    }

    private static void AssertCreatedObjectsMatch(ComposedIntentResult result)
    {
        var expected = result.Operations.Where(operation => operation.EntityId is not null)
            .Select(operation => new CreatedObject(operation.EntityId!, operation.Kind)).ToArray();
        Assert.Equal(expected, result.CreatedObjects);
    }

    [Fact]
    public void ABatchThatRunsOutOfMemoryHasItsOwnRefusalAndKeepsTheEmptyDraft()
    {
        var path = shared.RestorePristine(pristine);
        Assert.True(ProposalCommands.New(new(path, Version, "large", "Too large"), TestActors.Person).Succeeded);
        var before = JsonSerializer.Serialize(ReadDraft(path, "large"));
        CommandOutcome<ComposedBatchResponse> refused;
        ProposalCommands.BeforeDraftSave.Value = _ => throw new OutOfMemoryException();
        try
        {
            refused = ProposalCommands.ComposeBatch(new(path, Version, "large", BatchJson(
            [
                ("compose-author-phoneme", new { name = "i", representations = new[] { "i" } }),
                ("compose-author-phoneme", new { name = "u", representations = new[] { "u" } }),
            ])), TestActors.Person);
        }
        finally
        {
            ProposalCommands.BeforeDraftSave.Value = null;
        }

        Assert.Equal(RefusalCodes.DraftOutOfMemory, refused.Refusal!.Code);
        Assert.Equal("2", refused.Refusal.Facts!["batchSize"]);
        Assert.Contains($"memory budget of {refused.Refusal.Facts["budgetMegabytes"]} MB", refused.Refusal.Message);
        Assert.Contains("smaller batch", refused.Refusal.Message);
        Assert.Contains("MOTIF_MEMORY_BUDGET", refused.Refusal.Message);
        Assert.DoesNotContain("repeat the call", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, JsonSerializer.Serialize(ReadDraft(path, "large")));
    }

    [Fact]
    public void AnMcpComposeOutOfMemoryBeforeSaveAsksAPersonToRaiseTheBudgetAndRestart()
    {
        var path = shared.RestorePristine(pristine);
        string vernacular;
        using (var cache = new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().LoadScratchCopy(path))
            vernacular = cache.ServiceLocator.WritingSystems.DefaultVernacularWritingSystem.Id;
        var mcp = SIL.Motif.Contract.Requests.Actor.Agent("mcp:assistant");
        Assert.True(ProposalCommands.New(new(path, Version, "mcp-large", "Too large"), mcp).Succeeded);
        CommandOutcome<ComposedBatchResponse> refused;
        ProposalCommands.BeforeDraftSave.Value = _ => throw new OutOfMemoryException();
        try
        {
            refused = ProposalCommands.ComposeBatch(new(path, Version, "mcp-large", BatchJson(
            [
                ("compose-author-text", new
                {
                    title = "T",
                    ws = vernacular,
                    paragraphs = new[] { new { segments = new[] { new[] { "hello" } } } },
                }),
            ])), mcp);
        }
        finally
        {
            ProposalCommands.BeforeDraftSave.Value = null;
        }

        Assert.Equal(RefusalCodes.DraftOutOfMemory, refused.Refusal!.Code);
        Assert.Contains("ask a person to set MOTIF_MEMORY_BUDGET", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("restart the MCP server", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("repeat the call", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ABatchThatRunsOutOfMemoryAfterSaveReportsTheSavedDraftAndOperationCount()
    {
        var path = shared.RestorePristine(pristine);
        Assert.True(ProposalCommands.New(new(path, Version, "saved-oom", "Saved before OOM"), TestActors.Person).Succeeded);
        CommandOutcome<ComposedBatchResponse> refused;
        ProposalCommands.AfterDraftSave.Value = _ => throw new OutOfMemoryException();
        try
        {
            refused = ProposalCommands.ComposeBatch(new(path, Version, "saved-oom", BatchJson(
            [
                ("compose-author-phoneme", new { name = "i", representations = new[] { "i" } }),
                ("compose-author-phoneme", new { name = "u", representations = new[] { "u" } }),
            ])), TestActors.Person);
        }
        finally
        {
            ProposalCommands.AfterDraftSave.Value = null;
        }

        var savedCount = ReadDraft(path, "saved-oom").Operations.Count;
        Assert.True(savedCount > 0);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.DraftOutOfMemory, refused.Refusal!.Code);
        Assert.Equal("true", refused.Refusal.Facts["saved"]);
        Assert.Equal(savedCount.ToString(System.Globalization.CultureInfo.InvariantCulture), refused.Refusal.Facts["operationCount"]);
        Assert.Contains("was saved", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{savedCount} operations", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("show", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("Do not repeat", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASingleComposeThatRunsOutOfMemoryAfterSaveReportsTheSavedDraftAndOperationCount()
    {
        var path = shared.RestorePristine(pristine);
        Assert.True(ProposalCommands.New(new(path, Version, "single-oom", "Saved before OOM"), TestActors.Person).Succeeded);
        CommandOutcome<ComposedOperationsResponse> refused;
        ProposalCommands.AfterDraftSave.Value = _ => throw new OutOfMemoryException();
        try
        {
            refused = ProposalCommands.ComposeIntent(new(path, Version, "single-oom", "compose-author-phoneme",
                JsonSerializer.Serialize(new { name = "i", representations = new[] { "i" } })), TestActors.Person);
        }
        finally
        {
            ProposalCommands.AfterDraftSave.Value = null;
        }

        var savedCount = ReadDraft(path, "single-oom").Operations.Count;
        Assert.True(savedCount > 0);
        Assert.False(refused.Succeeded);
        Assert.Equal(RefusalCodes.DraftOutOfMemory, refused.Refusal!.Code);
        Assert.Equal("true", refused.Refusal.Facts["saved"]);
        Assert.Equal(savedCount.ToString(System.Globalization.CultureInfo.InvariantCulture), refused.Refusal.Facts["operationCount"]);
        Assert.Contains("was saved", refused.Refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"{savedCount} operations", refused.Refusal.Message, StringComparison.Ordinal);
        Assert.Contains("show", refused.Refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ComposingManyEntriesCostsTheSamePerEntryOverFixedAndLargerLexicons()
    {
        var (smallPath, vernacular, analysis, categoryId) = PrepareSeededLexicon(100);
        var (largePath, _, _, largeCategoryId) = PrepareSeededLexicon(400);
        try
        {
            // Warm up JIT and first-use tables on a throwaway draft before measuring allocations.
            Assert.True(ProposalCommands.New(new(smallPath, Version, "warmup", "Warm up"), TestActors.Person).Succeeded);
            var warm = ProposalCommands.ComposeBatch(new(smallPath, Version, "warmup", EntryBatchJson("w", 1, vernacular, analysis, categoryId)), TestActors.Person);
            Assert.True(warm.Succeeded, warm.Refusal?.Message);

            var (_, bytes100On100) = MeasureEntryBatch(smallPath, "s100", "a", 100, vernacular, analysis, categoryId);
            var (_, bytes400On100) = MeasureEntryBatch(smallPath, "s400", "b", 400, vernacular, analysis, categoryId);
            var (_, bytes100On400) = MeasureEntryBatch(largePath, "l100", "c", 100, vernacular, analysis, largeCategoryId);

            output.WriteLine($"100 entries / 100 lexicon: {bytes100On100:N0} bytes ({bytes100On100 / 100:N0}/entry)");
            output.WriteLine($"400 entries / 100 lexicon: {bytes400On100:N0} bytes ({bytes400On100 / 400:N0}/entry)");
            output.WriteLine($"100 entries / 400 lexicon: {bytes100On400:N0} bytes ({bytes100On400 / 100:N0}/entry)");

            WorkBudget.AssertGrowth(bytes100On100, 100, bytes400On100, 400, "composing entries over the same lexicon");
            // Building the lookup index once grows linearly with the lexicon, never per new entry.
            WorkBudget.AssertGrowth(bytes100On100, 100, bytes100On400, 400, "composing 100 entries over a 4x larger lexicon", slack: 0.5);
        }
        finally
        {
            TryDeleteDir(Path.GetDirectoryName(smallPath)!);
            TryDeleteDir(Path.GetDirectoryName(largePath)!);
        }
    }

    private (string Path, string Vernacular, string Analysis, Guid CategoryId) PrepareSeededLexicon(int existingCount)
    {
        var dir = MachineScope.UniqueScratch($"motif-compose-scale-{existingCount}-");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, NewLangProjFixture.ProjectName + ".fwdata");
        string vernacular;
        string analysis;
        Guid categoryId;
        using (var cache = pristine.NewScratch())
        {
            vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
            analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
            categoryId = pristine.Seed.PartOfSpeechId;
            var services = cache.ServiceLocator;
            var entryFactory = services.GetInstance<ILexEntryFactory>();
            var stemFactory = services.GetInstance<IMoStemAllomorphFactory>();
            var msaFactory = services.GetInstance<IMoStemMsaFactory>();
            var senseFactory = services.GetInstance<ILexSenseFactory>();
            var stemType = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            var pos = services.GetInstance<IPartOfSpeechRepository>().GetObject(categoryId);
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                for (var index = 0; index < existingCount; index++)
                {
                    var entry = entryFactory.Create();
                    var form = stemFactory.Create();
                    entry.LexemeFormOA = form;
                    form.MorphTypeRA = stemType;
                    form.Form.set_String(cache.DefaultVernWs, TsStringUtils.MakeString($"seed{index:D4}", cache.DefaultVernWs));
                    var msa = msaFactory.Create();
                    entry.MorphoSyntaxAnalysesOC.Add(msa);
                    msa.PartOfSpeechRA = pos;
                    var sense = senseFactory.Create();
                    entry.SensesOS.Add(sense);
                    sense.MorphoSyntaxAnalysisRA = msa;
                    sense.Gloss.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString($"seedgloss{index:D4}", cache.DefaultAnalWs));
                }
            });
            new SIL.Motif.Host.LcmUtils.FwDataProjectLoader().SavePrivate(cache);
            PristineProjectFixture.CopyFieldWorksProjectFiles(Path.GetDirectoryName(cache.ProjectId.Path)!, dir);
        }
        return (path, vernacular, analysis, categoryId);
    }

    private static (ComposedBatchResponse Result, long AllocatedBytes) MeasureEntryBatch(
        string path, string draft, string prefix, int count, string vernacular, string analysis, Guid categoryId)
    {
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Scale guard"), TestActors.Person).Succeeded);
        var json = EntryBatchJson(prefix, count, vernacular, analysis, categoryId);
        var (outcome, bytes) = WorkBudget.Measure(() =>
            ProposalCommands.ComposeBatch(new(path, Version, draft, json), TestActors.Person));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.Equal(count, outcome.Value!.Intents.Count);
        return (outcome.Value, bytes);
    }

    private static string EntryBatchJson(string prefix, int count, string vernacular, string analysis, Guid categoryId) =>
        JsonSerializer.Serialize(new
        {
            intents = Enumerable.Range(0, count).Select(index => new
            {
                verb = "compose-author-lexical-entry",
                intent = new
                {
                    form = $"{prefix}form{index:D4}",
                    formWs = vernacular,
                    morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                    gloss = $"{prefix}gloss{index:D4}",
                    analysisWs = analysis,
                    msa = new { kind = "stem", category = CanonicalId.FromGuid(categoryId).Value },
                },
            }),
        });

    private static void TryDeleteDir(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Minted identities differ between the two Drafts, so each is replaced by its first-appearance order.
    private static string Normalized(string path, string draft)
    {
        var document = ReadDraft(path, draft);
        var text = JsonSerializer.Serialize(new { document.Operations, ComposerProvenance = ReplayProvenance.Without(document.ComposerProvenance) });
        var tokens = document.Operations
            .SelectMany(operation => new[] { operation.OperationId, operation.EntityId })
            .OfType<string>().Distinct().Select((id, index) => (id, token: $"#{index}"));
        foreach (var (id, token) in tokens)
            text = text.Replace(id, token, StringComparison.Ordinal);
        return text;
    }
}
