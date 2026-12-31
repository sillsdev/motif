using SIL.Motif.Host;
using Microsoft.Data.Sqlite;
using SIL.Motif.Contract.Projects;

namespace SIL.Motif.Host.Store;

/// <summary>Represents one process's connection boundary onto a project's Motif database.</summary>
/// <remarks>
/// A thin wrapper over <see cref="MotifSqliteStore"/>: this type owns only what is specific to a project
/// database — validating <see cref="ProjectLocator"/> and worker-version arguments, and the
/// <see cref="MotifSchema"/> descriptor those arguments feed. The open-and-create ceremony, shared active-use
/// lease, connection lifecycle, and failure translation it delegates to are shared with
/// <see cref="MachineDatabase"/>.
/// </remarks>
public sealed partial class MotifDatabase : IDisposable
{
    private readonly MotifSqliteStore _store;

    private MotifDatabase(MotifSqliteStore store, ProjectLocator project)
    {
        _store = store;
        Project = project;
    }

    /// <summary>The FieldWorks project paired with this database.</summary>
    public ProjectLocator Project { get; }

    /// <summary>
    /// Opens a project database with a shared active-use lease, creating it if absent. Older project stores
    /// carry authored data into the current schema; newer stores are refused.
    /// </summary>
    /// <param name="path">The sibling Motif database path.</param>
    /// <param name="project">The project locator that must match persisted metadata.</param>
    /// <param name="supportedSchema">The schema generation this worker requires; usually <see cref="MotifSchema.CurrentSchema"/>.</param>
    /// <param name="workerVersion">The worker version used for compatibility checks.</param>
    /// <param name="ownershipPatience">Maximum wait for store locks; defaults to 30 seconds.</param>
    /// <param name="timeProvider">The clock used when creating the database, or <see langword="null"/> for system time.</param>
    /// <returns>An owned database boundary whose connections are configured for worker use.</returns>
    /// <exception cref="InvalidDataException">The file identity, metadata, or project binding is invalid.</exception>
    /// <exception cref="NotSupportedException">The schema or worker compatibility is unsupported.</exception>
    public static MotifDatabase OpenOwned(
        string path,
        ProjectLocator project,
        int supportedSchema,
        Version workerVersion,
        TimeSpan? ownershipPatience = null,
        TimeProvider? timeProvider = null)
    {
        ReadVerbStoreAccess.ThrowIfWriteForbidden();
        var descriptor = Describe(path, project, supportedSchema, workerVersion, timeProvider);
        return new MotifDatabase(MotifSqliteStore.Open(path, descriptor, ownershipPatience), project);
    }

    /// <summary>Whether the project has a store; ask this, never <see cref="File.Exists"/>.</summary>
    /// <exception cref="MotifStoreVersionException">A stopped upgrade or restore left the store elsewhere.</exception>
    /// <exception cref="MotifStoreLockException">Another Motif process is putting it in place now.</exception>
    public static bool Exists(string path, ProjectLocator project) => MotifSqliteStore.Exists(path,
        Describe(path, project, MotifSchema.CurrentSchema, MotifProductVersion.Current));

    /// <summary>Finishes an upgrade a crash stopped after the old store was moved; for verbs that may write.</summary>
    public static void FinishUnfinishedUpgrade(string path, ProjectLocator project)
    {
        ReadVerbStoreAccess.ThrowIfWriteForbidden();
        MotifSqliteStore.FinishUnfinished(path, Describe(path, project, MotifSchema.CurrentSchema, MotifProductVersion.Current));
    }

