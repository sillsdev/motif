using System.Diagnostics;
using System.Reflection;
using SIL.LCModel;
using SIL.LCModel.Core.Text;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Host;

[Collection(LcmCacheParallelCollections.Group0)]
public sealed class ProjectSaveLeaseTests(PristineProjectFixture pristine)
{
    [Fact]
    public void ASaveOfALiveProjectOpenedWithoutALeaseIsRefused()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadCache(path);

        var refused = Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
        Assert.Contains("without a held project lease", refused.Message);
        Assert.Throws<InvalidOperationException>(() => loader.Save(cache, path));
    }

    [Fact]
    public void ASaveOfAReadOpenedCacheIsRefusedEvenWhileAnotherCallerHoldsTheLease()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCache(path);

        Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
    }

    [Fact]
    public void ASaveOfAScratchOpenOfALiveProjectIsRefused()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var cache = loader.LoadScratchCopy(path);

        Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
    }

    [Fact]
    public void ASaveUnderTheLeaseTakenBeforeTheLoadSucceeds()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, lease);
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            cache.LangProject.Description.set_String(cache.DefaultAnalWs,
                TsStringUtils.MakeString("Edited under the lease", cache.DefaultAnalWs)));

        loader.Save(cache, path);

        Assert.Contains("Edited under the lease", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReadOpenOfAnOlderModelIsRefusedByNameAndLeavesTheFileByteIdentical(bool liveRead)
    {
        var path = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(path);
        var loader = new FwDataProjectLoader();

        var refused = Assert.Throws<ProjectModelOlderException>(() => liveRead ? loader.LoadLiveReadCache(path) : loader.LoadCache(path));

        Assert.Contains("Open this project once in FieldWorks first", refused.Message);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void AScratchOpenOfACopyStillUpgradesAnOlderModel()
    {
        var path = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(path);

        using var cache = new FwDataProjectLoader().LoadScratchCopy(path);

        Assert.NotEqual(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void AWriteOpenOfAnOlderModelIsRefusedAndTheFileStaysByteIdentical()
    {
        var path = pristine.CopyProjectFile();
        var before = OlderModelProject.Downgrade(path);
        using var lease = ProjectApplyLease.TryAcquire(path)!;

        Assert.Throws<ProjectModelOlderException>(() => new FwDataProjectLoader().LoadCacheForWrite(path, lease));
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("read")]
    [InlineData("live-read")]
    [InlineData("scratch")]
    [InlineData("write")]
    public void EveryOpenStopsLibLcmsOwnSaveTimer(string how)
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using var lease = how == "write" ? ProjectApplyLease.TryAcquire(path) : null;
        using var cache = how switch
        {
            "read" => loader.LoadCache(path),
            "live-read" => loader.LoadLiveReadCache(path),
            "scratch" => loader.LoadScratchCopy(path),
            _ => loader.LoadCacheForWrite(path, lease!),
        };

        var manager = cache.ServiceLocator.GetInstance<IUndoStackManager>();
        var timer = (System.Timers.Timer)manager.GetType()
            .GetField("m_saveTimer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(manager)!;
        Assert.False(timer.Enabled);
    }

    [Fact]
    public void ASaveAfterTheLeaseIsReleasedIsRefused()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        var lease = ProjectApplyLease.TryAcquire(path)!;
        using var cache = loader.LoadCacheForWrite(path, lease);
        lease.Dispose();

        var refused = Assert.Throws<InvalidOperationException>(() => loader.Save(cache));
        Assert.Contains("released", refused.Message);
    }

    [Fact]
    public void ALeaseForAnotherProjectOrAReleasedLeaseCannotOpenForWrite()
    {
        var path = pristine.CopyProjectFile();
        var other = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        using (var wrong = ProjectApplyLease.TryAcquire(other)!)
            Assert.Throws<InvalidOperationException>(() => loader.LoadCacheForWrite(path, wrong));
        var released = ProjectApplyLease.TryAcquire(path)!;
        released.Dispose();
        Assert.Throws<InvalidOperationException>(() => loader.LoadCacheForWrite(path, released));
    }

    [Fact]
    public void ASecondWriterIsRefusedItsLeaseWhileTheFirstHoldsOne()
    {
        var path = pristine.CopyProjectFile();
        using var first = ProjectApplyLease.TryAcquire(path)!;

        Assert.Null(ProjectApplyLease.TryAcquire(path));
    }

    [Fact]
    public void APrivateCopyMadeByTheScratchFactorySavesWithoutALease()
    {
        var path = pristine.CopyProjectFile();
        var loader = new FwDataProjectLoader();
        var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "private-" + Guid.NewGuid().ToString("N"));
        using var copy = new ScratchCacheFactory(loader).CreateFromFileCopy(path, root);

        loader.Save(copy);
    }

    [Fact]
    public void ACopyMadeWhileTheLeaseIsHeldDoesNotCarryTheLeaseFile()
    {
        var path = pristine.CopyProjectFile();
        var root = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(path))!, "held-" + Guid.NewGuid().ToString("N"));
        using var lease = ProjectApplyLease.TryAcquire(path)!;

        using var copy = new ScratchCacheFactory(new FwDataProjectLoader()).CreateFromFileCopy(path, root);

        Assert.DoesNotContain(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories), ProjectApplyLease.IsLeaseFile);
    }

    [Fact]
    public void LoadScratchCacheRequiresPrivateProjectCopyAndHasNoRawStringOverload()
    {
        var scratchOverloads = typeof(FwDataProjectLoader)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Where(method => method.Name == nameof(FwDataProjectLoader.LoadScratchCache))
            .ToArray();

        Assert.NotEmpty(scratchOverloads);
        Assert.All(scratchOverloads, method =>
        {
            var parameters = method.GetParameters();
            Assert.NotEmpty(parameters);
            Assert.Equal(typeof(PrivateProjectCopy), parameters[0].ParameterType);
        });
        Assert.Empty(typeof(PrivateProjectCopy).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.DoesNotContain(typeof(PrivateProjectCopy).GetMethods(BindingFlags.Public | BindingFlags.Static),
            method => method.Name is "op_Implicit" or "op_Explicit" &&
                method.GetParameters().Any(parameter => parameter.ParameterType == typeof(string)));
    }

    [Fact]
    public async Task ReadHolderIgnoresDeadProcessHolderAndDoesNotBlockRelease()
    {
        var root = MachineScope.UniqueScratch("lease-holder");
        Directory.CreateDirectory(root);
        try
        {
            var fwData = Path.Combine(root, "Project.fwdata");
            File.WriteAllText(fwData, "");
            var deadPid = await ExitedPidAsync();
            var holderPath = ProjectApplyLease.PathFor(fwData) + ".holder";
            File.WriteAllText(holderPath, $"{deadPid} dead-process");

            Assert.Null(ProjectApplyLease.ReadHolder(fwData));

            var lease = ProjectApplyLease.TryAcquire(fwData)!;
            Assert.StartsWith($"{Environment.ProcessId} ", ProjectApplyLease.ReadHolder(fwData), StringComparison.Ordinal);

            using (var concurrentReader = new FileStream(holderPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                Assert.True(concurrentReader.CanRead);
                lease.Dispose();
            }

            Assert.False(File.Exists(holderPath));
            Assert.Null(ProjectApplyLease.ReadHolder(fwData));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<int> ExitedPidAsync()
    {
        var start = HostPlatform.IsWindows
            ? new ProcessStartInfo("cmd.exe", "/c exit 0")
            : new ProcessStartInfo("true");
        start.UseShellExecute = false;
        using var child = TestChildren.Start(start);
        await child.WaitForExitAsync();
        return child.Id;
    }
}
