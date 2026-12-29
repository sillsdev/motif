using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class ComplexFormRefComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    public ComplexFormRefComposerTests(PristineProjectFixture pristine) => _cache = pristine.NewScratch();
    public void Dispose() { if (!_cache.IsDisposed) _cache.Dispose(); }

    [Fact]
    public void LibLcmShowsADerivativeUnderItsPrimaryComponentOnly()
    {
        ILexEntry stem = null!, affix = null!;
        ILexEntryRef reference = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            stem = Entry();
            affix = Entry();
            var derived = Entry();
            reference = _cache.ServiceLocator.GetInstance<ILexEntryRefFactory>().Create();
            derived.EntryRefsOS.Add(reference);
            reference.RefType = LexEntryRefTags.krtComplexForm;
            reference.ComplexEntryTypesRS.Add(Derivation());
            derived.AddComponent(stem);
            derived.AddComponent(affix);
        });

        Assert.Equal([stem.Guid, affix.Guid], reference.ComponentLexemesRS.Select(item => item.Guid));
        Assert.Equal([stem.Guid], reference.PrimaryLexemesRS.Select(item => item.Guid));
        Assert.Equal([stem.Guid], reference.ShowComplexFormsInRS.Select(item => item.Guid));
    }

    public enum Named { Nothing, Empty, Affix }

    [Theory]
    [InlineData(true, false, Named.Nothing, "stem")]
    [InlineData(false, false, Named.Nothing, "")]
    [InlineData(true, false, Named.Empty, "")]
    [InlineData(true, false, Named.Affix, "affix")]
    [InlineData(true, true, Named.Nothing, "stem,affix")]
    public void TheComposedLinkShowsADerivativeUnderItsPrimaryUnlessAnotherListIsNamed(
        bool primary, bool otherType, Named named, string shown)
    {
        ILexEntry stem = null!, affix = null!, derived = null!;
        ILexEntryType type = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            stem = Entry();
            affix = Entry();
            derived = Entry();
            type = Derivation();
            if (!otherType) return;
            type = _cache.ServiceLocator.GetInstance<ILexEntryTypeFactory>().Create();
            _cache.LangProject.LexDbOA.ComplexEntryTypesOA.PossibilitiesOS.Add(type);
        });
        var operation = ComplexFormRefComposer.Build(_cache, new(Id(derived), [Id(stem), Id(affix)], [Id(type)],
            primary ? [Id(stem)] : null,
            named switch { Named.Empty => [], Named.Affix => [Id(affix)], _ => null }), CanonicalId.Mint(), CanonicalId.Mint());
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, [operation]);

        ProposalApplier.Apply(_cache, proposal, ScratchDryRun.Of(_cache, proposal).Anchor, "tester", "",
            SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal(shown.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(name => name == "stem" ? stem.Guid : affix.Guid),
            Assert.Single(derived.EntryRefsOS).ShowComplexFormsInRS.Select(item => item.Guid));
    }

    [Fact]
    public void EveryPrimaryIsListedAndASensePrimaryIsListedAsTheSense()
    {
        ILexEntry stem = null!, other = null!, derived = null!;
        ILexSense sense = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            stem = Entry();
            sense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            stem.SensesOS.Add(sense);
            other = Entry();
            derived = Entry();
        });
        var operation = ComplexFormRefComposer.Build(_cache, new(Id(derived), [Id(sense), Id(other)],
            [Id(Derivation())], [Id(sense), Id(other)], null), CanonicalId.Mint(), CanonicalId.Mint());
        var proposal = new Proposal(new Dictionary<string, string> { ["lexical"] = "1.0" }, CanonicalId.Mint(), null, [operation]);

        ProposalApplier.Apply(_cache, proposal, ScratchDryRun.Of(_cache, proposal).Anchor, "tester", "",
            SIL.Motif.Contract.Requests.ApplyModes.Person);

        Assert.Equal([sense.Guid, other.Guid],
            Assert.Single(derived.EntryRefsOS).ShowComplexFormsInRS.Select(item => item.Guid));
    }

    private static CanonicalId Id(ICmObject value) => CanonicalId.FromGuid(value.Guid);

    private ILexEntry Entry() => _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();

    private ILexEntryType Derivation() =>
        _cache.ServiceLocator.GetInstance<ILexEntryTypeRepository>().GetObject(LexEntryTypeTags.kguidLexTypDerivation);
}