    /// <summary>Opens a validated existing project store for read-only access without creating or upgrading it.</summary>
    /// <param name="path">The existing sibling Motif database path.</param>
    /// <param name="project">The project locator that must match persisted metadata.</param>
    /// <returns>A database boundary whose connections cannot write to the store.</returns>
    /// <exception cref="FileNotFoundException">The store's active-use lease does not exist.</exception>
    /// <exception cref="InvalidDataException">The file identity, metadata, or project binding is invalid.</exception>
    /// <exception cref="NotSupportedException">The store schema or worker compatibility is unsupported.</exception>
    /// <exception cref="IOException">The existing store is unavailable.</exception>
    public static MotifDatabase OpenExistingReadOnly(string path, ProjectLocator project)
    {
        _ = Exists(path, project);
        var descriptor = Describe(path, project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
        RefuseOlderStoreWithoutLease(path, descriptor.Name);
        return new MotifDatabase(MotifSqliteStore.OpenExistingReadOnly(path, descriptor), project);
    }

    // A malformed .motif.toml throws, so the store's Retain wrapper keeps every backup and traces why.
    private static int RetainedBackups(ProjectLocator project) =>
        new SIL.Motif.Host.Config.ProjectConfigurationReader().Read(project).RetentionBackups;

    private static MotifSqliteStoreDescriptor Describe(
        string path, ProjectLocator project, int supportedSchema, Version workerVersion,
        TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A database path is required.", nameof(path));
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(project.FullFwDataPath))
            throw new ArgumentException("A full .fwdata path is required.", nameof(project));
        if (string.IsNullOrWhiteSpace(project.FieldWorksProjectIdentity))
            throw new ArgumentException("A FieldWorks project identity is required.", nameof(project));
        ArgumentNullException.ThrowIfNull(workerVersion);
        if (supportedSchema < 1) throw new ArgumentOutOfRangeException(nameof(supportedSchema));
        if (supportedSchema > MotifSchema.CurrentSchema)
            throw new NotSupportedException($"Motif schema {supportedSchema} is not known to this worker.");
        if (workerVersion < MotifSchema.MinimumWorkerVersion(supportedSchema))
            throw new NotSupportedException(
                $"Worker {workerVersion} is older than schema {supportedSchema} minimum " +
                $"{MotifSchema.MinimumWorkerVersion(supportedSchema)}.");

        return new MotifSqliteStoreDescriptor
        {
            Name = "Motif database",
            ApplicationId = MotifSchema.ApplicationId,
            CurrentSchema = supportedSchema,
            IncrementalVacuum = true,
            ValidateSchema = MotifSchema.ValidateSchema,
            Create = (connection, transaction) => MotifSchema.Create(connection, transaction, project, timeProvider),
            // Every job, progress and Proposal write goes through here, so its files stay open between calls.
            PooledConnections = true,
            // An older store is replaced by a fresh one that keeps the Proposals and Receipts.
            RebuildOlder = supportedSchema == MotifSchema.CurrentSchema,
            CheckBeforeRebuild = old => RefuseOtherProjectOrNewerWorker(old, project, workerVersion),
            CarryAfterRebuild = StoreCarry.Copy,
            RequireRebuildRequest = (old, schema, rows) => RequireUpgradeRequest(old, project, schema, supportedSchema, rows),
            // The old store is moved aside, not deleted; the project's [retention] backups setting caps how many stay.
            MoveAside = reason => StoreBackups.MoveAsideHeldExclusively(project, path, reason, timeProvider),
            MoveAsideUnfinished = finished => StoreBackups.HasMoveAsideWithoutReceipt(project, finished, StoreBackups.PreUpgrade),
            CompleteMoveAside = finished => StoreBackups.CompleteMoveAside(project, finished, StoreBackups.PreUpgrade),
            RecoveredBackup = finished => StoreBackups.MovedStoreFolder(project, finished, withReceipt: true),
            KeptElsewhere = missing => KeptElsewhere(missing, project),
            Retain = safety => StoreBackupRetention.Prune(Path.GetDirectoryName(safety.Directory)!, StoreBackups.PreUpgrade,
                safety.Directory, supportedSchema, new StoreBackupRetentionPolicy(RetainedBackups(project),
                    StoreBackupRetentionPolicy.Default.MaxBytes), path),
            CarriedTables = StoreCarry.KeptTables,
            NoticeName = "project store",
            OnWritableOpen = MotifSchema.EnsureStoreId,
            BeforeOpen = connection =>
            {
                var metadata = MotifSchema.ReadMetadata(connection);
                EnsureLocatorMatches(metadata.Project, project, path);
                if (workerVersion < metadata.MinimumWorkerVersion)
                    throw new MotifStoreVersionException(MachineScope.FullPath(path),
                        $"Worker {workerVersion} is older than database minimum {metadata.MinimumWorkerVersion}. " +
                        "Install the newer Motif, or restore a pre-upgrade backup with motif store restore.")
                    { Newer = true };
            }
        };
    }

    // A reused pre-restore folder keeps an earlier attempt's store and numbers the later ones.
    private static string? NewestMovedStore(string folder)
    {
        if (!Directory.Exists(folder)) return null;
        const string again = StoreBackups.StoreName + ".again-";
        return Directory.EnumerateFiles(folder, StoreBackups.StoreName + "*")
            .Select(file => (file, name: Path.GetFileName(file)))
            .Select(item => (item.file, number: item.name == StoreBackups.StoreName ? 1
                : item.name.StartsWith(again, StringComparison.Ordinal) &&
                    int.TryParse(item.name[again.Length..], out var n) ? n : 0))
            .Where(item => item.number > 0).OrderBy(item => item.number).Select(item => item.file).LastOrDefault();
    }

