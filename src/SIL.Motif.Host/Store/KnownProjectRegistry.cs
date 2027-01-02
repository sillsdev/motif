using SIL.Motif.Host;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace SIL.Motif.Host.Store;

/// <summary>One project this installation knows, its machine-local tag, and when it was last seen.</summary>
public sealed record KnownProjectRecord(
    string WorkspaceKey, string FullFwDataPath, DateTimeOffset LastSeenUtc, string? ProjectTag);

/// <summary>Result of updating <c>KnownProjects</c> after a store relocation.</summary>
public sealed record KnownProjectRelocation(KnownProjectRecord Record, string? TransferredTag);

/// <summary>Maintains Known projects in the machine store and assigns each one a unique project tag.</summary>
public sealed class KnownProjectRegistry
{
    private readonly MachineDatabase _database;

    public KnownProjectRegistry(MachineDatabase database) =>
        _database = database ?? throw new ArgumentNullException(nameof(database));

    /// <summary>The machine store's file, so a caller can tell whether the list may have changed.</summary>
    internal string StorePath => _database.FullPath;

    /// <summary>How stale <c>LastSeenUtc</c> may get before a repeat sighting of an unchanged project rewrites it.</summary>
    internal static readonly TimeSpan SeenResolution = TimeSpan.FromHours(1);

    /// <summary>Records a project, preserving its tag when the same workspace key is recorded again.</summary>
    public KnownProjectRecord Record(string workspaceKey, string fullFwDataPath, DateTimeOffset lastSeenUtc)
    {
        ValidateRecord(workspaceKey, fullFwDataPath, lastSeenUtc);
        var path = MachineScope.FullPath(fullFwDataPath);
        var seen = lastSeenUtc.ToString("O", CultureInfo.InvariantCulture);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        return Record(connection, transaction, workspaceKey, path, seen, lastSeenUtc);
    }

    /// <summary>
    /// Records <paramref name="newWorkspaceKey"/> at <paramref name="newFullFwDataPath"/>, moving
    /// <paramref name="oldWorkspaceKey"/>'s tag to it when <paramref name="transferTag"/> is <see langword="true"/>,
    /// the old row holds a tag, and the new path does not already hold a distinct tag.
    /// </summary>
    public KnownProjectRelocation Relocate(
        string oldWorkspaceKey, string newWorkspaceKey, string newFullFwDataPath, DateTimeOffset lastSeenUtc, bool transferTag)
    {
        RequireWorkspaceKey(oldWorkspaceKey);
        ValidateRecord(newWorkspaceKey, newFullFwDataPath, lastSeenUtc);
        var path = MachineScope.FullPath(newFullFwDataPath);
        var seen = lastSeenUtc.ToString("O", CultureInfo.InvariantCulture);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        if (transferTag && !StringComparer.Ordinal.Equals(oldWorkspaceKey, newWorkspaceKey))
        {
            var oldEntry = Find(connection, transaction, oldWorkspaceKey);
            var newEntry = Find(connection, transaction, newWorkspaceKey);
            if (oldEntry?.ProjectTag is { } transferredTag && newEntry?.ProjectTag is null)
            {
                if (newEntry is null)
                {
                    using var move = connection.CreateCommand();
                    move.Transaction = transaction;
                    move.CommandText = "UPDATE KnownProjects SET WorkspaceKey = $newKey, FullFwDataPath = $path, " +
                        "LastSeenUtc = $seen WHERE WorkspaceKey = $oldKey;";
                    move.Parameters.AddWithValue("$newKey", newWorkspaceKey);
                    move.Parameters.AddWithValue("$path", path);
                    move.Parameters.AddWithValue("$seen", seen);
                    move.Parameters.AddWithValue("$oldKey", oldWorkspaceKey);
                    move.ExecuteNonQuery();
                }
                else
                {
                    Delete(connection, transaction, oldWorkspaceKey);
                    UpdatePathAndSeen(connection, transaction, newWorkspaceKey, path, seen, transferredTag);
                }

                transaction.Commit();
                return new KnownProjectRelocation(
                    new KnownProjectRecord(newWorkspaceKey, path, lastSeenUtc, transferredTag), transferredTag);
            }
        }

        return new KnownProjectRelocation(Record(connection, transaction, newWorkspaceKey, path, seen, lastSeenUtc), null);
    }

