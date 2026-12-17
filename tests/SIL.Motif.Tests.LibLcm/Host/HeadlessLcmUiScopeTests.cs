using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Output;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Host;

/// <summary>A notice LibLCM raises from its own background write thread reaches the invocation that opened the cache.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class HeadlessLcmUiScopeTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ABackendWriteFailureOnLibLcmsBackgroundThreadLandsInTheOpeningInvocationsNotices()
    {
        using var scope = InvocationOutput.Begin(null, NoticeMode.Collect);
        using var cache = pristine.NewScratch();
        var path = cache.ProjectId.Path;
        var entry = cache.ServiceLocator.GetInstance<ILexEntryRepository>().GetObject(pristine.Seed.FirstEntryId);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            entry.Comment.set_String(cache.DefaultAnalWs, TsStringUtils.MakeString("unsaved", cache.DefaultAnalWs)));
        var backup = Path.ChangeExtension(path, "bak");
        if (File.Exists(backup)) File.Delete(backup);
        Directory.CreateDirectory(backup);
        try
        {
            Assert.Throws<IOException>(() => new FwDataProjectLoader().SavePrivate(cache));
            SpinWait.SpinUntil(() => scope.Notices.Count > 0, Wait.Scaled(TimeSpan.FromMinutes(1)));
        }
        finally { Directory.Delete(backup); }

        Assert.Contains(scope.Notices, notice => notice.Kind == NoticeKinds.Info && notice.Text.StartsWith("Error:", StringComparison.Ordinal));
    }
}
