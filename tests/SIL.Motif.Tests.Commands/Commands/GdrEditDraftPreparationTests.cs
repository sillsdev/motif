using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Queries;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Projects;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Host;
using SIL.Motif.Host.Gdr;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Store;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Guide edit and decide skip unrelated Draft operations during scratch replay (#2613).</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group1)]
public sealed class GdrEditDraftPreparationTests(
    PristineProjectFixture pristine,
    GdrEditDraftPreparationTests.SharedGdrEditDraftFixture shared)
    : IClassFixture<GdrEditDraftPreparationTests.SharedGdrEditDraftFixture>
{
    public sealed class SharedGdrEditDraftFixture : IDisposable
    {
        private SavedStates? _states;
        private string? _fwDataPath;

        internal string RestoreSeededProject(PristineProjectFixture pristine)
        {
            if (_states is null)
            {
                using (var cache = pristine.NewScratch())
                {
                    SeededGdrs.Seed(cache);
                    NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
                    {
                        var styles = cache.LangProject.StylesOC;
                        var normal = styles.FirstOrDefault(s => s.Name == "Normal");
                        if (normal is null)
                        {
                            normal = cache.ServiceLocator.GetInstance<IStStyleFactory>().Create();
                            styles.Add(normal);
                            normal.Name = "Normal";
                            normal.Type = StyleType.kstParagraph;
                        }
                    });
                    _fwDataPath = cache.ProjectId.Path;
                    new FwDataProjectLoader().SavePrivate(cache);
                }
                var root = Path.Combine(Path.GetDirectoryName(_fwDataPath)!, "gdr-perf-root");
                Directory.CreateDirectory(root);
                Assert.True(BaselineCaptureCommand.Capture(new BaselineCaptureRequest(_fwDataPath), root).Succeeded);
                _states = new SavedStates(Path.GetDirectoryName(_fwDataPath)!);
            }
            return _states.Restore("base", () => _fwDataPath!);
        }

        public void Dispose() => _states?.Dispose();
    }

    private static readonly JsonElement Empty = JsonDocument.Parse("{}").RootElement.Clone();

    [Fact]
    public void SelectForPreparationClosesOverDependenciesAndSkipsUnrelatedOperations()
    {
        var baseDep = Op("lexical/lexDb/createEntries", CanonicalId.Mint("e/"));
        var midDep = Op("lexical/lexEntry/createSenses", CanonicalId.Mint("s/"), dependsOn: [baseDep.OperationId]);
        var seed = Op(GdrSectionOperationKinds.Create, CanonicalId.Mint("g/"), dependsOn: [midDep.OperationId]);
        var unrelated1 = Op("grammar/moMorphData/createAdhocProhibition", CanonicalId.Mint("a/"));
        var unrelated2 = Op("grammar/phPhonData/createPhonRules", CanonicalId.Mint("r/"));

        var selected = ProposalCommands.SelectForPreparation(
            [unrelated1, baseDep, midDep, unrelated2, seed],
            op => op.Kind == GdrSectionOperationKinds.Create);

        Assert.Equal([baseDep.OperationId, midDep.OperationId, seed.OperationId],
            selected.Select(op => op.OperationId).ToArray());

        var none = ProposalCommands.SelectForPreparation([unrelated1, unrelated2],
            op => op.Kind == GdrSectionOperationKinds.Create);
        Assert.Empty(none);
    }

    [Fact]
    public void SelectForPreparationPreservesDanglingDependenciesForSortToRefuse()
    {
        var missingId = CanonicalId.Mint("m/");
        var seed = Op(GdrSectionOperationKinds.Create, CanonicalId.Mint("g/"), dependsOn: [missingId]);
        var unrelated = Op("grammar/moMorphData/createAdhocProhibition", CanonicalId.Mint("a/"));

        var selected = ProposalCommands.SelectForPreparation(
            [unrelated, seed],
            op => op.Kind == GdrSectionOperationKinds.Create);

        Assert.Single(selected);
        Assert.Throws<ContractParseException>(() => OperationExecutionOrder.Sort(selected));
    }

    [Fact]
    public void SelectForPreparationPreservesWritingSystemAndTargetAbbreviationOperations()
    {
        var targetSection = CanonicalId.Mint("g/");
        var otherSection = CanonicalId.Mint("g/");
        var addWs = Op(LangProjectVernacularWritingSystemOperationKinds.AddVernacular, CanonicalId.Mint("lp/"));
        var targetAbbrev = new OperationEnvelope(CanonicalId.Mint("op/"),
            CmPossibilityAbbreviationOperationKinds.SetAbbreviation, target: targetSection, after: Empty);
        var otherAbbrev = new OperationEnvelope(CanonicalId.Mint("op/"),
            CmPossibilityAbbreviationOperationKinds.SetAbbreviation, target: otherSection, after: Empty);
        var targetClearAbbrev = new OperationEnvelope(CanonicalId.Mint("op/"),
            CmPossibilityAbbreviationOperationKinds.ClearAbbreviation, target: targetSection, after: Empty);
        var unrelated = Op("grammar/moMorphData/createAdhocProhibition", CanonicalId.Mint("a/"));
        var targets = new HashSet<Guid> { targetSection.ToGuid() };

        var selected = ProposalCommands.SelectForPreparation(
            [unrelated, addWs, targetAbbrev, otherAbbrev, targetClearAbbrev],
            op => ProposalCommands.AffectsGdrPreparation(op, targets));

        Assert.Equal([addWs.OperationId, targetAbbrev.OperationId, targetClearAbbrev.OperationId],
            selected.Select(op => op.OperationId).ToArray());
    }

    [Fact]
    public void EditingGuideSectionOnDraftWithWritingSystemOpReplaysItAndSkipsUnrelatedOperations()
    {
        const string draftName = "ws-plus-unrelated-draft";
        const int unrelatedCount = 50;
        var path = SeedProject();
        Assert.True(ProposalCommands.New(new(path, MotifProductVersion.CurrentText, draftName, "WS + unrelated ops"), TestActors.Person).Succeeded);
        var lpId = ReadLangProjectId(path);
        var wsOpId = AppendAddVernacularOperation(path, draftName, lpId, "qaa-Latn");
        var unrelatedIds = AppendUnrelatedOperations(path, draftName, unrelatedCount);

        var shown = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1"),
            Path.GetFileNameWithoutExtension(path), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var updated = AppendToDiscussion(shown.Value!, "Note alongside new vernacular WS.");

        var preparedCounts = new List<int>();
        ProposalCommands.OnPreparedOperations.Value = preparedCounts.Add;
        try
        {
            var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", updated, draftName), TestActors.Person);
            Assert.True(edited.Succeeded, edited.Refusal?.Message);
            Assert.NotEmpty(preparedCounts);
            // The writing-system op is replayed; the 50 unrelated ops are skipped.
            Assert.All(preparedCounts, count => Assert.Equal(1, count));
        }
        finally
        {
            ProposalCommands.OnPreparedOperations.Value = null;
        }

        var remaining = ReadDraftOperationIds(path, draftName);
        Assert.Contains(wsOpId, remaining);
        Assert.All(unrelatedIds, id => Assert.Contains(id, remaining));
    }

    [Fact]
    public void GuideEditAndDecideOnLargeDraftDoNotReplayUnrelatedOperationsAndKeepThemIntact()
    {
        const string draftName = "large-draft";
        const int unrelatedCount = 250;
        var path = SeedProject();
        Assert.True(ProposalCommands.New(new(path, MotifProductVersion.CurrentText, draftName, "Many unrelated ops"), TestActors.Person).Succeeded);
        var unrelatedIds = AppendUnrelatedOperations(path, draftName, unrelatedCount);

        var shown = GdrQuery.ShowMarkdown(new GdrShowRequest(path, "GDR-1"),
            Path.GetFileNameWithoutExtension(path), TestActors.Person);
        Assert.True(shown.Succeeded, shown.Refusal?.Message);
        var updated = AppendToDiscussion(shown.Value!, "Added note for perf regression check.");

        var preparedCounts = new List<int>();
        ProposalCommands.OnPreparedOperations.Value = preparedCounts.Add;
        try
        {
            var edited = GdrEditCommands.Edit(new GdrEditRequest(path, "GDR-1", updated, draftName), TestActors.Person);
            Assert.True(edited.Succeeded, edited.Refusal?.Message);
            Assert.True(edited.Value!.OperationCount > 0);
            Assert.NotEmpty(preparedCounts);
            Assert.All(preparedCounts, count => Assert.Equal(0, count));

            preparedCounts.Clear();
            var decided = GdrEditCommands.Decide(new GdrDecideRequest(
                path, "GDR-1", "Option A", "Option B", "Option A keeps the analysis minimal.", draftName), TestActors.Person);
            Assert.True(decided.Succeeded, decided.Refusal?.Message);
            Assert.True(decided.Value!.OperationCount > 0);
            Assert.NotEmpty(preparedCounts);
            // Only the prior Guide field edit (or none, since it is replaced) is eligible — never the 250 unrelated ops.
            Assert.All(preparedCounts, count => Assert.True(count < 5, $"Expected < 5 prepared ops, got {count}."));
        }
        finally
        {
            ProposalCommands.OnPreparedOperations.Value = null;
        }

        var remaining = ReadDraftOperationIds(path, draftName);
        Assert.All(unrelatedIds, id => Assert.Contains(id, remaining));
        Assert.True(remaining.Count > unrelatedCount);
    }

    [Fact]
    public void EditingStagedGuideSectionOnLargeDraftReplaysOnlyGuideAndStyleOperations()
    {
        const string draftName = "staged-section-large-draft";
        const int unrelatedCount = 250;
        var path = SeedProject();
        Assert.True(ProposalCommands.New(new(path, MotifProductVersion.CurrentText, draftName, "Staged section + unrelated ops"), TestActors.Person).Succeeded);
        var added = GdrAddCommands.Add(new GdrAddRequest(path, "Staged Perf Section", Markdown: "Initial body.", Draft: draftName),
            TestActors.Person);
        Assert.True(added.Succeeded, added.Refusal?.Message);
        var sectionNumber = added.Value!.Abbreviation;
        var unrelatedIds = AppendUnrelatedOperations(path, draftName, unrelatedCount);

        var preparedCounts = new List<int>();
        ProposalCommands.OnPreparedOperations.Value = preparedCounts.Add;
        try
        {
            var shown = GdrQuery.ShowMarkdown(new GdrShowRequest(path, sectionNumber, AsOf: draftName),
                Path.GetFileNameWithoutExtension(path), TestActors.Person);
            Assert.True(shown.Succeeded, shown.Refusal?.Message);
            Assert.NotEmpty(preparedCounts);
            Assert.All(preparedCounts, count => Assert.True(count < 5, $"ReadStagedGdrSection prepared {count} ops."));

            preparedCounts.Clear();
            var edited = GdrEditCommands.Edit(new GdrEditRequest(path, sectionNumber,
                AppendToDiscussion(shown.Value!, "Follow-up paragraph."), draftName), TestActors.Person);
            Assert.True(edited.Succeeded, edited.Refusal?.Message);
            Assert.NotEmpty(preparedCounts);
            Assert.All(preparedCounts, count => Assert.True(count < 5, $"Edit prepared {count} ops."));
        }
        finally
        {
            ProposalCommands.OnPreparedOperations.Value = null;
        }

        var remaining = ReadDraftOperationIds(path, draftName);
        Assert.All(unrelatedIds, id => Assert.Contains(id, remaining));
    }

    private string SeedProject() => shared.RestoreSeededProject(pristine);

    private static string ReadLangProjectId(string projectPath)
    {
        var locator = new ProjectLocator(projectPath, Path.GetFileNameWithoutExtension(projectPath));
        return ProjectReadCache.ReadSaved(locator, (_, cache) => CanonicalId.FromGuid(cache.LangProject.Guid).Value);
    }

    private static string AppendAddVernacularOperation(string projectPath, string draftName, string langProjectId, string wsTag)
    {
        var opId = CanonicalId.Mint().Value;
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new ProposalRepository(database);
            var loaded = repository.GetDraft(draftName).ProposalJson!;
            var draft = ProposalCommands.DeserializeDraft(loaded);
            draft.ContractVersions.TryAdd("writingSystems", "1.0");
            draft.Operations.Add(new DraftOperation
            {
                OperationId = opId,
                Kind = LangProjectVernacularWritingSystemOperationKinds.AddVernacular,
                Target = langProjectId,
                After = new Dictionary<string, JsonElement>
                {
                    ["ws"] = JsonSerializer.SerializeToElement(wsTag),
                },
            });
            Assert.True(repository.TrySaveDraft(draftName, loaded, ProposalCommands.SerializeDraft(draft)));
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return opId;
    }

    private static List<string> AppendUnrelatedOperations(string projectPath, string draftName, int count)
    {
        var ids = new List<string>(count);
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new ProposalRepository(database);
            var loaded = repository.GetDraft(draftName).ProposalJson!;
            var draft = ProposalCommands.DeserializeDraft(loaded);
            draft.ContractVersions.TryAdd("grammar", "1.0");
            for (var i = 0; i < count; i++)
            {
                var opId = CanonicalId.Mint().Value;
                ids.Add(opId);
                draft.Operations.Add(new DraftOperation
                {
                    OperationId = opId,
                    Kind = "grammar/moMorphData/createAdhocProhibition",
                    EntityId = CanonicalId.Mint().Value,
                    Target = CanonicalId.Mint().Value,
                    After = new Dictionary<string, JsonElement>
                    {
                        ["kind"] = JsonSerializer.SerializeToElement("morpheme"),
                        ["first"] = JsonSerializer.SerializeToElement(CanonicalId.Mint().Value),
                        ["rest"] = JsonSerializer.SerializeToElement(new[] { CanonicalId.Mint().Value }),
                        ["adjacency"] = JsonSerializer.SerializeToElement("adjacent-to-right"),
                    },
                });
            }
            Assert.True(repository.TrySaveDraft(draftName, loaded, ProposalCommands.SerializeDraft(draft)));
            return CommandOutcome<string>.Success("ok");
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return ids;
    }

    private static HashSet<string> ReadDraftOperationIds(string projectPath, string draftName)
    {
        var outcome = ProjectStoreCommand.Run(projectPath, MotifProductVersion.CurrentText, (database, _) =>
        {
            var repository = new ProposalRepository(database);
            var ops = ProposalCommands.OperationsOf(database, draftName);
            Assert.True(ops.Succeeded, ops.Refusal?.Message);
            return CommandOutcome<HashSet<string>>.Success(ops.Value!.Select(op => op.OperationId.Value).ToHashSet(StringComparer.Ordinal));
        });
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static string AppendToDiscussion(string fwMarkdown, string paragraph)
    {
        var close = fwMarkdown.LastIndexOf("\n:::", StringComparison.Ordinal);
        Assert.True(close >= 0, $"Expected closing ::: in Guide markdown: {fwMarkdown}");
        return fwMarkdown[..close] + "\n\n" + paragraph + fwMarkdown[close..];
    }

    private static OperationEnvelope Op(string kind, CanonicalId entity, IReadOnlyList<CanonicalId>? dependsOn = null) =>
        new(CanonicalId.Mint("op/"), kind, entityId: entity, after: Empty,
            dependsOn: dependsOn?.Select(id => new OperationDependency(id)).ToArray());
}
