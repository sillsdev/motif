using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Opens a project a test owns outright, so the test can edit and save it without taking a lease.</summary>
public static class PrivateTestProjects
{
    /// <summary>Wraps a test-owned project path so tests can pass it to <see cref="FwDataProjectLoader.LoadScratchCache"/>.</summary>
    public static PrivateProjectCopy PrivateCopy(string fwDataPath) => new(fwDataPath);

    /// <summary>Opens a test-owned project copy as a scratch cache, suppressing global writing-system persistence.</summary>
    public static LcmCache LoadScratchCopy(this FwDataProjectLoader loader, string fwDataPath, string? templatesFolder = null) =>
        loader.LoadScratchCache(new PrivateProjectCopy(fwDataPath), templatesFolder);

    public static LcmCache LoadPrivateCache(this FwDataProjectLoader loader, string fwDataPath) =>
        FwDataProjectLoader.AdoptPrivateProject(loader.LoadScratchCache(new PrivateProjectCopy(fwDataPath)));

    /// <summary>Saves a cache of a project the test owns; the cache is registered as private first.</summary>
    public static void SavePrivate(this FwDataProjectLoader loader, LcmCache cache) =>
        loader.Save(FwDataProjectLoader.AdoptPrivateProject(cache));
}
