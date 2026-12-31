using SIL.Motif.Host;
using System.Threading;
using Microsoft.Data.Sqlite;
using SIL.Motif.Host.LcmUtils;
using SIL.Motif.Host.Output;
using SIL.Motif.Host.Platform;
using SIL.Motif.Contract.Settings;

namespace SIL.Motif.Host.Store;

/// <summary>
/// What one schema supplies so <see cref="MotifSqliteStore"/> can open, create and validate a database
/// whose shape it does not itself know.
/// </summary>
/// <remarks>
/// <see cref="ValidateSchema"/> and <see cref="Create"/> close over whatever else that schema needs —
/// <see cref="MotifSchema.Create"/> closes over the requesting <c>ProjectLocator</c>, for instance — so
/// this descriptor only has to carry the four things that are not already fixed at the call site: the
/// application id, the schema this build requires, schema validation and one-step creation, and an
/// optional extra check on an existing database's identity before it is handed back.
/// </remarks>
internal sealed class MotifSqliteStoreDescriptor
{
    /// <summary>What to call this database when refusing it, so a user with both can tell them apart.</summary>
    public required string Name { get; init; }

    /// <summary>The SQLite <c>application_id</c> this schema's databases are stamped with.</summary>
    public required int ApplicationId { get; init; }

    /// <summary>The schema this build requires: an empty file is created at it, anything else is refused.</summary>
    public required int CurrentSchema { get; init; }

    /// <summary>Validates that an existing database has exactly <see cref="CurrentSchema"/>'s shape.</summary>
    public required Action<SqliteConnection, SqliteTransaction?> ValidateSchema { get; init; }

    /// <summary>Builds every table, index and identity row a brand-new database needs, in one step.</summary>
    public required Action<SqliteConnection, SqliteTransaction?> Create { get; init; }

    /// <summary>
    /// Runs once schema validation passes on an existing database, before it is handed back. <see
    /// cref="MotifSchema"/> uses this to reject a database registered to a different project or too old a
    /// worker; <see cref="MachineSchema"/> has nothing to check here and leaves it null.
    /// </summary>
    public Action<SqliteConnection>? BeforeOpen { get; init; }

    /// <summary>Runs on a writable open of an existing, validated store, before it is shared.</summary>
    public Action<SqliteConnection>? OnWritableOpen { get; init; }

    /// <summary>
    /// Keeps closed connections pooled for the store's lifetime instead of closing their files.
    /// </summary>
    /// <remarks>
    /// When the last unpooled connection closes, SQLite checkpoints and deletes the <c>-wal</c> and <c>-shm</c>
    /// files, and the next open creates them again. Where Windows Defender scans, that costs about 12 ms per
    /// repository call against about 2 ms pooled. A pooled store holds its files open until it is disposed, so a
    /// database whose deletion between calls must be noticed, as the machine database's is, stays unpooled.
    /// </remarks>
    public bool PooledConnections { get; init; }

    /// <summary>Enables incremental reclamation when creating a new database.</summary>
    public bool IncrementalVacuum { get; init; }

    /// <summary>
    /// Backs the store up for a caller holding it exclusively, for the reason named (<c>pre-upgrade</c>) before it is
    /// rebuilt. Null when the old store is simply kept until the rebuilt one has replaced it.
    /// </summary>
    public Func<string, StoreSafetyBackup>? BackUp { get; init; }

    /// <summary>
    /// Runs after an upgrade (or rebuild) has finished, with the backup it made, to keep the backups within their caps.
    /// A failure here never fails the upgrade.
    /// </summary>
    public Action<StoreSafetyBackup>? Retain { get; init; }

    /// <summary>Moves the old store aside instead of deleting it and returns where it went; null deletes it.</summary>
    public Func<string, StoreSafetyBackup>? MoveAside { get; init; }

    /// <summary>Runs when a crash left the old store moved aside but the new one not yet in place, to finish what the move owed.</summary>
    public Action<string>? CompleteMoveAside { get; init; }

    /// <summary>Whether a moved-aside store still lacks its receipt, which <see cref="CompleteMoveAside"/> would write.</summary>
    public Func<string, bool>? MoveAsideUnfinished { get; init; }

    /// <summary>Returns the newest moved-aside backup folder (with receipt) for a recovered upgrade, or null.</summary>
    public Func<string, string?>? RecoveredBackup { get; init; }

    /// <summary>
    /// For a store that is not at its path: says where its data is when a stopped upgrade or restore left it elsewhere,
    /// and what to run. Null when nothing was left.
    /// </summary>
    public Func<string, string?>? KeptElsewhere { get; init; }

    /// <summary>
    /// When true, an existing store of an older schema is replaced by a fresh one that <see cref="CarryAfterRebuild"/>
    /// fills from the old one. A newer store is still refused.
    /// </summary>
    public bool RebuildOlder { get; init; }

    /// <summary>
    /// Copies what a person authored out of the old store (the second argument; its backup when one was taken) into the
    /// freshly created store, in the transaction that creates it, and returns the rows it kept for each table.
    /// </summary>
    public Func<SqliteConnection, string, StoreCarryResult?>? CarryAfterRebuild { get; init; }

    /// <summary>Runs before an older store is replaced, to refuse one that is not this project's or needs a newer worker.</summary>
    public Action<string>? CheckBeforeRebuild { get; init; }

    /// <summary>Tables <see cref="CarryAfterRebuild"/> copies, so a rebuild's notice does not list them as dropped.</summary>
    public IReadOnlyCollection<string> CarriedTables { get; init; } = [];

