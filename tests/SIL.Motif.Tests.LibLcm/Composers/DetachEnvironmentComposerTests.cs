using SIL.LCModel;
using SIL.LCModel.Core.Cellar;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Runner.Composers;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Composers;

[Collection(LcmCacheParallelCollections.Group1)]
public sealed class DetachEnvironmentComposerTests : IDisposable
{
    private readonly LcmCache _cache;
    private readonly ILexEntry _entry;
    private readonly IPhEnvironment _target;
    private readonly IPhEnvironment _other;

    public DetachEnvironmentComposerTests(PristineProjectFixture pristine)
    {
        _cache = pristine.NewScratch();
        _entry = _cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        IPhEnvironment target = null!, other = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            target = Environment("pulli", "/ ் _");
            other = Environment("other", "/ a _");
        });
        (_target, _other) = (target, other);
    }

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    private IPhEnvironment Environment(string name, string text)
    {
        var environment = _cache.ServiceLocator.GetInstance<IPhEnvironmentFactory>().Create();
        _cache.LangProject.PhonologicalDataOA.EnvironmentsOS.Add(environment);
        environment.Name.set_String(_cache.DefaultAnalWs, name);
        environment.StringRepresentation = TsStringUtils.MakeString(text, _cache.DefaultVernWs);
        return environment;
    }

    private static CanonicalId Id(ICmObject item) => CanonicalId.FromGuid(item.Guid);

    private IMoAffixAllomorph Affix()
    {
        IMoAffixAllomorph form = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            form = _cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            _entry.AlternateFormsOS.Add(form);
            form.MorphTypeRA = _cache.ServiceLocator.GetInstance<IMoMorphTypeRepository>().GetObject(MoMorphTypeTags.kguidMorphSuffix);
            form.Form.set_String(_cache.DefaultVernWs, "suffix");
        });
        return form;
    }

    private IMoStemAllomorph Stem() => Assert.IsAssignableFrom<IMoStemAllomorph>(_entry.LexemeFormOA);

    [Fact]
    public void RemovesTheEnvironmentFromEveryAllomorphKindAndKeepsTheOthersAndTheEnvironment()
    {
        var affix = Affix();
        var stem = Stem();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            stem.PhoneEnvRC.Add(_target);
            stem.PhoneEnvRC.Add(_other);
            affix.PhoneEnvRC.Add(_target);
            affix.PositionRS.Add(_target);
            affix.PositionRS.Add(_other);
        });
        var intent = new DetachEnvironmentIntent(Id(_target), "/ ் _");

        var users = DetachEnvironmentComposer.ReadAffectedUsers(_cache, intent);
        var operations = DetachEnvironmentComposer.Build(_cache, intent);
        SoundSystemComposerTests.Execute(_cache, operations);

        Assert.Equal(2, users.Count);
        Assert.Contains(users, user => user.Id == Id(stem).Value && user.Name.Contains("1 other environment"));
        Assert.Contains(users, user => user.Id == Id(affix).Value && user.Name.Contains("phoneEnv and position"));
        Assert.Equal(3, operations.Count);
        Assert.Equal([_other.Guid], stem.PhoneEnvRC.Select(item => item.Guid));
        Assert.Empty(affix.PhoneEnvRC);
        Assert.Equal([_other.Guid], affix.PositionRS.Select(item => item.Guid));
        Assert.Contains(_target, _cache.LangProject.PhonologicalDataOA.EnvironmentsOS);
    }

    [Fact]
    public void DeleteEnvironmentRunsAfterTheRemovalsAndDeletesTheEnvironment()
    {
        var stem = Stem();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () => stem.PhoneEnvRC.Add(_target));
        var operations = DetachEnvironmentComposer.Build(_cache, new(Id(_target), "pulli", DeleteEnvironment: true));

        SoundSystemComposerTests.Execute(_cache, operations);

        Assert.Equal(UnusedObjectDeleteOperationKinds.DeleteEnvironment, operations[^1].Kind);
        Assert.DoesNotContain(_target, _cache.LangProject.PhonologicalDataOA.EnvironmentsOS);
        Assert.Empty(stem.PhoneEnvRC);
    }

    [Fact]
    public void AnUnusedEnvironmentIsRefusedUnlessDeleteIsAsked()
    {
        var refusal = Assert.Throws<InvalidOperationException>(() => DetachEnvironmentComposer.Build(_cache, new(Id(_target), "pulli")));
        Assert.StartsWith(DetachEnvironmentComposer.Unused, refusal.Message, StringComparison.Ordinal);
        var delete = DetachEnvironmentComposer.Build(_cache, new(Id(_target), "pulli", DeleteEnvironment: true));
        Assert.Equal([UnusedObjectDeleteOperationKinds.DeleteEnvironment], delete.Select(operation => operation.Kind));
    }

    [Fact]
    public void AStaleGuardAndANonEnvironmentAreRefusedWithTheirNames()
    {
        var stale = Assert.Throws<InvalidOperationException>(() => DetachEnvironmentComposer.Build(_cache, new(Id(_target), "nope"))).Message;
        var notFound = Assert.Throws<InvalidOperationException>(() => DetachEnvironmentComposer.Build(_cache, new(Id(_entry), "x"))).Message;
        Assert.StartsWith(DetachEnvironmentComposer.Stale, stale, StringComparison.Ordinal);
        Assert.StartsWith(DetachEnvironmentComposer.NotFound, notFound, StringComparison.Ordinal);
        Assert.Contains("Next:", stale);
        Assert.Contains("Next:", notFound);
    }

    [Fact]
    public void AnAllomorphLeftWithNoEnvironmentIsListedAsAWarningAndTheDetachIsNotRefused()
    {
        var stem = Stem();
        var affix = Affix();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            stem.PhoneEnvRC.Add(_target);
            affix.PhoneEnvRC.Add(_target);
            affix.PhoneEnvRC.Add(_other);
        });

        var listing = DetachEnvironmentComposer.ReadAffectedUsers(_cache, new(Id(_target), "pulli"));
        var operations = DetachEnvironmentComposer.Build(_cache, new(Id(_target), "pulli"));

        var warning = Assert.Single(listing, item => item.Kind == DetachEnvironmentComposer.MatchesEverywhereKind);
        Assert.Equal(Id(stem).Value, warning.Id);
        Assert.Contains("matches in every environment", warning.Name);
        Assert.Equal(2, operations.Count);
    }

    [Fact]
    public void AHolderOfAnotherKindIsRefusedAsUnsupportedWithTheHolderListedAndNothingStaged()
    {
        // A custom reference field is how an environment gets a holder other than an allomorph.
        var metadata = (IFwMetaDataCacheManaged)_cache.MetaDataCacheAccessor;
        var environmentClass = metadata.GetClassIds().Single(id => metadata.GetClassName(id) == "PhEnvironment");
        var field = metadata.AddCustomField("LexEntry", "EnvironmentNote", CellarPropertyType.ReferenceAtomic, environmentClass);
        var stem = Stem();
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            stem.PhoneEnvRC.Add(_target);
            _cache.DomainDataByFlid.SetObjProp(_entry.Hvo, field, _target.Hvo);
        });

        var refusal = Assert.Throws<InvalidOperationException>(() => DetachEnvironmentComposer.Build(_cache, new(Id(_target), "pulli")));

        Assert.StartsWith(DetachEnvironmentComposer.Unsupported, refusal.Message, StringComparison.Ordinal);
        Assert.Contains(Id(_entry).Value, refusal.Message);
        Assert.Contains("Next:", refusal.Message);
    }
}
