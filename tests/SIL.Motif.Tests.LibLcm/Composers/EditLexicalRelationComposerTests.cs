using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Parsing;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.DryRun;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class EditLexicalRelationComposerTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private ILexRefType SeedType(LexRefTypeTags.MappingTypes mappingType, string name, string? reverseName = null)
    {
        ILexRefType type = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            var list = _cache.LangProject.LexDbOA.ReferencesOA ??=
                services.GetInstance<ICmPossibilityListFactory>().Create();
            type = services.GetInstance<ILexRefTypeFactory>().Create();
            list.PossibilitiesOS.Add(type);
            type.MappingType = (int)mappingType;
            type.Name.set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString(name, _cache.DefaultAnalWs));
            if (reverseName is not null)
                type.ReverseName.set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString(reverseName, _cache.DefaultAnalWs));
        });
        return type;
    }

    private (ILexEntry Entry, ILexSense Sense) SeedEntry(string form, string gloss)
    {
        ILexEntry entry = null!;
        ILexSense sense = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            entry = services.GetInstance<ILexEntryFactory>().Create();
            var lexeme = services.GetInstance<IMoStemAllomorphFactory>().Create();
            entry.LexemeFormOA = lexeme;
            lexeme.Form.set_String(_cache.DefaultVernWs, TsStringUtils.MakeString(form, _cache.DefaultVernWs));
            sense = services.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
            sense.Gloss.set_String(_cache.DefaultAnalWs, TsStringUtils.MakeString(gloss, _cache.DefaultAnalWs));
        });
        return (entry, sense);
    }

    private static CanonicalId Id(ICmObject obj) => CanonicalId.FromGuid(obj.Guid);

    private static Proposal Wrap(IReadOnlyList<OperationEnvelope> ops) =>
        new(new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, ops);

    private void ApplyProposal(Proposal proposal)
    {
        var dry = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "motif-tests", "lexical-relation", ApplyModes.Person);
    }

    [Fact]
    public void AddsAndRemovesSymmetricSenseRelationAndDeletesEmptyLexReference()
    {
        var syn = SeedType(LexRefTypeTags.MappingTypes.kmtSenseCollection, "Synonyms");
        var (_, big) = SeedEntry("big", "large");
        var (_, huge) = SeedEntry("huge", "enormous");

        var addIntent = EditLexicalRelationComposer.Parse(JsonSerializer.SerializeToElement(new
        {
            action = "add",
            relationType = Id(syn).Value,
            from = Id(big).Value,
            to = Id(huge).Value,
        }));
        var addOps = EditLexicalRelationComposer.Build(_cache, addIntent);
        var op = Assert.Single(addOps);
        Assert.Equal(LexicalRelationOperationKinds.Create, op.Kind);

        var dry = ScratchDryRun.Of(_cache, Wrap(addOps));
        var effect = Assert.Single(dry.ExpectedEffects);
        Assert.Equal(LexicalRelationOperationKinds.MembersField, effect.Field);

        ProposalApplier.Apply(_cache, Wrap(addOps), dry.Anchor, "motif-tests", "add-syn", ApplyModes.Person);

        var relation = Assert.Single(syn.MembersOC);
        Assert.Equal([big.Guid, huge.Guid], relation.TargetsRS.Select(t => t.Guid));

        // Adding in either order is refused as a duplicate.
        Assert.Equal(RefusalCodes.LexicalRelationAlreadyExists, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(syn), Id(big), Id(huge)))).Code);
        Assert.Equal(RefusalCodes.LexicalRelationAlreadyExists, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(syn), Id(huge), Id(big)))).Code);

        // Removing in reverse order matches the symmetric relation and deletes it cleanly.
        var removeOps = EditLexicalRelationComposer.Build(_cache, new("remove", Id(syn), Id(huge), Id(big)));
        Assert.Equal(LexicalRelationOperationKinds.Delete, Assert.Single(removeOps).Kind);
        ApplyProposal(Wrap(removeOps));
        Assert.Empty(syn.MembersOC);
    }

    [Fact]
    public void AddsAndRemovesEntryToEntryAndMixedSenseToEntryRelations()
    {
        var compare = SeedType(LexRefTypeTags.MappingTypes.kmtEntryPair, "Compare");
        var (e1, s1) = SeedEntry("cat", "feline");
        var (e2, _) = SeedEntry("dog", "canine");

        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("add", Id(compare), Id(e1), Id(e2)))));
        Assert.Single(compare.MembersOC);
        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("remove", Id(compare), Id(e1), Id(e2)))));
        Assert.Empty(compare.MembersOC);

        var mixed = SeedType(LexRefTypeTags.MappingTypes.kmtEntryOrSenseCollection, "See also");
        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("add", Id(mixed), Id(s1), Id(e2)))));
        var rel = Assert.Single(mixed.MembersOC);
        Assert.Equal([s1.Guid, e2.Guid], rel.TargetsRS.Select(t => t.Guid));
        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("remove", Id(mixed), Id(e2), Id(s1)))));
        Assert.Empty(mixed.MembersOC);
    }

    [Fact]
    public void DirectedRelationsRespectOrderForDuplicatesAndRemoval()
    {
        var partWhole = SeedType(LexRefTypeTags.MappingTypes.kmtEntryOrSenseTree, "Whole", reverseName: "Part");
        var (hand, _) = SeedEntry("hand", "hand");
        var (finger, _) = SeedEntry("finger", "finger");

        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("add", Id(partWhole), Id(hand), Id(finger)))));

        // Same direction is duplicate; reversed direction is distinct for a directed relation.
        Assert.Equal(RefusalCodes.LexicalRelationAlreadyExists, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(partWhole), Id(hand), Id(finger)))).Code);
        Assert.Equal(RefusalCodes.LexicalRelationNotFound, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("remove", Id(partWhole), Id(finger), Id(hand)))).Code);

        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("add", Id(partWhole), Id(finger), Id(hand)))));
        Assert.Equal(2, partWhole.MembersOC.Count);

        // Removing (hand, finger) leaves (finger, hand) intact.
        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("remove", Id(partWhole), Id(hand), Id(finger)))));
        var remaining = Assert.Single(partWhole.MembersOC);
        Assert.Equal([finger.Guid, hand.Guid], remaining.TargetsRS.Select(t => t.Guid));
    }

    [Fact]
    public void RemovingOneLinkFromThreeTargetCollectionPreservesRemainingTwoTargets()
    {
        var syn = SeedType(LexRefTypeTags.MappingTypes.kmtSenseCollection, "Synonyms");
        var (_, s1) = SeedEntry("red", "red");
        var (_, s2) = SeedEntry("crimson", "crimson");
        var (_, s3) = SeedEntry("scarlet", "scarlet");
        ILexReference seeded = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            seeded = _cache.ServiceLocator.GetInstance<ILexReferenceFactory>().Create();
            syn.MembersOC.Add(seeded);
            seeded.TargetsRS.Add(s1);
            seeded.TargetsRS.Add(s2);
            seeded.TargetsRS.Add(s3);
        });

        var removeOps = EditLexicalRelationComposer.Build(_cache, new("remove", Id(syn), Id(s1), Id(s3)));
        var op = Assert.Single(removeOps);
        Assert.Equal(LexicalRelationOperationKinds.RemoveLink, op.Kind);
        ApplyProposal(Wrap(removeOps));

        var remaining = Assert.Single(syn.MembersOC);
        Assert.Equal(seeded.Guid, remaining.Guid);
        Assert.Equal([s1.Guid, s2.Guid], remaining.TargetsRS.Select(t => t.Guid));
    }

    [Fact]
    public void RefusesMissingTypeIncompatibleMappingSelfLinkNotFoundAndStaleTargets()
    {
        var senseOnly = SeedType(LexRefTypeTags.MappingTypes.kmtSensePair, "Antonym");
        var entryOnly = SeedType(LexRefTypeTags.MappingTypes.kmtEntryPair, "Entry Pair");
        var (e1, s1) = SeedEntry("hot", "hot");
        var (e2, s2) = SeedEntry("cold", "cold");

        // Missing or wrong-class relation type.
        Assert.Equal(RefusalCodes.LexicalRelationInvalidType, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", CanonicalId.Mint(), Id(s1), Id(s2)))).Code);
        Assert.Equal(RefusalCodes.LexicalRelationInvalidType, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(e1), Id(s1), Id(s2)))).Code);

        // Incompatible mapping types.
        Assert.Equal(RefusalCodes.LexicalRelationIncompatibleTarget, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(senseOnly), Id(e1), Id(s2)))).Code);
        Assert.Equal(RefusalCodes.LexicalRelationIncompatibleTarget, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(entryOnly), Id(s1), Id(e2)))).Code);

        // Self-link.
        Assert.Equal(RefusalCodes.LexicalRelationSelfLink, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(senseOnly), Id(s1), Id(s1)))).Code);

        // Removing a non-existent link.
        Assert.Equal(RefusalCodes.LexicalRelationNotFound, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("remove", Id(senseOnly), Id(s1), Id(s2)))).Code);

        // Drift: targets change between compose and apply.
        ApplyProposal(Wrap(EditLexicalRelationComposer.Build(_cache, new("add", Id(senseOnly), Id(s1), Id(s2)))));
        var rel = Assert.Single(senseOnly.MembersOC);
        var staleRemove = new OperationEnvelope(CanonicalId.Mint(), LexicalRelationOperationKinds.Delete,
            target: Id(rel),
            after: JsonSerializer.SerializeToElement(new { expectedTargets = new[] { Id(s2).Value, Id(s1).Value } }));
        var refused = Assert.ThrowsAny<ProposalRefusalException>(() => ScratchDryRun.Of(_cache, Wrap([staleRemove])));
        Assert.Equal(RefusalCodes.LexicalRelationStale, refused.Code);

        // DeleteHandler.ReadCurrentFootprint includes TargetsRS for drift detection.
        var footprint = OperationHandlerRegistry.Resolve(LexicalRelationOperationKinds.Delete, "test")
            .ReadCurrentFootprint(_cache, staleRemove);
        Assert.Equal(Id(s1).Value, footprint.Before["target:0"]);
        Assert.Equal(Id(s2).Value, footprint.Before["target:1"]);

        // Unknown MappingType fails closed instead of widening to entry-or-sense.
        var unknownType = SeedType((LexRefTypeTags.MappingTypes)99, "Mystery");
        Assert.Equal("unknown", LexicalRelationMapping.TargetKind(99));
        Assert.False(LexicalRelationMapping.AllowsEntry(99));
        Assert.False(LexicalRelationMapping.AllowsSense(99));
        Assert.Equal(RefusalCodes.LexicalRelationInvalidType, Assert.ThrowsAny<ProposalRefusalException>(() =>
            EditLexicalRelationComposer.Build(_cache, new("add", Id(unknownType), Id(e1), Id(e2)))).Code);
    }

    [Fact]
    public void ParseRejectsInvalidActionAndUnknownProperties()
    {
        var id = CanonicalId.Mint().Value;
        Assert.Throws<ArgumentException>(() => EditLexicalRelationComposer.Parse(JsonSerializer.SerializeToElement(new
        {
            action = "replace",
            relationType = id,
            from = id,
            to = id,
        })));
        Assert.Throws<ContractParseException>(() => EditLexicalRelationComposer.Parse(JsonSerializer.SerializeToElement(new
        {
            action = "add",
            relationType = id,
            from = id,
            to = id,
            extra = true,
        })));
    }
}
