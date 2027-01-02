using System.Text.Json;
using SIL.LCModel;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class BatchComposerDependencyScalingTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string Tag = "lang-sme@9ba7be7 GPL-3.0";

    [Fact]
    public void SetEntryAttributionDependsOnlyOnEachEntriesOwnFourOps()
    {
        const int entryCount = 100;
        var (path, vernacular, analysis, _) = SeedProject(includeVariantType: false);
        const string draft = "attr-scaling";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Attribution scaling"), TestActors.Person).Succeeded);

        var entrySteps = Enumerable.Range(0, entryCount)
            .Select(index => AuthorStep($"attrform{index}", vernacular, analysis))
            .ToArray();
        var batch = ProposalCommands.ComposeBatch(
            new ComposeBatchRequest(path, Version, draft, Json(new { intents = entrySteps })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);

        var staged = ReadDraft(path, draft);
        var createdEntries = staged.Operations
            .Where(op => op.Kind == "lexical/lexDb/createEntries")
            .Select(op => op.EntityId!.Value.Value)
            .ToArray();
        Assert.Equal(entryCount, createdEntries.Length);
        var attribution = ProposalCommands.ComposeIntent(new(path, Version, draft,
            "compose-set-entry-attribution",
            Json(new { tag = Tag, entries = createdEntries.Select(id => new { entry = id }).ToArray() })),
            TestActors.Person);
        Assert.True(attribution.Succeeded, attribution.Refusal?.Message);

        var proposal = ReadDraft(path, draft);
        var byEntry = createdEntries.ToDictionary(id => CanonicalId.Parse(id).ToGuid(),
            id =>
            {
                var guid = CanonicalId.Parse(id).ToGuid();
                return proposal.Operations
                    .Where(op => op.EntityId?.ToGuid() == guid ||
                        (op.Target?.ToGuid() == guid && op.Kind != AttributionOperationKinds.AppendToBibliography))
                    .Select(op => op.OperationId)
                    .ToHashSet();
            });
        Assert.All(byEntry.Values, ops => Assert.Equal(4, ops.Count));

        var bibliographyOps = proposal.Operations
            .Where(op => op.Kind == AttributionOperationKinds.AppendToBibliography)
            .ToArray();
        Assert.Equal(entryCount, bibliographyOps.Length);
        var totalEdges = 0;
        foreach (var op in bibliographyOps)
        {
            var actual = op.DependsOn.Select(dependency => dependency.OperationId).ToHashSet();
            Assert.Equal(4, actual.Count);
            Assert.True(actual.SetEquals(byEntry[op.Target!.Value.ToGuid()]),
                $"Expected {op.Target.Value.Value} to depend only on its own 4 ops, got {actual.Count} edges.");
            totalEdges += op.DependsOn.Count;
        }
        Assert.Equal(4 * entryCount, totalEdges);
    }

    [Fact]
    public void UnrelatedEntriesInOneBatchCanBeRemovedWithoutTouchingLaterEntries()
    {
        var (path, vernacular, analysis, _) = SeedProject(includeVariantType: false);
        const string draft = "remove-one-entry";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Remove one entry"), TestActors.Person).Succeeded);

        var batch = ProposalCommands.ComposeBatch(new ComposeBatchRequest(path, Version, draft, Json(new
        {
            intents = new[]
            {
                AuthorStep("first", vernacular, analysis),
                AuthorStep("second", vernacular, analysis),
                AuthorStep("third", vernacular, analysis),
            },
        })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);

        var proposal = ReadDraft(path, draft);
        var creates = proposal.Operations.Where(op => op.Kind == "lexical/lexDb/createEntries").ToArray();
        Assert.Equal(3, creates.Length);
        Assert.All(creates, create => Assert.Empty(create.DependsOn));

        var firstIds = batch.Value!.Intents[0].Operations.Select(op => op.OperationId).ToHashSet(StringComparer.Ordinal);
        var laterIds = batch.Value.Intents.Skip(1)
            .SelectMany(intent => intent.Operations.Select(op => op.OperationId))
            .ToHashSet(StringComparer.Ordinal);

        var createOnly = ProposalCommands.RemoveOperations(
            new RemoveOperationsRequest(path, Version, draft, [creates[0].OperationId.Value], Force: false),
            TestActors.Person);
        Assert.False(createOnly.Succeeded);
        Assert.DoesNotContain(laterIds, id => createOnly.Refusal!.Message.Contains(id, StringComparison.Ordinal));
        foreach (var ownDependent in firstIds.Where(id => id != creates[0].OperationId.Value))
            Assert.Contains(ownDependent, createOnly.Refusal!.Message, StringComparison.Ordinal);

        var removed = ProposalCommands.RemoveOperations(
            new RemoveOperationsRequest(path, Version, draft, [.. firstIds], Force: false),
            TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);

        var remaining = ReadDraft(path, draft).Operations.Select(op => op.OperationId.Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(remaining.SetEquals(laterIds));
    }

    [Fact]
    public void MakeVariantsOfDependsOnlyOnEachLinksOwnEntryAndComponent()
    {
        const int pairCount = 50;
        var (path, vernacular, analysis, variantTypeId) = SeedProject(includeVariantType: true);
        const string draft = "make-variants-scaling";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "MakeVariantsOf scaling"), TestActors.Person).Succeeded);

        var steps = new List<object>(pairCount * 2);
        for (var index = 0; index < pairCount; index++)
        {
            steps.Add(AuthorStep($"main{index}", vernacular, analysis));
            steps.Add(AuthorStep($"var{index}", vernacular, analysis));
        }
        var batch = ProposalCommands.ComposeBatch(
            new ComposeBatchRequest(path, Version, draft, Json(new { intents = steps })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);

        var staged = ReadDraft(path, draft);
        var createdInOrder = staged.Operations
            .Where(op => op.Kind == "lexical/lexDb/createEntries")
            .Select(op => op.EntityId!.Value)
            .ToArray();
        Assert.Equal(pairCount * 2, createdInOrder.Length);
        var links = new List<(CanonicalId Variant, CanonicalId Main)>(pairCount);
        for (var index = 0; index < pairCount; index++)
            links.Add((createdInOrder[index * 2 + 1], createdInOrder[index * 2]));

        var composed = ProposalCommands.ComposeIntent(new(path, Version, draft,
            "compose-make-variants-of",
            Json(new
            {
                variantType = Id(variantTypeId),
                links = links.Select(link => new { entry = link.Variant.Value, component = link.Main.Value }).ToArray(),
            })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);

        var proposal = ReadDraft(path, draft);
        var ownOpsByEntry = links.SelectMany(link => new[] { link.Variant, link.Main })
            .ToDictionary(id => id.ToGuid(), id => proposal.Operations
                .Where(op => op.EntityId?.ToGuid() == id.ToGuid() ||
                    (op.Target?.ToGuid() == id.ToGuid() && op.Kind != VariantRefCreateOperationKinds.Create))
                .Select(op => op.OperationId)
                .ToHashSet());
        var mainByVariant = links.ToDictionary(link => link.Variant.ToGuid(), link => link.Main.ToGuid());

        var variantOps = proposal.Operations
            .Where(op => op.Kind == VariantRefCreateOperationKinds.Create)
            .ToArray();
        Assert.Equal(pairCount, variantOps.Length);
        foreach (var op in variantOps)
        {
            var variantGuid = op.Target!.Value.ToGuid();
            var mainGuid = mainByVariant[variantGuid];
            var expected = ownOpsByEntry[variantGuid].Union(ownOpsByEntry[mainGuid]).ToHashSet();
            var actual = op.DependsOn.Select(dependency => dependency.OperationId).ToHashSet();
            Assert.Equal(expected.Count, actual.Count);
            Assert.True(actual.SetEquals(expected));
        }
    }

    [Fact]
    public void StripVariantSensesVariantLinkSetKeepsOwnEntryDependencyWithoutCrossDependencies()
    {
        const int pairCount = 40;
        using var cache = pristine.NewScratch();
        var pairs = new List<(Guid Variant, Guid Main, Guid MainSense, Guid VariantRef)>(pairCount);
        var priorOps = new List<OperationEnvelope>(pairCount * 2);
        var variantCreatorByGuid = new Dictionary<Guid, CanonicalId>(pairCount);
        var mainCreatorByGuid = new Dictionary<Guid, CanonicalId>(pairCount);
        var variantRefToEntry = new Dictionary<Guid, Guid>(pairCount);
        var mainByVariant = new Dictionary<Guid, Guid>(pairCount);

        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var list = cache.LangProject.LexDbOA.VariantEntryTypesOA;
            if (list is null)
            {
                list = services.GetInstance<ICmPossibilityListFactory>().Create();
                cache.LangProject.LexDbOA.VariantEntryTypesOA = list;
            }
            var variantType = services.GetInstance<ILexEntryTypeFactory>().Create();
            list.PossibilitiesOS.Add(variantType);
            var pos = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            var entryFactory = services.GetInstance<ILexEntryFactory>();
            var formFactory = services.GetInstance<IMoStemAllomorphFactory>();
            var msaFactory = services.GetInstance<IMoStemMsaFactory>();
            var senseFactory = services.GetInstance<ILexSenseFactory>();
            var refFactory = services.GetInstance<ILexEntryRefFactory>();

            for (var index = 0; index < pairCount; index++)
            {
                var main = entryFactory.Create();
                var mainForm = formFactory.Create();
                main.LexemeFormOA = mainForm;
                mainForm.Form.set_String(cache.DefaultVernWs, $"smain{index}");
                var mainMsa = msaFactory.Create();
                main.MorphoSyntaxAnalysesOC.Add(mainMsa);
                mainMsa.PartOfSpeechRA = pos;
                var mainSense = senseFactory.Create();
                main.SensesOS.Add(mainSense);
                mainSense.MorphoSyntaxAnalysisRA = mainMsa;
                mainSense.Gloss.set_String(cache.DefaultAnalWs, $"meaning smain{index}");

                var variant = entryFactory.Create();
                var variantForm = formFactory.Create();
                variant.LexemeFormOA = variantForm;
                variantForm.Form.set_String(cache.DefaultVernWs, $"svar{index}");
                var variantMsa = msaFactory.Create();
                variant.MorphoSyntaxAnalysesOC.Add(variantMsa);
                variantMsa.PartOfSpeechRA = pos;
                var variantSense = senseFactory.Create();
                variant.SensesOS.Add(variantSense);
                variantSense.MorphoSyntaxAnalysisRA = variantMsa;
                variantSense.Gloss.set_String(cache.DefaultAnalWs, $"meaning svar{index}");
                var entryRef = refFactory.Create();
                variant.EntryRefsOS.Add(entryRef);
                entryRef.RefType = LexEntryRefTags.krtVariant;
                entryRef.ComponentLexemesRS.Add(main);
                entryRef.VariantEntryTypesRS.Add(variantType);

                pairs.Add((variant.Guid, main.Guid, mainSense.Guid, entryRef.Guid));
                variantRefToEntry[entryRef.Guid] = variant.Guid;
                mainByVariant[variant.Guid] = main.Guid;

                var mainCreator = new OperationEnvelope(CanonicalId.Mint(), "lexical/lexDb/createEntries",
                    entityId: CanonicalId.FromGuid(main.Guid));
                var variantCreator = new OperationEnvelope(CanonicalId.Mint(), "lexical/lexDb/createEntries",
                    entityId: CanonicalId.FromGuid(variant.Guid));
                priorOps.Add(mainCreator);
                priorOps.Add(variantCreator);
                mainCreatorByGuid[main.Guid] = mainCreator.OperationId;
                variantCreatorByGuid[variant.Guid] = variantCreator.OperationId;
            }
        });

        var authored = JsonSerializer.SerializeToElement(new
        {
            entries = pairs.Select(pair => new { entry = Id(pair.Variant) }).ToArray(),
        });
        IComposerDefinition definition = new StripVariantSensesDefinition();
        Assert.True(definition.ScopeDependenciesToOperation);
        var built = definition.Compose(cache, authored, CanonicalId.Mint(), () => CanonicalId.Mint());
        var stagedIndex = new ProposalCommands.StagedDependencyIndex(priorOps);
        var declared = ProposalCommands.DeclareDependencies(authored, built, stagedIndex,
            scopeToOperation: definition.ScopeDependenciesToOperation,
            extraReferences: op => definition.ExtraDependencyReferences(cache, op));

        var allCreators = priorOps.Select(op => op.OperationId).ToHashSet();
        var repointOps = declared.Where(op => op.Kind == VariantLinkOperationKinds.Set).ToArray();
        Assert.Equal(pairCount, repointOps.Length);
        foreach (var op in repointOps)
        {
            var ownVariantGuid = variantRefToEntry[op.Target!.Value.ToGuid()];
            var ownCreator = variantCreatorByGuid[ownVariantGuid];
            var actualDeps = op.DependsOn.Select(dependency => dependency.OperationId).ToHashSet();

            Assert.Equal([ownCreator], actualDeps.ToArray());
        }

        var removeOps = declared.Where(op => op.Kind == LexSenseRemoveOperationKinds.Remove).ToArray();
        Assert.Equal(pairCount, removeOps.Length);
        foreach (var op in removeOps)
        {
            var ownVariantGuid = CanonicalId.Parse(op.After!.Value.GetProperty("entry").GetString()!).ToGuid();
            var ownCreator = variantCreatorByGuid[ownVariantGuid];
            var ownMainCreator = mainCreatorByGuid[mainByVariant[ownVariantGuid]];
            var actualDeps = op.DependsOn.Select(dependency => dependency.OperationId).ToHashSet();

            Assert.Contains(ownCreator, actualDeps);
            Assert.Empty(actualDeps.Intersect(allCreators).Except([ownCreator, ownMainCreator]));
        }

        // Without a repoint op, Remove still waits on an in-draft setVariantLink.
        var (existingVariant, _, existingMainSense, existingRef) = pairs[0];
        SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var entryRef = cache.ServiceLocator.GetInstance<ILexEntryRefRepository>().GetObject(existingRef);
            entryRef.ComponentLexemesRS.Clear();
            entryRef.ComponentLexemesRS.Add(cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(existingMainSense));
        });
        var priorRepoint = new OperationEnvelope(CanonicalId.Mint(), VariantLinkOperationKinds.Set,
            target: CanonicalId.FromGuid(existingRef));
        var noRepointAuthored = JsonSerializer.SerializeToElement(new { entries = new[] { new { entry = Id(existingVariant) } } });
        var noRepointBuilt = definition.Compose(cache, noRepointAuthored, CanonicalId.Mint(), () => CanonicalId.Mint());
        var noRepointRemove = Assert.Single(ProposalCommands.DeclareDependencies(noRepointAuthored, noRepointBuilt,
            new ProposalCommands.StagedDependencyIndex([priorRepoint]),
            scopeToOperation: definition.ScopeDependenciesToOperation,
            extraReferences: op => definition.ExtraDependencyReferences(cache, op)));
        Assert.Contains(priorRepoint.OperationId, noRepointRemove.DependsOn.Select(dependency => dependency.OperationId));
    }

    private (string Path, string Vernacular, string Analysis, Guid VariantTypeId) SeedProject(bool includeVariantType)
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        var analysis = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        Guid variantTypeId = default;
        if (includeVariantType)
        {
            SIL.LCModel.Infrastructure.NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                var services = cache.ServiceLocator;
                var list = cache.LangProject.LexDbOA.VariantEntryTypesOA;
                if (list is null)
                {
                    list = services.GetInstance<ICmPossibilityListFactory>().Create();
                    cache.LangProject.LexDbOA.VariantEntryTypesOA = list;
                }
                var type = services.GetInstance<ILexEntryTypeFactory>().Create();
                list.PossibilitiesOS.Add(type);
                variantTypeId = type.Guid;
            });
        }
        new FwDataProjectLoader().SavePrivate(cache);
        return (path, vernacular, analysis, variantTypeId);
    }

    private object AuthorStep(string form, string vernacular, string analysis) => new
    {
        verb = "compose-author-lexical-entry",
        intent = new
        {
            form,
            formWs = vernacular,
            morphType = Id(MoMorphTypeTags.kguidMorphStem),
            gloss = "meaning " + form,
            analysisWs = analysis,
            msa = new { kind = "stem", category = Id(pristine.Seed.PartOfSpeechId) },
        },
    };

    private static Proposal ReadDraft(string path, string draft)
    {
        var stored = ProjectStoreCommand.Run<Proposal>(path, Version, (database, _) =>
        {
            var repository = new ProposalRepository(database);
            var json = ProposalCommands.BuildProposalJson(
                ProposalCommands.DeserializeDraft(repository.GetDraft(draft).ProposalJson!));
            return CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(json));
        });
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        return stored.Value!;
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;
    private static string Json(object value) => JsonSerializer.Serialize(value);
}
