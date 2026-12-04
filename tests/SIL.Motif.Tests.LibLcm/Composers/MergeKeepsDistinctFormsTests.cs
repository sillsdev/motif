using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Model.Effects;
using SIL.Motif.Runner.Apply;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Execution;
using SIL.Motif.Tests.TestFixtures;
using Xunit;
using static SIL.Motif.Tests.Composers.AffixTestSupport;

namespace SIL.Motif.Tests.Composers;

/// <summary>
/// Entry merge collapses two forms of one entry only when they are true duplicates; equal text with a different
/// inflection class or environment keeps both forms, and the Dry Run names each pair it kept apart.
/// </summary>
[Collection(LcmCacheParallelCollections.Group3)]
public sealed class MergeKeepsDistinctFormsTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly CanonicalId _category;
    private readonly CanonicalId _classX;
    private readonly CanonicalId _classY;

    public MergeKeepsDistinctFormsTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _category = CanonicalId.FromGuid(pristine.Seed.PartOfSpeechId);
        _classX = AddInflectionClass(_cache, _category, "classX");
        _classY = AddInflectionClass(_cache, _category, "classY");
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private IMoAffixAllomorph Affix(CanonicalId form) => (IMoAffixAllomorph)Get<IMoForm>(_cache, form);

    private void Restrict(CanonicalId form, CanonicalId? inflectionClass = null, CanonicalId? environment = null) =>
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => Restrict(Affix(form), inflectionClass, environment));

    private void Restrict(IMoAffixAllomorph form, CanonicalId? inflectionClass, CanonicalId? environment)
    {
        if (inflectionClass is { } cls)
            form.InflectionClassesRC.Add(Get<IMoInflClass>(_cache, cls));
        if (environment is { } env)
            form.PhoneEnvRC.Add(Get<IPhEnvironment>(_cache, env));
    }

    private IMoAffixAllomorph AddAlternate(CanonicalId entry, string text, CanonicalId? inflectionClass = null,
        CanonicalId? environment = null)
    {
        IMoAffixAllomorph alternate = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            alternate = _cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            Get<ILexEntry>(_cache, entry).AlternateFormsOS.Add(alternate);
            alternate.Form.set_String(_cache.DefaultVernWs, text);
            alternate.MorphTypeRA = Get<IMoMorphType>(_cache, MorphType(MoMorphTypeTags.kguidMorphSuffix));
            Restrict(alternate, inflectionClass, environment);
        });
        return alternate;
    }

    private Guid[] Classes(IMoForm form) => ((IMoAffixForm)form).InflectionClassesRC.Select(c => c.Guid).ToArray();

    private Guid[] Environments(IMoForm form) => ((IMoAffixAllomorph)form).PhoneEnvRC.Select(e => e.Guid).ToArray();

    [Fact]
    public void EqualTextWithDifferentInflectionClassesKeepsBothForms()
    {
        var kept = AddInflectionalPrefix(_cache, "an", _category);
        var merged = AddInflectionalPrefix(_cache, "an", _category);
        Restrict(kept.Form, _classX);
        Restrict(merged.Form, _classY);

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, kept.Entry)));

        var survivor = Get<ILexEntry>(_cache, kept.Entry);
        Assert.Equal([_classX.ToGuid()], Classes(survivor.LexemeFormOA));
        var alternate = Assert.Single(survivor.AlternateFormsOS);
        Assert.Equal(merged.Form.ToGuid(), alternate.Guid);
        Assert.Equal([_classY.ToGuid()], Classes(alternate));
        Assert.Equal("an", alternate.Form.VernacularDefaultWritingSystem.Text);
    }

    [Fact]
    public void ATrueDuplicateLexemeFormStillBecomesOneForm()
    {
        var kept = AddInflectionalPrefix(_cache, "an", _category);
        var merged = AddInflectionalPrefix(_cache, "an", _category);
        Restrict(kept.Form, _classX);
        Restrict(merged.Form, _classX);

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, kept.Entry)));

        var survivor = Get<ILexEntry>(_cache, kept.Entry);
        Assert.Empty(survivor.AlternateFormsOS);
        Assert.Equal([_classX.ToGuid()], Classes(survivor.LexemeFormOA));
    }

    [Fact]
    public void EqualTextWithDifferentEnvironmentsKeepsBothForms()
    {
        var kept = AddInflectionalPrefix(_cache, "an", _category);
        var merged = AddInflectionalPrefix(_cache, "an", _category);
        var first = AddEnvironment(_cache, "after-vowel");
        var second = AddEnvironment(_cache, "after-consonant");
        Restrict(kept.Form, environment: first);
        Restrict(merged.Form, environment: second);

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, kept.Entry)));

        var survivor = Get<ILexEntry>(_cache, kept.Entry);
        Assert.Equal([first.ToGuid()], Environments(survivor.LexemeFormOA));
        Assert.Equal([second.ToGuid()], Environments(Assert.Single(survivor.AlternateFormsOS)));
    }

    [Fact]
    public void ATrueDuplicateByEnvironmentStillBecomesOneForm()
    {
        var kept = AddInflectionalPrefix(_cache, "an", _category);
        var merged = AddInflectionalPrefix(_cache, "an", _category);
        var environment = AddEnvironment(_cache, "after-vowel");
        Restrict(kept.Form, environment: environment);
        Restrict(merged.Form, environment: environment);

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, kept.Entry)));

        var survivor = Get<ILexEntry>(_cache, kept.Entry);
        Assert.Empty(survivor.AlternateFormsOS);
        Assert.Equal([environment.ToGuid()], Environments(survivor.LexemeFormOA));
    }

    [Fact]
    public void AlternateFormsWithEqualTextKeepTheirOwnClassesAndOnlyDuplicatesCollapse()
    {
        var kept = AddInflectionalPrefix(_cache, "an", _category);
        var merged = AddInflectionalPrefix(_cache, "an", _category);
        var onSurvivor = AddAlternate(kept.Entry, "en", _classX);
        var duplicateOnSurvivor = AddAlternate(kept.Entry, "en", _classX);
        var onMerged = AddAlternate(merged.Entry, "en", _classY);

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, kept.Entry)));

        var survivor = Get<ILexEntry>(_cache, kept.Entry);
        var forms = survivor.AlternateFormsOS.Where(f => f.Form.VernacularDefaultWritingSystem.Text == "en").ToArray();
        Assert.Equal(2, forms.Length);
        Assert.Contains(forms, f => Classes(f).SequenceEqual([_classX.ToGuid()]));
        Assert.Contains(forms, f => Classes(f).SequenceEqual([_classY.ToGuid()]));
        Assert.Contains(survivor.AlternateFormsOS, f => f.Guid == onMerged.Guid);
        Assert.Equal(1, new[] { onSurvivor.Guid, duplicateOnSurvivor.Guid }.Count(g => Exists(_cache, CanonicalId.FromGuid(g))));
    }

    [Fact]
    public void TheDryRunNamesEachPairKeptApartAndWhatDiffered()
    {
        var kept = AddInflectionalPrefix(_cache, "an", _category);
        var merged = AddInflectionalPrefix(_cache, "an", _category);
        Restrict(kept.Form, _classX);
        Restrict(merged.Form, _classY);

        var proposal = Proposal(MergeLexicalEntriesComposer.Build(_cache, new(merged.Entry, kept.Entry)));
        var dryRun = ScratchDryRun.Of(_cache, proposal);
        var preview = dryRun.ExpectedEffects.Single(e => e.Preview is not null && e.Field != ExpectedEffect.WarningField).Preview!.Value.GetProperty("keptApart");

        var pair = Assert.Single(preview.EnumerateArray());
        Assert.Equal("an", pair.GetProperty("text").GetString());
        Assert.Equal(["InflectionClasses"], pair.GetProperty("differ").EnumerateArray().Select(d => d.GetString()!).ToArray());
        Assert.Contains(kept.Form.Value, pair.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(merged.Form.Value, pair.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void KeepingAFormApartLeavesTheHomographNumbersOfTheOtherEntriesRenumberedAsInLibLcm()
    {
        var first = AddInflectionalPrefix(_cache, "an", _category);
        var second = AddInflectionalPrefix(_cache, "an", _category);
        var third = AddInflectionalPrefix(_cache, "an", _category);
        Restrict(first.Form, _classX);
        Restrict(second.Form, _classY);
        Assert.Equal([1, 2, 3], new[] { first, second, third }.Select(e => Get<ILexEntry>(_cache, e.Entry).HomographNumber));

        ApplyOps(_cache, MergeLexicalEntriesComposer.Build(_cache, new(second.Entry, first.Entry)));

        Assert.Equal(1, Get<ILexEntry>(_cache, first.Entry).HomographNumber);
        Assert.Equal(2, Get<ILexEntry>(_cache, third.Entry).HomographNumber);
        Assert.Equal("an", Get<ILexEntry>(_cache, first.Entry).AlternateFormsOS.Single().Form.VernacularDefaultWritingSystem.Text);
        Assert.Equal("an", Get<ILexEntry>(_cache, first.Entry).LexemeFormOA.Form.VernacularDefaultWritingSystem.Text);
    }
}
