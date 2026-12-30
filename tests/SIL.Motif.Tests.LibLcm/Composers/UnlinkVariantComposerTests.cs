using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Commands;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Contract.Requests;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class UnlinkVariantComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    public UnlinkVariantComposerTests(PristineProjectFixture pristine) => _cache = pristine.NewScratch();
    public void Dispose() { if (!_cache.IsDisposed) _cache.Dispose(); }

    [Fact]
    public void EmptyVariantReferenceOnEntryWithSenseIsRemovedThroughDryRunAndApply()
    {
        var (source, reference, _, _) = Seed(addSense: true);
        var intent = UnlinkVariantIntentParser.Parse(JsonDocument.Parse(
            $"{{\"target\":\"{Id(reference).Value}\",\"expectedComponents\":[]}}").RootElement);
        var operations = UnlinkVariantComposer.Build(_cache, intent);
        var proposal = Proposal(operations);
        var dry = ScratchDryRun.Of(_cache, proposal);
        Assert.Equal(["lexical/lexEntry/entryRefs"], dry.ExpectedEffects.Select(e => e.Field));
        Assert.Equal(Id(reference), dry.ExpectedEffects[0].CanonicalId);
        Assert.Single(source.EntryRefsOS);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", ApplyModes.Person);
        Assert.Empty(source.EntryRefsOS);
        Assert.Single(source.SensesOS);
        Assert.False(_cache.ServiceLocator.ObjectRepository.TryGetObject(reference.Guid, out _));
    }

    [Fact]
    public void TargetedUnlinkRemovesSingleComponentVariantReferenceAndKeepsMainEntry()
    {
        var (source, reference, target, type) = Seed(addSense: true);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            reference.ComponentLexemesRS.Add(target);
            reference.VariantEntryTypesRS.Add(type);
        });
        var intent = UnlinkVariantIntentParser.Parse(JsonDocument.Parse(
            $"{{\"target\":\"{Id(reference).Value}\",\"component\":\"{Id(target).Value}\",\"expectedComponents\":[\"{Id(target).Value}\"]}}").RootElement);
        var proposal = Proposal(UnlinkVariantComposer.Build(_cache, intent));
        var dry = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", ApplyModes.Person);
        Assert.Empty(source.EntryRefsOS);
        Assert.True(_cache.ServiceLocator.ObjectRepository.TryGetObject(target.Guid, out _));
    }

    [Fact]
    public void RemovingOneComponentFromMultiComponentReferenceKeepsRemainingTargetEvenWithoutSense()
    {
        var (source, reference, target1, type) = Seed(addSense: false);
        ILexEntry target2 = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            target2 = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            reference.ComponentLexemesRS.Add(target1);
            reference.ComponentLexemesRS.Add(target2);
            reference.VariantEntryTypesRS.Add(type);
        });
        var operations = UnlinkVariantComposer.Build(_cache,
            new(Id(reference), Component: Id(target1), ExpectedComponents: [Id(target1), Id(target2)]));
        var proposal = Proposal(operations);
        var dry = ScratchDryRun.Of(_cache, proposal);
        Assert.Contains("lexical/lexEntryRef/componentLexemes", dry.ExpectedEffects.Select(e => e.Field));
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", ApplyModes.Person);
        Assert.Single(source.EntryRefsOS);
        Assert.Equal(target2.Guid, Assert.Single(reference.ComponentLexemesRS).Guid);
        Assert.Equal(type.Guid, Assert.Single(reference.VariantEntryTypesRS).Guid);
    }

    [Fact]
    public void WrongExpectedComponentAndStaleReferenceAreRefused()
    {
        var (_, reference, target, type) = Seed(addSense: true);
        ILexEntry other = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            other = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            reference.ComponentLexemesRS.Add(target);
            reference.VariantEntryTypesRS.Add(type);
        });

        Assert.Equal(RefusalCodes.VariantStaleReference, Assert.ThrowsAny<ProposalRefusalException>(() =>
            UnlinkVariantComposer.Build(_cache, new(Id(reference), ExpectedComponents: [Id(other)]))).Code);
        Assert.Equal(RefusalCodes.VariantStaleReference, Assert.ThrowsAny<ProposalRefusalException>(() =>
            UnlinkVariantComposer.Build(_cache, new(Id(reference), ExpectedComponents: []))).Code);
        Assert.Equal(RefusalCodes.VariantStaleReference, Assert.ThrowsAny<ProposalRefusalException>(() =>
            UnlinkVariantComposer.Build(_cache, new(Id(reference), Component: Id(other)))).Code);

        var proposal = Proposal(UnlinkVariantComposer.Build(_cache, new(Id(reference), ExpectedComponents: [Id(target)])));
        var dry = ScratchDryRun.Of(_cache, proposal);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => reference.ComponentLexemesRS.Add(other));
        Assert.Throws<PreconditionRefusal>(() =>
            ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", ApplyModes.Person));
    }

    [Fact]
    public void EmptyVariantRefRejectsNonEmptyComponentGuard()
    {
        var (_, reference, target, _) = Seed(addSense: true);
        Assert.Equal(RefusalCodes.VariantStaleReference, Assert.ThrowsAny<ProposalRefusalException>(() =>
            UnlinkVariantComposer.Build(_cache, new(Id(reference), Component: Id(target)))).Code);
    }

    [Fact]
    public void SenselessEntryRefusesWithoutOptInAndSucceedsWithAllowSenseless()
    {
        var (source, reference, target, type) = Seed(addSense: false);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            reference.ComponentLexemesRS.Add(target);
            reference.VariantEntryTypesRS.Add(type);
        });

        var refusal = Assert.ThrowsAny<ProposalRefusalException>(() =>
            UnlinkVariantComposer.Build(_cache, new(Id(reference))));
        Assert.Equal(RefusalCodes.VariantUnlinkLeavesSenseless, refusal.Code);
        Assert.Contains("allowSenseless", refusal.Message);
        Assert.Single(source.EntryRefsOS);

        var operations = UnlinkVariantComposer.Build(_cache, new(Id(reference), AllowSenseless: true));
        var proposal = Proposal(operations);
        var dry = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", ApplyModes.Person);
        Assert.Empty(source.EntryRefsOS);
        Assert.Empty(source.SensesOS);
    }

    [Fact]
    public void SenselessEntryWithAnotherEntryRefAllowsRemovingEmptyVariantRefWithoutOptIn()
    {
        var (source, reference, target, _) = Seed(addSense: false);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var complexRef = _cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            source.EntryRefsOS.Add(complexRef);
            complexRef.RefType = LexEntryRefTags.krtComplexForm;
            complexRef.ComponentLexemesRS.Add(target);
        });

        var proposal = Proposal(UnlinkVariantComposer.Build(_cache, new(Id(reference), ExpectedComponents: [])));
        var dry = ScratchDryRun.Of(_cache, proposal);
        ProposalApplier.Apply(_cache, proposal, dry.Anchor, "tester", "", ApplyModes.Person);
        Assert.Single(source.EntryRefsOS);
        Assert.Equal(LexEntryRefTags.krtComplexForm, source.EntryRefsOS[0].RefType);
    }

    [Fact]
    public void ComplexFormReferenceIsRefusedAsInvalidVariantReference()
    {
        var (_, reference, _, _) = Seed(addSense: true);
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => reference.RefType = LexEntryRefTags.krtComplexForm);
        Assert.Equal(RefusalCodes.VariantInvalidReference, Assert.ThrowsAny<ProposalRefusalException>(() =>
            UnlinkVariantComposer.Build(_cache, new(Id(reference)))).Code);
    }

    private (ILexEntry Source, ILexEntryRef Reference, ILexEntry Target, ILexEntryType Type) Seed(bool addSense)
    {
        ILexEntry source = null!, target = null!;
        ILexEntryRef reference = null!;
        ILexEntryType type = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            var services = _cache.ServiceLocator;
            source = services.GetInstance<ILexEntryFactory>().Create();
            target = services.GetInstance<ILexEntryFactory>().Create();
            if (addSense)
                source.SensesOS.Add(services.GetInstance<ILexSenseFactory>().Create());
            reference = services.GetInstance<ILexEntryRefFactory>().Create();
            source.EntryRefsOS.Add(reference);
            reference.RefType = LexEntryRefTags.krtVariant;
            var list = _cache.LangProject.LexDbOA.VariantEntryTypesOA;
            if (list is null)
            {
                list = services.GetInstance<ICmPossibilityListFactory>().Create();
                _cache.LangProject.LexDbOA.VariantEntryTypesOA = list;
            }
            type = services.GetInstance<ILexEntryTypeFactory>().Create();
            list.PossibilitiesOS.Add(type);
        });
        return (source, reference, target, type);
    }

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);
    private static Proposal Proposal(IReadOnlyList<OperationEnvelope> operations) =>
        new(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, operations);
}