    private static KnownProjectRecord Record(
        SqliteConnection connection, SqliteTransaction transaction, string workspaceKey, string path, string seen,
        DateTimeOffset lastSeenUtc)
    {
        var existing = Find(connection, transaction, workspaceKey);
        if (existing is not null)
        {
            var tag = existing.ProjectTag ?? TryDefaultTag(connection, transaction, path);
            // Nothing changed and the last sighting is recent: leave the row, and the file, as they are.
            if (existing.FullFwDataPath == path && existing.ProjectTag == tag &&
                (lastSeenUtc - existing.LastSeenUtc).Duration() < SeenResolution)
                return existing;
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE KnownProjects SET FullFwDataPath = $path, LastSeenUtc = $seen, " +
                "ProjectTag = $tag WHERE WorkspaceKey = $key;";
            update.Parameters.AddWithValue("$key", workspaceKey);
            update.Parameters.AddWithValue("$path", path);
            update.Parameters.AddWithValue("$seen", seen);
            update.Parameters.AddWithValue("$tag", (object?)tag ?? DBNull.Value);
            update.ExecuteNonQuery();
            transaction.Commit();
            return existing with { FullFwDataPath = path, LastSeenUtc = lastSeenUtc, ProjectTag = tag };
        }

        var tagForNewProject = TryDefaultTag(connection, transaction, path);
        Insert(connection, transaction, workspaceKey, path, seen, tagForNewProject);
        transaction.Commit();
        return new KnownProjectRecord(workspaceKey, path, lastSeenUtc, tagForNewProject);
    }

    /// <summary>Ensures a project has a usable tag, refusing when no automatic candidate is available.</summary>
    /// <exception cref="ProjectTagException">The vernacular or folder candidate cannot be assigned.</exception>
    public KnownProjectRecord EnsureTag(string workspaceKey, string fullFwDataPath, DateTimeOffset lastSeenUtc)
    {
        ValidateRecord(workspaceKey, fullFwDataPath, lastSeenUtc);
        var path = MachineScope.FullPath(fullFwDataPath);
        var seen = lastSeenUtc.ToString("O", CultureInfo.InvariantCulture);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var existing = Find(connection, transaction, workspaceKey);
        if (existing?.ProjectTag is { } retainedTag)
        {
            UpdatePathAndSeen(connection, transaction, workspaceKey, path, seen, retainedTag);
            transaction.Commit();
            return existing with { FullFwDataPath = path, LastSeenUtc = lastSeenUtc };
        }

        var tag = DefaultNamingHolder(connection, transaction, path);
        if (existing is null)
            Insert(connection, transaction, workspaceKey, path, seen, tag);
        else
            UpdatePathAndSeen(connection, transaction, workspaceKey, path, seen, tag);
        transaction.Commit();
        return new KnownProjectRecord(workspaceKey, path, lastSeenUtc, tag);
    }

    /// <summary>Records a project with a person's explicitly chosen tag.</summary>
    /// <exception cref="ProjectTagException">The tag is invalid or belongs to another Known project.</exception>
    public KnownProjectRecord RecordWithTag(
        string workspaceKey, string fullFwDataPath, DateTimeOffset lastSeenUtc, string tag)
    {
        ValidateRecord(workspaceKey, fullFwDataPath, lastSeenUtc);
        var path = MachineScope.FullPath(fullFwDataPath);
        RequireTag(tag, path);
        var seen = lastSeenUtc.ToString("O", CultureInfo.InvariantCulture);
        using var connection = _database.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var existing = Find(connection, transaction, workspaceKey);
        if (IsTaken(connection, transaction, tag, existing?.WorkspaceKey))
            throw new ProjectTagException(ProjectTagProblem.Taken, tag, path,
                HolderOf(connection, transaction, tag));

        if (existing is null)
        {
            Insert(connection, transaction, workspaceKey, path, seen, tag);
        }
        else
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE KnownProjects SET FullFwDataPath = $path, LastSeenUtc = $seen, " +
                "ProjectTag = $tag WHERE WorkspaceKey = $key;";
            update.Parameters.AddWithValue("$key", workspaceKey);
            update.Parameters.AddWithValue("$path", path);
            update.Parameters.AddWithValue("$seen", seen);
            update.Parameters.AddWithValue("$tag", tag);
            update.ExecuteNonQuery();
        }

