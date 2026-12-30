using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.DomainServices;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Model.DryRun;
using SIL.Motif.Model.Snapshot;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using SIL.Motif.Contract.Canonicalization;
using SIL.Motif.Commands;

namespace SIL.Motif.Tests.Composers;

[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group2)]
public sealed class EditMorphotacticsComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly SeededProject _seed;
    private readonly IPartOfSpeech _category;

    public EditMorphotacticsComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _seed = pristine.Seed;
        _category = _cache.ServiceLocator.GetInstance<ICmObjectRepository>()
            .GetObject(_seed.PartOfSpeechId) as IPartOfSpeech ?? throw new InvalidOperationException();
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Fact]
    public void EditAffixSlotChangesOnlyOptionality()
    {
        var slot = CreateSlot(_category, "TAM", optional: false);
        var intent = new EditAffixSlotIntent(Id(slot), ExpectedOptional: false, Optional: true);

        var operation = Assert.Single(EditAffixSlotComposer.Build(_cache, intent));
        Assert.Equal(MoInflAffixSlotOptionalOperationKinds.SetOptional, operation.Kind);
        Assert.Equal(Id(slot), operation.Target);
        Assert.True(MoInflAffixSlotOptionalSetPayload.Parse(operation.After!.Value));
        Assert.False(slot.Optional);

        var unrelatedName = slot.Name.BestAnalysisAlternative.Text;
        var proposal = Proposal(EditAffixSlotComposer.Build(_cache, intent));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.True(slot.Optional);
        Assert.Equal(unrelatedName, slot.Name.BestAnalysisAlternative.Text);
        Assert.Equal("true", Assert.Single(receipt.ActualEffects).After[BooleanFieldAlternatives.Key]);
    }

    [Fact]
    public void EditAffixTemplateUsesExplicitPrefixPlacementAndLeavesOtherFieldsAlone()
    {
        var first = CreateSlot(_category, "P1");
        var second = CreateSlot(_category, "P2");
        var suffix = CreateSlot(_category, "S1");
        var template = CreateTemplate(_category, [first, second], [suffix]);
        var originalName = template.Name.BestAnalysisAlternative.Text;
        var intent = new EditAffixTemplateIntent(Id(template),
            [Id(first), Id(second)], [Id(second), Id(first)],
            [Id(suffix)], [Id(suffix)]);

        var operation = Assert.Single(EditAffixTemplateComposer.Build(_cache, intent));

        Assert.Equal(MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots, operation.Kind);
        Assert.Equal(Id(template), operation.Target);
        Assert.Equal(Id(first), MoInflAffixTemplatePrefixSlotsMemberPayload.Parse(operation.After!.Value,
            MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots));
        Assert.Equal(new Placement(Id(second), null), operation.Placement);
        Assert.Empty(operation.DependsOn);

        var proposal = Proposal([operation]);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var effect = Assert.Single(dryRun.ExpectedEffects);
        Assert.Equal(SnapshotFields.MoInflAffixTemplatePrefixSlots, effect.Field);
        var receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal([second.Guid, first.Guid], template.PrefixSlotsRS.Select(item => item.Guid));
        Assert.Equal([suffix.Guid], template.SuffixSlotsRS.Select(item => item.Guid));
        Assert.Equal(originalName, template.Name.BestAnalysisAlternative.Text);
        _ = Assert.Single(receipt.ActualEffects);
    }

    [Fact]
    public void EditAffixTemplateAddsAndRemovesSlotsAndReadsBackTheRequestedOrder()
    {
        var fv = CreateSlot(_category, "FV");
        var post = CreateSlot(_category, "POST");
        var gone = CreateSlot(_category, "GONE");
        var template = CreateTemplate(_category, [gone], [fv]);
        var intent = new EditAffixTemplateIntent(Id(template), [Id(gone)], [], [Id(fv)], [Id(fv), Id(post)]);

        var operations = EditAffixTemplateComposer.Build(_cache, intent);

        Assert.Equal([MoInflAffixTemplatePrefixSlotsOperationKinds.RemoveRefPrefixSlots,
            MoInflAffixTemplateSuffixSlotsOperationKinds.AddRefSuffixSlots], operations.Select(op => op.Kind));
        var proposal = Proposal(operations.ToArray());
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Empty(template.PrefixSlotsRS);
        Assert.Equal([fv.Guid, post.Guid], template.SuffixSlotsRS.Select(item => item.Guid));
    }

    [Fact]
    public void EditAffixTemplateRejectsDuplicateRequestedSlots()
    {
        var fv = CreateSlot(_category, "FV");
        var template = CreateTemplate(_category, [], [fv]);
        var error = Assert.Throws<InvalidOperationException>(() => EditAffixTemplateComposer.Build(_cache,
            new EditAffixTemplateIntent(Id(template), [], [], [Id(fv)], [Id(fv), Id(fv)])));
        Assert.Contains("unique identities", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EditAffixTemplateRefusesForeignCategorySlotsCrossListDuplicatesUnknownIdsAndStaleExpectations()
    {
        var fv = CreateSlot(_category, "FV");
        var foreign = CreateSlot(CreateCategory(null, "Other"), "Foreign");
        var template = CreateTemplate(_category, [], [fv]);

        string Refusal(EditAffixTemplateIntent intent) =>
            Assert.Throws<InvalidOperationException>(() => EditAffixTemplateComposer.Build(_cache, intent)).Message;

        Assert.Contains("does not belong to the template category or one of its ancestors",
            Refusal(new(Id(template), [], [], [Id(fv)], [Id(fv), Id(foreign)])), StringComparison.Ordinal);
        Assert.Contains("more than once across the prefix and suffix lists",
            Refusal(new(Id(template), [], [Id(fv)], [Id(fv)], [Id(fv)])), StringComparison.Ordinal);
        Assert.Contains("differ from the expected order",
            Refusal(new(Id(template), [], [], [], [Id(fv)])), StringComparison.Ordinal);
        Assert.Throws<KeyNotFoundException>(() => EditAffixTemplateComposer.Build(_cache,
            new(Id(template), [], [], [Id(fv)], [Id(fv), CanonicalId.Mint()])));
    }

    [Fact]
    public void EditAffixTemplateAddsAnAncestorSlotAndReordersInOneEdit()
    {
        var parentSlot = CreateSlot(_category, "Parent");
        var child = CreateCategory(_category, "Child");
        var own = CreateSlot(child, "Own");
        var existing = CreateSlot(child, "Existing");
        var template = CreateTemplate(child, [], [existing, own]);

        var operations = EditAffixTemplateComposer.Build(_cache, new EditAffixTemplateIntent(Id(template),
            [], [], [Id(existing), Id(own)], [Id(parentSlot), Id(own), Id(existing)]));

        var proposal = Proposal(operations.ToArray());
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal([parentSlot.Guid, own.Guid, existing.Guid], template.SuffixSlotsRS.Select(item => item.Guid));
    }

    [Fact]
    public void EditInflectionalAffixAllowsSlotsFromItsCategoryOrAnAncestorAndChangesNoOtherField()
    {
        var parentSlot = CreateSlot(_category, "Parent");
        var child = CreateCategory(_category, "Child");
        var msa = CreateInflectionalMsa(_seed.FirstEntryId, child);
        var originalCategory = msa.PartOfSpeechRA;
        var intent = new EditInflectionalAffixIntent(Id(msa), [], [Id(parentSlot)]);

        var operation = Assert.Single(EditInflectionalAffixComposer.Build(_cache, intent));

        Assert.Equal(MoInflAffMsaSlotsOperationKinds.AddRefSlots, operation.Kind);
        Assert.Equal(Id(msa), operation.Target);
        Assert.Equal(Id(parentSlot).Value,
            MoInflAffMsaSlotsMemberPayload.Parse(operation.After!.Value,
                MoInflAffMsaSlotsOperationKinds.AddRefSlots).Value);
        Assert.Empty(msa.SlotsRC);

        var proposal = Proposal([operation]);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var receipt = ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal([parentSlot.Guid], msa.SlotsRC.Select(item => item.Guid));
        Assert.Same(originalCategory, msa.PartOfSpeechRA);
        Assert.Equal(Id(parentSlot).Value, Assert.Single(receipt.ActualEffects).After.Values.Single());
    }

    [Fact]
    public void EditInflectionalAffixRejectsWrongMsaSubtypeAndUnrelatedCategorySlot()
    {
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(_seed.FirstEntryId);
        var stem = Assert.IsAssignableFrom<IMoStemMsa>(entry.MorphoSyntaxAnalysesOC.Single());
        var stemError = Assert.Throws<InvalidOperationException>(() => EditInflectionalAffixComposer.Build(_cache,
            new EditInflectionalAffixIntent(Id(stem), [], [])));
        Assert.Contains("existing inflectional affix", stemError.Message, StringComparison.OrdinalIgnoreCase);

        var unrelatedCategory = CreateCategory(null, "Other");
        var unrelatedSlot = CreateSlot(unrelatedCategory, "Other slot");
        var msa = CreateInflectionalMsa(_seed.FirstEntryId, _category);
        var slotError = Assert.Throws<InvalidOperationException>(() => EditInflectionalAffixComposer.Build(_cache,
            new EditInflectionalAffixIntent(Id(msa), [], [Id(unrelatedSlot)])));
        Assert.Contains("does not belong to the affix category or one of its ancestors or subcategories", slotError.Message,
            StringComparison.Ordinal);
        Assert.Empty(msa.SlotsRC);
    }

    [Fact]
    public void PreflightLeavesAuthoredTemplateOrderAndIntentDigestUnchanged()
    {
        var first = CreateSlot(_category, "P1");
        var second = CreateSlot(_category, "P2");
        var template = CreateTemplate(_category, [first, second], []);
        var operation = Assert.Single(EditAffixTemplateComposer.Build(_cache,
            new EditAffixTemplateIntent(Id(template), [Id(first), Id(second)], [Id(second), Id(first)], [], [])));
        var proposal = Proposal([operation]);
        var intentDigest = IntentDigest.Compute(proposal);

        var fitResults = ChangeFitPreflight.Check(_cache, proposal);

        Assert.Empty(fitResults);
        Assert.Equal(intentDigest, IntentDigest.Compute(proposal));
        Assert.Equal(operation.Placement, Assert.Single(proposal.Operations).Placement);
        Assert.Equal(Id(first), MoInflAffixTemplatePrefixSlotsMemberPayload.Parse(
            proposal.Operations[0].After!.Value, MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots));
    }

    [Fact]
    public void ParsersRejectUnknownPropertiesAndDuplicateSlotIds()
    {
        var id = CanonicalId.FromGuid(Guid.Empty).Value;
        using var slotIntent = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = id,
            expectedOptional = false,
            optional = true,
            name = "TAM",
        }));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(
            () => EditAffixSlotIntentParser.Parse(slotIntent.RootElement));

        using var msaIntent = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = id,
            expectedSlots = Array.Empty<string>(),
            slots = new[] { id, id },
        }));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(
            () => EditInflectionalAffixIntentParser.Parse(msaIntent.RootElement));
    }

    [Fact]
    public void EditAffixTemplateRenamesGuardedAndRefusesStaleBlankOrDuplicateNames()
    {
        var wsHandle = _cache.DefaultAnalWs;
        var ws = _cache.WritingSystemFactory.GetStrFromWs(wsHandle);
        var first = CreateSlot(_category, "P1");
        var second = CreateSlot(_category, "P2");
        var template = CreateTemplate(_category, [first, second], []);
        var sibling = CreateTemplate(_category, [first], []);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            template.Name.set_String(wsHandle, "T-N");
            sibling.Name.set_String(wsHandle, "Existing");
        });

        using var renameJson = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = Id(template).Value,
            writingSystem = ws,
            expectedName = "T-N",
            name = "Noun template",
        }));
        var renameIntent = EditAffixTemplateIntentParser.Parse(renameJson.RootElement);
        var renameOp = Assert.Single(EditAffixTemplateComposer.Build(_cache, renameIntent));
        Assert.Equal(MoInflAffixTemplateNameOperationKinds.SetName, renameOp.Kind);
        Assert.Equal(Id(template), renameOp.Target);

        var staleError = Assert.Throws<InvalidOperationException>(() => EditAffixTemplateComposer.Build(_cache,
            new EditAffixTemplateIntent(Id(template), null, null, null, null,
                new EditAffixTemplateRename(ws, "Wrong", "Noun template"))));
        Assert.Contains("expected 'Wrong'", staleError.Message, StringComparison.Ordinal);

        Assert.Throws<InvalidOperationException>(() => EditAffixTemplateComposer.Build(_cache,
            new EditAffixTemplateIntent(Id(template), null, null, null, null,
                new EditAffixTemplateRename(ws, "T-N", "   "))));

        var duplicateError = Assert.Throws<InvalidOperationException>(() => EditAffixTemplateComposer.Build(_cache,
            new EditAffixTemplateIntent(Id(template), null, null, null, null,
                new EditAffixTemplateRename(ws, "T-N", "Existing"))));
        Assert.Contains("already has an affix template named 'Existing'", duplicateError.Message, StringComparison.Ordinal);

        // No-op when already named the target name.
        Assert.Empty(EditAffixTemplateComposer.Build(_cache,
            new EditAffixTemplateIntent(Id(template), null, null, null, null,
                new EditAffixTemplateRename(ws, "T-N", "T-N"))));

        // Combined rename + reorder emits both operations.
        var both = EditAffixTemplateComposer.Build(_cache,
            new EditAffixTemplateIntent(Id(template), [Id(first), Id(second)], [Id(second), Id(first)], [], [],
                new EditAffixTemplateRename(ws, "T-N", "Noun template")));
        Assert.Equal([MoInflAffixTemplateNameOperationKinds.SetName, MoInflAffixTemplatePrefixSlotsOperationKinds.MovePrefixSlots],
            both.Select(op => op.Kind));
        Assert.Equal("T-N", template.Name.get_String(wsHandle).Text);

        var proposal = Proposal([renameOp]);
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dryRun.Anchor, "motif-tests", "", SIL.Motif.Contract.Requests.ApplyModes.Person);
        Assert.Equal("Noun template", template.Name.get_String(wsHandle).Text);

        // Renaming an unnamed template with expectedName: "" succeeds.
        var unnamed = CreateTemplate(_category, [first], []);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            unnamed.Name.set_String(wsHandle, string.Empty));
        using var unnamedRenameJson = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = Id(unnamed).Value,
            writingSystem = ws,
            expectedName = "",
            name = "Fresh name",
        }));
        var unnamedOp = Assert.Single(EditAffixTemplateComposer.Build(_cache,
            EditAffixTemplateIntentParser.Parse(unnamedRenameJson.RootElement)));
        Assert.Equal(MoInflAffixTemplateNameOperationKinds.SetName, unnamedOp.Kind);

        // Neither group supplied -> refused.
        using var neitherJson = JsonDocument.Parse(JsonSerializer.Serialize(new { target = Id(template).Value }));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(
            () => EditAffixTemplateIntentParser.Parse(neitherJson.RootElement));

        // Partial slot group -> refused.
        using var partialSlotJson = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = Id(template).Value,
            expectedPrefixSlots = new[] { Id(first).Value },
        }));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(
            () => EditAffixTemplateIntentParser.Parse(partialSlotJson.RootElement));

        // Partial rename group -> refused.
        using var partialRenameJson = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            target = Id(template).Value,
            name = "Only name",
        }));
        Assert.Throws<SIL.Motif.Contract.Parsing.ContractParseException>(
            () => EditAffixTemplateIntentParser.Parse(partialRenameJson.RootElement));
    }

    private IMoInflAffixSlot CreateSlot(IPartOfSpeech category, string name, bool optional = false)
    {
        IMoInflAffixSlot slot = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            slot = _cache.ServiceLocator.GetInstance<IMoInflAffixSlotFactory>().Create();
            category.AffixSlotsOC.Add(slot);
            slot.Name.set_String(_cache.DefaultAnalWs, name);
            slot.Optional = optional;
        });
        return slot;
    }

    private IPartOfSpeech CreateCategory(IPartOfSpeech? parent, string name)
    {
        IPartOfSpeech category = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            category = _cache.ServiceLocator.GetInstance<IPartOfSpeechFactory>().Create();
            (parent is null ? _cache.LangProject.PartsOfSpeechOA.PossibilitiesOS : parent.SubPossibilitiesOS)
                .Add(category);
            category.Name.set_String(_cache.DefaultAnalWs, name);
        });
        return category;
    }

    private IMoInflAffixTemplate CreateTemplate(IPartOfSpeech category,
        IReadOnlyList<IMoInflAffixSlot> prefixes, IReadOnlyList<IMoInflAffixSlot> suffixes)
    {
        IMoInflAffixTemplate template = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            template = _cache.ServiceLocator.GetInstance<IMoInflAffixTemplateFactory>().Create();
            category.AffixTemplatesOS.Add(template);
            template.Name.set_String(_cache.DefaultAnalWs, "Verb template");
            foreach (var slot in prefixes) template.PrefixSlotsRS.Add(slot);
            foreach (var slot in suffixes) template.SuffixSlotsRS.Add(slot);
        });
        return template;
    }

    private IMoInflAffMsa CreateInflectionalMsa(Guid entryId, IPartOfSpeech category)
    {
        IMoInflAffMsa msa = null!;
        var entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
            msa = _cache.ServiceLocator.GetInstance<IMoInflAffMsaFactory>().Create(
                entry, SandboxGenericMSA.Create(MsaType.kInfl, category)));
        return msa;
    }

    private Proposal Proposal(IReadOnlyList<OperationEnvelope> operations) => new(
        new Dictionary<string, string> { ["grammar"] = "1.0" }, CanonicalId.Mint(), null, operations);

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);
}
