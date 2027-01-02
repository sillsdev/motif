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
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Store;
using Xunit;

namespace SIL.Motif.Tests.Commands;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class DeleteSenseDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";

    [Fact]
    public void TheDeletionsAreCliFirstAndHaveNoApplyPathThroughAgentTools()
    {
        foreach (var verb in new[] { "compose-delete-sense", "compose-remove-alternate-form" })
        {
            var descriptor = Assert.Single(ProposalCommands.ComposerDescriptors, composer => composer.Verb == verb);
            Assert.False(descriptor.IsAgentTool);
            Assert.Contains(verb, ProposalCommands.DraftComposers.Keys);
        }
    }

    [Fact]
    public void AMoveADeletionAndAnAlternateFormRemovalFormOneDraftComposedAgainstEachOther()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Guid entryId = default, formId = default;
        var senses = new List<Guid>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            entryId = entry.Guid;
            var stem = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = stem;
            form.Form.set_String(cache.DefaultVernWs, "tuig");
            var alternate = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(alternate);
            alternate.MorphTypeRA = stem;
            alternate.Form.set_String(cache.DefaultVernWs, "tinuig");
            formId = alternate.Guid;
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            foreach (var gloss in new[] { "year", "annual", "yearly" })
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, gloss);
                sense.MorphoSyntaxAnalysisRA = msa;
                senses.Add(sense.Guid);
            }
        });
        new FwDataProjectLoader().SavePrivate(cache);
        const string draft = "clean-tuig";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Clean tuig"), TestActors.Person).Succeeded);

        var moved = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-move-sense-to-entry", Json(new
        {
            sense = Id(senses[1]), form = "tinuig", formWs = vernacular,
            morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value,
        })), TestActors.Person);
        Assert.True(moved.Succeeded, moved.Refusal?.Message);
        var deleted = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-delete-sense",
            Json(new { target = Id(senses[2]), owner = Id(entryId) })), TestActors.Person);
        Assert.True(deleted.Succeeded, deleted.Refusal?.Message);
        var onlySense = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-delete-sense",
            Json(new { target = Id(senses[0]), owner = Id(entryId) })), TestActors.Person);
        Assert.False(onlySense.Succeeded);
        Assert.Contains("only sense", onlySense.Refusal?.Message ?? "", StringComparison.Ordinal);
        var removed = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-remove-alternate-form",
            Json(new { entry = Id(entryId), form = Id(formId) })), TestActors.Person);
        Assert.True(removed.Succeeded, removed.Refusal?.Message);
        var extra = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-delete-sense",
            Json(new { target = Id(senses[2]), owner = Id(entryId), force = true })), TestActors.Person);
        Assert.False(extra.Succeeded);

        Assert.True(DraftRationale.Write(path, Version, draft,
            "tinuig has its own entry; the other sense and the alternate form are duplicates.").Succeeded);
        var finalized = DraftRationale.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var stored = ProjectStoreCommand.Run<Proposal>(path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!)));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        var proposal = stored.Value!;
        Assert.Single(proposal.Operations, op => op.Kind == LexSenseRemoveOperationKinds.Remove);
        Assert.Single(proposal.Operations, op => op.Kind == AlternateFormRemoveOperationKinds.Remove);

        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "delete senses");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        ProposalApplier.Apply(cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var root = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
        Assert.Equal([senses[0]], root.SensesOS.Select(sense => sense.Guid));
        Assert.Empty(root.AlternateFormsOS);
        Assert.Equal(senses[1], cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(senses[1]).Guid);
        Assert.False(cache.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(senses[2]));
    }

    [Fact]
    public void DeleteSenseRefusesDescendantsWithoutCascadeAndReportsCountsInSingleAndBatchCompose()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        Guid entryId = default, leafId = default, stubId = default, exampleOnlyId = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            entryId = entry.Guid;
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "paka");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);

            ILexSense AddSense(ILexEntry owner, string gloss)
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                owner.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, gloss);
                sense.MorphoSyntaxAnalysisRA = msa;
                return sense;
            }

            AddSense(entry, "keep");
            leafId = AddSense(entry, "leaf").Guid;

            var stub = AddSense(entry, "stub");
            stubId = stub.Guid;
            stub.ExamplesOS.Add(services.GetInstance<ILexExampleSentenceFactory>().Create());
            var child = services.GetInstance<ILexSenseFactory>().Create();
            stub.SensesOS.Add(child);
            child.Gloss.set_String(cache.DefaultAnalWs, "child");
            child.MorphoSyntaxAnalysisRA = msa;
            child.ExamplesOS.Add(services.GetInstance<ILexExampleSentenceFactory>().Create());
            var grandchild = services.GetInstance<ILexSenseFactory>().Create();
            child.SensesOS.Add(grandchild);
            grandchild.Gloss.set_String(cache.DefaultAnalWs, "grandchild");
            grandchild.MorphoSyntaxAnalysisRA = msa;

            var exampleOnly = AddSense(entry, "example-only");
            exampleOnlyId = exampleOnly.Guid;
            exampleOnly.ExamplesOS.Add(services.GetInstance<ILexExampleSentenceFactory>().Create());
        });
        new FwDataProjectLoader().SavePrivate(cache);

        const string draft = "cascade-guard";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Cascade guard"), TestActors.Person).Succeeded);

        var leaf = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-delete-sense",
            Json(new { target = Id(leafId), owner = Id(entryId) })), TestActors.Person);
        Assert.True(leaf.Succeeded, leaf.Refusal?.Message);
        var leafInfo = Assert.Single(leaf.Value!.RelatedObjects!, item => item.Kind == SIL.Motif.Runner.Composers.DeleteSenseComposer.DescendantsKind);
        Assert.Equal("Deleted with 0 sub-sense(s) and 0 example(s)", leafInfo.Name);

        var refusedStub = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-delete-sense",
            Json(new { target = Id(stubId), owner = Id(entryId) })), TestActors.Person);
        Assert.False(refusedStub.Succeeded);
        Assert.Equal(RefusalCodes.DeleteSenseCascadeRequired, refusedStub.Refusal!.Code);
        Assert.Equal("2", refusedStub.Refusal.Facts["subsenses"]);
        Assert.Equal("2", refusedStub.Refusal.Facts["examples"]);
        Assert.Equal(draft, refusedStub.Refusal.Facts["draftName"]);
        Assert.NotNull(RefusalCatalog.NextStepFor(refusedStub.Refusal));
        Assert.Contains("2 sub-sense(s) and 2 example(s)", refusedStub.Refusal.Message, StringComparison.Ordinal);

        var confirmedStub = ProposalCommands.ComposeIntent(new(path, Version, draft, "compose-delete-sense",
            Json(new { target = Id(stubId), owner = Id(entryId), cascade = true })), TestActors.Person);
        Assert.True(confirmedStub.Succeeded, confirmedStub.Refusal?.Message);
        var stubInfo = Assert.Single(confirmedStub.Value!.RelatedObjects!, item => item.Kind == SIL.Motif.Runner.Composers.DeleteSenseComposer.DescendantsKind);
        Assert.Equal("Deleted with 2 sub-sense(s) and 2 example(s)", stubInfo.Name);

        const string batchDraft = "cascade-batch";
        Assert.True(ProposalCommands.New(new(path, Version, batchDraft, "Cascade batch"), TestActors.Person).Succeeded);
        var refusedBatch = ProposalCommands.ComposeBatch(new(path, Version, batchDraft,
            Json(new { intents = new[] { new { verb = "compose-delete-sense", intent = new { target = Id(exampleOnlyId), owner = Id(entryId) } } } })),
            TestActors.Person);
        Assert.False(refusedBatch.Succeeded);
        Assert.Equal(RefusalCodes.DeleteSenseCascadeRequired, refusedBatch.Refusal!.Code);
        Assert.Contains("0 sub-sense(s) and 1 example(s)", refusedBatch.Refusal.Message, StringComparison.Ordinal);

        const string batchDraft2 = "cascade-batch-ok";
        Assert.True(ProposalCommands.New(new(path, Version, batchDraft2, "Cascade batch ok"), TestActors.Person).Succeeded);
        var confirmedBatch = ProposalCommands.ComposeBatch(new(path, Version, batchDraft2,
            Json(new { intents = new[] { new { verb = "compose-delete-sense", intent = new { target = Id(exampleOnlyId), owner = Id(entryId), cascade = true } } } })),
            TestActors.Person);
        Assert.True(confirmedBatch.Succeeded, confirmedBatch.Refusal?.Message);
        var batchInfo = Assert.Single(Assert.Single(confirmedBatch.Value!.Intents).RelatedObjects!,
            item => item.Kind == SIL.Motif.Runner.Composers.DeleteSenseComposer.DescendantsKind);
        Assert.Equal("Deleted with 0 sub-sense(s) and 1 example(s)", batchInfo.Name);
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static string Json(object value) => JsonSerializer.Serialize(value);
}
