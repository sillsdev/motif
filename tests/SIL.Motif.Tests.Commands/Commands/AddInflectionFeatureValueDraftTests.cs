using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Requests;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class AddInflectionFeatureValueDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Fact]
    public void BatchCanAddInflectionFeatureValueAndReferenceItInFeatureStructureAndStemName()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var categoryId = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId).Value;
        var msaId = CanonicalId.FromGuid(cache.ServiceLocator.GetInstance<ILexEntryRepository>()
            .GetObject(pristine.Seed.FirstEntryId).MorphoSyntaxAnalysesOC.First().Guid).Value;
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        cache.Dispose();

        const string draft = "add-inflection-feature-value";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Extend inflection feature"), TestActors.Person).Succeeded);
        var batch = ProposalCommands.ComposeBatch(new(path, Version, draft, JsonSerializer.Serialize(new
        {
            intents = new object[]
            {
                new
                {
                    verb = "compose-author-inflection-feature",
                    @as = "possession",
                    intent = new
                    {
                        name = "Possession",
                        ws,
                        values = new[] { new { name = "Possessed", abbreviation = "poss" } },
                        categories = new[] { categoryId },
                    },
                },
                new
                {
                    verb = "compose-add-inflection-feature-value",
                    @as = "unpossessed",
                    intent = new
                    {
                        feature = "@possession",
                        name = "Unpossessed",
                        abbreviation = "unposs",
                    },
                },
                new
                {
                    verb = "compose-author-feature-structure",
                    @as = "stemFs",
                    intent = new { msa = msaId },
                },
                new
                {
                    verb = "compose-author-feature-value",
                    intent = new
                    {
                        featStruc = "@stemFs",
                        feature = "@possession",
                        value = "@unpossessed",
                    },
                },
                new
                {
                    verb = "compose-author-stem-name",
                    @as = "stemName",
                    intent = new
                    {
                        category = categoryId,
                        name = "PossStem",
                        ws,
                        regions = new[] { new[] { new { feature = "@possession", value = "@possession:values:Possessed" } } },
                    },
                },
                new
                {
                    verb = "compose-edit-stem-name",
                    intent = new
                    {
                        target = "@stemName",
                        expectedName = "PossStem",
                        addRegions = new[] { new { choices = new[] { new { feature = "@possession", value = "@unpossessed" } } } },
                    },
                },
            },
        })), TestActors.Person);
        Assert.True(batch.Succeeded, batch.Refusal?.Message);

        var proposal = ReadDraftProposal(path, draft);
        ProposalOperationSlotValidator.Validate(proposal);
        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "Batch dry run");
        var dryRun = ProposalDryRunner.Run(scratch, proposal);
        Assert.NotEmpty(dryRun.ExpectedEffects);

        var storedFeature = Assert.IsAssignableFrom<IFsClosedFeature>(Assert.Single(
            scratch.PeekCache().LangProject.MsFeatureSystemOA.FeaturesOC));
        Assert.Equal(["Possessed", "Unpossessed"],
            storedFeature.ValuesOC.Select(v => v.Name.get_String(scratch.PeekCache().DefaultAnalWs).Text)
                .Order(StringComparer.Ordinal));
        var stemName = Assert.Single(scratch.PeekCache().ServiceLocator.GetInstance<IPartOfSpeechRepository>()
            .GetObject(CanonicalId.Parse(categoryId).ToGuid()).StemNamesOC);
        Assert.Equal(2, stemName.RegionsOC.Count);
    }

    [Fact]
    public void ComposeIntentRefusesPhonologicalFeatureExceptionFeatureAndDuplicateValue()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var ws = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultAnalWs);
        var phonoOps = AuthorPhonologicalFeatureComposer.Build(cache, new("voice", [new("plus", "+")]));
        var inflectionOps = AuthorInflectionFeatureComposer.Build(cache, new("Number", ws, [new("Singular", "sg")]));
        var exceptionOps = AuthorExceptionFeatureComposer.Build(cache, new("NoPlural", ws, "nopl"));
        ExecuteAuthored(cache, [.. phonoOps, .. inflectionOps, .. exceptionOps]);
        new FwDataProjectLoader().Save(cache);
        cache.Dispose();

        var phonoId = phonoOps.Single(o => o.Kind == FsFeatureSystemFeaturesOperationKinds.Create).EntityId!.Value.Value;
        var inflectionId = inflectionOps.Single(o => o.Kind == FsFeatureSystemFeaturesOperationKinds.Create).EntityId!.Value.Value;
        var exceptionId = exceptionOps.Single(o => o.Kind == CmPossibilityListPossibilitiesOperationKinds.Create).EntityId!.Value.Value;

        const string draft = "refusal-checks";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Check refusals"), TestActors.Person).Succeeded);

        var phonoRefusal = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-add-inflection-feature-value",
            JsonSerializer.Serialize(new { feature = phonoId, name = "minus" })), TestActors.Person);
        Assert.False(phonoRefusal.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, phonoRefusal.Refusal?.Code);

        var exceptionRefusal = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-add-inflection-feature-value",
            JsonSerializer.Serialize(new { feature = exceptionId, name = "extra" })), TestActors.Person);
        Assert.False(exceptionRefusal.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, exceptionRefusal.Refusal?.Code);

        var missingRefusal = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-add-inflection-feature-value",
            JsonSerializer.Serialize(new { feature = CanonicalId.Mint().Value, name = "extra" })), TestActors.Person);
        Assert.False(missingRefusal.Succeeded);
        Assert.Equal(RefusalCodes.InflectionUnknownFeature, missingRefusal.Refusal?.Code);

        var dupRefusal = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-add-inflection-feature-value",
            JsonSerializer.Serialize(new { feature = inflectionId, name = "Singular" })), TestActors.Person);
        Assert.False(dupRefusal.Succeeded);
        Assert.Equal("draft.invalid", dupRefusal.Refusal?.Code);

        var emptyWsRefusal = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-add-inflection-feature-value",
            JsonSerializer.Serialize(new { feature = inflectionId, name = "Plural", ws = "  " })), TestActors.Person);
        Assert.False(emptyWsRefusal.Succeeded);
        Assert.Equal("draft.invalid", emptyWsRefusal.Refusal?.Code);
    }

    [Fact]
    public void ComposingAndApplyingTwiceOnTwoFreshScratchesProducesIdenticalSemanticDigests()
    {
        var digests = new List<string>();
        var createdIds = new List<string>();
        var paths = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            using var cache = pristine.NewScratch();
            paths.Add(cache.ProjectId.Path);
            cache.Dispose();
        }

        foreach (var path in paths)
        {
            const string draft = "determinism-check";
            Assert.True(ProposalCommands.New(new(path, Version, draft, "Deterministic add-value"), TestActors.Person).Succeeded);
            var batch = ProposalCommands.ComposeBatch(new(path, Version, draft, """
                {"intents":[
                  {"verb":"compose-author-inflection-feature","as":"number","intent":
                    {"name":"Number","ws":"en","values":[{"name":"Singular","abbreviation":"sg"}]}},
                  {"verb":"compose-add-inflection-feature-value","as":"plural","intent":
                    {"feature":"@number","name":"Plural","abbreviation":"pl","ws":"en"}}
                ]}
                """), TestActors.Person);
            Assert.True(batch.Succeeded, batch.Refusal?.Message);
            var added = Assert.Single(batch.Value!.Intents[1].CreatedObjects,
                obj => obj.Kind == FsClosedFeatureValuesOperationKinds.Create);
            createdIds.Add(added.Id);

            var proposal = ReadDraftProposal(path, draft);
            using var live = new FwDataProjectLoader().LoadScratchCopy(path);
            var dryRun = ScratchDryRun.Of(live, proposal);
            ProposalApplier.Apply(
                live, proposal, dryRun.Anchor, "determinism", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
            digests.Add(BaselineSemanticDigest.Compute(live));
        }

        Assert.Equal(createdIds[0], createdIds[1]);
        Assert.Equal(digests[0], digests[1]);
    }

    private static Proposal ReadDraftProposal(string path, string draft)
    {
        var outcome = ProjectStoreCommand.Run(path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(ProposalCommands.BuildProposalJson(
                ProposalCommands.DeserializeDraft(new ProposalRepository(database).GetDraft(draft).ProposalJson!)))));
        Assert.True(outcome.Succeeded, outcome.Refusal?.Message);
        return outcome.Value!;
    }

    private static void ExecuteAuthored(LcmCache cache, IReadOnlyList<OperationEnvelope> operations) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            foreach (var operation in operations)
                OperationHandlerRegistry.Resolve(operation.Kind, "add-inflection-feature-value test setup")
                    .ApplyAndCaptureEffect(cache, operation, []);
        });
}