    /// <summary>
    /// Whether the store at <paramref name="storePath"/> is missing while an upgrade, restore or backup of it is beside
    /// it, so what it names is unknown rather than nothing.
    /// </summary>
    public static bool StoppedPartway(string storePath)
    {
        if (File.Exists(storePath)) return false;
        const string extension = ".motif.db";
        var name = Path.GetFileName(storePath);
        if (File.Exists(storePath + ".rebuilding") || File.Exists(storePath + ".upgrading")) return true;
        if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) return false;
        var root = MotifDataPaths.Backups(
            Path.GetDirectoryName(MachineScope.FullPath(storePath))!, name[..^extension.Length]);
        return Directory.Exists(root) &&
            (Directory.EnumerateDirectories(root, StoreBackups.PreUpgrade + "-*")
                .Any(folder => File.Exists(Path.Combine(folder, StoreBackups.StoreName)) &&
                    !StoreBackups.HasReceipt(folder)) ||
             Directory.EnumerateDirectories(root, "pre-restore-*")
                .Any(folder => File.Exists(Path.Combine(folder, StoreBackups.RestoreIncompleteMarker)) &&
                    NewestMovedStore(Path.Combine(folder, "moved")) is not null));
    }

    // Where a project's store is when it is not at its path because an upgrade or restore stopped partway.
    private static string? KeptElsewhere(string path, ProjectLocator project)
    {
        var root = StoreBackups.BackupsRoot(path, project);
        if (Directory.Exists(root))
            foreach (var folder in Directory.EnumerateDirectories(root, "pre-restore-*"))
            {
                var marker = Path.Combine(folder, StoreBackups.RestoreIncompleteMarker);
                var moved = NewestMovedStore(Path.Combine(folder, "moved"));
                if (!File.Exists(marker) || moved is null) continue;
                var backup = File.ReadAllText(marker).Trim();
                return backup.Length > 0
                    ? StoreUpgradeMessages.Format("StoppedRestore", moved, backup)
                    : StoreUpgradeMessages.Format("StoppedRestoreUnnamed", moved, path);
            }
        var rebuilding = File.Exists(path + ".rebuilding");
        var old = StoreBackups.MovedStoreFolder(project, path, withReceipt: false) ??
            (rebuilding ? StoreBackups.MovedStoreFolder(project, path, withReceipt: true) : null);
        return old is null ? null : StoreUpgradeMessages.Format("MovedOldStore", old);
    }

    /// <summary>
    /// Reads the random id written when the store file at a path was created, or null when the file cannot be read
    /// as a current Motif store (absent, locked, another schema, or being created). A copy keeps its source's id.
    /// </summary>
    public static string? TryReadStoreId(string path)
    {
        try
        {
            using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = MachineScope.FullPath(path), Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT StoreId FROM MotifStoreIdentity WHERE Id = 1;";
            return command.ExecuteScalar() as string is { Length: > 0 } id ? id : null;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or InvalidOperationException
            or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Opens a configured connection while this worker owns the database.</summary>
    public SqliteConnection OpenConnection() => _store.OpenConnection();

    /// <summary>Reads an existing project store without creating it or changing its journal mode.</summary>
    /// <param name="path">The existing sibling Motif database path.</param>
    /// <param name="project">The project locator that must match persisted metadata.</param>
    /// <param name="read">Reads optional display data from one validated read-only transaction.</param>
    /// <returns>The data returned by <paramref name="read"/>.</returns>
    /// <remarks>Store leases fail immediately; entering the read snapshot waits at most one second for SQLite.</remarks>
    public static T ReadExisting<T>(string path, ProjectLocator project, Func<SqliteConnection, SqliteTransaction, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        _ = Exists(path, project);
        var descriptor = Describe(path, project, MotifSchema.CurrentSchema, MotifProductVersion.Current);
        RefuseOlderStoreWithoutLease(path, descriptor.Name);
        using var lease = MotifSqliteStore.AcquireExistingReadLease(path);
        using var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = MachineScope.FullPath(path),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1,
        }.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction(deferred: true);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "PRAGMA application_id;";
            if (Convert.ToInt32(command.ExecuteScalar()) != MotifSchema.ApplicationId)
                throw new InvalidDataException("The file is not a Motif project database.");
            command.CommandText = "PRAGMA user_version;";
            var schema = Convert.ToInt32(command.ExecuteScalar());
            if (schema > 0 && schema < MotifSchema.CurrentSchema) throw NeedsUpgrade(path, descriptor.Name, schema);
            if (schema != MotifSchema.CurrentSchema)
                throw new NotSupportedException("The project database has another schema version.");
        }
        MotifSchema.ValidateReadSchema(connection, transaction);
        var metadata = MotifSchema.ReadMetadata(connection, transaction);
        EnsureLocatorMatches(metadata.Project, project, path);
        if (MotifProductVersion.Current < metadata.MinimumWorkerVersion)
            throw new NotSupportedException("The project database requires a newer worker.");
        return read(connection, transaction);
    }

    // A store copied without its lock file would otherwise only say that storage is unavailable.
    private static void RefuseOlderStoreWithoutLease(string path, string name)
    {
        if (File.Exists(path + ".use.lock") || !File.Exists(path)) return;
        int schema;
        try { schema = ReadStoreFileFacts(path).SchemaVersion; }
        // What cannot be inspected is left to the missing-lock refusal that follows.
        catch (Exception exception) when (exception is IOException or InvalidDataException) { return; }
        if (schema > 0 && schema < MotifSchema.CurrentSchema) throw NeedsUpgrade(path, name, schema);
    }

    private static void RequireUpgradeRequest(string path, ProjectLocator project, int schema, int target,
        IReadOnlyDictionary<string, long> rows)
    {
        if (StoreUpgradeRequest.Active is not { } request) throw NeedsUpgrade(path, "Motif database", schema);
        var saved = SavedResultCounts.From(rows);
        if (request.DeleteSavedResults || !saved.Any) return;
        throw new MotifStoreVersionException(MachineScope.FullPath(path), StoreUpgradeMessages.Format("UpgradeDeletesResults",
            project.FullFwDataPath, schema, target, saved.Jobs, saved.Assessments, saved.WordResults, saved.ReviewReports))
        { Upgradable = true, WouldDelete = saved, FromSchema = schema };
    }

    private static MotifStoreVersionException NeedsUpgrade(string path, string name, int schema) =>
        new(MachineScope.FullPath(path), StoreUpgradeMessages.Format(
            "OlderStore", name, Path.GetFileName(path), schema, MotifSchema.CurrentSchema))
        { Upgradable = true };

    /// <summary>Gets the fully resolved path of the owned Motif database.</summary>
    public string FullPath => _store.FullPath;

    internal int TrackedConnectionCount => _store.TrackedConnectionCount;

    /// <summary>Closes this process's connections. Nothing is released for anyone else.</summary>
    public void Dispose() => _store.Dispose();

    internal static SqliteConnection OpenConfiguredConnectionForTesting(
        string path,
        Action<SqliteConnection> configure) => MotifSqliteStore.OpenConnectionForTesting(path, configure);

    // No backup is written of another project's store, or of one this worker may not read.
    internal static void RefuseOtherProjectOrNewerWorker(string path, ProjectLocator project, Version workerVersion)
    {
        using var connection = OpenReadOnlyUnpooled(MachineScope.FullPath(path));
        (ProjectLocator Project, Version MinimumWorkerVersion) metadata;
        try
        {
            metadata = MotifSchema.ReadMetadata(connection);
        }
        catch (SqliteException exception) when (!SqliteConnections.IsBusy(exception))
        {
            throw new InvalidDataException(StoreUpgradeMessages.Get("MissingMetadata"), exception)
            { Data = { [MotifSqliteStore.SourceInvalidKey] = true } };
        }
        EnsureLocatorMatches(metadata.Project, project, path);
        if (workerVersion < metadata.MinimumWorkerVersion)
            throw new MotifStoreVersionException(MachineScope.FullPath(path), StoreUpgradeMessages.Get("NewerWorker"))
            { Newer = true };
    }

    private static void EnsureLocatorMatches(ProjectLocator stored, ProjectLocator requested, string path)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(stored.FullFwDataPath, requested.FullFwDataPath) ||
            !StringComparer.Ordinal.Equals(stored.FieldWorksProjectIdentity, requested.FieldWorksProjectIdentity))
            throw StoreProjectMismatch.Create(MachineScope.FullPath(path), stored.FullFwDataPath);
    }
}
