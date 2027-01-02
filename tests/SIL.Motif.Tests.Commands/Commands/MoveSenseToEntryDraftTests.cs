using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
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

[Collection(LcmCacheParallelCollections.Group2)]
public sealed class MoveSenseToEntryDraftTests(PristineProjectFixture pristine)
{
    private const string Version = "0.1.0";
    private const string Verb = "compose-move-sense-to-entry";

    [Fact]
    public void TheMoveIsCliFirstAndHasNoApplyPathThroughAgentTools()
    {
        var descriptor = Assert.Single(ProposalCommands.ComposerDescriptors, composer => composer.Verb == Verb);
        Assert.False(descriptor.IsAgentTool);
        Assert.Contains(Verb, ProposalCommands.DraftComposers.Keys);
    }

    [Fact]
    public void TwoMovesFromOneRootBecomeOneDraftThatFinalizesDryRunsAndApplies()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Guid entryId = default;
        var senses = new List<Guid>();
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var entry = services.GetInstance<ILexEntryFactory>().Create();
            entryId = entry.Guid;
            var form = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = form;
            form.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            form.Form.set_String(cache.DefaultVernWs, "ayu");
            var msa = services.GetInstance<IMoStemMsaFactory>().Create();
            entry.MorphoSyntaxAnalysesOC.Add(msa);
            msa.PartOfSpeechRA = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            foreach (var gloss in new[] { "tree", "kaayu", "maayu" })
            {
                var sense = services.GetInstance<ILexSenseFactory>().Create();
                entry.SensesOS.Add(sense);
                sense.Gloss.set_String(cache.DefaultAnalWs, gloss);
                sense.MorphoSyntaxAnalysisRA = msa;
                senses.Add(sense.Guid);
            }
        });
        new FwDataProjectLoader().SavePrivate(cache);
        const string draft = "split-ayu";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Split ayu"), TestActors.Person).Succeeded);
        var morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;

        var refusedExtra = ProposalCommands.ComposeIntent(new(path, Version, draft, Verb, Json(new
        {
            sense = Id(senses[1]), form = "kaayu", formWs = vernacular, morphType, apply = true,
        })), TestActors.Person);
        Assert.False(refusedExtra.Succeeded);
        foreach (var (sense, form) in new[] { (senses[1], "kaayu"), (senses[2], "maayu") })
        {
            var composed = ProposalCommands.ComposeIntent(new(path, Version, draft, Verb, Json(new
            {
                sense = Id(sense), form, formWs = vernacular, morphType,
            })), TestActors.Person);
            Assert.True(composed.Succeeded, composed.Refusal?.Message);
        }
        Assert.True(DraftRationale.Write(path, Version, draft,
            "kaayu and maayu are derived words, not senses of ayu.").Succeeded);
        var finalized = DraftRationale.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var stored = ProjectStoreCommand.Run<Proposal>(path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!)));
        Assert.True(stored.Succeeded, stored.Refusal?.Message);
        var proposal = stored.Value!;
        var moves = proposal.Operations.Where(op => op.Kind == LexSenseMoveOperationKinds.MoveToEntry).ToArray();
        Assert.Equal(2, moves.Length);
        Assert.All(moves, move => Assert.Equal(2, move.DependsOn.Count));

        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "move senses");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        ProposalApplier.Apply(cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var root = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
        Assert.Equal([senses[0]], root.SensesOS.Select(sense => sense.Guid));
        Assert.Equal(root.MorphoSyntaxAnalysesOC.Single().Guid, root.SensesOS[0].MorphoSyntaxAnalysisRA.Guid);
        var owners = senses.Skip(1).Select(id =>
            cache.ServiceLocator.GetInstance<ILexSenseRepository>().GetObject(id).Owner.Guid).ToArray();
        Assert.Equal(2, owners.Distinct().Count());
        Assert.DoesNotContain(entryId, owners);
    }

    [Fact]
    public void MovingASenseIntoAnExistingEntryThroughADraftFinalizesDryRunsAndApplies()
    {
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var vernacular = cache.WritingSystemFactory.GetStrFromWs(cache.DefaultVernWs);
        Guid sourceEntryId = default, sourceMsa1 = default, sourceMsa2 = default, movedSenseId = default, keptSenseId = default;
        Guid targetEntryId = default, targetMsa = default, targetSenseId = default;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var services = cache.ServiceLocator;
            var pos = services.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);

            var source = services.GetInstance<ILexEntryFactory>().Create();
            sourceEntryId = source.Guid;
            var sForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            source.LexemeFormOA = sForm;
            sForm.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            sForm.Form.set_String(cache.DefaultVernWs, "ayu");
            var m1 = services.GetInstance<IMoStemMsaFactory>().Create();
            source.MorphoSyntaxAnalysesOC.Add(m1);
            m1.PartOfSpeechRA = pos;
            sourceMsa1 = m1.Guid;
            var m2 = services.GetInstance<IMoStemMsaFactory>().Create();
            source.MorphoSyntaxAnalysesOC.Add(m2);
            m2.PartOfSpeechRA = pos;
            sourceMsa2 = m2.Guid;
            var kept = services.GetInstance<ILexSenseFactory>().Create();
            source.SensesOS.Add(kept);
            kept.Gloss.set_String(cache.DefaultAnalWs, "tree");
            kept.MorphoSyntaxAnalysisRA = m1;
            keptSenseId = kept.Guid;
            var moving = services.GetInstance<ILexSenseFactory>().Create();
            source.SensesOS.Add(moving);
            moving.Gloss.set_String(cache.DefaultAnalWs, "kaayu");
            moving.ImportResidue = TsStringUtils.MakeString("<orig>ayu</orig>", cache.DefaultAnalWs);
            moving.MorphoSyntaxAnalysisRA = m2;
            movedSenseId = moving.Guid;

            var target = services.GetInstance<ILexEntryFactory>().Create();
            targetEntryId = target.Guid;
            var tForm = services.GetInstance<IMoStemAllomorphFactory>().Create();
            target.LexemeFormOA = tForm;
            tForm.MorphTypeRA = services.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphStem);
            tForm.Form.set_String(cache.DefaultVernWs, "kaayu");
            var tm = services.GetInstance<IMoStemMsaFactory>().Create();
            target.MorphoSyntaxAnalysesOC.Add(tm);
            tm.PartOfSpeechRA = pos;
            targetMsa = tm.Guid;
            var existing = services.GetInstance<ILexSenseFactory>().Create();
            target.SensesOS.Add(existing);
            existing.Gloss.set_String(cache.DefaultAnalWs, "goodness");
            existing.MorphoSyntaxAnalysisRA = tm;
            targetSenseId = existing.Guid;
        });
        new FwDataProjectLoader().SavePrivate(cache);
        const string draft = "move-into-existing";
        Assert.True(ProposalCommands.New(new(path, Version, draft, "Move kaayu sense"), TestActors.Person).Succeeded);
        var morphType = CanonicalId.FromGuid(MoMorphTypeTags.kguidMorphStem).Value;

        var refusedMixed = ProposalCommands.ComposeIntent(new(path, Version, draft, Verb, Json(new
        {
            sense = Id(movedSenseId), targetEntry = Id(targetEntryId), form = "kaayu", formWs = vernacular, morphType,
        })), TestActors.Person);
        Assert.False(refusedMixed.Succeeded);

        var composed = ProposalCommands.ComposeIntent(new(path, Version, draft, Verb, Json(new
        {
            sense = Id(movedSenseId), targetEntry = Id(targetEntryId), targetAnalysis = Id(targetMsa),
        })), TestActors.Person);
        Assert.True(composed.Succeeded, composed.Refusal?.Message);

        Assert.True(DraftRationale.Write(path, Version, draft,
            "The kaayu sense belongs inside the existing kaayu entry without merging ayu.").Succeeded);
        var finalized = DraftRationale.Finalize(new(path, Version, draft));
        Assert.True(finalized.Succeeded, finalized.Refusal?.Message);
        var stored = ProjectStoreCommand.Run<Proposal>(path, Version, (database, _) =>
            CommandOutcome<Proposal>.Success(ProposalJsonParser.Parse(new ProposalRepository(database)
                .Get(CanonicalId.Parse(finalized.Value!.ProposalId)).ProposalJson!)));
        var proposal = stored.Value!;
        var move = Assert.Single(proposal.Operations);
        Assert.Equal(LexSenseMoveOperationKinds.MoveToEntry, move.Kind);
        Assert.True(LexSenseMovePayload.Parse(move.After!.Value).AllowExisting);

        using var scratch = DryRunScratch.Adopt(new FwDataProjectLoader().LoadScratchCopy(path), "move into existing");
        var dry = ProposalDryRunner.Run(scratch, proposal);
        ProposalApplier.Apply(cache, proposal, dry.Anchor, "tester", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        var sourceAfter = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(sourceEntryId);
        Assert.Equal([keptSenseId], sourceAfter.SensesOS.Select(s => s.Guid));
        Assert.Equal(sourceMsa1, sourceAfter.MorphoSyntaxAnalysesOC.Single().Guid);
        Assert.False(cache.ServiceLocator.GetInstance<ICmObjectRepository>().IsValidObjectId(sourceMsa2));

        var targetAfter = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(targetEntryId);
        Assert.Equal([targetSenseId, movedSenseId], targetAfter.SensesOS.Select(s => s.Guid));
        var moved = targetAfter.SensesOS[1];
        Assert.Equal("kaayu", moved.Gloss.get_String(cache.DefaultAnalWs).Text);
        Assert.Equal("<orig>ayu</orig>", moved.ImportResidue.Text);
        Assert.Equal(targetMsa, moved.MorphoSyntaxAnalysisRA.Guid);
    }

    private static string Id(Guid guid) => CanonicalId.FromGuid(guid).Value;

    private static string Json(object value) => JsonSerializer.Serialize(value);
}
