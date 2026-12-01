using System.Text.Json;
using SIL.LCModel;
using SIL.LCModel.Core.KernelInterfaces;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Contract.Ids;
using SIL.Motif.Contract.Model;
using SIL.Motif.Runner.Operations;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Runner;

/// <summary>Pins how creating a lexicon entry reads its owning slot: an entry of the lexicon is a ref, any other object with the identity is a collision.</summary>
[Collection(LcmCacheParallelCollections.Group2)]
public sealed class LexDbEntriesCreateFootprintTests(PristineProjectFixture pristine)
{
    private static OperationEnvelope Create(LcmCache cache, Guid entity) =>
        new(CanonicalId.Mint(), LexDbEntriesOperationKinds.Create, entityId: CanonicalId.FromGuid(entity),
            target: CanonicalId.FromGuid(cache.LangProject.LexDbOA.Guid), after: JsonSerializer.SerializeToElement(new { }));

    [Fact]
    public void AnEntryOfTheLexiconIsARefAnotherObjectIsACollisionAndAFreshIdentityIsNeither()
    {
        using var cache = pristine.NewScratch();
        ILexEntry entry = null!;
        ILexSense sense = null!;
        UndoableUnitOfWorkHelper.Do("setup", "setup", cache.ServiceLocator.GetInstance<IActionHandler>(), () =>
        {
            var entryId = Guid.NewGuid();
            var made = OperationHandlerRegistry.Resolve(LexDbEntriesOperationKinds.Create, "test")
                .ApplyAndCaptureEffect(cache, Create(cache, entryId), []);
            Assert.Empty(made.Before);
            Assert.Equal(["ref"], made.After.Keys);
            Assert.Equal(CanonicalId.FromGuid(entryId).Value, made.After["ref"]);
            entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(entryId);
            sense = cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
        });
        Assert.Contains(entry, cache.LangProject.LexDbOA.Entries);
        var handler = OperationHandlerRegistry.Resolve(LexDbEntriesOperationKinds.Create, "test");

        var member = handler.ReadCurrentFootprint(cache, Create(cache, entry.Guid)).Before;
        var other = handler.ReadCurrentFootprint(cache, Create(cache, sense.Guid)).Before;
        var fresh = handler.ReadCurrentFootprint(cache, Create(cache, Guid.NewGuid())).Before;

        Assert.Equal(["ref"], member.Keys);
        Assert.Equal(CanonicalId.FromGuid(entry.Guid).Value, member["ref"]);
        Assert.Equal(["collision"], other.Keys);
        Assert.Equal(CanonicalId.FromGuid(sense.Guid).Value, other["collision"]);
        Assert.Empty(fresh);
    }
}
