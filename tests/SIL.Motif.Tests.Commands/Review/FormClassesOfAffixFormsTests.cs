using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands.Review;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands.Review;

/// <summary>Pins that form classes read from every affix form, so an affix process is not an unknown form (#977).</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class FormClassesOfAffixFormsTests(PristineProjectFixture pristine)
{
    [Fact]
    public void AnAffixAllomorphAndAnAffixProcessBothListTheirDirectClassesOnly()
    {
        using var cache = pristine.NewScratch();
        IMoAffixAllomorph allomorph = null!;
        IMoAffixProcess process = null!;
        IMoAffixProcess unrestricted = null!;
        IMoInflClass parent = null!, child = null!;
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
        {
            var pos = cache.ServiceLocator.GetInstance<IPartOfSpeechRepository>().GetObject(pristine.Seed.PartOfSpeechId);
            parent = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            pos.InflectionClassesOC.Add(parent);
            child = cache.ServiceLocator.GetInstance<IMoInflClassFactory>().Create();
            parent.SubclassesOC.Add(child);
            var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.SecondEntryId);
            allomorph = cache.ServiceLocator.GetInstance<IMoAffixAllomorphFactory>().Create();
            entry.AlternateFormsOS.Add(allomorph);
            allomorph.InflectionClassesRC.Add(parent);
            process = cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
            entry.AlternateFormsOS.Add(process);
            process.InflectionClassesRC.Add(child);
            unrestricted = cache.ServiceLocator.GetInstance<IMoAffixProcessFactory>().Create();
            entry.AlternateFormsOS.Add(unrestricted);
        });

        Assert.Equal([CanonicalId.FromGuid(parent.Guid).Value], BaselineCauseSource.ClassesOf(allomorph).Select(item => item.Id));
        Assert.Equal([CanonicalId.FromGuid(child.Guid).Value], BaselineCauseSource.ClassesOf(process).Select(item => item.Id));
        Assert.Empty(BaselineCauseSource.ClassesOf(unrestricted));
    }
}
