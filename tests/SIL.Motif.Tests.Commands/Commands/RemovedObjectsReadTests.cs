using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Runner.Snapshotting;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>
/// What a unit of work removes is read from LibLCM's own record of it, so a LibLCM that keeps that record
/// elsewhere fails here first.
/// </summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group3)]
public sealed class RemovedObjectsReadTests(PristineProjectFixture pristine) : IDisposable
{
    private readonly LcmCache _cache = pristine.NewScratch();

    public void Dispose()
    {
        if (!_cache.IsDisposed) _cache.Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARemovalIsReadWithItsClassAndOwnerAndTheCommitAddsNone(bool undoable)
    {
        var (entry, sense) = Entry();
        var before = All();
        IReadOnlyList<RemovedObjects.Removed> read = [];
        void Work()
        {
            var shortLived = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(shortLived);
            shortLived.Delete();
            entry.Delete();
            read = RemovedObjects.Read(_cache);
        }
        var entryId = entry.Guid;
        var senseId = sense.Guid;

        if (undoable) UndoableUnitOfWorkHelper.Do("u", "r", _cache.ActionHandlerAccessor, Work);
        else NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, Work);

        Assert.Equal(before.Except(All()).Order(), read.Select(item => item.Id).Order());
        Assert.Equal("LexEntry", Assert.Single(read, item => item.Id == entryId).ClassName);
        var removedSense = Assert.Single(read, item => item.Id == senseId);
        Assert.Equal(("LexSense", entryId), (removedSense.ClassName, removedSense.Owner));
    }

    [Fact]
    public void OnlyWhatFollowsTheMarkIsRead()
    {
        var (first, _) = Entry();
        var (second, _) = Entry();
        var secondId = second.Guid;

        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            first.Delete();
            var mark = RemovedObjects.Mark(_cache);
            second.Delete();
            var read = RemovedObjects.Read(_cache, mark);

            Assert.Contains(read, item => item.Id == secondId);
            Assert.Equal(2, read.Count(item => item.ClassName is "LexEntry" or "LexSense"));
        });
    }

    private (ILexEntry Entry, ILexSense Sense) Entry()
    {
        ILexEntry entry = null!;
        ILexSense sense = null!;
        NonUndoableUnitOfWorkHelper.Do(_cache.ActionHandlerAccessor, () =>
        {
            entry = _cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            sense = _cache.ServiceLocator.GetInstance<ILexSenseFactory>().Create();
            entry.SensesOS.Add(sense);
        });
        return (entry, sense);
    }

    private Guid[] All() =>
        _cache.ServiceLocator.GetInstance<ICmObjectRepository>().AllInstances().Select(item => item.Guid).ToArray();
}