    /// <summary>Throws when this request may not rebuild an older store, given its path, schema and rows per table.</summary>
    public Action<string, int, IReadOnlyDictionary<string, long>>? RequireRebuildRequest { get; init; }

    /// <summary>What a rebuilt store is called in the notice that says it was rebuilt.</summary>
    public string NoticeName { get; init; } = "project store";
}

/// <summary>
/// The open-and-create ceremony and connection lifecycle shared by every database Motif owns — a
/// project's Motif database and the machine store alike. <see cref="MotifDatabase"/> and
/// <see cref="MachineDatabase"/> are thin wrappers around this: each supplies its own
/// <see cref="MotifSqliteStoreDescriptor"/> and keeps its own public factory and argument checks, and this
/// module does the rest identically for both.
/// </summary>
/// <remarks>
/// <para>
/// Each open holds a shared use lease for the object's lifetime. Other Motif processes can take the same
/// lease, while reset needs an exclusive lease before it deletes an incompatible database. The separate
/// ownership lock is taken only while a fresh database is being created, because creation is the one
/// operation two processes must never interleave.
/// </para>
/// <para>
/// Creation itself runs inside <c>BEGIN IMMEDIATE</c>/<c>COMMIT</c>, with an explicit <c>ROLLBACK</c> on
/// failure, so a process that dies mid-creation leaves the file empty rather than half built — the next
/// opener sees an ordinary, uncreated database and tries again. A project schema may supply an upgrade
/// callback; other schemas refuse an existing database at a different version.
/// </para>
/// </remarks>
internal sealed class MotifSqliteStore : IDisposable
{
    /// <summary>Where an upgrade or reset is, for tests that stop it between steps as a crash would.</summary>
    internal static readonly TestHook<Action<string>> StepHook = new();

    /// <summary>The bytes free on the store's disk, for tests of an upgrade that does not fit.</summary>
    internal static readonly TestHook<Func<long>> FreeSpaceHook = new();

    private const long UpgradeSpaceMarginBytes = 64L << 20;

    private static readonly TimeSpan DefaultOwnershipPatience = TimeSpan.FromSeconds(30);
    private readonly string _path;
    private readonly string _name;
    private readonly FileStream _useLease;
    private readonly object _stateGate = new();
    private readonly HashSet<SqliteConnection> _connections = [];
    private readonly bool _pooled;
    private readonly bool _readOnly;
    private readonly string? _poolConnectionString;
    private bool _disposed;

    private MotifSqliteStore(string path, string name, FileStream useLease, bool pooled, bool readOnly = false)
    {
        _path = path;
        _name = name;
        _useLease = useLease;
        _pooled = pooled;
        _readOnly = readOnly;
        _poolConnectionString = pooled ? StoreFiles.PoolKey(path, readOnly) : null;
        if (_poolConnectionString is not null) StoreFiles.RegisterPoolOwner(_poolConnectionString);
    }

    /// <summary>Opens a store with a shared use lease, creating its schema if absent.</summary>
    /// <param name="path">The database file path.</param>
    /// <param name="descriptor">The schema and identity rules for the database.</param>
    /// <param name="ownershipPatience">Maximum wait for store locks; defaults to 30 seconds.</param>
    public static MotifSqliteStore Open(string path, MotifSqliteStoreDescriptor descriptor,
        TimeSpan? ownershipPatience = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var fullPath = MachineScope.FullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        FileStream? useLease = null;
        FileStream? ownership = null;
        StoreSafetyBackup? keptBackup = null;
        try
        {
            if (descriptor.RebuildOlder)
                keptBackup = PrepareRebuild(fullPath, descriptor, ownershipPatience ?? DefaultOwnershipPatience);
            useLease = AcquireUseLease(fullPath, ownershipPatience ?? DefaultOwnershipPatience);
            // Never create an empty store over data a stopped upgrade or restore left elsewhere.
            if (!HasContent(fullPath) && LeftElsewhere(fullPath, descriptor) is { } unfinished) throw unfinished;
            // This orders first creation without excluding other readers.
            if (NeedsCreation(fullPath))
                ownership = AcquireOwnership(fullPath, ownershipPatience ?? DefaultOwnershipPatience);
            using var connection = OpenInspectionConnection(fullPath);
            var schema = Inspect(connection, descriptor, fullPath);

            if (schema == 0)
            {
                // Outside a transaction auto_vacuum commits a page by itself; BEGIN IMMEDIATE would fix the mode at none.
                Execute(connection, descriptor.IncrementalVacuum ? "BEGIN;" : "BEGIN IMMEDIATE;");
                try
                {
                    if (descriptor.IncrementalVacuum) Execute(connection, "PRAGMA auto_vacuum = INCREMENTAL;");
                    Step("creating");
                    SetApplicationId(connection, descriptor.ApplicationId);
                    descriptor.Create(connection, null);
                    descriptor.ValidateSchema(connection, null);
                    SetUserVersion(connection, null, descriptor.CurrentSchema);
                    Execute(connection, "COMMIT;");
                }
                catch
                {
                    try { Execute(connection, "ROLLBACK;"); }
                    catch (SqliteException) { }
                    throw;
                }
            }
            else
            {
                ValidateExisting(connection, descriptor);
                descriptor.OnWritableOpen?.Invoke(connection);
            }

            SqliteConnections.EnableWal(connection);
            Step("opened");
            ownership?.Dispose();
            ownership = null;
            var store = new MotifSqliteStore(fullPath, descriptor.Name, useLease, descriptor.PooledConnections);
            useLease = null;
            // Old backups are pruned only once the new store has been opened and read.
            if (keptBackup is not null) Retain(descriptor, keptBackup);
            return store;
        }
        catch (Exception exception) when (keptBackup is not null && exception is not MotifStoreLockException)
        {
            ownership?.Dispose();
            useLease?.Dispose();
            var from = MotifDatabase.ReadStoreFileFacts(Path.Combine(keptBackup.Directory, StoreBackups.StoreName)).SchemaVersion;
            throw new MotifStoreUpgradeFailedException(fullPath, MotifStoreUpgradeFailedException.ReopenStep, from,
                descriptor.CurrentSchema, keptBackup, exception);
        }
        catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
        {
            ownership?.Dispose();
            useLease?.Dispose();
            throw new InvalidDataException($"The {descriptor.Name} is corrupt or is not a database.", exception);
        }
        catch (SqliteException exception)
        {
            ownership?.Dispose();
            useLease?.Dispose();
            throw new IOException($"The {descriptor.Name} is unavailable.", exception);
        }
        catch
        {
            ownership?.Dispose();
            useLease?.Dispose();
            throw;
        }
    }

