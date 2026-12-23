using SIL.LCModel;
using SIL.Motif.LiveHost.Baselines;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Builds the on-disk layout expected by tests that open a published Baseline.</summary>
internal static class PublishedBaselineFixture
{
    /// <summary>Publishes a loaded, saved project and returns the published <c>.fwdata</c> path.</summary>
    public static async Task<string> PublishAsync(LcmCache cache, string publishedRoot)
    {
        cache.ServiceLocator.WritingSystemManager.Save();
        var copy = await new SavedProjectFileCopier()
            .CopyAsync(cache.ProjectId.Path, publishedRoot, CancellationToken.None).ConfigureAwait(false);
        return Finish(publishedRoot, copy.FwDataPath);
    }

    /// <summary>Publishes saved project files and returns the published <c>.fwdata</c> path.</summary>
    public static Task<string> PublishAsync(
        string sourceFwDataPath,
        IReadOnlyList<string> sourceWritingSystemPaths,
        string publishedRoot)
    {
        var writingSystems = Directory.CreateDirectory(Path.Combine(publishedRoot, "WritingSystemStore")).FullName;
        var fwData = Path.Combine(publishedRoot, Path.GetFileName(sourceFwDataPath));
        File.Copy(sourceFwDataPath, fwData);
        foreach (var path in sourceWritingSystemPaths)
            File.Copy(path, Path.Combine(writingSystems, Path.GetFileName(path)));
        return Task.FromResult(Finish(publishedRoot, fwData));
    }

    private static string Finish(string publishedRoot, string fwData)
    {
        Directory.CreateDirectory(Path.Combine(publishedRoot, "WritingSystemStore"));
        Directory.CreateDirectory(Path.Combine(publishedRoot, "SharedSettings"));
        return fwData;
    }
}
