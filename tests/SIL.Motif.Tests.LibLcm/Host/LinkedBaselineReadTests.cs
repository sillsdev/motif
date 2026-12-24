using System.Security.Cryptography;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Host;
using SIL.Motif.Host.Assess;
using SIL.Motif.Host.Baselines;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.PanGloss;
using SIL.Motif.Host.Platform;
using SIL.Motif.Tests.TestFixtures;
using Xunit;

namespace SIL.Motif.Tests.Host;

/// <summary>A published Baseline is read through hard links: none of those reads may change it or copy its project file.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class LinkedBaselineReadTests : IDisposable
{
    private readonly string _root = MachineScope.Scratch("SIL.Motif.LinkedBaselineReadTests", Guid.NewGuid().ToString("N"));
    private readonly string _published;
    private readonly string _fwData;

    public LinkedBaselineReadTests(PristineProjectFixture pristine)
    {
        var source = pristine.CopyProjectFile();
        var writingSystems = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(source)!, "WritingSystemStore"), "*.ldml");
        _published = Path.Combine(_root, "baselines", new string('a', 64));
        _fwData = PublishedBaselineFixture.PublishAsync(source, writingSystems, _published).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        foreach (var folder in new[] { _root, BaselineScratchFactory.StagingRootFor(Path.Combine(_root, "baselines")) })
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void AReadOpensTheBaselinesOwnFileAndReleasesItsNameWhenDisposed()
    {
        using (var reader = BaselineReadCache.Open(_fwData))
        {
            var opened = reader.Cache.ProjectId.Path;
            Assert.NotEqual(_fwData, opened);
            Assert.Equal(IdentityOf(_fwData), IdentityOf(opened));
        }

        Assert.Equal(1u, FileIdentity.Read(_fwData)!.Value.LinkCount);
        Assert.False(Directory.Exists(BaselineScratchFactory.StagingRootFor(Path.Combine(_root, "baselines"))));
    }

    [Fact]
    public void AFinishedCopyIsReadThroughItsOwnFileAndKeepsItsBytes()
    {
        var job = Path.Combine(_root, "trials", "job");
        var copy = new ScratchCacheFactory().CopyToDirectory(_fwData, job).FwDataPath;
        var before = ManifestOf(job);
        var staging = BaselineScratchFactory.StagingRootFor(job);

        using (var reader = BaselineReadCache.OpenFinished(copy, staging))
        {
            var cache = reader.Cache;
            Assert.Equal(IdentityOf(copy), IdentityOf(cache.ProjectId.Path));
            Assert.Throws<InvalidOperationException>(() => new FwDataProjectLoader().Save(cache));
            // The job's folder still names one project, which is how its copy is found.
            Assert.Single(Directory.GetFiles(job, "*.fwdata", SearchOption.AllDirectories));
        }

        Assert.Equal(before, ManifestOf(job));
        Assert.Equal(1u, FileIdentity.Read(copy)!.Value.LinkCount);
        Assert.False(Directory.Exists(staging));
        Assert.Throws<BaselineStagingException>(() => BaselineReadCache.OpenFinished(copy, staging, (_, _) => 18));
    }

    [Fact]
    public void ALiveFolderNamedForNoDigestIsCopied()
    {
        var other = Path.Combine(_root, "baselines", "mine");
        Directory.CreateDirectory(Path.Combine(other, "WritingSystemStore"));
        var live = Path.Combine(other, Path.GetFileName(_fwData));
        File.Copy(_fwData, live);
        foreach (var file in Directory.GetFiles(Path.Combine(_published, "WritingSystemStore")))
            File.Copy(file, Path.Combine(other, "WritingSystemStore", Path.GetFileName(file)));

        using var reader = BaselineReadCache.Open(live);

        Assert.NotEqual(IdentityOf(live), IdentityOf(reader.Cache.ProjectId.Path));
    }

    [Fact]
    public void WritingSystemsSettingsAndSavesThroughAReadLeaveTheBaselinesBytesAndDigest()
    {
        var before = ManifestOf(_published);
        var digest = BatchInvocationEvidence.DigestSource(_fwData);

        using (var reader = BaselineReadCache.Open(_fwData))
        {
            var cache = reader.Cache;
            NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor, () =>
            {
                cache.ServiceLocator.WritingSystemManager.GetOrSet("de", out var added);
                cache.ServiceLocator.WritingSystems.AddToCurrentAnalysisWritingSystems(added);
                cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create();
            });
            cache.ServiceLocator.WritingSystemManager.Save();
            Assert.Throws<InvalidOperationException>(() => new FwDataProjectLoader().Save(cache));
            // Even a caller that got past that guard saves by rename, which parts the link from the Baseline.
            var staged = cache.ProjectId.Path;
            new FwDataProjectLoader().SavePrivate(cache);
            Assert.NotEqual(IdentityOf(_fwData), IdentityOf(staged));
        }

        Assert.Equal(before, ManifestOf(_published));
        Assert.Equal(digest, BatchInvocationEvidence.DigestSource(_fwData));
    }

    [Fact]
    public void ARefusedHardLinkRefusesTheReadAndCopiesNothing()
    {
        var refusal = Assert.Throws<BaselineStagingException>(() => BaselineReadCache.Open(_fwData, (_, _) => 18));

        Assert.Equal("job.baseline-staging-unavailable", refusal.Code);
        Assert.False(Directory.Exists(BaselineScratchFactory.StagingRootFor(Path.Combine(_root, "baselines"))));
    }

    [Fact]
    public async Task ReadersAtOnceEachOpenTheBaseline()
    {
        var digest = BatchInvocationEvidence.DigestSource(_fwData);

        var counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            using var reader = BaselineReadCache.Open(_fwData);
            Assert.Equal(digest, BatchInvocationEvidence.DigestSource(_fwData));
            return reader.Cache.ServiceLocator.GetInstance<ILexEntryRepository>().Count;
        })));

        Assert.Single(counts.Distinct());
    }

    [Fact]
    public void ADigestWaitsOutALoadThatHoldsAnotherNameOfTheFile()
    {
        var digest = BatchInvocationEvidence.DigestSource(_fwData);
        var other = Path.Combine(_root, "other.fwdata");
        BaselineScratchFactory.Link(_fwData, other);
        using var load = new FileStream(other, FileMode.Open, FileAccess.Read, FileShare.None);
        LinkedFiles.Waiting.Value = load.Dispose;

        Assert.Equal(digest, BatchInvocationEvidence.DigestSource(_fwData));
    }

    [Fact]
    public void ALoadWaitsOutAReaderOfTheBaselineThatOutlastsAProjectsUsualWait()
    {
        using var read = new FileStream(_fwData, FileMode.Open, FileAccess.Read, FileShare.Read);
        var waits = 0;
        // A project held by another process is refused after eight attempts.
        LinkedFiles.Waiting.Value = () => { if (++waits == 12) read.Dispose(); };

        using (BaselineReadCache.Open(_fwData)) { }

        Assert.Equal(12, waits);
    }

    [Fact]
    public void ASourceKeptFromABaselineIsItsFileAndOutlivesIt()
    {
        var digest = BatchInvocationEvidence.DigestSource(_fwData);

        var kept = AssessmentSourceFolders.Publish(Path.Combine(_root, "assessment-sources"), _fwData);

        Assert.Equal(IdentityOf(_fwData), IdentityOf(kept));
        Directory.Delete(_published, recursive: true);
        AssessmentSourceFolders.Verify(kept, digest);
    }

    [Fact]
    public void ARefusedHardLinkRefusesTheKeptSourceAndLeavesNoFolder()
    {
        var store = Path.Combine(_root, "assessment-sources");

        Assert.Throws<BaselineStagingException>(() => AssessmentSourceFolders.Publish(store, _fwData, (_, _) => 18));

        Assert.Empty(Directory.GetFileSystemEntries(store));
    }

    [Fact]
    public void AnAssessScratchLinksItsSourceAndLeavesItUnchanged()
    {
        var kept = AssessmentSourceFolders.Publish(Path.Combine(_root, "assessment-sources"), _fwData);
        var digest = BatchInvocationEvidence.DigestSource(kept);
        var before = ManifestOf(_published);
        string opened;

        using (var scratch = AssessmentSourceScratch.Create(kept, digest))
        {
            opened = scratch.Path;
            Assert.Equal(IdentityOf(kept), IdentityOf(opened));
            using var cache = new FwDataProjectLoader().LoadScratchCache(scratch.Copy);
        }

        Assert.False(File.Exists(opened));
        Assert.Equal(before, ManifestOf(_published));
        AssessmentSourceFolders.Verify(kept, digest);
    }

    [Fact]
    public void AnAssessScratchIsStagedBesideItsSourcesStoreWhereverTheTempFolderIs()
    {
        var kept = AssessmentSourceFolders.Publish(Path.Combine(_root, "assessment-sources"), _fwData);
        using var temp = MachineScope.UseTempRoot(Path.Combine(_root, "elsewhere"));
        var staging = BaselineScratchFactory.StagingRootFor(Path.Combine(_root, "assessment-sources"));

        using (var scratch = AssessmentSourceScratch.Create(kept, BatchInvocationEvidence.DigestSource(kept)))
            Assert.Equal(staging, Path.GetDirectoryName(Path.GetDirectoryName(scratch.Path)));

        Assert.False(Directory.Exists(staging));
    }

    [Fact]
    public void AnAssessScratchRefusesAChangedSourceAndARefusedLink()
    {
        var digest = BatchInvocationEvidence.DigestSource(_fwData);

        Assert.Throws<InvalidDataException>(() => AssessmentSourceScratch.Create(_fwData, "sha256:" + new string('0', 64)));
        Assert.Throws<BaselineStagingException>(() => AssessmentSourceScratch.Create(_fwData, digest, (_, _) => 18));

        Assert.Equal(1u, FileIdentity.Read(_fwData)!.Value.LinkCount);
    }

    private static (ulong, ulong, ulong) IdentityOf(string path)
    {
        var identity = FileIdentity.Read(path)!.Value;
        return (identity.Volume, identity.Index, identity.IndexHigh);
    }

    private static string ManifestOf(string root) => string.Join("\n",
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path) +
                (File.Exists(path) ? ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "")));
}