        transaction.Commit();
        return new KnownProjectRecord(workspaceKey, path, lastSeenUtc, tag);
    }

    /// <summary>Finds one recorded project by its workspace key.</summary>
    public KnownProjectRecord? Find(string workspaceKey)
    {
        RequireWorkspaceKey(workspaceKey);
        using var connection = _database.OpenConnection();
        return Find(connection, null, workspaceKey);
    }

    /// <summary>Lists every recorded project, ordered by workspace key.</summary>
    public IReadOnlyList<KnownProjectRecord> List()
    {
        using var connection = _database.OpenConnection();
        return List(connection);
    }

    /// <summary>
    /// Lists every recorded project from the machine store under <paramref name="managedRoot"/> without opening it
    /// for writing: an absent store lists nothing, and nothing is created or upgraded.
    /// </summary>
    public static IReadOnlyList<KnownProjectRecord> ListExisting(string managedRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(managedRoot);
        var path = MotifDataPaths.MachineDatabase(managedRoot);
        // Still empty once any creation has finished means nobody completed one, so nothing was ever recorded.
        if (!MachineDatabase.Exists(managedRoot) || new FileInfo(path).Length == 0) return [];
        using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        return List(connection);
    }

    private static IReadOnlyList<KnownProjectRecord> List(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT WorkspaceKey, FullFwDataPath, LastSeenUtc, ProjectTag " +
            "FROM KnownProjects ORDER BY WorkspaceKey;";
        using var reader = command.ExecuteReader();
        var records = new List<KnownProjectRecord>();
        while (reader.Read()) records.Add(Read(reader));
        return records;
    }

    /// <summary>Removes a project from the registry. A project not present is left silently absent.</summary>
    public void Forget(string workspaceKey)
    {
        RequireWorkspaceKey(workspaceKey);
        using var connection = _database.OpenConnection();
        Delete(connection, null, workspaceKey);
    }

    private static void Delete(SqliteConnection connection, SqliteTransaction? transaction, string workspaceKey)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM KnownProjects WHERE WorkspaceKey = $key;";
        command.Parameters.AddWithValue("$key", workspaceKey);
        command.ExecuteNonQuery();
    }

    private static KnownProjectRecord? Find(
        SqliteConnection connection, SqliteTransaction? transaction, string workspaceKey)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT WorkspaceKey, FullFwDataPath, LastSeenUtc, ProjectTag " +
            "FROM KnownProjects WHERE WorkspaceKey = $key;";
        command.Parameters.AddWithValue("$key", workspaceKey);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    private static void Insert(
        SqliteConnection connection, SqliteTransaction transaction, string key, string path, string seen, string? tag)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO KnownProjects (WorkspaceKey, FullFwDataPath, LastSeenUtc, ProjectTag) " +
            "VALUES ($key, $path, $seen, $tag);";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$seen", seen);
        command.Parameters.AddWithValue("$tag", (object?)tag ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static void UpdatePathAndSeen(
        SqliteConnection connection, SqliteTransaction transaction, string key, string path, string seen, string tag)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE KnownProjects SET FullFwDataPath = $path, LastSeenUtc = $seen, " +
            "ProjectTag = $tag WHERE WorkspaceKey = $key;";
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$seen", seen);
        command.Parameters.AddWithValue("$tag", tag);
        command.ExecuteNonQuery();
    }

    private static string? TryDefaultTag(
        SqliteConnection connection, SqliteTransaction transaction, string path)
    {
        try
        {
            return DefaultNamingHolder(connection, transaction, path);
        }
        catch (ProjectTagException exception) when (exception.Problem == ProjectTagProblem.Unavailable)
        {
            return null;
        }
    }

    private static string DefaultNamingHolder(SqliteConnection connection, SqliteTransaction transaction, string path)
    {
        try { return ProjectTags.DefaultFree(path, path, candidate => IsTaken(connection, transaction, candidate, null)); }
        catch (ProjectTagException exception) when (exception.Problem == ProjectTagProblem.Taken)
        {
            throw new ProjectTagException(exception.Problem, exception.Tag, path,
                HolderOf(connection, transaction, exception.Tag));
        }
    }

    private static string? HolderOf(SqliteConnection connection, SqliteTransaction transaction, string tag)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT FullFwDataPath FROM KnownProjects WHERE ProjectTag = $tag LIMIT 1;";
        command.Parameters.AddWithValue("$tag", tag);
        return command.ExecuteScalar() as string;
    }

    /// <summary>A moved or deleted project leaves its row behind; its tag is free once its file is gone.</summary>
    private static void ReleaseStaleHolder(
        SqliteConnection connection, SqliteTransaction transaction, string tag, string? exceptWorkspaceKey)
    {
        using var find = connection.CreateCommand();
        find.Transaction = transaction;
        find.CommandText = "SELECT WorkspaceKey, FullFwDataPath FROM KnownProjects WHERE ProjectTag = $tag;";
        find.Parameters.AddWithValue("$tag", tag);
        string? staleKey = null;
        using (var reader = find.ExecuteReader())
        {
            if (!reader.Read()) return;
            var key = reader.GetString(0);
            if (key == exceptWorkspaceKey || File.Exists(reader.GetString(1))) return;
            staleKey = key;
        }

        using var release = connection.CreateCommand();
        release.Transaction = transaction;
        release.CommandText = "UPDATE KnownProjects SET ProjectTag = NULL WHERE WorkspaceKey = $key;";
        release.Parameters.AddWithValue("$key", staleKey);
        release.ExecuteNonQuery();
    }

    private static bool IsTaken(
        SqliteConnection connection, SqliteTransaction transaction, string tag, string? exceptWorkspaceKey)
    {
        ReleaseStaleHolder(connection, transaction, tag, exceptWorkspaceKey);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = exceptWorkspaceKey is null
            ? "SELECT EXISTS (SELECT 1 FROM KnownProjects WHERE ProjectTag = $tag);"
            : "SELECT EXISTS (SELECT 1 FROM KnownProjects WHERE ProjectTag = $tag AND WorkspaceKey <> $key);";
        command.Parameters.AddWithValue("$tag", tag);
        if (exceptWorkspaceKey is not null) command.Parameters.AddWithValue("$key", exceptWorkspaceKey);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0;
    }

    private static KnownProjectRecord Read(SqliteDataReader reader)
    {
        try
        {
            var lastSeen = DateTimeOffset.ParseExact(reader.GetString(2), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind);
            if (lastSeen.Offset != TimeSpan.Zero)
                throw new InvalidDataException("The persisted last-seen time is not UTC.");
            var tag = reader.IsDBNull(3) ? null : reader.GetString(3);
            if (tag is not null && !ProjectTags.IsValid(tag))
                throw new InvalidDataException("The persisted project tag is invalid.");
            return new KnownProjectRecord(reader.GetString(0), reader.GetString(1), lastSeen, tag);
        }
        catch (InvalidDataException) { throw; }
        catch (Exception exception) when (exception is FormatException or InvalidCastException)
        {
            throw new InvalidDataException("The persisted Known project row is malformed.", exception);
        }
    }

    private static void ValidateRecord(string workspaceKey, string fullFwDataPath, DateTimeOffset lastSeenUtc)
    {
        RequireWorkspaceKey(workspaceKey);
        if (string.IsNullOrWhiteSpace(fullFwDataPath))
            throw new ArgumentException("A full .fwdata path is required.", nameof(fullFwDataPath));
        if (lastSeenUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("The last-seen time must be UTC.", nameof(lastSeenUtc));
    }

    private static void RequireTag(string tag, string path)
    {
        if (!ProjectTags.IsValid(tag))
            throw new ProjectTagException(ProjectTagProblem.Invalid, tag ?? string.Empty, path);
    }

    private static void RequireWorkspaceKey(string workspaceKey)
    {
        if (string.IsNullOrWhiteSpace(workspaceKey))
            throw new ArgumentException("A project workspace key is required.", nameof(workspaceKey));
    }
}
