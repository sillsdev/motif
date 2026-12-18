using SIL.Motif.Host;
using SIL.Motif.Host.Assess;

namespace SIL.Motif.Worker.Store;

internal static class AssessmentSourceArtifactStore
{
    /// <summary>Retains the project as one source folder under the worker's <c>assessment-sources</c> and returns its <c>.fwdata</c>.</summary>
    internal static string Persist(string workerRoot, string sourcePath, string sourceIdentity,
        string? ownerStorePath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workerRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        var fullRoot = MachineScope.FullPath(workerRoot);
        var destination = AssessmentSourceFolders.Publish(
            MotifDataPaths.AssessmentSources(fullRoot), sourcePath);
        Verify(destination, sourceIdentity);
        EntryOwners.Record(fullRoot, MotifDataPaths.AssessmentSourcesFolder, sourceIdentity, ownerStorePath);
        return destination;
    }

    internal static void Verify(string sourcePath, string sourceIdentity) =>
        AssessmentSourceFolders.Verify(sourcePath, sourceIdentity);
}
