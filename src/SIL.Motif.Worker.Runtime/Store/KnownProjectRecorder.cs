using SIL.Motif.Contract.Projects;
using SIL.Motif.Host.Store;
using SIL.Motif.Worker.Projects;

namespace SIL.Motif.Worker.Store;

/// <summary>Shares the machine-store registration policy used by command and CLI entry points.</summary>
public static class KnownProjectRecorder
{
    /// <summary>Result of updating the machine store after relocating a project's store.</summary>
    public sealed record RelocationOutcome(string? TransferredTag, Exception? Failure);

    /// <summary>Records a project, returning the storage cause when the machine store is unavailable.</summary>
    public static Exception? TryRecord(string managedRoot, ProjectLocator project)
    {
        try
        {
            using var machine = MachineDatabase.Open(managedRoot);
            new KnownProjectRegistry(machine).Record(
                ProjectWorkspaceKey.Compute(project), project.FullFwDataPath, DateTimeOffset.UtcNow);
            return null;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException or
            InvalidDataException or NotSupportedException or ProjectTagException)
        {
            return exception;
        }
    }

    /// <summary>
    /// Updates the machine store for a relocated project, moving any tag from <paramref name="oldProject"/> when
    /// <paramref name="transferTag"/> is <see langword="true"/>, and returning any failure instead of throwing.
    /// </summary>
    public static RelocationOutcome TryRelocate(
        string managedRoot, ProjectLocator oldProject, ProjectLocator newProject, bool transferTag)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
            ArgumentNullException.ThrowIfNull(oldProject);
            ArgumentNullException.ThrowIfNull(newProject);
            using var machine = MachineDatabase.Open(managedRoot);
            var relocation = new KnownProjectRegistry(machine).Relocate(
                ProjectWorkspaceKey.Compute(oldProject),
                ProjectWorkspaceKey.Compute(newProject),
                newProject.FullFwDataPath,
                DateTimeOffset.UtcNow,
                transferTag);
            return new RelocationOutcome(relocation.TransferredTag, null);
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException or
            InvalidDataException or NotSupportedException or ProjectTagException or
            Microsoft.Data.Sqlite.SqliteException)
        {
            return new RelocationOutcome(null, exception);
        }
    }

    /// <summary>Records a project with its default tag, or returns the existing tag unchanged.</summary>
    public static KnownProjectRecord EnsureKnown(string managedRoot, ProjectLocator project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
        ArgumentNullException.ThrowIfNull(project);
        using var machine = MachineDatabase.Open(managedRoot);
        return new KnownProjectRegistry(machine).EnsureTag(
            ProjectWorkspaceKey.Compute(project), project.FullFwDataPath, DateTimeOffset.UtcNow);
    }

    /// <summary>Reads the tag the machine store holds for a project, or <see langword="null"/> when it holds none.</summary>
    /// <remarks>Opens the store read-only, so it registers nothing and refreshes no last-seen time.</remarks>
    public static string? ReadTag(string managedRoot, ProjectLocator project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
        ArgumentNullException.ThrowIfNull(project);
        var path = SIL.Motif.Host.MotifDataPaths.MachineDatabase(managedRoot);
        if (!File.Exists(path)) return null;
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = path, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT ProjectTag FROM KnownProjects WHERE WorkspaceKey = $key;";
        command.Parameters.AddWithValue("$key", ProjectWorkspaceKey.Compute(project));
        return command.ExecuteScalar() as string;
    }

    /// <summary>Records or updates a project with a tag chosen by a person.</summary>
    public static KnownProjectRecord SetTag(string managedRoot, ProjectLocator project, string tag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
        ArgumentNullException.ThrowIfNull(project);
        using var machine = MachineDatabase.Open(managedRoot);
        return new KnownProjectRegistry(machine).RecordWithTag(
            ProjectWorkspaceKey.Compute(project), project.FullFwDataPath, DateTimeOffset.UtcNow, tag);
    }

    /// <summary>Removes a project's registration, so a copy that failed leaves no tag behind.</summary>
    public static void Forget(string managedRoot, ProjectLocator project)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
        ArgumentNullException.ThrowIfNull(project);
        using var machine = MachineDatabase.Open(managedRoot);
        new KnownProjectRegistry(machine).Forget(ProjectWorkspaceKey.Compute(project));
    }
}