    /// <summary>Opens a validated existing store for reads without creating or upgrading it.</summary>
    public static MotifSqliteStore OpenExistingReadOnly(string path, MotifSqliteStoreDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var fullPath = MachineScope.FullPath(path);
        FileStream? useLease = null;
        try
        {
            useLease = AcquireExistingReadLease(fullPath);
            using var connection = OpenReadOnlyConfiguredConnection(fullPath);
            if (Inspect(connection, descriptor, fullPath) == 0)
                throw new InvalidDataException($"The {descriptor.Name} has not been initialized.");
            ValidateExisting(connection, descriptor);
            var store = new MotifSqliteStore(fullPath, descriptor.Name, useLease, pooled: false, readOnly: true);
            useLease = null;
            return store;
        }
        catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
        {
            useLease?.Dispose();
            throw new InvalidDataException($"The {descriptor.Name} is corrupt or is not a database.", exception);
        }
        catch (SqliteException exception)
        {
            useLease?.Dispose();
            throw new IOException($"The {descriptor.Name} is unavailable.", exception);
        }
        catch
        {
            useLease?.Dispose();
            throw;
        }
    }

    // A failure to tidy old backups must never undo or hide an upgrade that finished.
    private static void Retain(MotifSqliteStoreDescriptor descriptor, StoreSafetyBackup safety)
    {
        try { descriptor.Retain?.Invoke(safety); }
        catch (Exception exception)
        {
            System.Diagnostics.Trace.TraceWarning("Motif could not tidy old store backups: " + exception.Message);
        }
    }

