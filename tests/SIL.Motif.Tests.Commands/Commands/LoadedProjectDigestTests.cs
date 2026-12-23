using System;
using System.IO;
using System.Linq;
using SIL.LCModel;
using SIL.LCModel.Infrastructure;
using SIL.Motif.Commands;
using SIL.Motif.Commands.Baselines;
using SIL.Motif.Commands.Store;
using SIL.Motif.Contract.Baselines;
using SIL.Motif.Contract.Responses;
using SIL.Motif.Host;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.LiveHost.Baselines;
using SIL.Motif.Tests.TestFixtures;
using SIL.Motif.Worker.Baselines;
using SIL.Motif.Worker.Projects;
using Xunit;

namespace SIL.Motif.Tests.Commands;

/// <summary>Pins when a loaded project is taken to be its Baseline without computing the semantic digest.</summary>
[Collection(global::SIL.Motif.Tests.TestFixtures.LcmCacheParallelCollections.Group0)]
public sealed class LoadedProjectDigestTests : IDisposable
{
    // A digest no model has: matching it proves that nothing was computed.
    private static readonly string NeverComputed = "sha256:" + new string('0', 64);

    private readonly PristineProjectFixture _pristine;
    private readonly string _managedRoot =
        MachineScope.Scratch("SIL.Motif.LoadedProjectDigestTests", Guid.NewGuid().ToString("N"));

    public LoadedProjectDigestTests(PristineProjectFixture pristine)
    {
        _pristine = pristine;
        Directory.CreateDirectory(_managedRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_managedRoot, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void BytesEqualToTheBaselineAreNotComputed()
    {
        var (path, baseline) = Captured();
        var recorded = Claiming(baseline, NeverComputed);

        using var cache = Load(path, recorded);

        Assert.True(LoadedProjectDigest.Matches(cache, recorded.Token));
    }

    [Fact]
    public void AnUnsavedChangeIsComputedAndRefused()
    {
        var (path, baseline) = Captured();
        using var cache = Load(path, baseline);
        Assert.True(LoadedProjectDigest.Matches(cache, baseline.Token));

        AddEntry(cache);

        Assert.False(LoadedProjectDigest.Matches(cache, baseline.Token));
    }

    [Fact]
    public void ASavedChangeIsComputedAndRefused()
    {
        var (path, baseline) = Captured();
        using var cache = Load(path, baseline);

        AddEntry(cache);
        new FwDataProjectLoader().SavePrivate(cache);

        Assert.False(LoadedProjectDigest.Matches(cache, baseline.Token));
    }

    [Fact]
    public void AFileReplacedWithTheBaselineAfterTheLoadIsComputedAndRefused()
    {
        var (path, baseline) = Captured();
        using (var edit = new FwDataProjectLoader().LoadCache(path))
        {
            AddEntry(edit);
            new FwDataProjectLoader().SavePrivate(edit);
        }
        using var cache = Load(path, baseline);

        File.Copy(baseline.FwDataPath, path, overwrite: true);

        Assert.False(LoadedProjectDigest.Matches(cache, baseline.Token));
    }

    [Fact]
    public void AnEditedLiveFileCopiedOverTheBaselinesFileIsComputedAndRefused()
    {
        var (path, baseline) = Captured();
        using (var edit = new FwDataProjectLoader().LoadCache(path))
        {
            AddEntry(edit);
            new FwDataProjectLoader().SavePrivate(edit);
        }
        File.SetAttributes(baseline.FwDataPath, FileAttributes.Normal);
        File.Copy(path, baseline.FwDataPath, overwrite: true);

        using var cache = Load(path, baseline);

        Assert.False(LoadedProjectDigest.Matches(cache, baseline.Token));
    }

    // Why equal .fwdata bytes are enough: the writing-system files take no part in the digest.
    [Fact]
    public void AChangedWritingSystemFileDoesNotMoveTheDigest()
    {
        var (path, baseline) = Captured();
        var ldml = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(path)!, "WritingSystemStore"), "*.ldml").First();
        var text = File.ReadAllText(ldml);
        File.WriteAllText(ldml, text.Replace("</ldml>", "<!-- edited --></ldml>"));
        Assert.NotEqual(text, File.ReadAllText(ldml));

        using var cache = new FwDataProjectLoader().LoadCache(path);

        Assert.Equal(baseline.Token.SemanticSnapshotDigest, BaselineSemanticDigest.Compute(cache));
    }

    private (string Path, BaselineRecord Baseline) Captured()
    {
        var path = _pristine.CopyProjectFile();
        var captured = BaselineCaptureCommand.Capture(new BaselineCaptureRequest(path), _managedRoot);
        Assert.True(captured.Succeeded, captured.Refusal?.Message);
        BaselineRecord? baseline = null;
        ProjectStoreCommand.Run(path, MotifProductVersion.CurrentText, (database, project) =>
        {
            baseline = new BaselineRepository(database).GetCurrentPublished(ProjectWorkspaceKey.Compute(project));
            return SIL.Motif.Contract.Commands.CommandOutcome<string>.Success("");
        });
        return (path, baseline!);
    }

    private static LcmCache Load(string path, BaselineRecord baseline) =>
        LoadedProjectDigest.Load(path, baseline, () => new FwDataProjectLoader().LoadCache(path));

    private static BaselineRecord Claiming(BaselineRecord baseline, string digest)
    {
        var token = baseline.Token;
        return baseline with
        {
            Token = new BaselineToken(token.ProjectIdentity, digest, token.ProjectionVersion, token.CapturedUtc,
                token.BundleDigest),
        };
    }

    private static void AddEntry(LcmCache cache) =>
        NonUndoableUnitOfWorkHelper.Do(cache.ActionHandlerAccessor,
            () => cache.ServiceLocator.GetInstance<ILexEntryFactory>().Create());
}
