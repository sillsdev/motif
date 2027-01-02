using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Catalog;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>An agent's grammar change cites a Guide section on every staging route; a person's may.</summary>
[Trait("MotifTestLevel", "Integration")]
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class GuideCiteRequiredTests(
    PristineProjectFixture pristine,
    GuideCiteRequiredTests.SharedGuideCiteFixture shared)
    : IClassFixture<GuideCiteRequiredTests.SharedGuideCiteFixture>
{
    private static string Version => MotifProductVersion.CurrentText;
    private static int _drafts;
    private const string Verb = "compose-author-alternate-form";

    internal sealed record World(string Path, string Intent, string Sense);

    /// <summary>Builds the seeded Guide world once and restores a clean snapshot at a stable path.</summary>
    public sealed class SharedGuideCiteFixture : IDisposable
    {
        private readonly string _root = MachineScope.UniqueScratch("motif-guide-cite-shared-");
        private readonly string _workDir;
        private readonly string _snapshotDir;
        private SnapshotMeta? _meta;

        public SharedGuideCiteFixture()
        {
            _workDir = Path.Combine(_root, "work");
            _snapshotDir = Path.Combine(_root, "base-snapshot");
        }

        internal World RestoreBase(PristineProjectFixture pristine)
        {
            var meta = EnsureSnapshot(pristine);
            RestoreDirectory(_snapshotDir, _workDir, meta.FwDataName);
            return new World(Path.Combine(_workDir, meta.FwDataName), meta.Intent, meta.Sense);
        }

        private SnapshotMeta EnsureSnapshot(PristineProjectFixture pristine)
        {
            if (_meta is not null) return _meta;
            string sourceDir;
            string fwDataName;
            string intent;
            string sense;
            using (var cache = pristine.NewScratch())
            {
                SeededGdrs.Seed(cache);
                var vern = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
                var entry = CanonicalId.FromGuid(pristine.Seed.FirstEntryId).Value;
                sense = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexSenseRepository>()
                    .AllInstances().First().Guid).Value;
                intent = JsonSerializer.Serialize(new
                {
                    entry, form = "variant", formWs = vern,
                    morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
                });
                new FwDataProjectLoader().SavePrivate(cache);
                sourceDir = Path.GetDirectoryName(cache.ProjectId.Path)!;
                fwDataName = Path.GetFileName(cache.ProjectId.Path);
            }
            // Cache is disposed above so no .fwdata.lock is held when copying.
            try
            {
                QuiesceAllDatabases(_workDir);
                if (Directory.Exists(_workDir))
                    Directory.Delete(_workDir, recursive: true);
                PristineProjectFixture.CopyFieldWorksProjectFiles(sourceDir, _workDir);
                var workFwDataPath = Path.Combine(_workDir, fwDataName);
                using (ProjectMotifDatabase.Open(workFwDataPath)) { }
                SnapshotDirectoryAtomic(_workDir, workFwDataPath, _snapshotDir);
            }
            catch
            {
                TryDeleteDirectory(_snapshotDir);
                QuiesceAllDatabases(_workDir);
                TryDeleteDirectory(_workDir);
                throw;
            }
            _meta = new SnapshotMeta(fwDataName, intent, sense);
            return _meta;
        }

        private static void SnapshotDirectoryAtomic(string sourceDir, string fwDataPath, string targetDir)
        {
            var storePath = SourceApprovalTestBase.StorePathFor(fwDataPath);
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

        private static void RestoreDirectory(string snapshotDir, string workDir, string fwDataName)
        {
            var workFwDataPath = Path.Combine(workDir, fwDataName);
            var workStorePath = SourceApprovalTestBase.StorePathFor(workFwDataPath);
            var workDatabases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workStorePath };
            if (Directory.Exists(workDir))
                foreach (var db in Directory.EnumerateFiles(
                             workDir, "*.motif.db", SearchOption.AllDirectories))
                    workDatabases.Add(db);
            QuiesceAllDatabases(workDir);
            StoreFiles.Quiesce(workStorePath);
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
            foreach (var db in workDatabases)
                StoreFiles.DeleteOrphanSidecars(db);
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
                foreach (var databasePath in Directory.EnumerateFiles(
                             root, pattern, SearchOption.AllDirectories))
                {
                    try { StoreFiles.Quiesce(databasePath); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            if (_meta is not null)
            {
                try
                {
                    StoreFiles.Quiesce(SourceApprovalTestBase.StorePathFor(
                        Path.Combine(_workDir, _meta.FwDataName)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            QuiesceAllDatabases(_root);
            TryDeleteDirectory(_root);
        }

        private sealed record SnapshotMeta(string FwDataName, string Intent, string Sense);
    }

    private World NewWorld() => shared.RestoreBase(pristine);

    private static string NewDraft(World world, Actor actor)
    {
        var name = "cite-" + Interlocked.Increment(ref _drafts);
        Assert.True(ProposalCommands.New(new(world.Path, Version, name, "Cite"), actor).Succeeded);
        return name;
    }

    // A person's Apply and an agent's both run the same rules; the caller identity decides which apply.
    private static Refusal? Admit(string path, string proposalId, IReadOnlyList<OperationEnvelope> operations, Actor actor)
    {
        var project = new SIL.Motif.Contract.Projects.ProjectLocator(path, "cite");
        using var database = ProjectMotifDatabase.Open(path);
        return ApplyAdmission.Check(new ApplyAdmissionContext(database, project, CanonicalId.Parse(proposalId),
            () => operations, actor), ApplyAdmissionPhase.Readiness);
    }

    private static DraftDocument Read(string path, string draft)
    {
        var loaded = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<DraftDocument>.Success(ProposalCommands.DeserializeDraft(
                new ProposalRepository(database).GetDraft(draft).ProposalJson!)));
        Assert.True(loaded.Succeeded, loaded.Refusal?.Message);
        return loaded.Value!;
    }

    // A refused batch discards the empty Draft it was aimed at, so a missing Draft counts as nothing staged.
    private static void AssertNothingStaged(World world, string draft)
    {
        try
        {
            Assert.Empty(Read(world.Path, draft).Operations);
        }
        catch (KeyNotFoundException)
        {
        }
    }

    private static CommandOutcome<object> Erase<T>(CommandOutcome<T> outcome) where T : class =>
        outcome.Succeeded ? CommandOutcome<object>.Success(outcome.Value!) : CommandOutcome<object>.Refused(outcome.Refusal!);

    private static CommandOutcome<object> Stage(string route, World world, string draft, string? guides = null, Actor? actor = null)
    {
        ArgumentNullException.ThrowIfNull(actor);
        var rowGuides = guides is null ? "" : ",\"guides\":" + JsonSerializer.Serialize(guides.Split(','));
        switch (route)
        {
            case "compose":
                using (var document = JsonDocument.Parse(world.Intent))
                    return Erase(ProposalCommands.Compose(new ComposeRequest(world.Path, Version, draft,
                        [new ComposeStepRequest(Verb, document.RootElement.Clone(),
                            Guides: guides?.Split(','))]), actor));
            case "batch":
                return Erase(ProposalCommands.ComposeBatch(new ComposeBatchRequest(world.Path, Version, draft,
                    "{\"intents\":[{\"verb\":\"" + Verb + "\",\"intent\":" + world.Intent + rowGuides + "}]}"), actor));
            default:
                return Erase(ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, draft, Verb, world.Intent), actor));
        }
    }

    private static IEnumerable<OperationGuideRefs?> Refs(DraftDocument draft) =>
        draft.Operations.Select(operation => OperationGuideRefs.FromProvenance(operation.Provenance));

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnAgentWithoutAGuideIsRefusedAndNothingIsStaged(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        var outcome = Stage(route, world, draft, actor: TestActors.Mcp);
        Assert.False(outcome.Succeeded);
        Assert.Equal(RefusalCodes.GuideCiteRequired, outcome.Refusal!.Code);
        Assert.Contains("--guide", outcome.Refusal.Message);
        AssertNothingStaged(world, draft);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnAgentWithADefaultGuideStagesWithTheSectionRecorded(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        using var scope = GuideCitation.Enter(["GDR-1"]);
        var outcome = Stage(route, world, draft, actor: TestActors.Mcp);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var refs = Refs(Read(world.Path, draft)).ToArray();
        Assert.NotEmpty(refs);
        Assert.All(refs, r => { Assert.Equal(OperationGuideRefs.Agent, r!.By); Assert.Single(r.Sections); });
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    public void AnAgentWithAPerRowGuideAndNoDefaultStagesWithThatSection(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        var outcome = Stage(route, world, draft, "GDR-2", TestActors.Mcp);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.All(Refs(Read(world.Path, draft)), r => Assert.Single(r!.Sections));
    }

    [Fact]
    public void APerRowGuideReplacesTheDefaultRatherThanMergingWithIt()
    {
        var world = NewWorld();
        var defaultDraft = NewDraft(world, TestActors.Mcp);
        var rowDraft = NewDraft(world, TestActors.Mcp);
        using var scope = GuideCitation.Enter(["GDR-1"]);
        Assert.True(Stage("batch", world, defaultDraft, actor: TestActors.Mcp).Succeeded);
        Assert.True(Stage("batch", world, rowDraft, "GDR-2", TestActors.Mcp).Succeeded);
        var byDefault = Refs(Read(world.Path, defaultDraft)).First()!.Sections.Single();
        var byRow = Refs(Read(world.Path, rowDraft)).First()!.Sections.Single();
        Assert.NotEqual(byDefault, byRow);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void AnUnresolvedSectionIsRefusedForAnAgentAndForAPerson(string route)
    {
        var world = NewWorld();
        var agentDraft = NewDraft(world, TestActors.Mcp);
        var personDraft = NewDraft(world, TestActors.Person);
        using (GuideCitation.Enter(["GDR-999"]))
            Assert.Equal(RefusalCodes.GuideCiteRequired, Stage(route, world, agentDraft, actor: TestActors.Mcp).Refusal!.Code);
        using (GuideCitation.Enter(["GDR-999"]))
            Assert.Equal(RefusalCodes.GuideCiteRequired, Stage(route, world, personDraft, actor: TestActors.Person).Refusal!.Code);
        AssertNothingStaged(world, agentDraft);
        AssertNothingStaged(world, personDraft);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void APersonWithoutAGuideStagesAndRecordsNoCitation(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Person);
        var outcome = Stage(route, world, draft, actor: TestActors.Person);
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        Assert.All(Refs(Read(world.Path, draft)), Assert.Null);
    }

    [Fact]
    public void APersonMayCiteASectionAndItIsRecordedAsAPersons()
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Person);
        using var scope = GuideCitation.Enter(["GDR-1"]);
        Assert.True(Stage("intent", world, draft, actor: TestActors.Person).Succeeded);
        Assert.All(Refs(Read(world.Path, draft)), r => Assert.Equal(OperationGuideRefs.Person, r!.By));
    }

    [Fact]
    public void TheDirectSetGlossRouteNeedsAGuideFromAnAgent()
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        var request = new AddSetGlossRequest(world.Path, Version, draft, world.Sense, "en", "eat (demo)");
        var refused = ProposalCommands.AddSetGloss(request, TestActors.Mcp);
        Assert.Equal(RefusalCodes.GuideCiteRequired, refused.Refusal!.Code);
        using (GuideCitation.Enter(["GDR-1"]))
            Assert.True(ProposalCommands.AddSetGloss(request, TestActors.Mcp).Succeeded);
        Assert.All(Refs(Read(world.Path, draft)), r => Assert.Equal(OperationGuideRefs.Agent, r!.By));
    }

    [Fact]
    public void TheDirectSetGlossRouteLetsAPersonStageWithoutAGuide()
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Person);
        Assert.True(ProposalCommands.AddSetGloss(new(world.Path, Version, draft, world.Sense, "en", "eat (demo)"), TestActors.Person).Succeeded);
    }

    [Fact]
    public void ExplicitActorControlsGuideCitationsForAgentsAndPersons()
    {
        var world = NewWorld();
        var entryId = CanonicalId.Parse(JsonDocument.Parse(world.Intent).RootElement.GetProperty("entry").GetString()!).Value;

        // Agent requires a Guide and records Agent.
        var agentOverPerson = NewDraft(world, TestActors.Agent);
        var glossRefused = ProposalCommands.AddSetGloss(
            new(world.Path, Version, agentOverPerson, world.Sense, "en", "agent gloss"), TestActors.Agent);
        Assert.Equal(RefusalCodes.GuideCiteRequired, glossRefused.Refusal!.Code);
        var delRefused = ProposalCommands.AddDeleteLexemeForm(
            new(world.Path, Version, agentOverPerson, entryId), TestActors.Agent);
        Assert.Equal(RefusalCodes.GuideCiteRequired, delRefused.Refusal!.Code);

        using (GuideCitation.Enter(["GDR-1"]))
            Assert.True(ProposalCommands.AddSetGloss(
                new(world.Path, Version, agentOverPerson, world.Sense, "en", "agent gloss"), TestActors.Agent).Succeeded);
        Assert.All(Refs(Read(world.Path, agentOverPerson)), r => Assert.Equal(OperationGuideRefs.Agent, r!.By));

        // Person succeeds without a Guide and records no citation.
        var personOverAgent = NewDraft(world, TestActors.Person);
        Assert.True(ProposalCommands.AddSetGloss(
            new(world.Path, Version, personOverAgent, world.Sense, "en", "person gloss"), TestActors.Person).Succeeded);
        Assert.True(ProposalCommands.AddDeleteLexemeForm(
            new(world.Path, Version, personOverAgent, entryId), TestActors.Person).Succeeded);
        Assert.All(Refs(Read(world.Path, personOverAgent)), Assert.Null);
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void ExplicitAgentActorRequiresGuideCitationOnEveryBatchRoute(string route)
    {
        var world = NewWorld();
        var refused = Stage(route, world, NewDraft(world, TestActors.Agent), actor: TestActors.Agent);
        Assert.Equal(RefusalCodes.GuideCiteRequired, refused.Refusal!.Code);
        var draft = NewDraft(world, TestActors.Agent);
        using var scope = GuideCitation.Enter(["GDR-1"]);
        var staged = Stage(route, world, draft, actor: TestActors.Agent);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.All(Refs(Read(world.Path, draft)), r => Assert.Equal(OperationGuideRefs.Agent, r!.By));
    }

    [Theory]
    [InlineData("compose")]
    [InlineData("batch")]
    [InlineData("intent")]
    public void ExplicitPersonActorSucceedsWithoutCitationOnEveryBatchRoute(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Person);
        var staged = Stage(route, world, draft, actor: TestActors.Person);
        Assert.True(staged.Succeeded, staged.Refusal?.Message);
        Assert.All(Refs(Read(world.Path, draft)), Assert.Null);
    }

    [Fact]
    public void ExplicitActorControlsGuideCitationsForTypedComposer()
    {
        var world = NewWorld();

        var agentDraft = NewDraft(world, TestActors.Agent);
        var refused = ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, agentDraft, "compose-author-alternate-form", world.Intent), TestActors.Agent);
        Assert.Equal(RefusalCodes.GuideCiteRequired, refused.Refusal!.Code);

        using (GuideCitation.Enter(["GDR-1"]))
        {
            var staged = ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, agentDraft, "compose-author-alternate-form", world.Intent), TestActors.Agent);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
        }
        Assert.All(Refs(Read(world.Path, agentDraft)), r => Assert.Equal(OperationGuideRefs.Agent, r!.By));

        var personDraft = NewDraft(world, TestActors.Person);
        var personStaged = ProposalCommands.ComposeIntent(new ComposeIntentRequest(world.Path, Version, personDraft, "compose-author-alternate-form", world.Intent), TestActors.Person);
        Assert.True(personStaged.Succeeded, personStaged.Refusal?.Message);
        Assert.All(Refs(Read(world.Path, personDraft)), Assert.Null);
    }

    [Fact]
    public void AgentApplyIsRefusedAProposalHoldingAnUncitedAgentOperation()
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        using (GuideCitation.Enter(["GDR-1"]))
            Assert.True(Stage("intent", world, draft, actor: TestActors.Mcp).Succeeded);
        var operations = Read(world.Path, draft).Operations;
        OperationEnvelope Envelope(DraftOperation operation, OperationGuideRefs? refs) => new(
            CanonicalId.Parse(operation.OperationId), operation.Kind,
            provenance: OperationGuideRefs.Replace(operation.Provenance, refs));
        var proposalId = CanonicalId.Mint("proposal").Value;
        var uncited = operations.Select(operation => Envelope(operation, new(OperationGuideRefs.Agent, []))).ToArray();
        Assert.Null(Admit(world.Path, proposalId, uncited, TestActors.Person));
        var refusal = Admit(world.Path, proposalId, uncited, TestActors.Mcp);
        Assert.Equal(RefusalCodes.ApplyAgentChangesUncited, refusal!.Code);
        var cited = operations.Select(operation => Envelope(operation,
            new(OperationGuideRefs.Agent, [Guid.NewGuid()]))).ToArray();
        Assert.NotEqual(RefusalCodes.ApplyAgentChangesUncited, Admit(world.Path, proposalId, cited, TestActors.Mcp)?.Code);
    }

    [Theory]
    [InlineData("intent")]
    [InlineData("setgloss")]
    public void AnAgentMayCiteASectionStagedInTheSameDraft(string route)
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        var section = ProposalCommands.StageGdrSection(world.Path, "Written with the rule", null, null, null, null, draft, TestActors.Mcp);
        Assert.True(section.Succeeded, section.Refusal?.Message);
        using var scope = GuideCitation.Enter([section.Value!.Abbreviation]);
        var outcome = route == "intent"
            ? Stage("intent", world, draft, actor: TestActors.Mcp)
            : Erase(ProposalCommands.AddSetGloss(new(world.Path, Version, draft, world.Sense, "en", "eat (demo)"), TestActors.Mcp));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        var staged = CanonicalId.Parse(section.Value.Id).ToGuid();
        Assert.Contains(Refs(Read(world.Path, draft)), r => r is not null && r.Sections.Contains(staged));
    }

    [Fact]
    public void ASectionNobodyStagedIsStillRefusedInTheDraft()
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        using var scope = GuideCitation.Enter(["GDR-77"]);
        Assert.Equal(RefusalCodes.GuideCiteRequired,
            ProposalCommands.AddSetGloss(new(world.Path, Version, draft, world.Sense, "en", "eat (demo)"), TestActors.Mcp).Refusal!.Code);
    }

    [Fact]
    public void AuthoringATextNeedsNoGuideFromAnAgent()
    {
        Assert.False(ComposerCatalog.RequiresGuideCitation("compose-author-text"));
        Assert.True(ComposerCatalog.RequiresGuideCitation("compose-author-alternate-form"));
        Assert.True(ComposerCatalog.RequiresGuideCitation("forms transduce"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("GDR-2", false)]
    [InlineData("GDR-2", true)]
    public void AnAgentStagesASourceWithoutASectionAndACitedOneIsRecorded(string? guides, bool batch)
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        var intent = JsonSerializer.Serialize(new
        {
            id = "stories", name = "Stories", kind = "corpus", path = "stories.txt", origin = "Field notes", licence = "Private",
        });
        using var scope = guides is null ? null : GuideCitation.Enter([guides]);

        if (batch)
        {
            var staged = ProposalCommands.ComposeBatch(new(world.Path, Version, draft,
                $$"""{"intents":[{"verb":"compose-add-source","intent":{{intent}}}]}""", null), TestActors.Mcp);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
        }
        else
        {
            var staged = ProposalCommands.ComposeIntent(
                new(world.Path, Version, draft, "compose-add-source", intent), TestActors.Mcp);
            Assert.True(staged.Succeeded, staged.Refusal?.Message);
        }

        var refs = Refs(Read(world.Path, draft)).ToArray();
        Assert.NotEmpty(refs);
        if (guides is null) Assert.All(refs, Assert.Null);
        else Assert.All(refs, r => Assert.Single(r!.Sections));
    }

    // A new composer of Sources or corpus text belongs in exactly one of the two lists.
    [Fact]
    public void EveryComposerOfSourcesOrTextsSaysWhetherAnAgentMustCiteForIt()
    {
        // These write analyses, which record a judgement about the language.
        string[] cite =
        [
            "compose-edit-analysis-decision", "compose-record-source-validated-decision", "compose-set-morph-bundle-sense",
        ];
        var composers = ComposerDefinitions.All
            .Where(composer => composer.Subjects.Contains("scripture-sources") || composer.Subjects.Contains("texts-and-analyses"))
            .Select(composer => composer.Verb).Order(StringComparer.Ordinal).ToArray();
        var exempt = composers.Where(verb => !ComposerCatalog.RequiresGuideCitation(verb)).ToArray();

        Assert.Equal(cite.Order(StringComparer.Ordinal), composers.Except(exempt, StringComparer.Ordinal));
        Assert.Equal(
            [
                "compose-add-source", "compose-author-text", "compose-author-wordform", "compose-delete-text",
                "compose-delete-text-segment-note", "compose-edit-text-notes", "compose-set-occurrence-approval",
                "compose-set-source-context", "compose-set-source-name", "compose-set-source-path",
                "compose-set-source-status", "compose-set-source-versification", "compose-set-text-name",
                "compose-set-text-occurrence-analysis",
            ], exempt);
    }

    [Fact]
    public void ApplyRefusesACitedSectionThatIsGoneUnlessTheProposalCreatesIt()
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Mcp);
        using (GuideCitation.Enter(["GDR-1"]))
            Assert.True(Stage("intent", world, draft, actor: TestActors.Mcp).Succeeded);
        var operations = Read(world.Path, draft).Operations;
        OperationEnvelope Envelope(DraftOperation operation, Guid cited) => new(
            CanonicalId.Parse(operation.OperationId), operation.Kind,
            provenance: OperationGuideRefs.Replace(operation.Provenance, new(OperationGuideRefs.Agent, [cited])));
        var proposalId = CanonicalId.Mint("proposal").Value;
        var saved = Refs(Read(world.Path, draft)).First()!.Sections.Single();
        Assert.Null(Admit(world.Path, proposalId, operations.Select(operation => Envelope(operation, saved)).ToArray(), TestActors.Person));
        var gone = Admit(world.Path, proposalId, operations.Select(operation => Envelope(operation, Guid.NewGuid())).ToArray(), TestActors.Person);
        Assert.Equal(RefusalCodes.ApplyGuideSectionMissing, gone!.Code);
        Assert.Contains("guide list", gone.Message);
    }

    [Fact]
    public void AnAgentMayApplyAnOperationStagedBeforeCitationsExisted()
    {
        var world = NewWorld();
        var draft = NewDraft(world, TestActors.Person);
        Assert.True(Stage("intent", world, draft, actor: TestActors.Person).Succeeded);
        var operations = Read(world.Path, draft).Operations
            .Select(operation => new OperationEnvelope(CanonicalId.Parse(operation.OperationId), operation.Kind)).ToArray();
        Assert.Null(Admit(world.Path, CanonicalId.Mint("proposal").Value, operations, TestActors.Mcp));
    }
}