    // Backs up and removes an older store under both locks; the open that follows creates it empty.
    private static StoreSafetyBackup? PrepareRebuild(string path, MotifSqliteStoreDescriptor descriptor, TimeSpan patience)
    {
        if (!NeedsRebuild(path, descriptor, out _) && !File.Exists(path + RebuildingSuffix) &&
            descriptor.MoveAsideUnfinished?.Invoke(path) != true &&
            (HasContent(path) || LeftElsewhere(path, descriptor) is null)) return null;
        // Asked before anything is written, then again once nothing else can add to the store.
        RequireRequest(path, descriptor);
        using var ownership = AcquireOwnership(path, patience);
        var deadline = DateTime.UtcNow.Add(patience);
        FileStream lease;
        while (true)
        {
            try { lease = AcquireExclusiveUseLease(path); break; }
            catch (MotifStoreLockException) when (DateTime.UtcNow < deadline) { Thread.Sleep(25); }
        }
        using (lease)
        {
            RequireRequest(path, descriptor);
            var pending = path + RebuildingSuffix;
            if (!HasContent(path) && LeftElsewhere(path, descriptor) is { } left)
            {
                // The old store's receipt is owed either way: a restore of it needs one.
                descriptor.CompleteMoveAside?.Invoke(path);
                if (!left.Upgradable) throw left;
                // A crash after the old store was removed: the finished new store is the one to keep.
                StoreFiles.DeleteWithSidecars(path);
                MoveIntoPlace(pending, path);
                Step("recovered");
                RecordRecoveredNotice(path, descriptor);
                return null;
            }
            StoreFiles.DeleteWithSidecars(pending);
            // A moved-aside store that a crash left without its receipt gets it on any later open.
            descriptor.CompleteMoveAside?.Invoke(path);
            if (!NeedsRebuild(path, descriptor, out var schema)) return null;
            var next = descriptor.CurrentSchema;
            descriptor.CheckBeforeRebuild?.Invoke(path);
            RefuseWithoutRoom(path, schema, next);
            var dropped = CountRows(path).Where(pair => !descriptor.CarriedTables.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
            StoreSafetyBackup? safety = null;
            if (descriptor.BackUp is not null)
            {
                try { safety = descriptor.BackUp(StoreBackups.PreUpgrade); }
                catch (Exception exception) when (IsUpgradeFailure(exception))
                {
                    throw new MotifStoreUpgradeFailedException(path, MotifStoreUpgradeFailedException.BackupStep, schema, next, null, exception);
                }
            }
            Step("backed-up");
            StoreFiles.Quiesce(path);
            StoreCarryResult? carried = null;
            try
            {
                // The new store is built and checked beside the old one, which stays until the new one is complete.
                carried = BuildRebuilt(pending, descriptor, safety is null ? path : Path.Combine(safety.Directory, StoreBackups.StoreName));
                Step("carried");
                StoreFiles.Quiesce(path);
                // The main file goes first so a crash never leaves an older main file beside the log that was removed.
                if (descriptor.MoveAside is null) File.Delete(path);
                else safety = descriptor.MoveAside(StoreBackups.PreUpgrade);
                Step("main-removed");
                StoreFiles.DeleteOrphanSidecars(path);
                Step("old-removed");
                MoveIntoPlace(pending, path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
            {
                StoreFiles.Quiesce(path);
                if (File.Exists(path)) StoreFiles.DeleteWithSidecars(pending);
                // With the old store moved away, the next open finishes the swap.
                var step = File.Exists(path)
                    ? MotifStoreUpgradeFailedException.BuildStep : MotifStoreUpgradeFailedException.SwapStep;
                throw new MotifStoreUpgradeFailedException(path, step, schema, next, safety, exception);
            }
            catch when (File.Exists(path))
            {
                StoreFiles.Quiesce(path);
                StoreFiles.DeleteWithSidecars(pending);
                throw;
            }
            Step("rebuilt");
            StoreUpgradeNotices.Record(new StoreUpgradeNotice(path, schema, next, safety?.Directory, safety?.ReceiptPath, dropped,
                descriptor.NoticeName, carried?.Kept, carried?.UnreadableTrials ?? 0));
            return safety;
        }
    }

    private const string RebuildingSuffix = ".rebuilding";

    // An earlier build's new store; its swap could stop with no store in place.
    private const string EarlierRebuildingSuffix = ".upgrading";

    /// <summary>
    /// The one question to ask before treating a store as absent. True when the file is there, false when this project
    /// has no store, and a refusal when a stopped upgrade or restore left its data elsewhere.
    /// </summary>
    /// <exception cref="MotifStoreVersionException">The store is not at its path but its data is beside it.</exception>
    /// <exception cref="MotifStoreLockException">Another Motif process is putting it in place now.</exception>
    public static bool Exists(string path, MotifSqliteStoreDescriptor descriptor)
    {
        var fullPath = MachineScope.FullPath(path);
        if (HasContent(fullPath)) return true;
        // A running upgrade renames the new store into place, so nothing may open that file while it holds its locks.
        if (HasEvidence(fullPath, descriptor) && IsOwned(fullPath)) throw Busy();
        // Looked at once: a file that appears after this counts as absent, as its creator may not be done.
        var present = File.Exists(fullPath);
        if (present) AwaitCreation(fullPath);
        // A zero-length file with no lease holds no store yet; non-empty files still need their lease.
        if (LeftElsewhere(fullPath, descriptor) is not { } left)
            return present && File.Exists(fullPath + ".use.lock");
        if (HasContent(fullPath)) return true;
        if (IsOwned(fullPath)) throw Busy();
        throw left;

        static MotifStoreLockException Busy() => new("Another Motif process is working on this database.",
            new IOException("The store's owner lock is held."));
    }

    // A creator takes the owner lock before its file appears, and the file stays empty until the one commit.
    private static void AwaitCreation(string path)
    {
        if (HasContent(path) || !IsHeld(path + ".owner.lock", FileShare.None)) return;
        Step("awaiting-creation");
        using var ownership = AcquireOwnership(path, DefaultOwnershipPatience);
    }

    private static bool HasEvidence(string path, MotifSqliteStoreDescriptor descriptor) =>
        File.Exists(path + RebuildingSuffix) || File.Exists(path + EarlierRebuildingSuffix) ||
        descriptor.KeptElsewhere?.Invoke(path) is not null;

    /// <summary>Removes a new store an upgrade left behind, once another store has taken its place.</summary>
    public static void DiscardRebuild(string path) =>
        StoreFiles.DeleteWithSidecars(MachineScope.FullPath(path) + RebuildingSuffix);

    // Retried for a few seconds: on Windows the rename fails with a reader's handle open.
    private static void MoveIntoPlace(string pending, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try
            {
                File.Move(pending, path);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException &&
                DateTime.UtcNow < deadline && !File.Exists(path))
            {
                using var pause = new ManualResetEventSlim();
                pause.Wait(100);
            }
        }
    }

    /// <summary>Puts a finished rebuilt store in place when a crash left it beside a missing one; else does nothing.</summary>
    public static void FinishUnfinished(string path, MotifSqliteStoreDescriptor descriptor)
    {
        var fullPath = MachineScope.FullPath(path);
        if (!HasContent(fullPath) && (File.Exists(fullPath + RebuildingSuffix) ||
                descriptor.MoveAsideUnfinished?.Invoke(fullPath) == true))
            PrepareRebuild(fullPath, descriptor, DefaultOwnershipPatience);
    }

    private static void RecordRecoveredNotice(string path, MotifSqliteStoreDescriptor descriptor)
    {
        if (descriptor.MoveAsideUnfinished?.Invoke(path) == true) return;
        var backup = descriptor.RecoveredBackup?.Invoke(path);
        var oldStore = backup is null ? null : Path.Combine(backup, StoreBackups.StoreName);
        if (backup is null || oldStore is null || !File.Exists(oldStore)) return;
        try
        {
            var fromSchema = MotifDatabase.ReadStoreFileFacts(oldStore).SchemaVersion;
            var dropped = CountRows(oldStore).Where(pair => !descriptor.CarriedTables.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            var kept = CountRows(path).Where(pair => descriptor.CarriedTables.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            StoreUpgradeNotices.Record(new StoreUpgradeNotice(path, fromSchema, descriptor.CurrentSchema, backup,
                Path.Combine(backup, StoreBackups.ReceiptName), dropped, descriptor.NoticeName, kept));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            // Recovery already finished moving the new store into place; a damaged old backup must not undo it.
        }
    }

    private static bool HasContent(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    // Upgradable says an open can finish it; otherwise a person has to act on what the message names.
    private static MotifStoreVersionException? LeftElsewhere(string path, MotifSqliteStoreDescriptor descriptor)
    {
        var file = Path.GetFileName(path);
        var pending = path + RebuildingSuffix;
        var kept = descriptor.KeptElsewhere?.Invoke(path);
        if (File.Exists(pending) && NewerSchemaOf(pending, descriptor) is { } newer)
            return new(path, StoreUpgradeMessages.Format("NewerUpgrade", descriptor.Name, file, newer)) { Newer = true };
        if (File.Exists(pending))
            return IsFinished(pending, descriptor)
                ? new(path, StoreUpgradeMessages.Format("UnfinishedUpgrade", descriptor.Name, file)) { Upgradable = true }
                : new(path, StoreUpgradeMessages.Format("IncompleteUpgrade", descriptor.Name, file, pending, kept ?? ""));
        if (File.Exists(path + EarlierRebuildingSuffix))
            return new(path, EarlierUpgradeMessage(path, descriptor.Name));
        return kept is null ? null : new(path, StoreUpgradeMessages.Format("StoreKeptElsewhere", descriptor.Name, file, kept));
    }

    private static int? NewerSchemaOf(string pending, MotifSqliteStoreDescriptor descriptor)
    {
        try
        {
            using var connection = OpenReadOnly(pending);
            var schema = PragmaInt(connection, "user_version");
            return schema > descriptor.CurrentSchema && PragmaInt(connection, "application_id") == descriptor.ApplicationId
                ? schema : null;
        }
        catch (SqliteException) { return null; }
    }

    // The highest schema, then the newest copy of it, is the store the earlier build was upgrading.
    private static string EarlierUpgradeMessage(string path, string name)
    {
        var file = Path.GetFileName(path);
        var pattern = new System.Text.RegularExpressions.Regex(
            "^" + System.Text.RegularExpressions.Regex.Escape(file) + @"\.schema([0-9]{1,9})\.bak([0-9]{0,9})\z");
        var newest = Directory.EnumerateFiles(Path.GetDirectoryName(path)!)
            .Select(candidate => (candidate, match: pattern.Match(Path.GetFileName(candidate))))
            .Where(item => item.match.Success)
            .OrderBy(item => int.Parse(item.match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ThenBy(item => item.match.Groups[2].Value.Length == 0 ? 1
                : int.Parse(item.match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))
            .Select(item => item.candidate).LastOrDefault();
        if (newest is null)
            return StoreUpgradeMessages.Format("EarlierUpgradeNoBackup", name, file, path + EarlierRebuildingSuffix);
        var sidecars = string.Concat(new[] { "-wal", "-shm" }.Where(suffix => File.Exists(newest + suffix))
            .Select(suffix => $", '{newest + suffix}' to '{path + suffix}'"));
        return StoreUpgradeMessages.Format("EarlierUpgrade", name, file, newest, path, sidecars);
    }

    // An upgrade holds the owner lock and the use lease; an earlier build's held only the lease.
    private static bool IsOwned(string path) =>
        IsHeld(path + ".owner.lock", FileShare.None) || IsHeld(path + ".use.lock", FileShare.ReadWrite | FileShare.Delete);

    private static bool IsHeld(string lockPath, FileShare share)
    {
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.Read, share);
            return false;
        }
        catch (IOException exception) { return IsOwnershipLockContention(exception); }
    }

    // The old store is moved rather than copied, and the new one is built from part of it, so it is no larger.
    private static void RefuseWithoutRoom(string path, int schema, int next)
    {
        var wal = new FileInfo(path + "-wal");
        var bytes = new FileInfo(path).Length + (wal.Exists ? wal.Length : 0);
        if (HasRoom(Path.GetDirectoryName(path)!, bytes, out var neededMb, out var freeMb)) return;
        throw new MotifStoreUpgradeFailedException(path, MotifStoreUpgradeFailedException.SpaceStep, schema, next, null,
            new IOException(StoreUpgradeMessages.Format("NoSpace", neededMb, freeMb)));
    }

    /// <summary>
    /// Whether <paramref name="folder"/>'s disk has room for <paramref name="bytes"/> and a margin, with both figures
    /// in MiB when it has not. A folder whose free space cannot be asked counts as having room.
    /// </summary>
    internal static bool HasRoom(string folder, long bytes, out long neededMb, out long freeMb)
    {
        var needed = bytes + UpgradeSpaceMarginBytes;
        neededMb = (needed >> 20) + 1;
        freeMb = 0;
        long free;
        try
        {
            var existing = folder;
            while (!Directory.Exists(existing) && Path.GetDirectoryName(existing) is { } parent) existing = parent;
            free = FreeSpaceHook.Value?.Invoke() ?? new DriveInfo(existing).AvailableFreeSpace;
        }
        // A network share has no drive to ask; a full one still fails the write itself.
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException) { return true; }
        freeMb = free >> 20;
        return free >= needed;
    }

    private static StoreCarryResult? BuildRebuilt(string pending, MotifSqliteStoreDescriptor descriptor, string backupStore)
    {
        using var connection = OpenInspectionConnection(pending);
        if (descriptor.IncrementalVacuum) Execute(connection, "PRAGMA auto_vacuum = INCREMENTAL;");
        Execute(connection, "BEGIN IMMEDIATE;");
        try
        {
            SetApplicationId(connection, descriptor.ApplicationId);
            descriptor.Create(connection, null);
            var carried = descriptor.CarryAfterRebuild?.Invoke(connection, backupStore);
            Step("building");
            descriptor.ValidateSchema(connection, null);
            SetUserVersion(connection, null, descriptor.CurrentSchema);
            Execute(connection, "COMMIT;");
            return carried;
        }
        catch
        {
            try { Execute(connection, "ROLLBACK;"); }
            catch (SqliteException) { }
            throw;
        }
    }

    // Finished means the current schema and identity, which are committed last.
    private static bool IsFinished(string pending, MotifSqliteStoreDescriptor descriptor)
    {
        try
        {
            using var connection = OpenReadOnly(pending);
            if (PragmaInt(connection, "user_version") != descriptor.CurrentSchema ||
                PragmaInt(connection, "application_id") != descriptor.ApplicationId) return false;
            // The header alone would pass a file cut short.
            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA quick_check(1);";
            return check.ExecuteScalar() as string == "ok";
        }
        catch (SqliteException) { return false; }
    }

    // True for an older store of this kind; a newer, empty, foreign or broken file is left for Open to refuse.
    private static bool NeedsRebuild(string path, MotifSqliteStoreDescriptor descriptor, out int schema)
    {
        schema = 0;
        if (!File.Exists(path)) return false;
        try
        {
            using var connection = OpenReadOnly(path);
            schema = PragmaInt(connection, "user_version");
            return schema > 0 && schema < descriptor.CurrentSchema &&
                PragmaInt(connection, "application_id") == descriptor.ApplicationId;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static void RequireRequest(string path, MotifSqliteStoreDescriptor descriptor)
    {
        if (descriptor.RequireRebuildRequest is not { } require || !NeedsRebuild(path, descriptor, out var schema)) return;
        require(path, schema, CountRows(path, strict: true));
    }

    private static Dictionary<string, long> CountRows(string path, bool strict = false)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            using var connection = OpenReadOnly(path);
            var tables = new List<string>();
            using (var list = connection.CreateCommand())
            {
                list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
                using var reader = list.ExecuteReader();
                while (reader.Read()) tables.Add(reader.GetString(0));
            }
            foreach (var table in tables)
            {
                using var count = connection.CreateCommand();
                var quoted = "\"" + table.Replace("\"", "\"\"") + "\"";
                count.CommandText = "SELECT COUNT(*) FROM " + quoted + ";";
                counts[table] = Convert.ToInt64(count.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            }
        }
        // A count that decides whether results may be deleted must not come back short.
        catch (SqliteException) when (!strict) { }
        return counts;
    }

    internal static void Step(string name) => StepHook.Value?.Invoke(name);

    // A held lock, a project mismatch and a too-old worker are their own refusals, not a failed upgrade.
    /// <summary>Marks an InvalidDataException that says the source itself is unusable, not that the upgrade failed.</summary>
    internal const string SourceInvalidKey = "SourceInvalid";

    private static bool IsUpgradeFailure(Exception exception) => exception switch
    {
        MotifStoreLockException or MotifStoreUpgradeFailedException or MotifStoreVersionException => false,
        InvalidDataException => !StoreProjectMismatch.TryRead(exception, out _, out _) && !exception.Data.Contains(SourceInvalidKey),
        IOException or UnauthorizedAccessException or SqliteException => true,
        _ => false,
    };

    private static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new MotifSqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(path).AbsoluteUri, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>
    /// Runs <paramref name="act"/> in one write transaction on an existing store while nothing else has it open: under
    /// the creation lock and an exclusive use lease, so a Motif process holding the store makes this refuse.
    /// </summary>
    /// <exception cref="MotifStoreLockException">Another Motif process holds the store open.</exception>
    /// <exception cref="FileNotFoundException">The store file is absent.</exception>
    /// <exception cref="MotifStoreVersionException">The store was made by a newer Motif.</exception>
    public static T WithExclusiveAccess<T>(string path, MotifSqliteStoreDescriptor descriptor,
        TimeSpan? ownershipPatience, Func<SqliteConnection, SqliteTransaction, int, T> act)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(act);
        var fullPath = MachineScope.FullPath(path);
        using var ownership = AcquireOwnership(fullPath, ownershipPatience ?? DefaultOwnershipPatience);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The Motif database does not exist.", fullPath);
        using var useLease = AcquireExclusiveUseLease(fullPath);
        try
        {
            using var connection = OpenInspectionConnection(fullPath);
            var applicationId = PragmaInt(connection, "application_id");
            var schema = PragmaInt(connection, "user_version");
            if (applicationId != descriptor.ApplicationId || schema < 1)
                throw new InvalidDataException($"The file is not a {descriptor.Name}.");
            if (schema > descriptor.CurrentSchema)
                throw new MotifStoreVersionException(fullPath,
                    $"This {descriptor.Name} is at schema {schema} and this build understands " +
                    $"{descriptor.CurrentSchema}. Something newer opened it; install the newer Motif, or restore a pre-upgrade backup with motif store restore.")
                    { Newer = true };
            if (schema == descriptor.CurrentSchema) descriptor.ValidateSchema(connection, null);
            using var transaction = connection.BeginTransaction();
            var result = act(connection, transaction, schema);
            transaction.Commit();
            return result;
        }
        catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
        {
            throw new InvalidDataException($"The {descriptor.Name} is corrupt or is not a database.", exception);
        }
        catch (SqliteException exception)
        {
            throw new IOException($"The {descriptor.Name} is unavailable.", exception);
        }
    }

    /// <summary>
    /// Runs <paramref name="act"/> under the creation lock and an exclusive use lease, without opening the database, so
    /// a Motif process holding the store makes this refuse.
    /// </summary>
    /// <exception cref="MotifStoreLockException">Another Motif process holds the store open.</exception>
    public static T WithExclusiveFiles<T>(string path, TimeSpan? ownershipPatience, Func<T> act)
    {
        var fullPath = MachineScope.FullPath(path);
        using var ownership = AcquireOwnership(fullPath, ownershipPatience ?? DefaultOwnershipPatience);
        using var useLease = AcquireExclusiveUseLease(fullPath);
        return act();
    }

    public SqliteConnection OpenConnection()
    {
        lock (_stateGate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(MotifSqliteStore));
            SqliteConnection connection;
            try
            {
                connection = OpenConfiguredConnection(_path, _pooled, RemoveConnection, _readOnly);
            }
            catch (SqliteException exception) when (SqliteConnections.IsCorruption(exception))
            {
                throw new InvalidDataException($"The {_name} is corrupt or is not a database.", exception);
            }
            catch (SqliteException exception)
            {
                throw new IOException($"The {_name} is unavailable.", exception);
            }
            _connections.Add(connection);
            return connection;
        }
    }

    public string FullPath => _path;

    public int TrackedConnectionCount
    {
        get
        {
            lock (_stateGate) return _connections.Count;
        }
    }

    public void Dispose()
    {
        List<SqliteConnection> connections;
        lock (_stateGate)
        {
            if (_disposed) return;
            _disposed = true;
            connections = [.. _connections];
            _connections.Clear();
        }

        try
        {
            foreach (var connection in connections)
            {
                if (connection is OwnedSqliteConnection owned)
                    owned.DisposeFromOwner();
                else
                    connection.Dispose();
            }
        }
        finally
        {
            try
            {
                if (_poolConnectionString is not null) StoreFiles.ReleasePoolOwner(_poolConnectionString);
            }
            finally
            {
                _useLease.Dispose();
            }
        }
    }

    internal static SqliteConnection OpenConnectionForTesting(string path, Action<SqliteConnection> configure) =>
        OpenConnectionCore(path, configure);

    private static SqliteConnection OpenInspectionConnection(string path)
        => OpenConnectionCore(path, SqliteConnections.ConfigureSession);

    private static SqliteConnection OpenReadOnlyConfiguredConnection(string path)
        => OpenConnectionCore(path, SqliteConnections.ConfigureSession, readOnly: true);

    private static SqliteConnection OpenConfiguredConnection(
        string path,
        bool pooled,
        Action<SqliteConnection>? onDisposed = null,
        bool readOnly = false)
        => OpenConnectionCore(path, readOnly ? SqliteConnections.ConfigureSession : SqliteConnections.ConfigureConnection,
            onDisposed, pooled, readOnly);

    private static SqliteConnection OpenConnectionCore(
        string path,
        Action<SqliteConnection> configure,
        Action<SqliteConnection>? onDisposed = null,
        bool pooled = false,
        bool readOnly = false)
    {
        if (!readOnly) ReadVerbStoreAccess.ThrowIfWriteForbidden();
        var connectionString = StoreFiles.ConnectionString(path, pooled, readOnly);
        var connection = onDisposed is null
            ? new MotifSqliteConnection(connectionString)
            : new OwnedSqliteConnection(connectionString, onDisposed);
        try
        {
            if (HasShortTestTimeout(path)) connection.DefaultTimeout = 1;
            connection.Open();
            if (pooled) RollBackAbandonedTransaction(connection, path);
            configure(connection);
            if (HasShortTestTimeout(path))
                SqliteConnections.SetBusyTimeout(connection, SqliteConnections.ShortBusyTimeoutMilliseconds);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>Rolls back a transaction a pooled handle came back from the pool still holding.</summary>
    private static void RollBackAbandonedTransaction(SqliteConnection connection, string path)
    {
        if (connection.Handle is not { } handle || SQLitePCL.raw.sqlite3_get_autocommit(handle) != 0) return;
        InvocationOutput.Notice(NoticeKinds.Info, $"Motif rolled back a transaction left open on a pooled connection to {Path.GetFileName(path)}.");
        using var command = connection.CreateCommand();
        command.CommandText = "ROLLBACK;";
        command.ExecuteNonQuery();
    }

    internal static bool HasShortTestTimeout(string path) =>
        TestPoints.ShortBusyTimeout.Value is { } shortFor &&
        string.Equals(MachineScope.FullPath(shortFor), MachineScope.FullPath(path), HostPaths.Comparison);

    private void RemoveConnection(SqliteConnection connection)
    {
        lock (_stateGate)
            _connections.Remove(connection);
    }

    private sealed class OwnedSqliteConnection : MotifSqliteConnection
    {
        private readonly Action<SqliteConnection> _onDisposed;
        private bool _disposedByOwner;

        public OwnedSqliteConnection(string connectionString, Action<SqliteConnection> onDisposed)
            : base(connectionString) => _onDisposed = onDisposed;

        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            finally
            {
                if (disposing) _onDisposed(this);
            }
        }

        public void DisposeFromOwner()
        {
            _disposedByOwner = true;
            Dispose();
        }

        public override void Open()
        {
            if (_disposedByOwner) throw new ObjectDisposedException(nameof(OwnedSqliteConnection));
            base.Open();
        }
    }

    /// Throws for a file that is not this store at this build's schema; returns its schema, 0 before creation.
    private static int Inspect(SqliteConnection connection, MotifSqliteStoreDescriptor descriptor, string fullPath)
    {
        var applicationId = PragmaInt(connection, "application_id");
        var schema = PragmaInt(connection, "user_version");
        if (applicationId != 0 && applicationId != descriptor.ApplicationId)
            throw new InvalidDataException($"The file is not a {descriptor.Name}.");
        if (schema < 0)
            throw new InvalidDataException($"The {descriptor.Name} has an invalid schema generation.");
        if (schema > descriptor.CurrentSchema)
            throw new MotifStoreVersionException(fullPath,
                $"This {descriptor.Name} is at schema {schema} and this build understands " +
                $"{descriptor.CurrentSchema}. " +
                "Something newer opened it; install the newer Motif, or restore a pre-upgrade backup with motif store restore.")
                { Newer = true };

        var hasTables = HasUserTables(connection);
        if (applicationId == 0 && schema != 0)
            throw new InvalidDataException($"A {descriptor.Name} with a schema must have its application id.");
        if (schema == 0 && hasTables)
            throw new InvalidDataException($"The existing database has no registered {descriptor.Name} schema.");

        // A read-only open cannot upgrade; a store that is never rebuilt cannot be upgraded at all.
        if (schema != 0 && schema != descriptor.CurrentSchema)
            throw new MotifStoreVersionException(fullPath,
                StoreUpgradeMessages.Format(descriptor.RebuildOlder ? "OlderStore" : "UnsupportedSchema", descriptor.Name, Path.GetFileName(fullPath), schema, descriptor.CurrentSchema))
            { Upgradable = descriptor.RebuildOlder };
        return schema;
    }

    private static void ValidateExisting(SqliteConnection connection, MotifSqliteStoreDescriptor descriptor)
    {
        descriptor.ValidateSchema(connection, null);
        descriptor.BeforeOpen?.Invoke(connection);
    }

    /// True when the file is absent or empty, so it still needs its schema created.
    private static bool NeedsCreation(string path)
    {
        if (!File.Exists(path)) return true;
        try
        {
            using var connection = OpenInspectionConnection(path);
            return PragmaInt(connection, "user_version") == 0;
        }
        catch (SqliteException)
        {
            return true;
        }
    }

    // Waits rather than fails: two processes opening a database that needs migrating is ordinary.
    private static FileStream AcquireOwnership(string path, TimeSpan patience, Action? onWaiting = null)
    {
        var deadline = DateTime.UtcNow.Add(patience);
        while (true)
        {
            try { return AcquireOwnershipCore(path); }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                onWaiting?.Invoke();
                onWaiting = null;
                Thread.Sleep(25);
            }
        }
    }

    /// <summary>Acquires a database's ownership file for a platform-specific lock test.</summary>
    internal static FileStream AcquireOwnershipForTesting(string path, TimeSpan patience) =>
        AcquireOwnership(path, patience);

    // Waits as long as a busy database is waited for: a backup holds the store exclusively for a moment.
    internal static FileStream AcquireExistingReadLease(string path)
    {
        var deadline = DateTime.UtcNow.Add(TestPoints.ReadLeasePatience.Value?.Invoke() ??
            TimeSpan.FromMilliseconds(SqliteConnections.BusyTimeoutMilliseconds));
        while (true)
        {
            try
            {
                return new FileStream(path + ".use.lock", FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            }
            catch (IOException exception) when (IsOwnershipLockContention(exception))
            {
                if (DateTime.UtcNow >= deadline)
                    throw new MotifStoreLockException("Another Motif process is resetting this database.", exception);
                Step("read-lease-waiting");
                Thread.Sleep(25);
            }
        }
    }

    private static FileStream AcquireUseLease(string path, TimeSpan patience)
    {
        var deadline = DateTime.UtcNow.Add(patience);
        while (true)
        {
            try
            {
                // Shared access modes let every opener coexist and become shared Unix file locks.
                return new FileStream(path + ".use.lock", FileMode.OpenOrCreate, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            }
            catch (IOException exception) when (IsOwnershipLockContention(exception))
            {
                if (DateTime.UtcNow >= deadline)
                    throw new MotifStoreLockException("Another Motif process is resetting this database.", exception);
                Thread.Sleep(25);
            }
        }
    }

    private static FileStream AcquireExclusiveUseLease(string path)
    {
        try
        {
            return new FileStream(path + ".use.lock", FileMode.OpenOrCreate, FileAccess.Read,
                FileShare.None, 1, FileOptions.None);
        }
        catch (IOException exception) when (IsOwnershipLockContention(exception))
        {
            throw new MotifStoreLockException("Another Motif process has this database open.", exception);
        }
    }

    private static FileStream AcquireOwnershipCore(string path)
    {
        var lockPath = path + ".owner.lock";
        FileStream stream;
        try
        {
            stream = new FileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                HostPlatform.IsWindows ? FileOptions.DeleteOnClose : FileOptions.None);
        }
        catch (IOException exception) when (IsOwnershipLockContention(exception))
        {
            throw new MotifStoreLockException("Another Motif worker owns this database.", exception);
        }

        try
        {
            if (HostPlatform.IsWindows) stream.Lock(0, 1);
            return stream;
        }
        catch (IOException exception) when (IsOwnershipLockContention(exception))
        {
            stream.Dispose();
            throw new MotifStoreLockException("Another Motif worker owns this database.", exception);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static bool IsOwnershipLockContention(IOException exception) =>
        ProjectFileHeldException.IsSharingViolation(exception);

    private static bool HasUserTables(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type IN ('table', 'index', 'view', 'trigger') " +
            "AND name NOT LIKE 'sqlite_%';";
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
    }

    private static void SetApplicationId(SqliteConnection connection, int applicationId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA application_id = {applicationId};";
        command.ExecuteNonQuery();
    }

    private static int PragmaInt(SqliteConnection connection, string pragma)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA {pragma};";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static void SetUserVersion(SqliteConnection connection, SqliteTransaction? transaction, int version)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA user_version = {version};";
        command.ExecuteNonQuery();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
