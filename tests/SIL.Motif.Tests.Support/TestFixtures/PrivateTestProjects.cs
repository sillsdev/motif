using SIL.LCModel;
using SIL.Motif.Host.LcmUtils;

namespace SIL.Motif.Tests.TestFixtures;

/// <summary>Opens a project a test owns outright, so the test can edit and save it without taking a lease.</summary>
public static class PrivateTestProjects
{
    public static LcmCache LoadPrivateCache(this FwDataProjectLoader loader, string fwDataPath) =>
        FwDataProjectLoader.AdoptPrivateProject(loader.LoadScratchCache(fwDataPath));

    /// <summary>Saves a cache of a project the test owns; the cache is registered as private first.</summary>
    public static void SavePrivate(this FwDataProjectLoader loader, LcmCache cache) =>
        loader.Save(FwDataProjectLoader.AdoptPrivateProject(cache));
}
